using System.Text;
using System.Text.Json;

namespace MBCCtools.Recorder;
internal static class WorkbenchTests
{
    private static void Check(bool value,string text){if(!value)throw new InvalidOperationException(text);}
    private static bool Refused(Action action)
    {
        try{action();return false;}catch(InvalidDataException){return true;}
    }
    internal static void Run(string root,bool maa)
    {
        string scratch=Path.Combine(Path.GetTempPath(),"mbcc-workbench-test-"+Guid.NewGuid().ToString("N"));
        var projectPath=Path.Combine(scratch,"MBCCtools");
        Directory.CreateDirectory(projectPath);
        static void CopyFixture(string from,string to)
        {
            Directory.CreateDirectory(to);
            foreach(var file in Directory.EnumerateFiles(from))File.Copy(file,Path.Combine(to,Path.GetFileName(file)));
            foreach(var sub in Directory.EnumerateDirectories(from))CopyFixture(sub,Path.Combine(to,Path.GetFileName(sub)));
        }
        try{
            File.Copy(Path.Combine(root,"interface.json"),Path.Combine(projectPath,"interface.json"));
            var pipe=Path.Combine(projectPath,"resource","base","pipeline");
            CopyFixture(Path.Combine(root,"resource","base","pipeline"),pipe);
            var index=ProjectNavigation.Load(projectPath);
            var warehouse=index.Tasks.Single(x=>x.Entry=="仓库识别");
            var chosen=index.Find(warehouse,"保存汇总").Single(x=>x.Hit.Name=="仓库识别_保存汇总");
            Check(chosen.Hit.RelativeFile.Contains("仓库识别.json")&&chosen.Score<10,"real warehouse node not reachable");
            var pass=index.Tasks.Single(x=>x.Entry=="密令");
            Check(index.Find(pass,"每日奖励").Any(x=>x.Hit.Name=="每日奖励"&&x.Score<10),"real daily-reward route missing");
            var source=chosen.Hit.File;
            var initial=File.ReadAllBytes(source);
            var existing=new ExistingPipeline(initial);
            var field=existing.Fields(chosen.Hit.Name).Single(x=>x.Name=="next");
            var original=existing.GetValue(chosen.Hit.Name,field).Value;
            using var old=JsonDocument.Parse(original,new JsonDocumentOptions{AllowTrailingCommas=true,CommentHandling=JsonCommentHandling.Skip});
            var candidates=old.RootElement.EnumerateArray().Select(v=>v.GetString()).ToArray();
            Check(candidates.Length>=2,"warehouse fixture should exercise priority routes");
            var edits=JsonSerializer.Serialize(candidates.Reverse(),Project.Json);
            existing.SetValue(chosen.Hit.Name,field,edits);
            var after=existing.Content.ToArray();
            var restored=new ExistingPipeline(after);
            restored.SetValue(chosen.Hit.Name,field,original);
            Check(restored.Content.Span.SequenceEqual(initial),"editing one route altered other bytes");
            var graph=new ExistingPipeline(after);
            graph.InsertBeforeCandidate(chosen.Hit.Name,"next",0,"未发布的测试节点","{ \"recognition\": \"DirectHit\", \"action\": \"DoNothing\", \"x_keep\": 7 }");
            Check(graph.RouteOverview("未发布的测试节点").Contains(candidates[^1]!),"new step did not reconnect to former destination");
            Check(graph.GetNodeJson("未发布的测试节点").Contains("x_keep"),"custom member lost");
            var update=ProjectWriteback.Existing(projectPath,source,initial,after);
            var updateTrail=Path.Combine(scratch,"history-update");
            update.Apply(updateTrail);
            File.AppendAllText(source,"\n ");
            Check(Refused(()=>ProjectWriteback.Undo(updateTrail,projectPath)),"undo must not overwrite later edits");
            File.WriteAllBytes(source,after);
            ProjectWriteback.Undo(updateTrail,projectPath);
            Check(File.ReadAllBytes(source).AsSpan().SequenceEqual(initial),"original pipeline not restored byte-for-byte");
            var launch=WorkbenchLaunch.Parse(["--project",projectPath,"--entry",warehouse.Entry,"--receipt",Path.Combine(scratch,"receipt.done")]);
            Check(launch.Root==projectPath&&launch.Entry==warehouse.Entry,"launcher did not pass selected entry");
            var deviceLaunch=WorkbenchLaunch.Parse(["--project",projectPath,"--record-new",
                "--adb-serial","127.0.0.1:16416","--adb-path",@"D:\MuMu Player\adb.exe"]);
            Check(deviceLaunch.RecordNew&&deviceLaunch.AdbSerial=="127.0.0.1:16416"&&
                deviceLaunch.AdbPath==@"D:\MuMu Player\adb.exe"&&launch.AdbSerial is null,
                "device handoff must preserve exact serial and spaced paths and be optional");
            var other=new DeviceChoice(new("Other",deviceLaunch.AdbPath!,"127.0.0.1:16426",default,default,"",""));
            var matching=new DeviceChoice(new("MuMu",deviceLaunch.AdbPath!,deviceLaunch.AdbSerial!,default,default,"",""));
            var alternateAdb=new DeviceChoice(new("MuMu alternate", "adb.exe",deviceLaunch.AdbSerial!,default,default,"",""));
            Check(MainWindow.MatchDesktopDevice([other,matching,alternateAdb],deviceLaunch.AdbSerial!,deviceLaunch.AdbPath)==matching
                && MainWindow.MatchDesktopDevice([other],deviceLaunch.AdbSerial!,deviceLaunch.AdbPath) is null
                && MainWindow.MatchDesktopDevice([matching,alternateAdb],deviceLaunch.AdbSerial!,null) is null,
                "device matching must not guess a different or ambiguous emulator");
            byte[] bytes=SelfTests.MakeFixture();
            var screenshot=ImageCodec.FromBytes(bytes);
            var demo=new Project{Entry="工作台测试密令"};
            var record=new RecordGesture();using var dummy=new TestDevice(screenshot);
            record.SetPreview(screenshot);var click=record.Apply(demo,screenshot,new(1080,560),dummy);
            click.Kind="TemplateMatch";click.Crop=new(980,525,135,62);click.Roi=new(910,475,285,160);
            var next=demo.Add(screenshot,new(1040,560));next.Delay=0;
            var result=Pipeline.Build(demo);Check(result.Issues.Count==0&&result.Templates.Count==1,"demo must generate matching image");
            var beforeInterface=File.ReadAllBytes(Path.Combine(projectPath,"interface.json"));
            var register=ProjectWriteback.NewTask(projectPath,"工作台验收（测试）",demo,result);
            var registerTrail=Path.Combine(scratch,"history-register");
            Check(File.ReadAllBytes(Path.Combine(projectPath,"interface.json")).AsSpan().SequenceEqual(beforeInterface),"preview wrote to project");
            register.Apply(registerTrail);
            var installed=ProjectNavigation.Load(projectPath);
            Check(installed.Tasks.Any(t=>t.Name=="工作台验收（测试）"&&t.Entry==demo.Entry),"task registration missing");
            Check(File.Exists(Path.Combine(pipe,demo.Entry+".json"))&&File.Exists(Path.Combine(projectPath,"resource","base","image",demo.Entry,"S1.png")),"recorded assets misplaced");
            Check(Refused(()=>ProjectWriteback.NewTask(projectPath,"工作台验收（测试）",demo,result)),"duplicate entry was accepted");
            ProjectWriteback.Undo(registerTrail,projectPath);
            Check(File.ReadAllBytes(Path.Combine(projectPath,"interface.json")).AsSpan().SequenceEqual(beforeInterface),"interface rollback differs from original");
            Check(!File.Exists(Path.Combine(pipe,demo.Entry+".json"))&&!File.Exists(Path.Combine(projectPath,"resource","base","image",demo.Entry,"S1.png")),"undo left new assets behind");
            var jsonc=Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("{\"task\":[ /*保留*/ ],\"custom\":1,}")).ToArray();
            var amended=ProjectWriteback.InsertTask(jsonc,"{\"name\":\"新任务\"}",false);
            Check(amended.AsSpan().StartsWith(Encoding.UTF8.GetPreamble())&&Encoding.UTF8.GetString(amended).Contains("/*保留*/"),"task insertion changed JSONC encoding/comments");
            if(maa){
                using var cts=new CancellationTokenSource(TimeSpan.FromSeconds(18));
                var trace=new List<(string Name,bool Complete)>();
                var frames=new List<Frame>();
                var simulated=DemoRun.Run(demo,result,demo.Entry,null,bytes,null,cts.Token,(name,complete)=>trace.Add((name,complete)),frame=>frames.Add(frame));
                Check(frames.Count>0&&frames.All(f=>f.Valid),"native cached frames not observed");
                Check(demo.Steps.All(s=>trace.Any(n=>n.Name==$"{demo.Entry}_S{s.Id}"&&n.Complete)),"missing completed step trace: "+string.Join(",",trace));
                Check(simulated.Contains("试跑完成")&&simulated.Contains("2 次"),"MaaFramework offline demo failed: "+simulated);
                Console.WriteLine("PASS: demo executed via real MaaFramework, two simulated clicks, no device.");
                DraftRecognitionCheck(bytes,false);
                DraftRecognitionCheck(bytes,true);
            }
            Console.WriteLine("PASS: real 通行证 and 仓库识别, insertion, byte preservation, add task + template, undo, conflict guard, launcher args.");
        }finally{Directory.Delete(scratch,true);}
    }
    private static void DraftRecognitionCheck(byte[] bytes,bool onError)
    {
        var frame=ImageCodec.FromBytes(bytes);
        var p=new Project{Entry=onError?"异常分支验收":"识别分支验收"};
        var root=p.Add();root.Title="检查界面";root.ClickAt="none";root.Delay=0;root.Wait=250;
        Step Candidate(bool hit,bool click){
            var s=p.Add(frame,click?new Pixel(1040,560):null);
            s.Kind="TemplateMatch";s.Crop=new(980,525,135,62);s.Threshold=.99;
            s.Roi=hit?new(910,475,285,160):new(110,140,280,150);
            s.ClickAt=click?"fixed":"none";s.Delay=0;s.Success=0;return s;
        }
        var miss=Candidate(false,false);
        var hit=Candidate(true,true);
        if(onError){
            var miss2=Candidate(false,false);
            Project.SetTargets(root,false,[miss.Id,miss2.Id]);
            Project.SetTargets(root,true,[miss.Id,hit.Id]);
        }else Project.SetTargets(root,false,[miss.Id,hit.Id]);
        var build=Pipeline.Build(p);
        Check(build.Issues.Count==0&&build.Warnings.All(s=>!s.Contains("入口走不到")),"valid draft branch marked invalid");
        var fields=(Dictionary<string,object?>)build.Nodes[p.Entry+"_S"+root.Id]!;
        var selected=(string[])fields[onError?"on_error":"next"]!;
        Check(selected.SequenceEqual(new[]{p.Entry+"_S"+miss.Id,p.Entry+"_S"+hit.Id}),"branch exported through always-matching guard");
        using var cancel=new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var run=DemoRun.Run(p,build,p.Entry,null,bytes,null,cancel.Token);
        Check(run.Contains("试跑完成")&&run.Contains("1 次"),"expected second recognizer to run exactly one action: "+run);
        Console.WriteLine($"PASS: MaaFramework picked second {(onError?"recovery":"success")} recognizer after first missed; no real device.");
    }
    private sealed class TestDevice(Frame screenshot):IRecorderDevice
    {
        public Frame Capture()=>screenshot;
        public void Click(Pixel p){}
        public void Dispose(){}
    }
}