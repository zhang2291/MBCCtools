using Avalonia;
using MaaFramework.Binding;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace MBCCtools.Recorder;
internal sealed record WorkbenchLaunch(string? Root,string? Entry,string? Receipt,bool RecordNew=false,string? AdbSerial=null,string? AdbPath=null,AdbScreencapMethods? ScreenCap=null,AdbInputMethods? Input=null,string? AdbConfig=null)
{
    internal static WorkbenchLaunch Parse(string[] args)
    {
        string? root=null,entry=null,receipt=null, adbSerial=null,adbPath=null;
        bool recordNew=false;
        string? config=null;
        AdbScreencapMethods? screenCap=null;
        AdbInputMethods? input=null;
        for(int i=0;i<args.Length;i++){
            if(args[i]=="--record-new"){recordNew=true;continue;}
            if(i+1>=args.Length||args[i+1].StartsWith("--",StringComparison.Ordinal))continue;
            switch(args[i]){
                case "--project": root=Path.GetFullPath(args[++i]);break;
                case "--entry": entry=args[++i];break;
                case "--receipt": receipt=Path.GetFullPath(args[++i]);break;
                case "--adb-serial": adbSerial=args[++i];break;
                case "--adb-path": adbPath=args[++i];break;
                case "--adb-screen-cap": if(ulong.TryParse(args[++i],out var capValue))screenCap=(AdbScreencapMethods)capValue;break;
                case "--adb-input": if(ulong.TryParse(args[++i],out var inputValue))input=(AdbInputMethods)inputValue;break;
                case "--adb-config": config=args[++i];break;
            }
        }
        return new(root,entry,receipt,recordNew,adbSerial,adbPath,screenCap,input,config);
    }
}
internal static class WorkbenchBridge
{
    internal static string? ReceiptPath;
    internal static void SignalDesktop(){
        var path=ReceiptPath;
        if(path is null||!string.Equals(Path.GetDirectoryName(path),Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())),StringComparison.OrdinalIgnoreCase)
           ||!System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(path),@"^mbcc-workbench-[0-9a-f]{32}\.done$"))return;
        try{using var f=new FileStream(path,FileMode.OpenOrCreate,FileAccess.Write,FileShare.Read);}
        catch(IOException){}catch(UnauthorizedAccessException){}
    }
    internal static string HistoryRoot=>Path.Combine(MaaDevice.DataDirectory,"workbench-history");
    internal static string NewHistory()=>Path.Combine(HistoryRoot,DateTime.UtcNow.ToString("yyyyMMdd-HHmmss")+"-"+Guid.NewGuid().ToString("N"));
    internal static async Task<string?> ChooseHistory(Window owner,string root)
    {
        if(!Directory.Exists(HistoryRoot))return null;
        string[] items=await Task.Run(()=>Directory.EnumerateDirectories(HistoryRoot).OrderDescending().Take(100).Where(d=>{
            try{
                var f=Path.Combine(d,"undo.json");
                if(!File.Exists(f))return false;
                using var doc=System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(f));
                return doc.RootElement.TryGetProperty("root",out var value)&&string.Equals(value.GetString(),root,OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal);
            }catch(IOException){return false;}catch(System.Text.Json.JsonException){return false;}
        }).ToArray());
        if(items.Length==0)return null;
        var list=new ListBox{ItemsSource=items.Select(x=>Path.GetFileName(x)).ToArray(),SelectedIndex=0};
        var yes=ActionButton("撤销选中记录",true);
        var no=ActionButton("取消");
        var layout=new Grid{Margin=new Thickness(16),RowDefinitions=new("Auto,*,Auto")};
        layout.Children.Add(Text("只撤销未被后来修改的文件。"));
        Grid.SetRow(list,1);layout.Children.Add(list);
        var buttons=Row(no,yes);Grid.SetRow(buttons,2);layout.Children.Add(buttons);
        var win=new Window{Title="写回记录",Width=560,Height=330,Content=layout,WindowStartupLocation=WindowStartupLocation.CenterOwner};
        Skin(win);yes.Click+=(_,_)=>{if(list.SelectedIndex>=0)win.Close(items[list.SelectedIndex]);};no.Click+=(_,_)=>win.Close();
        return await win.ShowDialog<string?>(owner);
    }
    internal static Button ActionButton(string label,bool primary=false){var b=new Button{Content=label};b.Classes.Add(primary?"PrimaryBtn":"SecondaryBtn");return b;}
    internal static T Skin<T>(T w) where T:Window {w.Classes.Add("dialogSurface");return w;}
    internal static TextBlock Text(string text,double size=14,bool bold=false){var t=new TextBlock{Text=text,TextWrapping=TextWrapping.Wrap,FontSize=size,FontWeight=bold?FontWeight.SemiBold:FontWeight.Normal};t.Classes.Add(size<=13&&!bold?"MutedText":bold?"SectionTitle":"BodyText");return t;}
    internal static StackPanel Row(params Control[] controls){var p=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8,HorizontalAlignment=HorizontalAlignment.Right};foreach(var c in controls)p.Children.Add(c);return p;}
    internal static Border Card(Control content){var b=new Border{Child=content};b.Classes.Add("WorkbenchCard");return b;}
    internal static async Task<string?> Review(Window owner,ProjectWriteback plan,string title,string? context=null)
    {
        var pane=new StackPanel{Spacing=10};
        pane.Children.Add(Text(title,23,true));
        pane.Children.Add(Text(plan.Root));
        if(!string.IsNullOrWhiteSpace(context))pane.Children.Add(Card(Text(context,13)));
        foreach(var edit in plan.Edits.Take(14))
            pane.Children.Add(Text((edit.Before is null?"新增  ":"修改  ")+edit.Relative,14,true));
        if(plan.Edits.Count>14)pane.Children.Add(Text($"另外 {plan.Edits.Count-14} 个模板文件。"));
        pane.Children.Add(Text("会保留原文件备份；不提交、不推送，也不会自动运行任务。"));
        var yes=ActionButton("确认写入",true);var no=ActionButton("取消");
        var grid=new Grid{RowDefinitions=new("*,Auto"),Margin=new Thickness(16)};
        grid.Children.Add(new ScrollViewer{Content=pane});
        var buttons=Row(no,yes);grid.Children.Add(buttons);Grid.SetRow(buttons,1);
        var window=Skin(new Window{Title="预览要写入的文件",Width=670,Height=context is null?420:535,Content=Card(grid),WindowStartupLocation=WindowStartupLocation.CenterOwner,ShowInTaskbar=false});
        yes.Click+=(_,_)=>window.Close(true);no.Click+=(_,_)=>window.Close(false);
        if(!await window.ShowDialog<bool>(owner))return null;
        var history=NewHistory();
        await Task.Run(()=>plan.Apply(history)); SignalDesktop();
        return history;
    }
    internal static async Task<string?> NameTask(Window owner,string entry,bool node=false)
    {
        var name=new TextBox{Text=entry,MaxLength=100,Watermark=node?"步骤名称":"任务在 MBCCtools 中的显示名称"};
        var stack=new StackPanel{Margin=new Thickness(18),Spacing=10};
        stack.Children.Add(Text(node?"新步骤叫什么？":"取一个任务列表里好认的名字",19,true));stack.Children.Add(name);
        stack.Children.Add(Text(node?"新步骤只会进草稿。":"任务入口："+entry+"  ·  默认不勾选"));
        var next=ActionButton(node?"加入草稿":"预览写入",true);var cancel=ActionButton("取消");
        stack.Children.Add(Row(cancel,next));
        var win=new Window{Title=node?"加入步骤":"加入 MBCCtools",Width=550,Height=225,Content=Card(stack),WindowStartupLocation=WindowStartupLocation.CenterOwner,ShowInTaskbar=false};
        Skin(win);cancel.Click+=(_,_)=>win.Close();next.Click+=(_,_)=>{if(!string.IsNullOrWhiteSpace(name.Text))win.Close(name.Text.Trim());};
        return await win.ShowDialog<string?>(owner);
    }
}

public sealed partial class MainWindow
{
    private string? lastWriteback;
    private bool openedFromDesktop;
    internal async Task OpenFromDesktop(WorkbenchLaunch launch)
    {
        if(launch.Root is null)return;
        if(!ProjectNavigation.LooksLikeRoot(launch.Root)){Note("桌面端提供的目录不是 MBCCtools 项目。");return;}
        linkedRoot=launch.Root; WorkbenchBridge.ReceiptPath=launch.Receipt; openedFromDesktop=true;
        if(!string.IsNullOrWhiteSpace(launch.AdbSerial))
            await Run(()=>InheritDesktopDeviceAsync(launch));
        if(!launch.RecordNew)await Run(()=>NavigateProjectAsync(false,launch));
    }
    private async Task<string?> WritebackRoot()
    {
        if(linkedRoot is not null&&ProjectNavigation.LooksLikeRoot(linkedRoot))return linkedRoot;
        var preferred=ProjectNavigation.Nearby(AppContext.BaseDirectory);
        var note=Path.Combine(MaaDevice.DataDirectory,"project-root.txt");
        if(File.Exists(note)){
            var stored=File.ReadAllText(note).Trim();
            if(ProjectNavigation.LooksLikeRoot(stored))preferred=stored;
        }
        if(preferred is not null)return linkedRoot=preferred;
        var answer=await StorageProvider.OpenFolderPickerAsync(new(){Title="选择 MBCCtools 项目或运行目录"});
        return linkedRoot=answer.FirstOrDefault()?.TryGetLocalPath();
    }
    private async Task AddToProject()
    {
        Sync();
        var plan=Pipeline.Build(project);
        if(plan.Issues.Count>0){await Dialog("还差几项",string.Join("\n",plan.Issues.Take(10)),null);return;}
        var root=await WritebackRoot();if(root is null)return;
        var dialog=new RegistrationReview(root,project.Entry.Trim(),plan.Warnings,
            name=>Task.Run(()=>ProjectWriteback.NewTask(root,name,project,plan)));
        var changes=await dialog.ShowDialog<ProjectWriteback?>(this);
        if(changes is null)return;
        var history=WorkbenchBridge.NewHistory();
        await Task.Run(()=>changes.Apply(history));
        lastWriteback=history;WorkbenchBridge.SignalDesktop();
        Note("已登记「"+dialog.TaskName.Text?.Trim()+"」。重新打开该 MBCCtools 后，在主页添加任务。");
    }
    private async Task UndoWriteback()
    {
        var root=await WritebackRoot();if(root is null)return;
        var path=lastWriteback??await WorkbenchBridge.ChooseHistory(this,root);if(path is null){Note("这个项目没有选中的撤销记录。");return;}
        if(!await Dialog("撤回工作台写入","只会还原工作台写入且之后没有被修改的文件。","撤回"))return;
        await Task.Run(()=>ProjectWriteback.Undo(path,root));WorkbenchBridge.SignalDesktop();lastWriteback=null;
        Note("已撤回写入。重新打开 MBCCtools 可看到还原后的任务。");
    }
}