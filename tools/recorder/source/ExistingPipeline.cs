using System.Text;
using System.Text.Json;

namespace MBCCtools.Recorder;

/// Byte-range edits of task fields. No normalization of untouched JSON/JSONC.
public sealed class ExistingPipeline
{
    public const int MaxBytes=16*1024*1024;
    public sealed record Field(string Name,string Label,string Hint,string[] Path,string DefaultValue)
    { public override string ToString()=>Label; }
    public sealed record Edge(string From,string To,string Route);
    private sealed record Span(int Start,int End,Dictionary<string,Span>? Properties,HashSet<string>? Repeated);
    private byte[] data;
    private Span root;
    private int bom;
    private static readonly JsonDocumentOptions Options=new(){CommentHandling=JsonCommentHandling.Skip,AllowTrailingCommas=true,MaxDepth=80};
    public ExistingPipeline(byte[] bytes)
    {
        data=bytes.ToArray();
        root=Parse(data,out bom);
        if(root.Properties!.ContainsKey("interface_version")&&root.Properties.ContainsKey("task"))
            throw new InvalidDataException("这是 interface.json。请选择 resource/base/pipeline 里的任务文件。");
    }
    public ReadOnlyMemory<byte> Content=>data;
    public string[] NodeNames=>root.Properties!.Where(x=>!x.Key.StartsWith('$')&&x.Value.Properties is not null).Select(x=>x.Key).ToArray();
    private static Span Parse(byte[] bytes,out int offset)
    {
        if(bytes.Length==0||bytes.Length>MaxBytes)throw new InvalidDataException("Pipeline 文件为空或超过 16 MiB。");
        offset=bytes.AsSpan().StartsWith(new byte[]{239,187,191})?3:0;
        var reader=new Utf8JsonReader(bytes.AsSpan(offset),new JsonReaderOptions{CommentHandling=JsonCommentHandling.Skip,AllowTrailingCommas=true,MaxDepth=80});
        if(!reader.Read()||reader.TokenType!=JsonTokenType.StartObject)throw new InvalidDataException("请选择 Pipeline JSON，根节点必须是对象。");
        var result=Read(ref reader,offset);
        if(reader.Read())throw new InvalidDataException("Pipeline 文件后面还有其他 JSON 内容。");
        return result;
    }
    private static Span Read(ref Utf8JsonReader reader,int bom)
    {
        int start=bom+(int)reader.TokenStartIndex;
        if(reader.TokenType!=JsonTokenType.StartObject){
            reader.Skip();
            return new(start,bom+(int)reader.BytesConsumed,null,null);
        }
        var props=new Dictionary<string,Span>(StringComparer.Ordinal);
        var repeats=new HashSet<string>(StringComparer.Ordinal);
        while(reader.Read()&&reader.TokenType!=JsonTokenType.EndObject){
            if(reader.TokenType!=JsonTokenType.PropertyName)throw new InvalidDataException("对象属性格式不正确。");
            var key=reader.GetString()!;
            if(!reader.Read())throw new InvalidDataException("属性值缺失。");
            var value=Read(ref reader,bom);
            if(!props.TryAdd(key,value))repeats.Add(key);
        }
        if(reader.TokenType!=JsonTokenType.EndObject)throw new InvalidDataException("对象缺少右大括号。");
        return new(start,bom+(int)reader.BytesConsumed,props,repeats);
    }
    private Span? Child(Span node,string name)
    {
        if(node.Repeated?.Contains(name)==true)throw new InvalidDataException($"「{name}」在同一对象里重复，无法确定要改哪一个。");
        return node.Properties?.GetValueOrDefault(name);
    }
    private Span Node(string name)=>Child(root,name) is {Properties:not null} n?n:throw new InvalidDataException("节点不存在或不是对象。");
    private string Raw(Span n)=>Encoding.UTF8.GetString(data,n.Start,n.End-n.Start);
    private string? Kind(Span node,string part)
    {
        var src=Child(node,part);
        if(src is null)return null;
        var field=src.Properties is null?src:Child(src,"type");
        if(field is null)return null;
        using var d=JsonDocument.Parse(Raw(field),Options);
        return d.RootElement.ValueKind==JsonValueKind.String?d.RootElement.GetString():null;
    }
    public Field[] Fields(string name)
    {
        var n=Node(name);
        var fields=new List<Field>{
            new("next","下一步","按顺序检查。例如先找领取，再找返回；靠前者优先。",["next"],"[]"),
            new("on_error","异常处理","等不到下一步或本节点动作失败时检查此列表。空数组表示不设异常处理。",["on_error"],"[]"),
            new("timeout","等下一组识别的时间","毫秒整数，属于当前节点等待 next 的时间。",["timeout"],"20000"),
            new("post_delay","动作后等待","毫秒整数。",["post_delay"],"0"),
        };
        var rec=Kind(n,"recognition");
        bool v2Rec=Child(n,"recognition")?.Properties is not null;
        bool v2Act=Child(n,"action")?.Properties is not null;
        void Rec(string key,string label,string hint,string def)=>fields.Add(new(key,label,hint,v2Rec?["recognition","param",key]:[key],def));
        if(rec is "OCR" or "TemplateMatch"){
            Rec("roi","识别范围 ROI","[x, y, 宽, 高]；也可保留字符串引用。","[0, 0, 0, 0]");
            if(rec=="OCR")Rec("expected","OCR 匹配文字","输入一个 JSON 字符串或字符串数组；保留 Maa 的正则规则。",JsonSerializer.Serialize("领取"));
            else{Rec("template","引用的模板路径","相对于 image 目录；这里只改引用，不复制模板。",JsonSerializer.Serialize("按钮.png"));
                Rec("threshold","图片匹配阈值","0 到 1 的小数；多个模板也可用数组。","0.8");}
        }
        if(Kind(n,"action")=="Click"||Child(n,"target") is not null)
            fields.Add(new("target","点击点或范围","[x, y] / [x, y, 宽, 高]、引用字符串，或 true（识别到的位置）。",v2Act?["action","param","target"]:["target"],"true"));
        return fields.ToArray();
    }

    public void ReplaceFile(string json)
    {
        var content=Encoding.UTF8.GetBytes(json);
        if(bom>0)content=data.AsSpan(0,bom).ToArray().Concat(content).ToArray();
        var candidate=new ExistingPipeline(content);
        if(candidate.NodeNames.Length==0)throw new InvalidDataException("Pipeline 至少需要一个节点。");
        data=candidate.data;root=candidate.root;bom=candidate.bom;
    }
    public string GetNodeJson(string node)=>Raw(Node(node));
    public void ReplaceNode(string node,string json)
    {
        var old=Node(node);
        using var validation=JsonDocument.Parse(json,Options);
        if(validation.RootElement.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("节点必须是 JSON 对象。");
        Apply(old.Start,old.End,Encoding.UTF8.GetBytes(json.Trim()));
    }
    public void InsertNode(string name,string json)
    {
        if(string.IsNullOrWhiteSpace(name)||name.Length>128||name[0] is '$' or '['||name.Any(char.IsControl)||root.Properties!.ContainsKey(name))
            throw new InvalidDataException("节点名为空、不合法或已存在。");
        using var validation=JsonDocument.Parse(json,Options);
        if(validation.RootElement.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("节点必须是 JSON 对象。");
        Insert(root,name,Encoding.UTF8.GetBytes(json.Trim()));
    }
    public void InsertBeforeCandidate(string node,string route,int order,string name,string json)
    {
        if(route is not ("next" or "on_error"))throw new InvalidDataException("不支持该连接类型。");
        var f=Fields(node).Single(x=>x.Name==route);
        var current=GetValue(node,f);
        using var routes=JsonDocument.Parse(current.Value,Options);
        var list=routes.RootElement.ValueKind==JsonValueKind.Array?routes.RootElement.EnumerateArray().ToArray():[routes.RootElement];
        if(order<0||order>=list.Length||list[order].ValueKind!=JsonValueKind.String)
            throw new InvalidDataException("请选择普通目标；特殊跳转请手动编辑。");
        var target=list[order].GetString()??"";
        if(target.Length==0||target.StartsWith('['))throw new InvalidDataException("带标记的跳转不会自动插步。");
        using var inserted=JsonDocument.Parse(json,Options);
        if(inserted.RootElement.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("新节点必须是 JSON 对象。");
        var copy=new ExistingPipeline(data);
        copy.InsertNode(name,json);
        var next=copy.Fields(name).Single(x=>x.Name=="next");
        if(copy.GetValue(name,next).Exists)throw new InvalidDataException("自动接线的新节点不能预设下一步。");
        copy.SetValue(name,next,JsonSerializer.Serialize(new[]{target},Project.Json));
        var routeJson="["+string.Join(", ",list.Select((v,i)=>i==order?JsonSerializer.Serialize(name,Project.Json):v.GetRawText()))+"]";
        copy.SetValue(node,f,routeJson);
        data=copy.data;root=copy.root;bom=copy.bom;
    }
    public (string Value,bool Exists) GetValue(string node,Field f)
    {
        Span? s=Node(node);
        foreach(var p in f.Path){if(s is null)return(f.DefaultValue,false);s=Child(s,p);}
        return s is null?(f.DefaultValue,false):(Raw(s),true);
    }
    public void SetValue(string node,Field f,string value)
    {
        if(!Fields(node).Any(x=>x.Name==f.Name&&x.Path.SequenceEqual(f.Path)))throw new InvalidDataException("该字段不适用于当前节点。");
        var replacement=Encoding.UTF8.GetBytes(value.Trim());
        using(var d=JsonDocument.Parse(replacement,Options))Validate(f.Name,d.RootElement);
        var path=f.Path;var parent=Node(node);
        for(int i=0;i<path.Length-1;i++){
            var nested=Child(parent,path[i]);
            if(nested is null&&i==path.Length-2){
                string wrapped="{ "+JsonSerializer.Serialize(path[^1])+": "+ value.Trim()+" }";
                Insert(parent,path[i],Encoding.UTF8.GetBytes(wrapped));return;
            }
            if(nested?.Properties is null)throw new InvalidDataException("原字段不是对象，未对该节点做任何修改。");
            parent=nested;
        }
        var old=Child(parent,path[^1]);
        if(old is null)Insert(parent,path[^1],replacement);else Apply(old.Start,old.End,replacement);
    }
    private void Insert(Span parent,string key,byte[] value)
    {
        // Prefix the new property. Do not touch any other existing token, comma, or comment.
        var nl=data.AsSpan().IndexOf("\r\n"u8)>=0?"\r\n":"\n";
        int line=parent.Start;while(line>bom&&data[line-1]!=10&&data[line-1]!=13)line--;
        int spaces=0;while(line+spaces<parent.Start&&data[line+spaces]==32)spaces++;
        string addition=nl+new string(' ',Math.Min(80,spaces+4))+JsonSerializer.Serialize(key,Project.Json)+": "
            +Encoding.UTF8.GetString(value)+(parent.Properties!.Count==0?"":",")+nl;
        Apply(parent.Start+1,parent.Start+1,Encoding.UTF8.GetBytes(addition));
    }
    private void Apply(int start,int end,byte[] replacement)
    {
        byte[] output=new byte[checked(data.Length-end+start+replacement.Length)];
        data.AsSpan(0,start).CopyTo(output);
        replacement.CopyTo(output,start);
        data.AsSpan(end).CopyTo(output.AsSpan(start+replacement.Length));
        var parsed=Parse(output,out var offset);
        data=output;root=parsed;bom=offset;
    }
    private static void Validate(string key,JsonElement value)
    {
        bool Int(JsonElement x)=>x.ValueKind==JsonValueKind.Number&&x.TryGetInt32(out _);
        bool Ranges(JsonElement x,int n)=>x.ValueKind==JsonValueKind.Array&&x.GetArrayLength()==n&&x.EnumerateArray().All(Int);
        bool Score(JsonElement x)=>x.ValueKind==JsonValueKind.Number&&x.TryGetDouble(out var d)&&d>=0&&d<=1;
        bool Ref(JsonElement x)=>x.ValueKind is JsonValueKind.String or JsonValueKind.Object;
        bool All(Func<JsonElement,bool> test)=>value.ValueKind==JsonValueKind.Array&&value.EnumerateArray().All(test);
        bool valid=key switch{
            "next" or "on_error"=>Ref(value)||All(Ref),
            "timeout"=>Int(value)&&value.GetInt32()>=-1,
            "post_delay"=>Int(value)&&value.GetInt32()>=0,
            "roi"=>value.ValueKind==JsonValueKind.String||Ranges(value,4),
            "target"=>value.ValueKind is JsonValueKind.True or JsonValueKind.String||Ranges(value,2)||Ranges(value,4),
            "expected" or "template"=>value.ValueKind==JsonValueKind.String||All(x=>x.ValueKind==JsonValueKind.String),
            "threshold"=>Score(value)||All(Score),
            _=>false
        };
        if(!valid)throw new InvalidDataException("值的类型不符合该字段；请看上方示例。");
    }
    public (string Name,string Search,Edge[] Edges)[] IndexNodes()
    {
        static string? Ref(JsonElement item)=>item.ValueKind==JsonValueKind.String?item.GetString()
            :item.ValueKind==JsonValueKind.Object&&item.TryGetProperty("name",out var n)&&n.ValueKind==JsonValueKind.String?n.GetString():null;
        return NodeNames.Select(name=>{
            var n=root.Properties![name];
            var keys=new List<string>();
            foreach(var key in new[]{"expected","template"}){
                var field=(n.Properties!.GetValueOrDefault("recognition")?.Properties?.GetValueOrDefault("param")?.Properties?.GetValueOrDefault(key)
                    ??n.Properties!.GetValueOrDefault(key));
                if(field is not null){
                    using var lex=JsonDocument.Parse(Raw(field),Options);
                    var v=lex.RootElement;
                    if(v.ValueKind==JsonValueKind.String)keys.Add(v.GetString()??"");
                    else if(v.ValueKind==JsonValueKind.Array)
                        keys.AddRange(v.EnumerateArray().Where(x=>x.ValueKind==JsonValueKind.String).Select(x=>x.GetString()??""));
                }
            }
            var refs=new List<Edge>();
            foreach(var route in new[]{"next","on_error"}){
                if(n.Properties!.GetValueOrDefault(route) is not {} raw)continue;
                using var d=JsonDocument.Parse(Raw(raw),Options);
                var a=d.RootElement.ValueKind==JsonValueKind.Array?d.RootElement.EnumerateArray().ToArray():[d.RootElement];
                foreach(var i in a)if(Ref(i) is {Length:>0} to)refs.Add(new(name,to,route));
            }
            return(name,string.Join(" ",keys),refs.ToArray());
        }).ToArray();
    }
    public static string ResolveLabel(string s)
    {
        while(s.StartsWith('[')&&s.IndexOf(']') is >0 and var q){
            if(s.AsSpan(1,q-1).Equals("Anchor".AsSpan(),StringComparison.OrdinalIgnoreCase))return "";
            s=s[(q+1)..];
        }
        return s;
    }
    public string RouteOverview(string focus)
    {
        _=Node(focus);
        var links=new List<Edge>();
        foreach(var name in NodeNames)
        {
            var node=root.Properties![name];
            foreach(string route in new[]{"next","on_error"}){
                if(node.Properties?.GetValueOrDefault(route) is not {} raw)continue;
                using var d=JsonDocument.Parse(Raw(raw),Options);
                var a=d.RootElement.ValueKind==JsonValueKind.Array?d.RootElement.EnumerateArray().ToArray():[d.RootElement];
                foreach(var item in a){
                    string? to=item.ValueKind==JsonValueKind.String?item.GetString()
                        :item.ValueKind==JsonValueKind.Object&&item.TryGetProperty("name",out var n)&&n.ValueKind==JsonValueKind.String?n.GetString():null;
                    if(!string.IsNullOrWhiteSpace(to))links.Add(new(name,to,route));
                }
            }
        }
        string Target(string s)=>ResolveLabel(s);
        var available=NodeNames.ToHashSet(StringComparer.Ordinal);
        string Describe(Edge x)=>available.Contains(Target(x.To))?x.To:x.To+"（不在当前文件）";
        static string Join(IEnumerable<string> a){var parts=a.Take(11).ToArray();return parts.Length==0?"无":string.Join(" → ",parts.Take(10))+(parts.Length>10?" → …":"");}
        return "从哪来： "+Join(links.Where(x=>Target(x.To)==focus).Select(x=>x.From+(x.Route=="on_error"?"（失败）":"")))
            +"\n下一步（检查顺序）： "+Join(links.Where(x=>x.From==focus&&x.Route=="next").Select(Describe))
            +"\n异常处理（检查顺序）： "+Join(links.Where(x=>x.From==focus&&x.Route=="on_error").Select(Describe));
    }
}
