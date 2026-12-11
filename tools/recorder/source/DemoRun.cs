using Avalonia;
using Avalonia.Controls;
using MaaFramework.Binding;
using MaaFramework.Binding.Buffers;
using System.IO.Compression;

namespace MBCCtools.Recorder;
internal static class DemoRun
{
    internal static string Run(Project project,BuildResult result,string start,MaaDevice? device,byte[]? screenshot,string? ocr,CancellationToken cancellation,Action<string,bool>? trace=null,Action<Frame>? preview=null)
    {
        var root=Path.Combine(Path.GetTempPath(),"MBCC-Workbench-run-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try{
            using var stream=new MemoryStream();
            Pipeline.ExportAsync(project,result,stream).GetAwaiter().GetResult();
            stream.Position=0;
            using(var zip=new ZipArchive(stream,ZipArchiveMode.Read,true))zip.ExtractToDirectory(root);
            if(project.Steps.Any(s=>s.Kind=="OCR")){
                var model=ocr??Path.Combine(AppContext.BaseDirectory,"models","ocr");
                var dest=Path.Combine(root,"model","ocr");Directory.CreateDirectory(dest);
                foreach(var name in new[]{"det.onnx","rec.onnx","keys.txt"})File.Copy(Path.Combine(model,name),Path.Combine(dest,name));
            }
            cancellation.ThrowIfCancellationRequested();
            if(device is not null)return device.TestRun(root,start,cancellation,trace,preview);
            MaaDevice.Init();
            var adapter=new StaticImageController(screenshot??throw new InvalidOperationException("没有离线截图。"),true);
            using var controller=new MaaCustomController(adapter);
            controller.SetOption_ScreenshotUseRawSize(true);
            var status=Perform(controller,root,start,cancellation,trace,preview);
            return status+"；模拟点击 "+adapter.SimulatedClicks+" 次（未操作模拟器）";
        }finally{try{Directory.Delete(root,true);}catch(IOException){}catch(UnauthorizedAccessException){}}
    }
    internal static string Perform(MaaController controller,string resources,string entry,CancellationToken cancellation,Action<string,bool>? trace=null,Action<Frame>? preview=null)
    {
        using var resource=new MaaResource(resources);
        using var tasker=new MaaTasker{Controller=controller,Resource=resource,DisposeOptions=DisposeOptions.None};
        if(!tasker.IsInitialized)throw new InvalidOperationException("MaaFramework 未能加载试跑资源。");
        cancellation.ThrowIfCancellationRequested();
        var job=tasker.AppendTask(entry);
        using var stop=cancellation.Register(()=>{try{tasker.Stop();}catch(InvalidOperationException){}});
        if(preview is not null){
            using var buffer=new MaaImageBuffer();
            do{
                try{if(MaaDevice.ReadCachedFrame(controller,buffer) is {} image)preview(image);}
                catch(IOException){}catch(InvalidOperationException){}
                if(job.Status is not (MaaJobStatus.Pending or MaaJobStatus.Running)||cancellation.IsCancellationRequested)break;
            }while(!cancellation.WaitHandle.WaitOne(400));
        }
        var status=job.Wait();
        if(trace is not null&&job.QueryTaskDetail() is {} detail){
            var count=detail.NodeIdList.Count();
            for(int i=Math.Max(0,count-120);i<count;i++){
                var node=job.QueryNodeDetail(i);
                if(node is not null)trace(node.NodeName,node.ActionCompleted);
            }
        }
        return cancellation.IsCancellationRequested?"试跑已停止":status==MaaJobStatus.Succeeded?"试跑完成":"试跑未完成（"+status+"）";
    }
}
public sealed partial class MainWindow
{
    private async Task TestDemo()
    {
        Sync();
        if(recording)return;
        if(DeviceList.SelectedItem is not DeviceChoice choice){Note("先选择一个模拟器。");return;}
        if(project.Scale!="short"||project.Steps.Count==0)
            throw new InvalidOperationException("试跑需要短边 720 坐标和至少一个步骤。");
        var snapshot=new Project{Entry=project.Entry,Scale=project.Scale,Pixels=project.Pixels,Start=project.Start};snapshot.Steps.AddRange(project.Steps);
        if(current is not null)snapshot.Start=current.Id;
        var result=Pipeline.Build(snapshot);
        if(result.Issues.Count>0){await Dialog("检查草稿",string.Join("\n",result.Issues.Take(10)),null);return;}
        bool fixedTargets=snapshot.Steps.Any(s=>s.Kind=="DirectHit"&&s.ClickAt!="none");
        var startStep=snapshot.Steps.FirstOrDefault(s=>s.Id==snapshot.Start)??snapshot.Steps[0];
        if(!await Dialog("在模拟器试跑？",$"起点：{startStep.Title}\n设备：{choice}\n会真实操作模拟器，最多 90 秒；不登记任务、不写入项目。"+(fixedTargets?"\n包含固定点击，请先把游戏停在正确画面。":""),"开始试跑"))return;
        live=false;gesture.Clear();
        using var cts=new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var progress=new TrialPreviewWindow(()=>_ = cts.CancelAsync());
        var opened=progress.ShowDialog(this);
        var trail=new List<(string Node,bool Completed)>();
        string status; Frame? failedFrame=null;
        try{
            (status,failedFrame)=await Task.Run(()=>{
                using var dedicated=new MaaDevice(choice);
                if(!cts.IsCancellationRequested)
                    try{progress.Publish(dedicated.Capture());}catch(IOException){}catch(InvalidOperationException){}
                var state=DemoRun.Run(snapshot,result,snapshot.Entry.Trim(),dedicated,null,modelDirectory,cts.Token,
                    (node,completed)=>trail.Add((node,completed)),progress.Publish);
                Frame? snapshotOnFailure=null;
                if(state.StartsWith("试跑未完成",StringComparison.Ordinal))
                    try{snapshotOnFailure=dedicated.Capture();}catch(InvalidOperationException){}catch(IOException){}
                return (state,snapshotOnFailure);
            });
            Note(status);
        }catch(OperationCanceledException) when(cts.IsCancellationRequested){status="试跑已停止";Note(status);}
        finally{progress.Finish();await opened;}
        await ShowTrialResult(status,snapshot,trail,failedFrame);
    }
    private async Task ShowTrialResult(string status,Project snapshot,List<(string Node,bool Completed)> trail,Frame? failedFrame)
    {
        var lookup=snapshot.Steps.ToDictionary(s=>$"{snapshot.Entry.Trim()}_S{s.Id}");
        var rows=new List<string>();
        foreach(var (name,completed) in trail){
            if(!lookup.TryGetValue(name,out var step))continue;
            var recognition=step.Kind switch{"OCR"=>$"文字「{step.Expected}」","TemplateMatch"=>"模板",_=>"无画面识别"};
            var action=step.ClickAt switch{"none"=>"不执行动作","recognition"=>"点击命中位置",_=>step.Target is {} p?$"录制点 ({p.X}, {p.Y})":"固定点"};
            rows.Add($"{rows.Count+1}. {step.Title}　{(completed?"已执行":"未完成")} · {recognition} · {action}");
        }
        if(rows.Count==0)rows.Add("没有返回已执行的草稿步骤。请核对起点画面、设备连接和识别设置。");
        else if(status.StartsWith("试跑未完成",StringComparison.Ordinal))rows.Add("流程未完成。先检查最后一步的动作，以及它后面的识别条件。");
        var pane=new Grid{RowDefinitions=new("Auto,*,Auto"),Margin=new Thickness(18)};
        pane.Children.Add(WorkbenchBridge.Text(status+" · 没有写入正式任务",18,true));
        var flow=new StackPanel{Spacing=8,Margin=new Thickness(0,8)};
        foreach(var line in rows)flow.Children.Add(WorkbenchBridge.Text(line));
        using var failure=failedFrame is null?null:new Avalonia.Media.Imaging.Bitmap(new MemoryStream(failedFrame.Png));
        if(failure is not null){
            flow.Children.Add(WorkbenchBridge.Text("试跑未完成时的设备画面",14,true));
            flow.Children.Add(new Image{Source=failure,MaxHeight=240});
        }
        var scroll=new ScrollViewer{Content=flow};Grid.SetRow(scroll,1);pane.Children.Add(scroll);
        var close=WorkbenchBridge.ActionButton("完成",true);
        var bar=WorkbenchBridge.Row(close);Grid.SetRow(bar,2);pane.Children.Add(bar);
        var window=WorkbenchBridge.Skin(new Window{Title="试跑结果",Width=680,Height=510,Content=pane,
            WindowStartupLocation=WindowStartupLocation.CenterOwner,ShowInTaskbar=false});
        close.Click+=(_,_)=>window.Close();
        await window.ShowDialog(this);
    }
}
