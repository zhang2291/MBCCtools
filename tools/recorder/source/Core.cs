using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;

namespace MBCCtools.Recorder;

public readonly record struct Pixel(int X, int Y);
public readonly record struct Region(int X, int Y, int W, int H)
{
    [JsonIgnore]
    public int[] Array => [X, Y, W, H];
    public static Region Between(Pixel a, Pixel b) =>
        new(Math.Min(a.X,b.X),Math.Min(a.Y,b.Y),Math.Abs(a.X-b.X)+1,Math.Abs(a.Y-b.Y)+1);
}
public readonly record struct Viewport(double X, double Y, double W, double H, int PxW, int PxH)
{
    public static Viewport Fit(double w,double h,int pw,int ph)
    {
        if (w<=0 || h<=0 || pw<=0 || ph<=0) return default;
        double k=Math.Min(w/pw,h/ph);
        return new((w-pw*k)/2,(h-ph*k)/2,pw*k,ph*k,pw,ph);
    }
    public Pixel? Map(double x,double y,bool clamp=false)
    {
        if (W<=0 || H<=0 || !double.IsFinite(x) || !double.IsFinite(y)) return null;
        if (!clamp && (x<X || y<Y || x>=X+W || y>=Y+H)) return null;
        return new((int)Math.Clamp(Math.Floor((x-X)/W*PxW),0,PxW-1),
                   (int)Math.Clamp(Math.Floor((y-Y)/H*PxH),0,PxH-1));
    }
}
public sealed record Frame(byte[] Png,int W,int H)
{
    public const int MaxBytes=16*1024*1024;
    [JsonIgnore]
    public bool Valid=>Png.Length is >24 and <=MaxBytes && W is >0 and <=8192 && H is >0 and <=8192
        && Png.AsSpan(0,8).SequenceEqual(new byte[]{137,80,78,71,13,10,26,10})
        && System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(Png.AsSpan(16,4))==W
        && System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(Png.AsSpan(20,4))==H;
}
public sealed class Step : System.ComponentModel.INotifyPropertyChanged
{
    public int Id {get;set;}
    private string title="";
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    public string Title
    {
        get=>title;
        set{if(title==value)return;title=value;PropertyChanged?.Invoke(this,new(nameof(Title)));PropertyChanged?.Invoke(this,new(nameof(Label)));}
    }
    public Frame? Shot {get;set;}
    public Pixel? Target {get;set;}
    public string Kind {get;set;}="DirectHit";
    public string Expected {get;set;}="";
    public double Threshold {get;set;}=.8;
    public Region? Roi {get;set;}
    public Region? Crop {get;set;}
    public byte[]? ImportedTemplate {get;set;}
    public int Wait {get;set;}=5000;
    public int Delay {get;set;}=500;
    public int Freeze {get;set;}
    public int Success {get;set;}=-1; // -1 following, 0 end
    public int Error {get;set;}=0;
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public int[]? NextSteps {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public int[]? ErrorSteps {get;set;}
    public string ClickAt {get;set;}="fixed"; // fixed, recognition, none
    [JsonIgnore]
    public string Label => $"{Id:00}  {Title}";
    [JsonIgnore]
    public string Summary => Error>0?$"找不到 → 步骤 {Error:00}":Kind switch{"OCR"=>string.IsNullOrWhiteSpace(Expected)?"待填文字":"文字识别","TemplateMatch"=>Crop is null&&ImportedTemplate is null?"待选模板":"图片匹配",_=>"固定坐标 · 不识别"};
    public void Replace(Frame next)
    {
        if(Shot is { } old && (next.W!=old.W||next.H!=old.H))
        {
            var sx=(double)next.W/old.W;var sy=(double)next.H/old.H;
            Pixel Remap(Pixel p)=>new(Math.Clamp((int)Math.Round(p.X*sx),0,next.W-1),Math.Clamp((int)Math.Round(p.Y*sy),0,next.H-1));
            Region? Adjust(Region? r) { if(r is not { } b)return null;var p=Remap(new(b.X,b.Y));return new(p.X,p.Y,Math.Clamp((int)Math.Round(b.W*sx),1,next.W-p.X),Math.Clamp((int)Math.Round(b.H*sy),1,next.H-p.Y));}
            if(Target is {} t)Target=Remap(t);
            Roi=Adjust(Roi);Crop=Adjust(Crop);
        }
        Shot=next;
    }
}
public sealed class Project
{
    public const int MaxSteps=1000;
    public const long MaxProjectBytes=200L*1024*1024;
    // Older workbenches must not silently drop a draft's multiple destinations.
    public int Version => Steps.Any(s=>s.NextSteps is {Length:>1}||s.ErrorSteps is {Length:>1})?3:2;
    public int[] Targets(Step step,bool recovery,int index)
    {
        if((recovery?step.ErrorSteps:step.NextSteps) is {} custom)return custom;
        int target=recovery?step.Error:step.Success;
        if(target==-1&&!recovery)target=index+1<Steps.Count?Steps[index+1].Id:0;
        return target==0?[]:[target];
    }
    public static void SetTargets(Step step,bool recovery,int[] ids)
    {
        if(recovery){step.ErrorSteps=ids.Length>1?ids:null;step.Error=ids.FirstOrDefault();}
        else{step.NextSteps=ids.Length>1?ids:null;step.Success=ids.FirstOrDefault();}
    }
    public string Entry {get;set;}="PTN_Recorded";
    public List<Step> Steps {get;set;}=[];
    public int Start {get;set;}
    public string Scale {get;set;}="short";
    public int Pixels {get;set;}=720;
    [JsonIgnore]
    public long ScreenshotBytes=>Steps.Sum(s=>(long)(s.Shot?.Png.Length??0)+(s.ImportedTemplate?.Length??0));
    public Step Add(Frame? frame=null,Pixel? point=null)
    {
        if(Steps.Count>=MaxSteps)throw new InvalidOperationException($"每个工程最多 {MaxSteps} 步。");
        if(frame is {} f && ScreenshotBytes+f.Png.Length>140L*1024*1024)
            throw new InvalidOperationException("工程图片接近大小上限，请先分段保存。");
        int id=Steps.Count==0?1:checked(Steps.Max(s=>s.Id)+1);
        if(id>99999999)throw new InvalidOperationException("节点编号已到上限。");
        var s=new Step{Id=id,Title=$"点击 {id}",Shot=frame,Target=point};Steps.Add(s);return s;
    }
    public void Remove(Step s)
    {
        if (!Steps.Remove(s))return;
        foreach(var n in Steps){
            if(n.ErrorSteps is {} er && Array.IndexOf(er,s.Id)>=0)SetTargets(n,true,er.Where(x=>x!=s.Id).ToArray());
            else if(n.Error==s.Id)n.Error=0;
            if(n.NextSteps is {} nt && Array.IndexOf(nt,s.Id)>=0)SetTargets(n,false,nt.Where(x=>x!=s.Id).ToArray());
            else if(n.Success==s.Id)n.Success=0;
        }
        if(Start==s.Id)Start=0;
    }
    public static readonly JsonSerializerOptions Json=new(){PropertyNamingPolicy=JsonNamingPolicy.CamelCase,PropertyNameCaseInsensitive=true,Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping,WriteIndented=true};
    public static async Task<Project> LoadAsync(Stream stream)
    {
        if(stream.CanSeek&&stream.Length>MaxProjectBytes)throw new InvalidDataException("工程超过 200 MiB。");
        using var doc=await JsonDocument.ParseAsync(stream);
        var root=doc.RootElement;
        int version=root.TryGetProperty("version",out var v)?v.GetInt32():0;
        if(!root.TryGetProperty("steps",out var list)||list.ValueKind!=JsonValueKind.Array||list.GetArrayLength()>MaxSteps)
            throw new InvalidDataException("工程步骤数据无效或超出上限。");
        Project p=version switch{2 or 3=>root.Deserialize<Project>(Json)??throw new InvalidDataException("工程无效。"),1=>ImportV1(root),_=>throw new InvalidDataException("不支持的工程版本。")};
        if(p.Steps.Any(s=>s.Id is <1 or >99999999 || s.Shot is {Valid:false})||p.Steps.Select(s=>s.Id).Distinct().Count()!=p.Steps.Count)
            throw new InvalidDataException("工程含无效截图或步骤 ID。");
        return p;
    }
    private static Project ImportV1(JsonElement old)
    {
        static string Text(JsonElement x,string name,string fallback="")=>x.TryGetProperty(name,out var d) && d.ValueKind==JsonValueKind.String?d.GetString()??fallback:fallback;
        static int Number(JsonElement x,string name,int fallback=0)=>x.TryGetProperty(name,out var d)&&int.TryParse(d.ToString(),out var n)?n:fallback;
        static int[] Values(JsonElement x,string name)=>x.TryGetProperty(name,out var d)&&d.ValueKind==JsonValueKind.Array?d.EnumerateArray().Select(y=>y.GetInt32()).ToArray():[];
        static bool Bool(JsonElement x,string name)=>x.TryGetProperty(name,out var d)&&d.ValueKind==JsonValueKind.True;
        static Region? R(int[] a)=>a.Length==4?new(a[0],a[1],a[2],a[3]):null;
        var p=new Project{Entry=Text(old,"entry","PTN_Recorded"),Scale=Text(old,"scale","short"),Pixels=Math.Clamp(Number(old,"pixels",720),1,8192),Start=Number(old,"start")};
        foreach(var d in old.GetProperty("steps").EnumerateArray())
        {
            if(d.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("有步骤为空。");
            var s=new Step {Id=Number(d,"id"),Title=Text(d,"title"),Kind=Text(d,"kind","DirectHit"),Expected=Text(d,"expected"),
                Wait=Math.Clamp(Number(d,"wait",5000),1,120000), Delay=Math.Clamp(Number(d,"delay",500),0,120000),Freeze=Math.Clamp(Number(d,"freeze"),0,120000),
                Success=Text(d,"success")=="auto"?-1:Number(d,"success"),Error=Number(d,"error"),Roi=R(Values(d,"roi")),Crop=R(Values(d,"crop")),
                ClickAt=Text(d,"action")=="DoNothing"?"none":Bool(d,"matched")?"recognition":"fixed"};
            if(d.TryGetProperty("threshold",out var t)&&t.TryGetDouble(out var n))s.Threshold=Math.Clamp(n,0,1);
            if(Values(d,"target") is [int x,int y])s.Target=new(x,y);
            if(d.TryGetProperty("snap",out var q)&&q.ValueKind==JsonValueKind.Object)
                s.Shot=ReadDataUri(Text(q,"src"), Number(q,"w"),Number(q,"h"));
            if(Text(d,"templateImage") is {Length:>0} img)s.ImportedTemplate=DecodeUri(img);
            p.Steps.Add(s);
        }
        return p;
    }
    private static byte[] DecodeUri(string uri)
    {
        var i=uri.IndexOf(',');
        if(i<0||!uri.StartsWith("data:image/",StringComparison.Ordinal)||uri.Length>32*1024*1024)throw new InvalidDataException("截图格式或大小无效。");
        return Convert.FromBase64String(uri[(i+1)..]);
    }
    private static Frame ReadDataUri(string uri,int w,int h)
    {
        var data=DecodeUri(uri);
        if(uri.StartsWith("data:image/png",StringComparison.Ordinal))return new(data,w,h);
        return ImageCodec.FromBytes(data);
    }
}
public sealed record BuildResult(Dictionary<string,object?> Nodes,Dictionary<string,Step> Templates,List<string> Issues,List<string> Warnings);
public static partial class Pipeline
{
    [GeneratedRegex(@"^\p{L}[\p{L}\p{N}_]{0,63}$")] private static partial Regex EntryId();
    public static string Literal(string s)=>string.Concat(s.Select(c=>".*+?^${}()|[]\\".Contains(c)?"\\"+c:c.ToString()));
    public static (int W,int H) Dimensions(Frame f,Project p) {
        var ratio=p.Scale switch{"raw"=>1.0,"long"=>(double)p.Pixels/Math.Max(f.W,f.H),"custom"=>(double)p.Pixels/Math.Min(f.W,f.H),_=>(double)720/Math.Min(f.W,f.H)};
        return (Math.Max(1,(int)Math.Round(f.W*ratio,MidpointRounding.AwayFromZero)),Math.Max(1,(int)Math.Round(f.H*ratio,MidpointRounding.AwayFromZero)));
    }
    public static Region ScaleRegion(Region r,Frame f,(int W,int H) d)
    {
        if(r.X<0||r.Y<0||r.W<1||r.H<1||(long)r.X+r.W>f.W||(long)r.Y+r.H>f.H)throw new InvalidDataException("方框超出截图，请重新框选。");
        int x=Math.Min(d.W-1,(int)((long)r.X*d.W/f.W)), y=Math.Min(d.H-1,(int)((long)r.Y*d.H/f.H));
        return new(x,y,Math.Max(1,(int)(((long)(r.X+r.W)*d.W+f.W-1)/f.W)-x),
            Math.Max(1,(int)(((long)(r.Y+r.H)*d.H+f.H-1)/f.H)-y));
    }
    public static BuildResult Build(Project p)
    {
        var nodes=new Dictionary<string,object?>();var tpl=new Dictionary<string,Step>();
        var errors=new List<string>();var warnings=new List<string>();
        var result=new BuildResult(nodes,tpl,errors,warnings);
        var id=p.Entry?.Trim()??"";
        if(!EntryId().IsMatch(id))errors.Add("入口 ID 需以文字或字母开头，只用文字、字母、数字和下划线。");
        if(p.Steps.Count is 0 or >Project.MaxSteps)errors.Add("录制步骤数量无效。");
        if(p.Steps.Select(s=>s.Id).Distinct().Count()!=p.Steps.Count)errors.Add("有重复的步骤 ID。");
        if(errors.Count!=0)return result;
        var map=p.Steps.ToDictionary(s=>s.Id);
        string Key(Step s)=>$"{id}_S{s.Id}";
        string Ref(Step s)=>Key(s)+(s.Kind=="DirectHit"?"":"_Wait");
        var edges=new Dictionary<string,string[]>();
        var root=p.Start==0?p.Steps[0]:map.GetValueOrDefault(p.Start);
        if(root is null){errors.Add("入口步骤不存在。");return result;}
        nodes[id]=new {post_delay=0,next=new[]{Ref(root)}};edges[id]=[Ref(root)];
        var fixedCount=0;
        for(int i=0;i<p.Steps.Count;i++)
        {
            var s=p.Steps[i];var key=Key(s);
            try{
                string[] Route(int[] ids,string label){
                    if(ids.Distinct().Count()!=ids.Length)throw new InvalidDataException("同一个步骤不能重复添加。");
                    var targets=new string[ids.Length];
                    for(int j=0;j<ids.Length;j++){
                        if(!map.TryGetValue(ids[j],out var a))throw new InvalidDataException("引用了不存在的步骤。");
                        // A waiting wrapper is DirectHit: it must never mask other alternative recognizers.
                        targets[j]=ids.Length==1?Ref(a):Key(a);
                        if(j+1<ids.Length&&a.Kind=="DirectHit")warnings.Add($"{s.Title}的{label}中，「{a.Title}」不识别画面，后面的步骤不会被检查。请给它加识别条件，或把它移到最后。");
                    }
                    return targets;
                }
                var next=Route(p.Targets(s,false,i),"下一步");
                var fail=Route(p.Targets(s,true,i),"异常处理");
                if(s.Kind is not ("DirectHit" or "OCR" or "TemplateMatch"))throw new InvalidDataException("识别类型不受支持。");
                var rec=new Dictionary<string,object?>();var act=new Dictionary<string,object?>();
                if(s.Kind!="DirectHit"&&s.Roi is {} roi)
                {
                    if(s.Shot is not {} f)throw new InvalidDataException("没有框选对应的截图。");
                    rec["roi"]=ScaleRegion(roi,f,Dimensions(f,p)).Array;
                }
                if(s.Kind=="OCR"){
                    if(string.IsNullOrWhiteSpace(s.Expected))throw new InvalidDataException("请填写 OCR 文字。");
                    rec["expected"]=new[]{Literal(s.Expected.Trim())};
                }
                if(s.Kind=="TemplateMatch")
                {
                    if(s.ImportedTemplate is null && (s.Shot is null||s.Crop is null))throw new InvalidDataException("请框选或导入模板。");
                    if(s.Crop is {} b && s.Shot is {} f) _=ScaleRegion(b,f,Dimensions(f,p));
                    string file=$"{id}/S{s.Id}.png";tpl[file]=s;
                    rec["template"]=new[]{file};rec["threshold"]=Math.Clamp(s.Threshold,0,1);
                }
                if(s.ClickAt!="none"){
                    if(s.ClickAt=="recognition"&&s.Kind!="DirectHit")act["target"]=true;
                    else if(s.Target is {} point&&s.Shot is {} f) {
                        var r=ScaleRegion(new(point.X,point.Y,1,1),f,Dimensions(f,p));
                        act["target"]=new[]{r.X,r.Y,1,1};
                        if(s.Kind=="DirectHit")fixedCount++;
                    }else throw new InvalidDataException("请设置点击点。");
                }
                var node=new Dictionary<string,object?>{{"recognition",new{type=s.Kind,param=rec}},
                    {"action",new{type=s.ClickAt=="none"?"DoNothing":"Click",param=act}},
                    {"post_delay",Math.Clamp(s.Delay,0,120000)},{"next",next}};
                if(next.Length>1||fail.Length>1)node["timeout"]=Math.Clamp(s.Wait,1,120000);
                if(s.Freeze>0)node["post_wait_freezes"]=Math.Clamp(s.Freeze,0,120000);
                if(fail.Length>0)node["on_error"]=fail;
                nodes[key]=node;edges[key]=[..next,..fail];
                if(s.Kind!="DirectHit"){
                    var guard=new Dictionary<string,object?>{{"post_delay",0},{"timeout",Math.Clamp(s.Wait,1,120000)},{"next",new[]{key}}};
                    if(fail.Length>0)guard["on_error"]=fail;
                    nodes[Ref(s)]=guard;edges[Ref(s)]=[key,..fail];
                }
            }catch(InvalidDataException e){errors.Add($"{s.Title}：{e.Message}");}
        }
        if(fixedCount>0)warnings.Add($"{fixedCount} 步为固定坐标，不判断画面是否正确。");
        if(errors.Count>0)return result;
        var seen=new HashSet<string>();var active=new HashSet<string>();var todo=new Stack<(string Key,bool End)>();todo.Push((id,false));
        bool cycle=false;
        while(todo.TryPop(out var w)){if(w.End){active.Remove(w.Key);continue;}if(active.Contains(w.Key)){cycle=true;continue;}if(!seen.Add(w.Key))continue;active.Add(w.Key);todo.Push((w.Key,true));foreach(var z in edges[w.Key])todo.Push((z,false));}
        if(cycle)warnings.Add("有循环，确认流程可以退出。");
        var missing=p.Steps.Where(s=>!seen.Contains(Key(s))&&!seen.Contains(Ref(s))).Select(s=>s.Title).ToArray();
        if(missing.Length>0)warnings.Add($"入口走不到 {missing.Length} 步：{string.Join("、",missing.Take(5))}");
        return result;
    }
    public static async Task ExportAsync(Project p,BuildResult plan,Stream destination)
    {
        if(plan.Issues.Count>0)throw new InvalidDataException(plan.Issues[0]);
        using var zip=new ZipArchive(destination,ZipArchiveMode.Create,true);
        await using(var stream=zip.CreateEntry($"pipeline/{p.Entry.Trim()}.json").Open())
            await JsonSerializer.SerializeAsync(stream,plan.Nodes,Project.Json);
        foreach(var (name,s) in plan.Templates){
            var data=ImageCodec.Template(s,p);
            await using var stream=zip.CreateEntry("image/"+name,CompressionLevel.NoCompression).Open();
            await stream.WriteAsync(data);
        }
    }
}
