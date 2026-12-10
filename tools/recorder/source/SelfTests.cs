using System.IO.Compression;
using System.Text;
using System.Text.Json;
using SkiaSharp;

namespace MBCCtools.Recorder;
public static class SelfTests
{
    private static void Require(bool ok,string description){if(!ok)throw new InvalidOperationException(description);}
    private sealed class FakeDevice : IRecorderDevice
    {
        public Pixel? Clicked {get;private set;}
        public bool Fail {get;set;}
        public required Frame Frame {get;init;}
        public Frame Capture()=>Frame;
        public void Click(Pixel p){if(Fail)throw new IOException("simulated");Clicked=p;}
        public void Dispose(){}
    }
    public static byte[] MakeFixture()
    {
        using var b=new SKBitmap(1280,720);using var c=new SKCanvas(b);
        c.Clear(new SKColor(29,31,40));
        using var paint=new SKPaint{Color=new SKColor(108,54,135)};
        c.DrawRect(new SKRect(950,510,1150,620),paint);
        paint.Color=SKColors.White; paint.TextSize=35;
        c.DrawText("CLAIM",988,568,paint);
        c.DrawCircle(1140,518,8,paint);
        using var encoded=b.Encode(SKEncodedImageFormat.Png,100);
        return encoded.ToArray();
    }
    public static async Task<int> Run()
    {
        try{
            var frame=ImageCodec.FromBytes(MakeFixture());Require(frame.Valid,"PNG invalid");
            var viewport=Viewport.Fit(800,650,1280,720);
            Require(viewport.Map(400,325)==new Pixel(640,360),"DPI scaling");
            Require(viewport.Map(300,2)==null,"letterbox must be ignored");
            using var dev=new FakeDevice{Frame=frame};var session=new RecordGesture();
            var p=new Project{Entry="密令录制"};
            session.SetPreview(frame);var step=session.Apply(p,frame,new(1080,562),dev);
            Require(dev.Clicked==new Pixel(1080,562)&&ReferenceEquals(step.Shot,frame),"tap/frame pairing");
            bool rejected=false;try{session.Apply(p,frame,new(10,10),dev);}catch(InvalidOperationException){rejected=true;}
            Require(rejected,"a consumed frame must not be reused");
            session.SetPreview(frame);dev.Fail=true;
            try{session.Apply(p,frame,new(0,0),dev);}catch(IOException){}
            Require(p.Steps.Count==1,"failed click must not add a step");
            step.Kind="TemplateMatch";step.Roi=new(900,460,330,216);step.Crop=new(980,530,134,65);
            var fallback=p.Add(frame,new(1200,100));fallback.Title="每周奖励";step.Error=fallback.Id;step.Success=0;fallback.Success=0;
            var plan=Pipeline.Build(p);
            Require(plan.Issues.Count==0&&plan.Templates.Count==1,"template pipeline validation");
            var json=JsonSerializer.Serialize(plan.Nodes,Project.Json);
            using var doc=JsonDocument.Parse(json);
            Require(doc.RootElement.GetProperty("密令录制_S1_Wait").GetProperty("on_error")[0].GetString()=="密令录制_S2","guard on_error");
            using var zip=new MemoryStream();await Pipeline.ExportAsync(p,plan,zip);zip.Position=0;
            using var archive=new ZipArchive(zip);
            Require(archive.GetEntry("pipeline/密令录制.json") is not null&&archive.GetEntry("image/密令录制/S1.png") is not null,"export contents");
            using var save=new MemoryStream();await JsonSerializer.SerializeAsync(save,p,Project.Json);save.Position=0;
            var opened=await Project.LoadAsync(save);Require(opened.Steps.Count==2,"project roundtrip");
            var old="{\"version\":1,\"entry\":\"旧工程\",\"steps\":["+string.Join(',',Enumerable.Range(1,501).Select(i=>$"{{\"id\":{i},\"title\":\"点击\",\"kind\":\"DirectHit\",\"action\":\"DoNothing\"}}"))+"]}";
            using var pre=new MemoryStream(Encoding.UTF8.GetBytes(old));
            Require((await Project.LoadAsync(pre)).Steps.Count==501,"501 legacy steps");
            if(Environment.GetEnvironmentVariable("MBCC_TEST_MAA")=="1"){
                var hit=PreviewRecognition.Check(p,step);Require(hit.Found,"actual Maa template recognition no hit");
                var model=Environment.GetEnvironmentVariable("MBCC_TEST_OCR");
                if(!string.IsNullOrEmpty(model)){
                    var english=Environment.GetEnvironmentVariable("MBCC_TEST_ENGLISH_PNG");
                    if(string.IsNullOrWhiteSpace(english))throw new InvalidOperationException("English fixture missing");
                    step.Shot=ImageCodec.FromBytes(File.ReadAllBytes(english));
                    step.Kind="OCR";step.Roi=new(240,205,900,285);step.Expected="CLAIM";
                    var ocr=PreviewRecognition.Check(p,step,model);Require(ocr.Found,"actual Maa OCR no hit");
                }
                var image=Environment.GetEnvironmentVariable("MBCC_TEST_CHINESE_PNG");
                if(!string.IsNullOrWhiteSpace(image)){
                    step.Shot=ImageCodec.FromBytes(File.ReadAllBytes(image));
                    step.Kind="OCR";step.Roi=new(250,220,650,240);step.Expected="领取";
                    var chinese=PreviewRecognition.Check(p,step);
                    Require(chinese.Found,"bundled Chinese model failed on fixture");
                }
                Console.WriteLine("PASS: MaaFramework offline recognition");
            }
            if(Environment.GetEnvironmentVariable("MBCC_TEST_ADB") is {Length:>0} adb){
                var candidates=MaaDevice.Discover(adb);
                Require(candidates.Any(c=>c.Device.AdbSerial=="127.0.0.1:16416"),"Maa Toolkit did not discover the test device");
                var entry=candidates.First(c=>c.Device.AdbSerial=="127.0.0.1:16416").Device;
                using var simulated=new MaaDevice(new DeviceChoice(entry with{
                    ScreencapMethods=MaaFramework.Binding.AdbScreencapMethods.Encode,InputMethods=MaaFramework.Binding.AdbInputMethods.AdbShell
                }));
                var got=simulated.Capture();Require(got.W==1280 && got.H==720,"Maa ADB capture size");
                simulated.Click(new(640,360));
                Console.WriteLine("PASS: actual Maa Toolkit discovery and controller capture/tap using an offline ADB fixture.");
            }
            var patchText = """
                {
                  // 保留这条注释
                  "起点": { "next": ["领取","[JumpBack]返回"], "custom_data": {"weight":42} },
                  "领取": { "recognition": {"type":"OCR","param":{"expected":"每日","roi":[10,20,30,40]}}, "next":["收尾"] },
                  "收尾": { "action":{"type":"Click"} }, // 保留原尾逗号
                }
                """;
            var legacy=new ExistingPipeline(Encoding.UTF8.GetBytes(patchText));
            Require(legacy.RouteOverview("领取").Contains("起点")&&legacy.RouteOverview("起点").Contains("[JumpBack]返回"),"local routes and prefixes");
            legacy.SetValue("领取",legacy.Fields("领取").Single(x=>x.Name=="expected"),JsonSerializer.Serialize("可领取",Project.Json));
            Require(Encoding.UTF8.GetString(legacy.Content.Span)==patchText.Replace("每日","可领取"),"byte-range edit must preserve comments, other nodes and data");
            legacy.SetValue("起点",legacy.Fields("起点").Single(x=>x.Name=="on_error"),JsonSerializer.Serialize(new[]{"收尾"},Project.Json));
            Require(legacy.RouteOverview("收尾").Contains("起点（失败）"),"adding error branch");
            legacy.SetValue("收尾",legacy.Fields("收尾").Single(x=>x.Name=="target"),"[200, 100]");
            Require(legacy.GetValue("收尾",legacy.Fields("收尾").Single(x=>x.Name=="target")).Value=="[200, 100]","insert missing action param");
            var before=legacy.Content.ToArray();
            try{legacy.SetValue("领取",legacy.Fields("领取").Single(x=>x.Name=="roi"),"[1,2]");throw new InvalidOperationException("invalid geometry accepted");}catch(InvalidDataException){}
            Require(legacy.Content.Span.SequenceEqual(before),"invalid edit must not change source copy");
            if(Environment.GetEnvironmentVariable("MBCC_TEST_PASS") is {Length:>0} sample){
                var actual=File.ReadAllBytes(sample);var repo=new ExistingPipeline(actual);
                Require(repo.RouteOverview("每日奖励").Contains("切换到密令任务"),"real repository incoming edge");
                var f=repo.Fields("切换到密令任务").Single(x=>x.Name=="expected");
                var existing=repo.GetValue("切换到密令任务",f).Value;
                var newValue=JsonSerializer.Serialize("领取_测试",Project.Json);
                repo.SetValue("切换到密令任务",f,newValue);
                var changed=Encoding.UTF8.GetString(repo.Content.Span);
                Require(changed.Replace(newValue,existing)==Encoding.UTF8.GetString(actual),"only intended token changed in MBCCtools real example");
            }
            Console.WriteLine("PASS: local route inspection, patch-only JSONC edits, missing param, failure branch, original source not overwritten.");
            string scratch=Path.Combine(Path.GetTempPath(),"MBCC-nav-tests-"+Guid.NewGuid().ToString("N"));
            try {
                var pd=Path.Combine(scratch,"resource","base","pipeline");Directory.CreateDirectory(pd);
                File.WriteAllText(Path.Combine(scratch,"interface.json"),"""
                {"name":"test","resource":[{"name":"官服","path":["resource/base"]}],"task":[{"name":"每日","entry":"入口","resource":["官服"]}]}
                """);
                File.WriteAllText(Path.Combine(pd,"entry.json"),"""{"入口":{"next":["任务页面","[Anchor]运行时目标"]},"运行时目标":{"next":[]}}""");
                File.WriteAllText(Path.Combine(pd,"action.jsonc"),"""{"任务页面":{"next":["具体节点"],"on_error":["回主界面"]},"具体节点":{"recognition":"OCR","expected":"领取奖励"},"回主界面":{}}""");
                var index=ProjectNavigation.Load(scratch);
                var found=index.Find(index.Tasks.Single(),"领取奖励").Single();
                Require(found.Hit.File.EndsWith("action.jsonc")&&found.Trail=="入口 → 任务页面 → 具体节点","cross-file route and OCR match");
                Require(index.Find(index.Tasks.Single(),"回主界面").Single().Trail.Contains("—失败→"),"failure breadcrumb");
                Require(index.Find(index.Tasks.Single(),"运行时目标").Single().Trail.Contains("未从"),"dynamic anchor must not be guessed");
                if(Environment.GetEnvironmentVariable("MBCC_TEST_PC_INTERFACE") is {Length:>0} iface&&Environment.GetEnvironmentVariable("MBCC_TEST_PASS") is {Length:>0} pass){
                    File.Copy(iface,Path.Combine(scratch,"interface.json"),true);
                    File.Copy(pass,Path.Combine(pd,"通行证.json"));
                    var actual=ProjectNavigation.Load(scratch);
                    var passTask=actual.Tasks.Single(t=>t.Entry=="密令");
                    var daily=actual.Find(passTask,"每日奖励").First(x=>x.Hit.Name=="每日奖励");
                    Require(daily.Hit.File.EndsWith("通行证.json")&&daily.Trail.Contains("切换到密令任务 → 每日奖励"),"real MBCCtools route resolution");
                }
            } finally {Directory.Delete(scratch,true);}
            Console.WriteLine("PASS: project task index, OCR keyword search, cross-file routes, dynamic-anchor guard, real MBCCtools sample.");

            Console.WriteLine("PASS: coordinate mapping, fresh-frame pairing, failed tap, v2 branches and ZIP, v1/501 reopen.");
            return 0;
        }catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
    }
}
