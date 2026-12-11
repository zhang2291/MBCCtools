using System.Text.Json;
using System.Text;

namespace MBCCtools.Recorder;
internal sealed class WorkbenchSession(ProjectNavigation project)
{
    private sealed record Source(byte[] Original,ExistingPipeline Document);
    internal sealed record Change(string File,string Node,string Field,string Before,string After);
    internal sealed record RouteRow(string Raw,string Label,string? Target);
    internal sealed record UndoState(string File,string Node,ExistingPipeline.Field Field,string? Previous);
    private static readonly JsonDocumentOptions JsonOptions=new(){AllowTrailingCommas=true,CommentHandling=JsonCommentHandling.Skip};
    private readonly Dictionary<string,Source> sources=new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string File,string Node,string Field),(ExistingPipeline.Field Field,string Value)> draft=new();
    private readonly Stack<UndoState> undo=new();
    internal ProjectNavigation Project=>project;
    internal int DirtyCount=>draft.Keys.Select(k=>(k.File,k.Node)).Distinct().Count();
    internal bool Dirty(ProjectHit hit)=>draft.Keys.Any(h=>h.File==hit.File&&h.Node==hit.Name);
    internal bool CanUndo=>undo.Count>0;
    private Source Open(string path)
    {
        if(sources.TryGetValue(path,out var result))return result;
        var info=new FileInfo(path);
        if(info.Length>ExistingPipeline.MaxBytes)throw new InvalidDataException("文件超过 16 MiB。");
        var bytes=File.ReadAllBytes(path);
        result=new(bytes,new ExistingPipeline(bytes));sources.Add(path,result);return result;
    }
    internal ExistingPipeline Document(ProjectHit hit)=>Open(hit.File).Document;
    internal ExistingPipeline.Field[] Fields(ProjectHit hit)=>Document(hit).Fields(hit.Name);
    internal string NodeJson(ProjectHit hit)=>Document(hit).GetNodeJson(hit.Name);
    internal string Value(ProjectHit hit,ExistingPipeline.Field field)=>draft.TryGetValue((hit.File,hit.Name,field.Name),out var d)?d.Value:Document(hit).GetValue(hit.Name,field).Value;
    internal string RouteValue(ProjectHit hit,string route)=>Value(hit,Fields(hit).Single(f=>f.Name==route));
    internal static RouteRow[] ReadRoutes(string text)
    {
        using var d=JsonDocument.Parse(text,JsonOptions);
        var values=d.RootElement.ValueKind==JsonValueKind.Array?d.RootElement.EnumerateArray().ToArray():[d.RootElement];
        return values.Select(v=>{
            var label=v.ValueKind==JsonValueKind.String?v.GetString()
                :v.ValueKind==JsonValueKind.Object&&v.TryGetProperty("name",out var x)&&x.ValueKind==JsonValueKind.String?x.GetString():null;
            var id=label is null?null:ExistingPipeline.ResolveLabel(label);
            return new RouteRow(v.GetRawText(),label??"特殊引用",string.IsNullOrEmpty(id)?null:id);
        }).ToArray();
    }
    internal void SetRoute(ProjectHit hit,string route,IEnumerable<string> entries)=>Set(hit,Fields(hit).Single(f=>f.Name==route),"["+string.Join(", ",entries)+"]");
    internal void Set(ProjectHit hit,ExistingPipeline.Field field,string value)
    {
        var s=Open(hit.File);value=value.Trim();
        var key=(hit.File,hit.Name,field.Name);
        var before=s.Document.GetValue(hit.Name,field).Value;
        if(Value(hit,field).Trim()==value)return;
        // Validate on its own source, without touching the baseline. The final transaction validates again.
        var candidate=new ExistingPipeline(s.Original);
        candidate.SetValue(hit.Name,field,value);
        undo.Push(new(hit.File,hit.Name,field,draft.TryGetValue(key,out var old)?old.Value:null));
        if(before.Trim()==value)draft.Remove(key);else draft[key]=(field,value);
    }
    internal void Undo()
    {
        if(!undo.TryPop(out var last))return;
        var key=(last.File,last.Node,last.Field.Name);
        if(last.Previous is null)draft.Remove(key);
        else draft[key]=(last.Field,last.Previous);
    }
    internal Change[] Changes()=>draft.Select(p=>new Change(p.Key.File,p.Key.Node,p.Key.Field,
        Open(p.Key.File).Document.GetValue(p.Key.Node,p.Value.Field).Value,p.Value.Value)).ToArray();
    internal ProjectWriteback Plan()
    {
        if(draft.Count==0)throw new InvalidDataException("没有可写回的修改。");
        return ProjectWriteback.Combine(project.Root,draft.GroupBy(x=>x.Key.File,StringComparer.OrdinalIgnoreCase).Select(g=>{
            var original=Open(g.Key).Original;
            var edited=new ExistingPipeline(original);
            foreach(var (k,v) in g)edited.SetValue(k.Node,v.Field,v.Value);
            return ProjectWriteback.Existing(project.Root,g.Key,original,edited.Content.ToArray());
        }));
    }
    internal void ResetAfterWrite(){draft.Clear();sources.Clear();undo.Clear();}
    internal ProjectHit? Resolve(string id,ProjectHit current,ProjectTask? task)
    {
        var candidates=project.MatchesExact(id);
        if(task is not null&&task.Bundles.Length>0)candidates=candidates.Where(c=>c.Bundles.Intersect(task.Bundles,StringComparer.Ordinal).Any()).ToArray();
        return candidates.Length==1?candidates[0]:null;
    }
    internal sealed record Summary(string Recognition,string Details,string Action,string ActionDetail);
    internal string DraftNodeJson(ProjectHit hit)
    {
        var draftForNode=draft.Where(p=>p.Key.File==hit.File&&p.Key.Node==hit.Name).ToArray();
        if(draftForNode.Length==0)return NodeJson(hit);
        var document=new ExistingPipeline(Open(hit.File).Original);
        foreach(var (key,edit) in draftForNode)document.SetValue(key.Node,edit.Field,edit.Value);
        return document.GetNodeJson(hit.Name);
    }
    internal string EffectiveSummary(ProjectHit hit){var s=Details(hit);return s.Recognition+" · "+s.Details+" / "+s.Action+" "+s.ActionDetail;}
    internal Summary Details(ProjectHit hit)
    {
        using var j=JsonDocument.Parse(DraftNodeJson(hit),JsonOptions);
        var node=j.RootElement;
        static string StringValue(JsonElement x)=>x.ValueKind switch{
            JsonValueKind.String=>x.GetString()??"",
            JsonValueKind.Array=>string.Join(" / ",x.EnumerateArray().Where(v=>v.ValueKind==JsonValueKind.String).Select(v=>v.GetString()).Take(3)),
            _=>""
        };
        static (string type,JsonElement param) Shape(JsonElement n,string key,string def){
            if(!n.TryGetProperty(key,out var v))return(def,n);
            if(v.ValueKind==JsonValueKind.String)return(v.GetString()??def,n);
            if(v.ValueKind==JsonValueKind.Object){
                var t=v.TryGetProperty("type",out var type)?StringValue(type):def;
                return(t,v.TryGetProperty("param",out var ptr)&&ptr.ValueKind==JsonValueKind.Object?ptr:v);
            }
            return(def,n);
        }
        var r=Shape(node,"recognition","DirectHit");
        var a=Shape(node,"action","DoNothing");
        var details=r.type switch{
            "OCR"=>"expected","TemplateMatch" or "FeatureMatch"=>"template","Custom"=>"custom_recognition",_=>""
        };
        var val=details.Length>0&&r.param.TryGetProperty(details,out var p)?StringValue(p):"";
        foreach(var f in Fields(hit))
            if((f.Name is "expected" or "template")&&draft.ContainsKey((hit.File,hit.Name,f.Name))){
                using var read=JsonDocument.Parse(Value(hit,f),JsonOptions);val=StringValue(read.RootElement);
            }
        var action=a.type=="Custom"&&a.param.TryGetProperty("custom_action",out var custom)?StringValue(custom):"";
        return new(r.type,val,a.type,action);
    }
    internal int References(string name,ProjectHit current)=>Document(current).IndexNodes()
        .SelectMany(n=>n.Edges).Count(e=>ExistingPipeline.ResolveLabel(e.To)==name)+project.Incoming(name,current.File).Length;
}