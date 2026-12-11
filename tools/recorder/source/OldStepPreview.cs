using System.Text.Json;
using MaaFramework.Binding;
using MaaFramework.Binding.Buffers;
using MaaFramework.Binding.Custom;

namespace MBCCtools.Recorder;
internal static class OldStepPreview
{
    // Single-frame recognition only. Do not load the project's agent, start app or execute a node's action.
    internal static RecognitionResult Check(Frame frame,string nodeJson,string resourceBase,string? modelOverride=null)
    {
        if(!frame.Valid)throw new InvalidDataException("截图无法读取。");
        using var doc=JsonDocument.Parse(nodeJson,new JsonDocumentOptions{AllowTrailingCommas=true,CommentHandling=JsonCommentHandling.Skip});
        var element=doc.RootElement;
        var r=element.TryGetProperty("recognition",out var value)?value:default;
        var type=r.ValueKind==JsonValueKind.String?r.GetString():
            r.ValueKind==JsonValueKind.Object&&r.TryGetProperty("type",out var t)?t.GetString():"DirectHit";
        if(type=="DirectHit")return new(true,null,"直接命中：这一步没有画面识别条件。");
        if(type is not ("OCR" or "TemplateMatch"))throw new InvalidDataException("这里只支持单独试文字识别或模板匹配；其他类型请在对应任务环境验证。");
        var v2=r.ValueKind==JsonValueKind.Object;
        var parameters=v2&&r.TryGetProperty("param",out var param)?param:v2?r:element;
        if(parameters.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("识别参数不是对象。");
        if(parameters.TryGetProperty("roi",out var roi)&&roi.ValueKind is not JsonValueKind.Array)
            throw new InvalidDataException("这个识别框依赖其他节点，单独试识别时无法解析。");
        if(parameters.TryGetProperty("roi",out roi)&&roi.ValueKind==JsonValueKind.Array&&roi.EnumerateArray().Any(x=>x.ValueKind!=JsonValueKind.Number))
            throw new InvalidDataException("这一步的识别框依赖其他节点。");
        var tmp=Path.Combine(Path.GetTempPath(),"MBCC-old-preview-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try{
            var fields=new Dictionary<string,object?>();
            string[] allow=type=="OCR"?["roi","roi_offset","expected","replace","order_by","index","only_rec","model"]:
                ["roi","roi_offset","template","threshold","method","green_mask","order_by","index"];
            foreach(var key in allow)if(parameters.TryGetProperty(key,out var prop))fields[key]=prop.Clone();
            if(type=="OCR"){
                if(!fields.ContainsKey("expected"))throw new InvalidDataException("没有 OCR 匹配文字，无法按本步条件试识别。");
                var model=fields.TryGetValue("model",out var m)&&m is JsonElement mv&&mv.ValueKind==JsonValueKind.String?mv.GetString():null;
                if(!string.IsNullOrEmpty(model))throw new InvalidDataException("这一步使用自定义 OCR 模型，不能用默认模型代替。");
                var bundled=Path.Combine(AppContext.BaseDirectory,"models","ocr");
                var source=modelOverride??Path.Combine(resourceBase,"model","ocr");
                if(!File.Exists(Path.Combine(source,"rec.onnx"))&&modelOverride is null)source=bundled;
                Directory.CreateDirectory(Path.Combine(tmp,"model","ocr"));
                foreach(var name in new[]{"det.onnx","rec.onnx","keys.txt"})
                    File.Copy(Path.Combine(source,name),Path.Combine(tmp,"model","ocr",name));
            }else{
                if(!parameters.TryGetProperty("template",out var image))throw new InvalidDataException("没有模板路径。");
                var paths=image.ValueKind==JsonValueKind.String?[image.GetString()!]:
                    image.EnumerateArray().Select(x=>x.GetString()??"").ToArray();
                if(paths.Length is <1 or >24)throw new InvalidDataException("试识别一次最多取 24 张模板。");
                var imageRoot=Path.GetFullPath(Path.Combine(resourceBase,"image"));
                for(int i=0;i<paths.Length;i++){
                    var p=paths[i].Replace('\\','/');
                    if(p.Length==0||p.Contains(':')||Path.IsPathRooted(p)||p.Split('/').Any(s=>s is "" or "." or ".."))throw new InvalidDataException("模板路径必须位于项目 image 文件夹内。");
                    var file=Path.GetFullPath(Path.Combine(imageRoot,p));
                    if(!File.Exists(file)||new FileInfo(file).Length>24L*1024*1024)throw new InvalidDataException("找不到模板或大小超过限制："+p);
                    for(string? path=file;path is not null&&path.Length>=imageRoot.Length;path=Path.GetDirectoryName(path))
                        if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("不会读取符号链接指向的模板。");
                    var dest=Path.Combine(tmp,"image",p);Directory.CreateDirectory(Path.GetDirectoryName(dest)!);File.Copy(file,dest);
                }
            }
            Directory.CreateDirectory(Path.Combine(tmp,"pipeline"));
            var pipeline=new Dictionary<string,object>{
                ["MBCCSinglePreviewStart"]=new{next=new[]{"MBCCSinglePreviewNode"},timeout=1,pre_delay=0,post_delay=0},
                ["MBCCSinglePreviewNode"]=new{recognition=new{type,param=fields},action="DoNothing",pre_delay=0,post_delay=0}
            };
            File.WriteAllText(Path.Combine(tmp,"pipeline","single.json"),JsonSerializer.Serialize(pipeline,Project.Json));
            MaaDevice.Init();
            using var resource=new MaaResource(tmp);
            using var control=new MaaCustomController(new StaticImageController(frame.Png));
            control.SetOption_ScreenshotUseRawSize(true);
            using var tasker=new MaaTasker{Controller=control,Resource=resource,DisposeOptions=DisposeOptions.None};
            if(!tasker.IsInitialized)throw new InvalidOperationException("Maa 识别初始化失败。");
            var job=tasker.AppendTask("MBCCSinglePreviewStart");job.Wait();
            using var info=job.QueryRecognitionDetail(1);
            if(info is null||!info.Hit)return new(false,null,"未命中（未操作设备）");
            if(info.HitBox is {} box&&box.TryGetValues(out var x,out var y,out var w,out var h))
                return new(true,new(x,y,w,h),"识别命中（未操作设备）");
            return new(true,null,"识别命中（未操作设备）");
        }finally{try{Directory.Delete(tmp,true);}catch(IOException){}catch(UnauthorizedAccessException){}}
    }
}