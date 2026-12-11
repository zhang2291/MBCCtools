using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.Media.Imaging;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using System.Diagnostics;
using System.Text.Json;

namespace MBCCtools.Recorder;

public sealed partial class MainWindow:Window
{
    private Project project=new();
    private Step? current;
    private IRecorderDevice? active;
    private DeviceChoice? connectedTo;
    private readonly RecordGesture gesture=new();
    private readonly DispatcherTimer timer=new(){Interval=TimeSpan.FromMilliseconds(900)};
    private Frame? shown;
    private Task<Frame>? previewCapture;
    private bool closed;
    private Bitmap? picture;
    private bool busy,recording,live,changing,dirty,closingWithApproval;
    private int startedCount;
    private int? recordAfterIndex;
    private Pixel? dragStart;
    private string drawing="roi";
    private Region? checkedBox;
    private string? modelDirectory;
    private string? pickedAdb;
    private string? linkedRoot;
    private sealed record Choice<T>(T Base,string Label){public override string ToString()=>Label;}
    private T Get<T>(string name) where T:Control=>this.FindControl<T>(name)??throw new InvalidOperationException("界面控件缺失："+name);
    private RecordingSurface SurfaceView=>Get<RecordingSurface>("Surface");
    private ListBox StepList=>Get<ListBox>("Steps");
    private ComboBox DeviceList=>Get<ComboBox>("Devices");
    private void Note(string s)=>Get<TextBlock>("Status").Text=s;
    private void Feedback(string s)=>Get<TextBlock>("Result").Text=s;
    private static readonly FilePickerFileType Images=new("图片"){Patterns=["*.png","*.jpg","*.jpeg","*.webp"]};
    private static readonly FilePickerFileType Json=new("录制台工程"){Patterns=["*.json"]};
    private static readonly FilePickerFileType ExistingFile=new("已有 Pipeline"){Patterns=["*.json","*.jsonc"]};
    private static readonly FilePickerFileType Zip=new("MAA 资源 ZIP"){Patterns=["*.zip"]};

    public MainWindow()
    {
        AvaloniaXamlLoader.Load(this);
        SetChoices("Scale", [new("short","短边 720（默认）"),new("raw","截图原始像素"),new("custom","自定义短边"),new("long","自定义长边")],project.Scale);
        Get<TextBox>("Entry").Text=project.Entry;
        Click("DiscoverButton",()=>ScanAsync());
        Click("PreviewButton",()=>ConnectPreviewAsync(false));
        Click("RecordButton",ToggleRecordAsync);
        Click("RecordAfterButton",async()=>{if(current is not {} selected||recording)return;if(selected.Success!=-1||selected.NextSteps is {Length:>0})throw new InvalidOperationException("当前步骤使用显式跳转。请在已有任务中明确要插入的位置。");recordAfterIndex=project.Steps.IndexOf(selected)+1;try{await ConnectPreviewAsync(true);}finally{if(!recording)recordAfterIndex=null;}});
        Click("OpenButton",OpenAsync);Click("SaveButton",async()=>{await TrySaveProjectAsync();});Click("ExportButton",ExportAsync);
        Click("ClearDraftButton",ConfirmClearDraftAsync);
        BindHelp("RecordingHintButton","RecordingHint");
        BindHelp("NextHintButton","NextHint");
        BindHelp("RecoveryHintButton","RecoveryHint");
        BindHelp("MarksHintButton","MarksHint");
        Click("ExistingButton",()=>NavigateProjectAsync(false));
        Click("HelpButton",()=>ShowHelp(false)); Click("InstallTask",ConfirmRecordedOutput); Click("RunDemo",TestDemo); Click("UndoWritebackButton",UndoWriteback);
        BuildRecordingMenu();AddTooltips();
        Click("OcrDirectory",PickOcrAsync);Click("FallbackAdb",PickAdbAsync);
        Click("TryRecognition",TryRecognitionAsync);Click("SuggestTemplate",SuggestTemplateAsync);Click("ReplaceFrame",ReplaceFrameAsync);
        Click("ImportFrame",()=>ImportImageAsync(false));Click("ImportTemplateButton",()=>ImportImageAsync(true));
        Click("AddButton",()=>{Sync();var s=project.Add();dirty=true;Edit(s);Select(s);return Task.CompletedTask;});
        Click("UpButton",()=>MoveStep(-1));Click("DownButton",()=>MoveStep(1));
        Click("DeleteButton",async()=>{if(current is {} s&&await Dialog($"删除「{s.Title}」？","指向它的分支会清除。","删除")){project.Remove(s);dirty=true;Edit(project.Steps.FirstOrDefault());Select(current);}});
        Click("StartHere",()=>{if(current is {} s){project.Start=s.Id;dirty=true;RefreshEntryLabel();Note($"入口改为「{s.Title}」。");}return Task.CompletedTask;});
        Click("ClearMarks",()=>{if(current is {} s){if(drawing=="roi")s.Roi=null;else if(drawing=="crop")s.Crop=null;else s.Target=null;checkedBox=null;dirty=true;Marks();}return Task.CompletedTask;});
        Click("PointMode",()=>Mode("point"));Click("RoiMode",()=>Mode("roi"));Click("CropMode",()=>Mode("crop"));
        Get<ComboBox>("Kind").SelectionChanged+=(_,_)=>OnKind();
        var titleInput=Get<TextBox>("TitleBox");
        titleInput.TextChanged+=(_,_)=>{
            if(changing||recording||current is not {} renamed||string.IsNullOrWhiteSpace(titleInput.Text))return;
            if(renamed.Title!=titleInput.Text.Trim()){renamed.Title=titleInput.Text.Trim();dirty=true;RefreshEntryLabel();}
        };
        titleInput.LostFocus+=(_,_)=>{if(!changing&&!recording&&current is {} step)titleInput.Text=step.Title;};
        DeviceList.SelectionChanged+=(_,_)=>{
            if(changing||busy||recording)return;
            live=false;gesture.Clear();
            Note(DeviceList.SelectedItem is null?"请选择模拟器。":"设备已选。可查看画面或开始录制。");
        };
        StepList.SelectionChanged+=(_,_)=>{
            if(changing||recording||busy)return;
            Sync();Edit(StepList.SelectedItem as Step);
        };
        SurfaceView.PointerPressed+=async (_,e)=>await Run(()=>OnPointerPress(e));
        SurfaceView.PointerMoved+=(_,e)=>{
            if(dragStart is not {} a||recording)return;
            var pos=e.GetPosition(SurfaceView);
            if(SurfaceView.View.Map(pos.X,pos.Y,true) is {} p){SurfaceView.Drag=Region.Between(a,p);SurfaceView.InvalidateVisual();}
        };
        SurfaceView.PointerReleased+=(_,e)=>{
            if(dragStart is not {} a)return;
            dragStart=null;SurfaceView.Drag=null;e.Pointer.Capture(null);
            var pos=e.GetPosition(SurfaceView);
            if(!recording&&current is {} s&&SurfaceView.View.Map(pos.X,pos.Y,true) is {} p){
                var r=Region.Between(a,p);
                if(r.W>=3&&r.H>=3){if(drawing=="roi")s.Roi=r;else if(drawing=="crop"){s.Crop=r;s.ImportedTemplate=null;}dirty=true;}
            }
            checkedBox=null;Marks();
        };
        SurfaceView.PointerCaptureLost+=(_,_)=>{dragStart=null;SurfaceView.Drag=null;SurfaceView.InvalidateVisual();};
        timer.Tick+=async (_,_)=>await RefreshPreviewAsync();
        timer.Start();
        Closing+=async (_,e)=>{
            if(closingWithApproval)return;
            if(busy){e.Cancel=true;Note("还有一项本地操作没结束，请稍等再关闭。");return;}
            Sync();
            if(!dirty)return;
            e.Cancel=true;
            if(await Dialog("还有未保存的更改","关闭会放弃本次未保存的步骤和标记。","直接关闭")){
                closingWithApproval=true;Close();
            }
        };
        Closed+=async (_,_)=>{
            closed=true;timer.Stop();picture?.Dispose();
            if(previewCapture is {} capture){try{await capture;}catch{ /* Closing does not report a missing frame. */ }}
            active?.Dispose();
        };
        Refill(null);Edit(null);Update();
    }
    private Task MoveStep(int by)
    {
        if(current is not {} step)return Task.CompletedTask;
        var i=project.Steps.IndexOf(step);var target=i+by;
        if(i<0||target<0||target>=project.Steps.Count)return Task.CompletedTask;
        Sync();project.Steps.RemoveAt(i);project.Steps.Insert(target,step);
        dirty=true;Select(step);return Task.CompletedTask;
    }
    private void AddTooltips()
    {
        var tips=new Dictionary<string,string>{
            ["DiscoverButton"]="用 MaaFramework 查找 MuMu 等模拟器实例。",
            ["Devices"]="只把画面与操作发给当前选中的设备。",
            ["PreviewButton"]="只看实时画面，不会操作游戏，也不会增加步骤。",
            ["RecordButton"]="开始后，在右侧画面点击才会发送操作并保存点击前截图。",
            ["OpenButton"]="打开之前保存的录制工程，包括截图、标记和步骤顺序。",
            ["SaveButton"]="保存可继续编辑的录制工程；这不是 MaaFramework 资源包。",
            ["ExportButton"]="检查步骤后导出 Pipeline JSON，以及使用到的模板 PNG。",
            ["ExistingButton"]="从 MBCCtools 任务入口跨文件找节点，定位后只改常用字段并另存副本。",
            ["HelpButton"]="查看按钮说明、资源目录和界面任务配置。",
            ["AddButton"]="在末尾添加一个空白步骤；可以随后导入截图。",
            ["UpButton"]="把选中的步骤上移。只改变默认顺序，不改变指定的下一步。",
            ["DownButton"]="把选中的步骤下移。只改变默认顺序。",
            ["DeleteButton"]="删除当前步骤，并移除指向它的连接。",
            ["Kind"]="选择文字、图片或不做识别。",
            ["Expected"]="填在当前截图区域里要找的文字。",
            ["ClickAt"]="固定点使用绿点；识别位置随命中框变化；也可以不点击。",
            ["PointMode"]="在截图上点击，设置固定点击点（绿点）。",
            ["RoiMode"]="在截图上拖一个蓝框，限制文字或图片的搜索范围。",
            ["CropMode"]="在截图上拖一个黄框，用框内图像作为识别模板。",
            ["ReplaceFrame"]="只从模拟器取一张当前画面，替换当前步骤截图，不发送点击。",
            ["ImportFrame"]="用本地图片作为步骤截图；没有选步骤时会新增。",
            ["ClearMarks"]="只清除当前编辑工具对应的标记。",
            ["TryRecognition"]="只测画面识别，不点击设备。",
            ["ImportTemplateButton"]="使用已有的模板图，而不是用黄框裁图。",
            ["StartHere"]="将选中的步骤作为新资源入口后的第一个步骤。",
            ["Scale"]="控制导出坐标和模板使用的分辨率基准。",
            ["Wait"]="识别等待时间。配置多个下一步时，也用于等待这些分支的超时。单位：毫秒。",
            ["Delay"]="当前动作执行成功后等待多久，单位毫秒。",
            ["Threshold"]="找图判定匹配的最低分数，范围 0 到 1。",
            ["OcrDirectory"]="用已有项目的 OCR 模型代替内置模型。",
            ["FallbackAdb"]="只有 Maa 默认找不到设备时，才选择已有 adb.exe。"
        };
        foreach(var (name,tip) in tips)ToolTip.SetTip(Get<Control>(name),tip);
    }
    private async Task NavigateProjectAsync(bool choose,WorkbenchLaunch? launch=null)
    {
        Sync();
        var hintFile=Path.Combine(MaaDevice.DataDirectory,"project-root.txt");
        var root=launch?.Root??(choose?null:ProjectNavigation.Nearby(AppContext.BaseDirectory));
        if(launch is null&&!choose&&File.Exists(hintFile)){
            try{
                var last=File.ReadAllText(hintFile).Trim();
                if(ProjectNavigation.LooksLikeRoot(last))root=last;
            }catch(IOException){}catch(UnauthorizedAccessException){}
        }
        if(root is null){
            root=(await StorageProvider.OpenFolderPickerAsync(new(){Title="只需选一次：MBCCtools 项目根目录"})).FirstOrDefault()?.TryGetLocalPath();
            if(root is null)return;
        }
        Note("正在读取项目任务入口和 Pipeline 步骤，不会修改源文件……");
        var index=await Task.Run(()=>ProjectNavigation.Load(root));
        linkedRoot=index.Root;
        try{Directory.CreateDirectory(MaaDevice.DataDirectory);File.WriteAllText(hintFile,index.Root);}
        catch(IOException){}catch(UnauthorizedAccessException){}
        var term=string.IsNullOrWhiteSpace(current?.Expected)?"":current.Expected.Trim();
        Note($"已读取 {index.FileCount} 个 Pipeline 文件。");
        await new SingleScreenWorkbench(index,launch?.Entry,()=>NavigateProjectAsync(true),OpenExistingAsync,ShowRecording,CaptureForWorkbench).ShowDialog(this);
    }
    private async Task OpenExistingAsync()
    {
        var f=(await StorageProvider.OpenFilePickerAsync(new(){Title="选择已有 Pipeline JSON/JSONC",FileTypeFilter=[ExistingFile]})).FirstOrDefault();
        if(f?.TryGetLocalPath() is not {} path)return;
        if(new FileInfo(path).Length>ExistingPipeline.MaxBytes)throw new InvalidDataException("Pipeline 超过 16 MiB。");
        var bytes=await File.ReadAllBytesAsync(path);
        var doc=await Task.Run(()=>new ExistingPipeline(bytes));
        if(doc.NodeNames.Length==0)throw new InvalidDataException("这个文件没有可编辑的 Pipeline 节点。不要选 interface.json。");
        await new ExistingPipelineWindow(doc,path).ShowDialog(this);
    }
    private async Task ShowHelp(bool afterExport,bool images=true)
    {
        Sync();
        var entry=project.Entry;
        var copy=new Button{Content="复制任务条目"};var close=new Button{Content="完成"};
        var pages=new TabControl{ItemsSource=new[]{
            new TabItem{Header="三步上手",Content=WorkbenchGuide.Page(false,copy)},
            new TabItem{Header="放进 MBCCtools",Content=WorkbenchGuide.Page(true,copy)}
        },SelectedIndex=afterExport?1:0};
        var footer=WorkbenchBridge.Row(close);footer.Margin=new Thickness(0,10,0,0);
        var grid=new Grid{RowDefinitions=new RowDefinitions("*,Auto"),Margin=new Thickness(16)};
        grid.Children.Add(pages);Grid.SetRow(footer,1);grid.Children.Add(footer);
        var win=new Window{Title=afterExport?"资源已导出":"录制台 · 图解帮助",Width=800,Height=610,MinWidth=620,MinHeight=410,WindowStartupLocation=WindowStartupLocation.CenterOwner,Content=grid,ShowInTaskbar=false};
        WorkbenchBridge.Skin(win);close.Classes.Add("PrimaryBtn");copy.Classes.Add("SecondaryBtn");close.Click+=(_,_)=>win.Close();
        copy.Click+=async (_,_)=>{if(win.Clipboard is {} clipboard){await clipboard.SetTextAsync(RecorderHelp.TaskSnippet(entry));copy.Content="已复制";}};
        await win.ShowDialog(this);
    }
    private void Click(string name,Func<Task> f)=>Get<Button>(name).Click+=async (_,_)=>await Run(f);
    private async Task Run(Func<Task> step,bool markBusy=true)
    {
        if(busy)return;
        if(markBusy){busy=true;Update();}
        try{
            if(previewCapture is {} capture){try{await capture;}catch{ /* The foreground action can retry. */ }}
            await step();
        }
        catch(Exception e){Note(e switch{
            DllNotFoundException=> "MaaFramework 本机组件没有加载。请完整解压；若仍失败，请检查 Windows VC++ x64 运行库。",
            BadImageFormatException=> "原生组件架构不匹配。这个包只支持 Windows x64。",
            _=>e.Message});}
        finally{if(markBusy){busy=false;Update();}}
    }
    private void Update()
    {
        RefreshRecordingPrimary();
        Get<Button>("RecordButton").Content=recording?"停止录制":"开始录制";
        var editing=!busy&&!recording;
        var hasStep=current is not null;
        var hasShot=current?.Shot is not null&&!live;
        foreach(var n in new[]{"DiscoverButton","PreviewButton","OpenButton","SaveButton","ExistingButton","AddButton","ImportFrame","OcrDirectory","FallbackAdb"})
            Get<Button>(n).IsEnabled=editing;
        Get<Button>("HelpButton").IsEnabled=!busy;
        Get<Button>("ExportButton").IsEnabled=editing&&project.Steps.Count>0;
        Get<Button>("ClearDraftButton").IsEnabled=editing&&project.Steps.Count>0;
        int position=current is {} selected?project.Steps.IndexOf(selected):-1;
        Get<Button>("UpButton").IsEnabled=editing&&position>0;
        Get<Button>("DownButton").IsEnabled=editing&&position>=0&&position<project.Steps.Count-1;
        Get<TextBlock>("EmptySteps").IsVisible=project.Steps.Count==0;
        Get<TextBlock>("EmptyEditor").IsVisible=!hasStep;
        Get<StackPanel>("Editor").IsVisible=hasStep;
        Get<TextBlock>("EntryLabel").IsVisible=hasStep;
        Get<Button>("StartHere").IsVisible=hasStep;
        Get<WrapPanel>("MarkLegend").IsVisible=hasShot;
        foreach(var n in new[]{"DeleteButton","ReplaceFrame","ImportTemplateButton","StartHere"})
            Get<Button>(n).IsEnabled=editing&&hasStep;
        foreach(var n in new[]{"PointMode","RoiMode","CropMode","ClearMarks"})
            Get<Button>(n).IsEnabled=editing&&hasShot;
        Get<Button>("TryRecognition").IsEnabled=editing&&hasShot&&current?.Kind is "OCR" or "TemplateMatch";
        Get<Button>("SuggestTemplate").IsEnabled=editing&&hasShot&&current?.Target is not null;
        Get<Button>("RecordButton").IsEnabled=!busy;DeviceList.IsEnabled=editing;
        StepList.IsEnabled=editing;
        Get<StackPanel>("Editor").IsEnabled=hasStep&&editing;
        Get<Expander>("Advanced").IsEnabled=editing;
        RefreshEntryLabel(); Get<Button>("InstallTask").Content=insertion is null?"登记到 MBCCtools":"预览接入已有任务"; Get<Button>("InstallTask").IsEnabled=!busy&&!recording&&project.Steps.Count>0; Get<Button>("RunDemo").IsEnabled=!busy&&!recording&&project.Steps.Count>0; Get<Button>("RecordAfterButton").IsEnabled=!busy&&!recording&&current is not null; Get<Button>("UndoWritebackButton").IsEnabled=!busy&&!recording;
        Get<TextBlock>("StepCountLabel").Text=recording?$"{project.Steps.Count} 步 · 本次已录 {project.Steps.Count-startedCount}":$"{project.Steps.Count} 步";
        Get<TextBlock>("ModeLabel").Text=recording?"录制中 · 点击右侧画面会操作游戏":live?"仅预览 · 不发送点击":"编辑 · 不发送点击";
        Get<TextBlock>("FrameModeLabel").Text=recording?"直接点游戏画面；画面刷新后再点下一步。":live?"实时预览不显示标记。停录后选一步，即可标记截图。":hasShot?"在截图上标记，不点击设备。":"选一个带截图的步骤即可标记。";
        RefreshToolSelection();
    }
    private void RefreshToolSelection()
    {
        foreach(var (n,v) in new[]{("PointMode","point"),("RoiMode","roi"),("CropMode","crop")}){
            var b=Get<Button>(n);b.Classes.Set("chosen",drawing==v);
        }
        Get<Button>("ClearMarks").Content=drawing switch{"point"=>"清除点击点","crop"=>"清除模板框",_=>"清除识别框"};
    }
    private async Task InheritDesktopDeviceAsync(WorkbenchLaunch launch)
    {
        if(!string.IsNullOrWhiteSpace(launch.AdbPath)&&File.Exists(launch.AdbPath))
            pickedAdb=launch.AdbPath;
        Note("正在查找 MBCCtools 选中的模拟器……");
        var devices=await Task.Run(()=>MaaDevice.Discover(pickedAdb));
        if(closed)return;
        var inherited=MatchDesktopDevice(devices,launch.AdbSerial!,launch.AdbPath);
        if(inherited is not null){
            var configured=inherited with {DesktopScreenCap=launch.ScreenCap,DesktopInput=launch.Input,DesktopConfig=launch.AdbConfig};
            devices[Array.IndexOf(devices,inherited)]=configured;
            inherited=configured;
        }
        changing=true;
        try{
            DeviceList.ItemsSource=devices;
            DeviceList.SelectedItem=inherited;
        }finally{changing=false;}
        if(inherited is null){
            Note("没找到 MBCCtools 选中的模拟器。请手动选择，或重新查找。");
            return;
        }
        if(launch.RecordNew)await ConnectPreviewAsync(false);
    }
    internal static DeviceChoice? MatchDesktopDevice(IEnumerable<DeviceChoice> devices,string serial,string? adbPath)
    {
        // Serial alone is not enough when different ADB installations expose devices under the same serial.
        var matches=devices.Where(d=>string.Equals(d.Device.AdbSerial,serial,StringComparison.Ordinal)
            &&(string.IsNullOrWhiteSpace(adbPath)||string.Equals(d.Device.AdbPath,adbPath,
                OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal)))
            .Take(2).ToArray();
        return matches.Length==1?matches[0]:null;
    }
    private async Task ScanAsync()
    {
        live=false;gesture.Clear();
        Note("MaaFramework 正在查找模拟器……");
        var previous=DeviceList.SelectedItem as DeviceChoice;
        var result=await Task.Run(()=>MaaDevice.Discover(pickedAdb));
        changing=true;
        try{
            DeviceList.ItemsSource=result;
            DeviceList.SelectedItem=result.FirstOrDefault(d=>previous is not null&&d.Device.AdbSerial==previous.Device.AdbSerial&&d.Device.AdbPath==previous.Device.AdbPath)
                ??(result.Length==1?result[0]:null);
        }finally{changing=false;}
        Note(result.Length switch{0=>"Maa 没找到设备。请先启动 MuMu；如果 MFAAvalonia 正在用一个自定义 ADB，可以从「高级」选它。",1=>"找到一个模拟器。可开始录制。",_=>$"找到 {result.Length} 个模拟器。先选目标，避免操作另一个实例。"});
    }
    private async Task ConnectPreviewAsync(bool start)
    {
        Sync();
        if(DeviceList.SelectedItem is null){await ScanAsync();if(DeviceList.SelectedItem is null)return;}
        var device=(DeviceChoice)DeviceList.SelectedItem;
        if(active is null||connectedTo!=device){
            live=false;gesture.Clear();
            var old=active;active=null;connectedTo=null;
            Note("正在连接模拟器，Maa 会选择截图和输入方式……");
            active=await Task.Run(()=>{old?.Dispose();return new MaaDevice(device);});
            connectedTo=device;
        }
        await DrawFreshAsync();
        live=true;
        if(start){recording=true;startedCount=project.Steps.Count;Marks();Note("正在录制。直接在右侧游戏画面单击；左栏会立即添加步骤。");}
        else Note("已连接。核对右侧是要录的游戏后，再点「开始录制」。");
    }
    private async Task RefreshPreviewAsync()
    {
        if(!live||busy||closed||previewCapture is not null||active is not {} device)return;
        var capture=Task.Run(device.Capture);previewCapture=capture;
        try{
            var fresh=await capture;
            if(closed||busy||!live||!ReferenceEquals(active,device))return;
            Present(fresh);gesture.SetPreview(fresh);
        }catch(Exception e){
            if(closed||busy||!live||!ReferenceEquals(active,device))return;
            // Leave the last frame visible, but disallow recording it. The next tick can recover.
            gesture.Clear();
            if(++previewFailures==1)Note("暂时没有新画面，正在重试。上次画面不会用于录制："+e.Message);
        }finally{previewCapture=null;}
        if(live&&!busy&&!closed&&gesture.Ready&&previewFailures>0){
            previewFailures=0;Note(recording?"画面已恢复，可以继续录制。":"画面已恢复。");
        }
    }
    private int previewFailures;
    private async Task DrawFreshAsync()
    {
        if(active is not {} one)return;
        gesture.Clear();
        Frame f=await Task.Run(one.Capture);
        Present(f);gesture.SetPreview(f);
    }
    private async Task ToggleRecordAsync()
    {
        if(recording){
            recording=false;recordAfterIndex=null;live=false;gesture.Clear();
            var n=project.Steps.Count-startedCount;
            Select(current);
            Note($"本次录入 {n} 步。"+(n==0?"请在录制台右侧游戏截图上点，不是在 MuMu 原窗口点。":"选择左栏一步即可编辑。"));
            return;
        }
        if(project.Steps.Count>=Project.MaxSteps)throw new InvalidOperationException("工程步数已满，请另开一段。");
        await ConnectPreviewAsync(true);
    }
    private async Task OnPointerPress(PointerPressedEventArgs e)
    {
        if(!e.GetCurrentPoint(SurfaceView).Properties.IsLeftButtonPressed)return;
        var q=e.GetPosition(SurfaceView);var point=SurfaceView.View.Map(q.X,q.Y);
        if(point is not {} p)return;
        if(recording)
        {
            if(active is not {} device||shown is not {} frame||!gesture.Ready){
                await DrawFreshAsync();Note("刚刷新了一帧。请看准按钮再点，本次没发送点击。");return;
            }
            Note("正在发送点击，请等画面更新……");
            var step=await Task.Run(()=>gesture.Apply(project,frame,p,device));
            if(recordAfterIndex is {} n){project.Steps.RemoveAt(project.Steps.Count-1);project.Steps.Insert(n,step);recordAfterIndex=n+1;}
            current=step;dirty=true;Refill(step);
            await Task.Delay(360);
            try{await DrawFreshAsync();Note($"本次已录 {project.Steps.Count-startedCount} 步。");}
            catch{gesture.Clear();Note("这一步已经保留；暂时没有新画面，正在等待刷新。");}
            return;
        }
        if(live){live=false;gesture.Clear();Edit(current);Note("已退出实时预览。选择左栏步骤来编辑，不会点游戏。");return;}
        if(current is not {} s||s.Shot is null){Note("选择一个带截图的步骤后再画标记。");return;}
        checkedBox=null;
        if(drawing=="point"){s.Target=p;dirty=true;Marks();Update();return;}
        dragStart=p;e.Pointer.Capture(SurfaceView);
    }
    private Task Mode(string name){drawing=name;RefreshToolSelection();Feedback(name switch{"point"=>"点截图修改点击位置。","roi"=>"在截图上拖出识别范围。",_=>"在截图上框出模板图片。"});return Task.CompletedTask;}
    private void Present(Frame? f)
    {
        if(ReferenceEquals(shown,f)){Marks();return;}
        if(f is not null&&shown is {} previous&&previous.W==f.W&&previous.H==f.H&&previous.Png.AsSpan().SequenceEqual(f.Png)){
            shown=f;SurfaceView.Frame=f;return;
        }
        Bitmap? next=null;
        if(f is not null){using var stream=new MemoryStream(f.Png,false);next=new Bitmap(stream);}
        var old=picture;picture=next;shown=f;
        SurfaceView.Shot=picture;SurfaceView.Frame=f;
        Get<TextBlock>("EmptyState").IsVisible=f is null;
        Marks();old?.Dispose();
    }
    private void Marks()
    {
        var s=recording||live?null:current;
        SurfaceView.Target=s?.Target;SurfaceView.Roi=s?.Roi;SurfaceView.Crop=s?.Crop;SurfaceView.Match=s is null?null:checkedBox;
        Get<TextBlock>("MatchLegend").IsVisible=s is not null&&checkedBox is not null;
        SurfaceView.InvalidateVisual();
    }
    private void Refill(Step? s)
    {
        changing=true;
        try{StepList.ItemsSource=project.Steps.ToArray();StepList.SelectedItem=s;if(s is not null)StepList.ScrollIntoView(s);}
        finally{changing=false;}
    }
    private void Select(Step? s){Refill(s);Edit(s);}
    private void Edit(Step? s)
    {
        current=s;checkedBox=null;Get<Border>("RecognitionNotice").IsVisible=false;live=false;SurfaceView.Drag=null;dragStart=null;
        changing=true;
        try{
            Get<TextBox>("TitleBox").Text=s?.Title??"";
            Get<TextBox>("Expected").Text=s?.Expected??"";
            SetChoices("Kind",[new("DirectHit","不识别"),new("OCR","识别文字"),new("TemplateMatch","匹配图片")],s?.Kind??"DirectHit");
            SetChoices("ClickAt",[new("fixed","录下的固定点"),new("recognition","识别到的位置"),new("none","不执行动作")],s?.ClickAt??"fixed");
            RefreshDraftRoutes();
            Get<NumericUpDown>("Wait").Value=s?.Wait??5000;
            Get<NumericUpDown>("Delay").Value=s?.Delay??500;
            Get<NumericUpDown>("Threshold").Value=(decimal)(s?.Threshold??.8);
            HintKind(s?.Kind??"DirectHit");
        }finally{changing=false;}
        Present(s?.Shot);Update();
    }
    private void HintKind(string kind){Get<StackPanel>("TextOptions").IsVisible=kind=="OCR";Get<StackPanel>("TemplateOptions").IsVisible=kind=="TemplateMatch";}
    private void OnKind()
    {
        var type=Value("Kind","DirectHit");HintKind(type);
        if(changing||current is null)return;
        current.Kind=type;drawing=type=="TemplateMatch"?"crop":type=="OCR"?"roi":"point";dirty=true;checkedBox=null;Marks();Update();
    }
    private void Sync()
    {
        if(changing||recording)return;
        var input=Get<TextBox>("Entry").Text?.Trim()??"PTN_Recorded";var scale=Value("Scale","short");var px=Int("Pixels",720);
        dirty|=project.Entry!=input||project.Scale!=scale||project.Pixels!=px;
        project.Entry=input;project.Scale=scale;project.Pixels=px;
        if(current is not {} s)return;
        var title=Get<TextBox>("TitleBox").Text?.Trim()??s.Title;if(title.Length==0)title=s.Title;
        var expected=Get<TextBox>("Expected").Text?.Trim()??"";
        var at=Value("ClickAt","fixed");
        var wait=Int("Wait",5000);var delay=Int("Delay",500);var threshold=(double)(Get<NumericUpDown>("Threshold").Value??.8m);
        dirty|=s.Title!=title||s.Expected!=expected||s.ClickAt!=at||s.Wait!=wait||s.Delay!=delay||s.Threshold!=threshold;
        s.Title=title;s.Expected=expected;s.ClickAt=at;s.Wait=wait;s.Delay=delay;s.Threshold=threshold;
    }
    private int Int(string n,int fallback)=>(int)(Get<NumericUpDown>(n).Value??fallback);
    private void SetChoices<T>(string n,Choice<T>[] c,T choice)
    {
        var b=Get<ComboBox>(n);b.ItemsSource=c;
        b.SelectedItem=c.FirstOrDefault(x=>EqualityComparer<T>.Default.Equals(x.Base,choice))??c.FirstOrDefault();
    }
    private T Value<T>(string n,T fallback)=>Get<ComboBox>(n).SelectedItem is Choice<T> c?c.Base:fallback;
    private async Task ImportImageAsync(bool template)
    {
        Sync();
        var f=(await StorageProvider.OpenFilePickerAsync(new(){Title=template?"导入模板":"导入步骤截图",FileTypeFilter=[Images]})).FirstOrDefault();
        if(f is null)return;
        await using var stream=await f.OpenReadAsync();if(stream.CanSeek&&stream.Length>20*1024*1024)throw new InvalidDataException("请使用 20 MiB 以内的图片。");
        using var data=new MemoryStream();await stream.CopyToAsync(data);
        var image=await Task.Run(()=>ImageCodec.FromBytes(data.ToArray()));
        if(template){if(current is not {} t)throw new InvalidOperationException("先选择一个步骤。");t.ImportedTemplate=image.Png;t.Crop=null;t.Kind="TemplateMatch";Edit(t);}
        else if(current is {} s){var sizeChanged=s.Shot is {} old&&(old.W!=image.W||old.H!=image.H);s.Replace(image);Edit(s);if(sizeChanged)Note("尺寸改变，已按比例保留标记，请看图复核。");}
        else Select(project.Add(image));
        dirty=true;
    }
    private async Task ReplaceFrameAsync()
    {
        if(current is not {} s)throw new InvalidOperationException("请选择要补帧的步骤。");
        if(active is null){await ImportImageAsync(false);return;}
        Sync();
        var f=await Task.Run(active.Capture);
        bool resized=s.Shot is {} old&&(old.W!=f.W||old.H!=f.H);
        s.Replace(f);dirty=true;Edit(s);
        Note(resized?"只替换这一帧；尺寸变化，已按比例保留标记。请复核。":"只替换了当前步骤的一帧，没有操作游戏。");
    }
    private async Task TryRecognitionAsync()
    {
        Sync();if(current is not {} s)throw new InvalidOperationException("请选择要试识别的步骤。");
        Note("MaaFramework 正在检查保存的截图，不操作模拟器……");
        var r=await Task.Run(()=>PreviewRecognition.Check(project,s,modelDirectory));
        checkedBox=r.Box;Marks();
        Get<TextBlock>("RecognitionStatus").Text=(r.Found?(s.Kind=="OCR"?$"命中：{r.Text??s.Expected}":"命中：模板图片"):"未命中这张截图")+" · 未执行动作";
        Get<Border>("RecognitionNotice").IsVisible=true;Note("试识别结束，没有发送设备点击。");
    }
    private async Task PickOcrAsync()
    {
        var d=(await StorageProvider.OpenFolderPickerAsync(new(){Title="选择 MBCCtools 的 OCR 模型目录"})).FirstOrDefault()?.TryGetLocalPath();
        if(d is null)return;
        foreach(var path in new[]{d,Path.Combine(d,"model","ocr"),Path.Combine(d,"resource","base","model","ocr")}){
            if(new[]{"det.onnx","rec.onnx","keys.txt"}.All(n=>File.Exists(Path.Combine(path,n)))){
                modelDirectory=path;Note("已选择项目的 Maa OCR 模型。");return;
            }
        }
        throw new InvalidDataException("未找到 det.onnx、rec.onnx 与 keys.txt。请选择 model/ocr 或 MBCCtools 根目录。");
    }
    private async Task PickAdbAsync()
    {
        var f=(await StorageProvider.OpenFilePickerAsync(new(){Title="选择 MFAAvalonia 或模拟器已使用的 adb.exe",FileTypeFilter=[new("ADB"){Patterns=["adb.exe"]}]})).FirstOrDefault();
        if(f?.TryGetLocalPath() is not {} path)return;
        pickedAdb=path;await ScanAsync();
    }
    private async Task OpenAsync()
    {
        Sync();
        if(dirty&&!await Dialog("替换当前工程？","尚未保存的步骤会丢失。","打开其他工程"))return;
        var f=(await StorageProvider.OpenFilePickerAsync(new(){Title="打开工程",FileTypeFilter=[Json]})).FirstOrDefault();
        if(f is null)return;
        await using var s=await f.OpenReadAsync();await LoadDraft(s);
    }
    internal async Task LoadDraft(Stream s)
    {
        var next=await Project.LoadAsync(s);
        project=next;dirty=false;
        Get<TextBox>("Entry").Text=project.Entry;Get<NumericUpDown>("Pixels").Value=project.Pixels;
        SetChoices("Scale",[new("short","短边 720（默认）"),new("raw","截图原始像素"),new("custom","自定义短边"),new("long","自定义长边")],project.Scale);
        Select(project.Steps.FirstOrDefault());Note($"已打开 {project.Steps.Count} 步。");
    }
    private async Task<bool> TrySaveProjectAsync()
    {
        Sync();
        var f=await StorageProvider.SaveFilePickerAsync(new(){Title="保存工程",SuggestedFileName="MAA-project",DefaultExtension="json",FileTypeChoices=[Json],ShowOverwritePrompt=true});
        if(f is null)return false;
        await WriteAtomic(f,async stream=>{
            await JsonSerializer.SerializeAsync(stream,project,Project.Json);
            if(stream.Length>Project.MaxProjectBytes)throw new InvalidDataException("工程超过 200 MiB，请分段保存。");
        });
        dirty=false;Note("录制工程已保存。");return true;
    }
    private async Task ExportAsync()
    {
        Sync();var result=Pipeline.Build(project);
        if(result.Issues.Count>0){
            await Dialog("请先补齐这些步骤",string.Join("\n",result.Issues.Take(12)),null);
            return;
        }
        if(result.Warnings.Count>0&&!await Dialog("导出前检查",string.Join("\n",result.Warnings),"仍然导出"))return;
        var f=await StorageProvider.SaveFilePickerAsync(new(){Title="导出 MaaFramework 资源",SuggestedFileName=project.Entry.Trim(),DefaultExtension="zip",FileTypeChoices=[Zip],ShowOverwritePrompt=true});
        if(f is null)return;
        await WriteAtomic(f,stream=>Task.Run(()=>Pipeline.ExportAsync(project,result,stream)));
        Note("资源 ZIP 已导出。未更改 MBCCtools 或界面入口。");
        await ShowHelp(true,result.Templates.Count>0);
    }
    internal static async Task WriteAtomic(IStorageFile f,Func<Stream,Task> produce,bool overwrite=true)
    {
        var path=f.TryGetLocalPath();
        if(path is null)throw new InvalidOperationException("请选择本机文件位置以便安全保存。");
        var tmp=path+".tmp."+Guid.NewGuid().ToString("N");
        try{
            await using(var stream=File.Open(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None)) {await produce(stream);await stream.FlushAsync();}
            File.Move(tmp,path,overwrite);
        }finally{try{File.Delete(tmp);}catch(IOException){}}
    }
    private Task<bool> Dialog(string title,string content,string? affirmative)
    {
        var actions=new StackPanel{Orientation=Avalonia.Layout.Orientation.Horizontal,HorizontalAlignment=Avalonia.Layout.HorizontalAlignment.Right,Spacing=8};
        var grid=new Grid{RowDefinitions=new RowDefinitions("Auto,*,Auto"),Margin=new Thickness(18)};
        var heading=new TextBlock{Text=title,FontSize=19,FontWeight=Avalonia.Media.FontWeight.SemiBold};
        var description=new ScrollViewer{Content=new TextBlock{Text=content,TextWrapping=Avalonia.Media.TextWrapping.Wrap},Margin=new Thickness(0,10)};
        grid.Children.Add(heading);grid.Children.Add(description);Grid.SetRow(description,1);grid.Children.Add(actions);Grid.SetRow(actions,2);
        var win=new Window{Title=title,Width=510,Height=270,MinHeight=210,WindowStartupLocation=WindowStartupLocation.CenterOwner,Content=grid,ShowInTaskbar=false};
        WorkbenchBridge.Skin(win);var no=WorkbenchBridge.ActionButton(affirmative is null?"知道了":"取消",affirmative is null);no.Click+=(_,_)=>win.Close(false);actions.Children.Add(no);
        if(affirmative is not null){var yes=WorkbenchBridge.ActionButton(affirmative,true);yes.Click+=(_,_)=>win.Close(true);actions.Children.Add(yes);}
        return win.ShowDialog<bool>(this);
    }
}
