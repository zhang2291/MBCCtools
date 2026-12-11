using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;

namespace MBCCtools.Recorder;
internal sealed partial class SingleScreenWorkbench
{
    private readonly Func<Window,string,BranchInsert?,Task>? recordFlow;
    private readonly Func<Task<Frame>>? captureFrame;
    private Frame? workbenchFrame;
    private Bitmap? workbenchBitmap;
    private string frameOwner="";
    private string CurrentFrameKey(ProjectHit h)=>h.File+"|"+h.Name;
    private static string RecName(string id)=>id switch{
        "OCR"=>"文字识别","TemplateMatch"=>"模板匹配","FeatureMatch"=>"特征匹配","ColorMatch"=>"颜色匹配","DirectHit"=>"直接命中","Custom"=>"自定义识别",
        "And"=>"组合识别：都满足","Or"=>"组合识别：满足其一","NeuralNetworkDetect" or "NeuralNetworkClassify"=>"模型识别",_=>id};
    private static string ActionName(string id)=>id switch{
        "DoNothing"=>"不操作","Click"=>"点击","Swipe"=>"滑动","StartApp"=>"启动应用","StopApp"=>"关闭应用",
        "Custom"=>"自定义动作","LongPress"=>"长按","ClickKey"=>"按键","InputText"=>"输入文字",_=>id};
    private static Control ShortValue(string s)
    {
        var v=Text(s.Length>28?s[..28]+"…":s,13);
        if(s.Length>28)ToolTip.SetTip(v,s);
        return v;
    }
    private static Control RecBadge(string id)
    {
        var b=new Border{Child=Text(RecName(id),11,true)};
        b.Classes.Add("Badge");
        b.Classes.Add(id switch{ "OCR"=>"BadgeOcr", "TemplateMatch" or "FeatureMatch"=>"BadgeTpl", "Custom"=>"BadgeCustom", _=>"BadgeDirect" });
        ToolTip.SetTip(b,id);return b;
    }
    private static Control ActionBadge(string id)
    {
        var b=Badge(ActionName(id),id=="Custom"?C("#6940A3"):Muted,id=="Custom"?C("#F1EBFB"):C("#EDF1F6"));
        ToolTip.SetTip(b,id);return b;
    }
    private Control Overview(ProjectHit hit)
    {
        var summary=session.Details(hit);
        var p=V(6);
        var edit=Btn("编辑本步参数");edit.Click+=(_,_)=>ShowDrawer("编辑本步参数 · "+Short(hit.Name),ParameterFields(hit,includeRaw:true));
        var top=new DockPanel{LastChildFill=true};DockPanel.SetDock(edit,Dock.Right);top.Children.Add(edit);
        top.Children.Add(Text("这一步做什么",17,true));p.Children.Add(top);
        p.Children.Add(H(Hint("识别方式"),RecBadge(summary.Recognition),ShortValue(summary.Details)));
        p.Children.Add(H(Hint("执行动作"),ActionBadge(summary.Action),ShortValue(summary.ActionDetail)));
        if(summary.Action=="Custom")p.Children.Add(Hint("此动作由 MBCCtools 执行；这里不单独调用它。"));
        bool has=workbenchFrame is not null&&frameOwner==CurrentFrameKey(hit);
        var camera=Btn("从模拟器截一张");camera.IsEnabled=captureFrame is not null;
        camera.Click+=async (_,_)=>await Execute(async ()=>{
            if(captureFrame is null)return;
            SetFrame(hit,await captureFrame());
        });
        var file=Btn("导入截图");file.Click+=async (_,_)=>await Execute(async ()=>{
            var result=await StorageProvider.OpenFilePickerAsync(new(){Title="选参考截图",AllowMultiple=false,FileTypeFilter=[new FilePickerFileType("图片"){Patterns=["*.png","*.jpg","*.jpeg","*.webp"]}]});
            var path=result.FirstOrDefault()?.TryGetLocalPath();if(path is null)return;
            if(new FileInfo(path).Length>24L*1024*1024)throw new InvalidDataException("截图大于 24 MiB。");
            SetFrame(hit,ImageCodec.FromBytes(await File.ReadAllBytesAsync(path)));
        });
        var help=Btn("?");
        ToolTip.SetTip(help,"这里是参考图，不会写入 Pipeline。蓝框、黄框和绿点在录制页选中带截图的步骤后显示。");
        var imageBar=H(Hint(has?"画面参考":"画面参考：暂无截图"),camera,file,help);
        p.Children.Add(imageBar);
        if(has&&workbenchBitmap is not null)p.Children.Add(new Image{Source=workbenchBitmap,MaxHeight=285,Stretch=Stretch.Uniform});
        return Box(p);
    }
    private void SetFrame(ProjectHit hit,Frame frame){
        using var png=new MemoryStream(frame.Png,false);
        workbenchBitmap?.Dispose();workbenchBitmap=new Bitmap(png);
        workbenchFrame=frame;frameOwner=CurrentFrameKey(hit);Render();
    }
    private Control ParameterFields(ProjectHit h,bool includeRaw)
    {
        var pane=V(7,Hint("修改留在草稿；通过顶部「预览写回」确认。"));
        foreach(var f in session.Fields(h).Where(f=>f.Name is not ("next" or "on_error" or "timeout"))){
            var baseline=session.Value(h,f);
            var b=new TextBox{Text=baseline,TextWrapping=TextWrapping.Wrap};
            b.LostFocus+=(_,_)=>{
                if(b.Text!=baseline)Mutate(()=>{
                    session.Set(h,f,b.Text??"");baseline=b.Text??"";
                },false);
            };
            pane.Children.Add(Text(f.Label,13,true));pane.Children.Add(b);ToolTip.SetTip(b,f.Hint);
        }
        if(includeRaw)
            pane.Children.Add(new Expander{Header="原始字段",Content=new TextBox{Text=session.NodeJson(h),AcceptsReturn=true,IsReadOnly=true,TextWrapping=TextWrapping.Wrap,MaxHeight=240}});
        return pane;
    }
    private string ResourceBase(ProjectHit h)
    {
        var d=new DirectoryInfo(Path.GetDirectoryName(h.File)!);
        while(d is not null&&d.Name!="pipeline")d=d.Parent;
        return d?.Parent?.FullName??throw new InvalidDataException("没有找到此节点所属的 Maa 资源目录。");
    }
    private async Task CheckSelected()
    {
        if(current is not {} hit){state.Text="先选一个任务里的步骤。";return;}
        var intro=Hint("用当前截图检查选中步骤。不会执行点击、滑动或项目自定义动作。");
        var go=Btn("检查这一步");
        var found=Hint("");
        go.Click+=async (_,_)=>await Execute(async ()=>{
            var frame=frameOwner==CurrentFrameKey(hit)?workbenchFrame:null;
            if(frame is null){
                if(captureFrame is null)throw new InvalidOperationException("请先导入截图。");
                frame=await captureFrame();
            }
            var json=session.DraftNodeJson(hit);
            var asset=ResourceBase(hit);
            var result=await Task.Run(()=>OldStepPreview.Check(frame,json,asset));
            found.Text=result.Detail;found.Foreground=result.Found?Green:Gold;
        },found);
        ShowDrawer("试识别 · "+Short(hit.Name),intro,go,found);
        await Task.CompletedTask;
    }
    private Task StartNewRecording()=>Execute(async ()=>{
        if(recordFlow is not null)await recordFlow(this,session.Project.Root,null);
    });
    private string? SpecialEdgeLabel(WorkbenchSession.RouteRow edge,ProjectHit source,ProjectHit? target)
    {
        if(edge.Label.Contains("[JumpBack]",StringComparison.OrdinalIgnoreCase))return "回跳";
        if(edge.Label.Contains("[Anchor]",StringComparison.OrdinalIgnoreCase))return "锚点";
        if(target is not null&&target.Name==source.Name&&target.File==source.File)
            return session.Details(target).Action=="DoNothing"?"循环等待":"回到本步";
        if(edge.Target is not null&&edge.Label!=edge.Target)return "特殊连接";
        return null;
    }
    private Task RecordRecovery(ProjectHit source,ProjectTask task)=>Execute(async ()=>{
        if(recordFlow is null)return;
        if(session.DirtyCount>0)throw new InvalidOperationException("先写回或撤销现有草稿，再录制补救步骤。");
        var seed=BranchInsert.CreateRecovery(session.Project,source,task);
        await recordFlow(this,session.Project.Root,seed);
        session.ResetAfterWrite();RefreshList();
    });
    private Task RecordThisEdge(ProjectHit source,string route,int position)
    {
        return Execute(async ()=>{
            if(recordFlow is null)return;
            if(session.DirtyCount>0)throw new InvalidOperationException("先写回或撤销现有草稿，再在此步前加录。");
            var seed=BranchInsert.Create(session.Project,source,route,position);
            await recordFlow(this,session.Project.Root,seed);
            session.ResetAfterWrite();RefreshList();
        });
    }
}