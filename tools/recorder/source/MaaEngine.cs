using MaaFramework.Binding;
using MaaFramework.Binding.Buffers;
using MaaFramework.Binding.Custom;
using SkiaSharp;
using System.Diagnostics;
using System.Text.Json;

namespace MBCCtools.Recorder;

public sealed record DeviceChoice(AdbDeviceInfo Device)
{
    public AdbScreencapMethods? DesktopScreenCap { get; init; }
    public AdbInputMethods? DesktopInput { get; init; }
    public string? DesktopConfig { get; init; }
    public override string ToString()=>string.IsNullOrWhiteSpace(Device.Name)?Device.AdbSerial:$"{Device.Name} · {Device.AdbSerial}";
}
public interface IRecorderDevice : IDisposable
{
    Frame Capture();
    void Click(Pixel p);
}
public sealed class MaaDevice : IRecorderDevice
{
    static readonly object InitLock=new();
    static bool initialized;
    private readonly MaaAdbController controller;
    private readonly MaaImageBuffer image=new();
    public static string DataDirectory=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"MBCCtools.Recorder");
    public static void Init()
    {
        lock(InitLock){
            if(initialized)return;
            Directory.CreateDirectory(DataDirectory);
            if(!MaaToolkit.Shared.Config.InitOption(DataDirectory))throw new InvalidOperationException("MaaFramework 本地初始化失败。");
            MaaGlobal.Shared.SetOption_SaveOnError(false);
            MaaGlobal.Shared.SetOption_DebugMode(false);
            initialized=true;
        }
    }
    public static DeviceChoice[] Discover(string? fallbackAdb=null)
    {
        Init();
        using var list=MaaToolkit.Shared.AdbDevice.Find(fallbackAdb??"");
        return list.Where(d=>!string.IsNullOrWhiteSpace(d.AdbSerial))
            .DistinctBy(d=>(d.AdbPath,d.AdbSerial)).Select(d=>new DeviceChoice(d)).ToArray();
    }
    public MaaDevice(DeviceChoice choice)
    {
        Init();
        var device=choice.Device;
        var cap=choice.DesktopScreenCap??device.ScreencapMethods;
        // Auto-selecting by speed can return the Android home display on multi-display MuMu.
        if(choice.DesktopScreenCap is null&&OperatingSystem.IsWindows()
            &&(device.Name?.Contains("MuMu",StringComparison.OrdinalIgnoreCase)??false)
            &&(cap&AdbScreencapMethods.EmulatorExtras)!=0)
            cap=AdbScreencapMethods.EmulatorExtras;
        var input=choice.DesktopInput??device.InputMethods;
        var config=choice.DesktopConfig??device.Config;
        controller=new MaaAdbController(device.AdbPath,device.AdbSerial,cap,input,
            string.IsNullOrWhiteSpace(config)?"{}":config,Path.Combine(AppContext.BaseDirectory,"MaaAgentBinary"),LinkOption.None);
        try{
            // Use the same coordinate grid as the capture returned to the UI.
            if(!controller.SetOption_ScreenshotTargetShortSide(720))throw new InvalidOperationException("MaaFramework 无法设置截图大小。");
            if(controller.LinkStart().Wait()!=MaaJobStatus.Succeeded)throw new IOException("MaaFramework 没连上该设备。请确认 MuMu 正在运行，或选择另一个实例。");
        }catch{image.Dispose();controller.Dispose();throw;}
    }
    public Frame Capture()
    {
        if(controller.Screencap().Wait()!=MaaJobStatus.Succeeded||ReadCachedFrame(controller,image,true) is not {} result)
            throw new IOException("没有拿到新的 Maa 截图。上次画面不会用于录制。");
        return result;
    }
    internal static Frame? ReadCachedFrame(MaaController ctrl,MaaImageBuffer buffer,bool normalize=false)
    {
        if(!ctrl.GetCachedImage(buffer)||!buffer.TryGetEncodedData(out byte[]? png)||png is null)return null;
        var result=new Frame(png,buffer.Width,buffer.Height);
        return result.Valid?result:normalize?ImageCodec.FromBytes(png):null;
    }
    public void Click(Pixel p)
    {
        if(controller.Click(p.X,p.Y).Wait()!=MaaJobStatus.Succeeded)
            throw new IOException("MaaFramework 没确认这次点击。本次未加入步骤。");
    }
    internal string TestRun(string assets,string entry,CancellationToken ct,Action<string,bool>? trace=null,Action<Frame>? preview=null)=>DemoRun.Perform(controller,assets,entry,ct,trace,preview);
    public void Dispose(){image.Dispose();controller.Dispose();}
}
public sealed class RecordGesture
{
    private Frame? shot;
    private long at;
    public void SetPreview(Frame frame){shot=frame;at=Stopwatch.GetTimestamp();}
    public void Clear()=>shot=null;
    public bool Ready=>shot is not null&&Stopwatch.GetElapsedTime(at)<TimeSpan.FromSeconds(4);
    public Step Apply(Project p,Frame displayed,Pixel target,IRecorderDevice device)
    {
        if(!Ready||!ReferenceEquals(shot,displayed)||!displayed.Valid)
            throw new InvalidOperationException("画面已过期。请等刷新后再点。");
        if(target.X<0||target.Y<0||target.X>=displayed.W||target.Y>=displayed.H)
            throw new InvalidOperationException("请点游戏画面内，不要点黑边。");
        if(p.Steps.Count>=Project.MaxSteps || p.ScreenshotBytes+displayed.Png.Length>140L*1024*1024)
            throw new InvalidOperationException("工程已达到录制容量。请保存并分段录制。");
        if(p.Steps.Count>0&&p.Steps.Max(s=>s.Id)>=99999999)
            throw new InvalidOperationException("工程节点编号已到上限。");
        Clear();
        device.Click(target); // only a successful controller click creates a step
        return p.Add(displayed,target);
    }
}
public static class ImageCodec
{
    private static SKBitmap Decode(byte[] input)
    {
        if(input.Length==0||input.Length>24*1024*1024)throw new InvalidDataException("图片文件大小不支持。");
        using var data=SKData.CreateCopy(input);
        using var codec=SKCodec.Create(data);
        if(codec is null||codec.Info.Width is <1 or >8192||codec.Info.Height is <1 or >8192||
           (long)codec.Info.Width*codec.Info.Height>16_000_000)
            throw new InvalidDataException("不能读取图片，或截图分辨率过高。");
        var bmp=SKBitmap.Decode(codec);
        return bmp??throw new InvalidDataException("图片解码失败。");
    }
    private static byte[] Encode(SKBitmap image)
    {
        using var result=image.Encode(SKEncodedImageFormat.Png,100)??throw new InvalidDataException("PNG 编码失败。");
        return result.ToArray();
    }
    public static Frame FromBytes(byte[] input)
    {
        using var b=Decode(input);var result=new Frame(Encode(b),b.Width,b.Height);
        if(!result.Valid)throw new InvalidDataException("PNG 超过大小上限。请用更低分辨率的画面。");
        return result;
    }
    public static byte[] Resize(Frame f,(int W,int H) d)
    {
        if(f.W==d.W&&f.H==d.H)return f.Png;
        if((long)d.W*d.H>8_400_000)throw new InvalidOperationException("识别尺寸过大，请使用短边 720。");
        using var src=Decode(f.Png);
        using var dst=new SKBitmap(d.W,d.H);
        using var canvas=new SKCanvas(dst);
        using var paint=new SKPaint{FilterQuality=SKFilterQuality.Medium};
        canvas.DrawBitmap(src,new SKRect(0,0,d.W,d.H),paint);
        return Encode(dst);
    }
    public static byte[] Template(Step s,Project p)
    {
        if(s.ImportedTemplate is {} tpl)return FromBytes(tpl).Png;
        var f=s.Shot??throw new InvalidDataException("没有用来裁模板的截图。");
        var r=s.Crop??throw new InvalidDataException("尚未框模板。");
        var d=Pipeline.Dimensions(f,p);var b=Pipeline.ScaleRegion(r,f,d);
        if((long)b.W*b.H>4_200_000)throw new InvalidDataException("模板太大，请框小一点。");
        using var src=Decode(f.Png);
        using var dst=new SKBitmap(b.W,b.H);
        using var canvas=new SKCanvas(dst);
        using var paint=new SKPaint{FilterQuality=SKFilterQuality.Medium};
        canvas.DrawBitmap(src,new SKRect(-b.X,-b.Y,d.W-b.X,d.H-b.Y),paint);
        return Encode(dst);
    }
}
public sealed record RecognitionResult(bool Found,Region? Box,string Detail,string? Text=null);
internal sealed class StaticImageController(byte[] png,bool simulateClicks=false):IMaaCustomController
{
    public string Name {get;set;}="MBCCtools offline screenshot";
    public bool Connect()=>true;
    public bool Connected()=>true;
    public bool RequestUuid(IMaaStringBuffer buffer)=>buffer.TrySetValue("MBCC-recorder-offline");
    public ControllerFeatures GetFeatures()=>0;
    public bool StartApp(string intent)=>false;
    public bool StopApp(string intent)=>false;
    public bool Screencap(IMaaImageBuffer buffer)=>buffer.TrySetEncodedData(png);
    public int SimulatedClicks {get;private set;}
    public bool Click(int x,int y){if(!simulateClicks)return false;SimulatedClicks++;return true;}
    public bool Swipe(int x1,int y1,int x2,int y2,int duration)=>false;
    public bool TouchDown(int contact,int x,int y,int pressure)=>false;
    public bool TouchMove(int contact,int x,int y,int pressure)=>false;
    public bool TouchUp(int contact)=>false;
    public bool ClickKey(int keycode)=>false;
    public bool InputText(string text)=>false;
    public bool KeyDown(int keycode)=>false;
    public bool KeyUp(int keycode)=>false;
    public bool Scroll(int dx,int dy)=>false;
    public bool RelativeMove(int dx,int dy)=>false;
    public bool Shell(string cmd,long millisecondsTimeout,IMaaStringBuffer buffer)=>false;
    public bool Inactive()=>true;
    public bool GetInfo(IMaaStringBuffer buffer)=>buffer.TrySetValue("{}");
    public void Dispose(){}
}
public static class PreviewRecognition
{
    private static string? OcrText(string? detail)
    {
        try{
            if(string.IsNullOrWhiteSpace(detail))return null; using var json=JsonDocument.Parse(detail);
            return json.RootElement.TryGetProperty("best",out var best)&&best.ValueKind==JsonValueKind.Object&&
                best.TryGetProperty("text",out var txt)&&txt.ValueKind==JsonValueKind.String?txt.GetString():null;
        }catch(JsonException){return null;}
    }
    public static RecognitionResult Check(Project p,Step step,string? modelDirectory=null)
    {
        MaaDevice.Init();
        if(step.Kind is not ("OCR" or "TemplateMatch"))throw new InvalidOperationException("请先选择文字或图片识别。");
        var frame=step.Shot??throw new InvalidOperationException("此步骤还没有截图。");
        var d=Pipeline.Dimensions(frame,p);
        var param=new Dictionary<string,object?>();
        if(step.Roi is {} roi)param["roi"]=Pipeline.ScaleRegion(roi,frame,d).Array;
        string tmp=Path.Combine(Path.GetTempPath(),"MBCC.Recorder",Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try{
            Directory.CreateDirectory(Path.Combine(tmp,"pipeline"));
            var screenshot=ImageCodec.Resize(frame,d);
            if(step.Kind=="OCR"){
                if(string.IsNullOrWhiteSpace(step.Expected))throw new InvalidOperationException("请填写识别文字。");
                var path=modelDirectory??Path.Combine(AppContext.BaseDirectory,"models","ocr");
                var dest=Path.Combine(tmp,"model","ocr");Directory.CreateDirectory(dest);
                foreach(var f in new[]{"det.onnx","rec.onnx","keys.txt"}){
                    if(!File.Exists(Path.Combine(path,f)))throw new InvalidOperationException("未找到 Maa OCR 模型。可选择 MBCCtools 的 resource/base/model/ocr 文件夹。");
                    File.Copy(Path.Combine(path,f),Path.Combine(dest,f));
                }
                param["expected"]=new[]{Pipeline.Literal(step.Expected.Trim())};
            }else{
                var dir=Path.Combine(tmp,"image");Directory.CreateDirectory(dir);
                File.WriteAllBytes(Path.Combine(dir,"sample.png"),ImageCodec.Template(step,p));
                param["template"]=new[]{"sample.png"};param["threshold"]=Math.Clamp(step.Threshold,0,1);
            }
            var pipeline=new Dictionary<string,object>{
                ["MBCCPreviewEntry"]=new{next=new[]{"MBCCPreviewTarget"},post_delay=0,pre_delay=0,timeout=1},
                ["MBCCPreviewTarget"]=new{recognition=new{type=step.Kind,param},action="DoNothing",post_delay=0,pre_delay=0}
            };
            File.WriteAllText(Path.Combine(tmp,"pipeline","preview.json"),JsonSerializer.Serialize(pipeline,Project.Json));
            using var resource=new MaaResource(tmp);
            using var dbg=new MaaCustomController(new StaticImageController(screenshot));
            // Never bind the live ADB controller in the recognition check.
            dbg.SetOption_ScreenshotUseRawSize(true);
            using var tasker=new MaaTasker{Controller=dbg,Resource=resource,DisposeOptions=DisposeOptions.None};
            if(!tasker.IsInitialized)throw new InvalidOperationException("离线识别初始化失败；没有操作设备。");
            var job=tasker.AppendTask("MBCCPreviewEntry");job.Wait();
            using var info=job.QueryRecognitionDetail(1);
            if(info is null||!info.Hit)return new(false,null,"未命中");
            if(info.HitBox is {} box&&box.TryGetValues(out var x,out var y,out var w,out var h))
            {
                var orig=new Region((int)Math.Floor((double)x*frame.W/d.W),(int)Math.Floor((double)y*frame.H/d.H),
                    Math.Max(1,(int)Math.Ceiling((double)w*frame.W/d.W)),Math.Max(1,(int)Math.Ceiling((double)h*frame.H/d.H)));
                return new(true,orig,"已命中",OcrText(info.Detail));
            }
            return new(true,null,"已命中",OcrText(info.Detail));
        }finally{try{Directory.Delete(tmp,true);}catch(IOException){}catch(UnauthorizedAccessException){}}
    }
}
