using System.Text.Json;

namespace MBCCtools.Recorder;
internal sealed record ProjectTask(string Name,string Entry,string[] Bundles)
{
    public override string ToString()=>$"{Name}（{Entry}）";
}
internal sealed record ProjectHit(string Name,string File,string RelativeFile,string Search,string[] Bundles,ExistingPipeline.Edge[] Edges)
{
    public override string ToString()=>$"{Name}  ·  {RelativeFile}";
}
internal sealed record RouteHit(ProjectHit Hit,string Trail,bool Ambiguous,int Score)
{
    public override string ToString()=>$"{Hit.Name}  ·  {Hit.RelativeFile}"+(Ambiguous?"（同名）":"");
}

internal sealed class ProjectNavigation
{
    private readonly ProjectHit[] nodes;
    private readonly Dictionary<string,ProjectHit[]> byName;
    public string Root {get;}
    public ProjectTask[] Tasks {get;}
    public int FileCount {get;}
    public int SkippedCount {get;}
    private ProjectNavigation(string root,ProjectTask[] tasks,ProjectHit[] hits,int files,int skipped)
    {
        Root=root;Tasks=tasks;nodes=hits;FileCount=files;SkippedCount=skipped;
        byName=hits.GroupBy(n=>n.Name,StringComparer.Ordinal).ToDictionary(g=>g.Key,g=>g.ToArray(),StringComparer.Ordinal);
    }

    public static bool LooksLikeRoot(string dir)=>File.Exists(Path.Combine(dir,"interface.json"))&&Directory.Exists(Path.Combine(dir,"resource"));
    public static string? Nearby(string start)
    {
        var matches=new HashSet<string>(OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal);
        var d=new DirectoryInfo(start);
        for(var i=0;i<=4&&d is not null;i++,d=d.Parent){
            if(LooksLikeRoot(d.FullName))return d.FullName;
            // Do not search a drive or the home directory. Only inspect the nearby named work folder.
            if(!d.Name.Equals("a-maa-dev",StringComparison.OrdinalIgnoreCase))continue;
            try{
                foreach(var folder in d.EnumerateDirectories("MBCCtools*",new EnumerationOptions{AttributesToSkip=FileAttributes.ReparsePoint,IgnoreInaccessible=true}).Take(20))
                    if(LooksLikeRoot(folder.FullName))matches.Add(folder.FullName);
            }catch(IOException){}catch(UnauthorizedAccessException){}
        }
        return matches.Count==1?matches.Single():null;
    }
    public static ProjectNavigation Load(string path)
    {
        string root=Path.GetFullPath(path);
        if(!LooksLikeRoot(root))throw new InvalidDataException("请选择 MBCCtools 项目根目录，也就是同时含 interface.json 和 resource 的文件夹。");
        var fp=Path.Combine(root,"interface.json");
        if(new FileInfo(fp).Length>4*1024*1024)throw new InvalidDataException("interface.json 过大。");
        var input=File.ReadAllBytes(fp);
        var bytes=input.AsMemory(input.AsSpan().StartsWith(new byte[]{239,187,191})?3:0);
        using var doc=JsonDocument.Parse(bytes,new JsonDocumentOptions{CommentHandling=JsonCommentHandling.Skip,AllowTrailingCommas=true});
        var top=doc.RootElement;
        static string Str(JsonElement o,string key)=>o.ValueKind==JsonValueKind.Object&&o.TryGetProperty(key,out var p)&&p.ValueKind==JsonValueKind.String?p.GetString()??"":"";
        static string[] GetStrings(JsonElement o,string key)=>o.ValueKind==JsonValueKind.Object&&o.TryGetProperty(key,out var v)?v.ValueKind==JsonValueKind.Array
            ?v.EnumerateArray().Where(i=>i.ValueKind==JsonValueKind.String).Select(i=>i.GetString()!).ToArray()
            :v.ValueKind==JsonValueKind.String?[v.GetString()!]:[]:[];
        static IEnumerable<JsonElement> Arr(JsonElement o,string key)=>o.TryGetProperty(key,out var p)&&p.ValueKind==JsonValueKind.Array?p.EnumerateArray().ToArray():[];
        var tasks=Arr(top,"task").Select(x=>new ProjectTask(Str(x,"name"),Str(x,"entry"),GetStrings(x,"resource")))
            .Where(x=>!string.IsNullOrWhiteSpace(x.Entry)).ToArray();
        var files=new Dictionary<string,HashSet<string>>(OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal);
        var options=new EnumerationOptions{RecurseSubdirectories=true,IgnoreInaccessible=true,AttributesToSkip=FileAttributes.ReparsePoint,MaxRecursionDepth=12};
        bool Within(string d){
            var rel=Path.GetRelativePath(root,d);
            if(Path.IsPathRooted(rel)||rel==".."||rel.StartsWith(".."+Path.DirectorySeparatorChar))return false;
            var cursor=root;
            foreach(var part in rel.Split(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar)){
                cursor=Path.Combine(cursor,part);
                if(Directory.Exists(cursor)&&(File.GetAttributes(cursor)&FileAttributes.ReparsePoint)!=0)return false;
            }
            return true;
        }
        int skipped=0;
        void Walk(string bundle,string relative){
            var directory=Path.GetFullPath(Path.Combine(root,relative,"pipeline"));
            if(!Within(directory)||!Directory.Exists(directory))return;
            foreach(var file in Directory.EnumerateFiles(directory,"*",options)){
                if(files.Count>=1600){skipped++;break;}
                var extension=Path.GetExtension(file);
                if(!(extension.Equals(".json",StringComparison.OrdinalIgnoreCase)||extension.Equals(".jsonc",StringComparison.OrdinalIgnoreCase))||Path.GetFileName(file).StartsWith('.'))continue;
                if(!files.TryGetValue(file,out var names))files[file]=names=new(StringComparer.Ordinal);
                names.Add(bundle);
            }
        }
        foreach(var bundle in Arr(top,"resource"))foreach(var d in GetStrings(bundle,"path")){
            try{Walk(Str(bundle,"name"),d);}
            catch(Exception e) when(e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException){skipped++;}
        }
        if(files.Count==0)Walk("官服",Path.Combine("resource","base"));
        var hits=new List<ProjectHit>();long consumed=0;
        foreach(var (file,bundles) in files){
            try{
                long length=new FileInfo(file).Length;
                if(length>ExistingPipeline.MaxBytes||length+consumed>80L*1024*1024){skipped++;continue;}
                consumed+=length;
                var pipeline=new ExistingPipeline(File.ReadAllBytes(file));
                foreach(var n in pipeline.IndexNodes()){
                    if(hits.Count>=20000){skipped++;break;}
                    hits.Add(new(n.Name,file,Path.GetRelativePath(root,file),n.Search,bundles.ToArray(),n.Edges));
                }
            }catch(Exception e) when(e is IOException or JsonException or InvalidDataException or UnauthorizedAccessException){skipped++;}
            if(hits.Count>=20000)break;
        }
        if(hits.Count==0)throw new InvalidDataException("没有从项目资源目录读到 Pipeline 节点。");
        return new(root,tasks,hits.ToArray(),files.Count,skipped);
    }

    internal ProjectHit[] RecoveryDestinations(ProjectTask task)=>nodes.Where(n=>
        (task.Bundles.Length==0||n.Bundles.Any(b=>task.Bundles.Contains(b,StringComparer.Ordinal)))
        &&byName[n.Name].Length==1).OrderBy(n=>n.Name,StringComparer.OrdinalIgnoreCase).ToArray();
    internal string[] PathsFor(string name)=>byName.GetValueOrDefault(name,[]).Select(n=>n.File).Distinct().ToArray();
    internal (string,string,string)[] Incoming(string name,string file)=>nodes.Where(n=>n.File!=file)
      .SelectMany(n=>n.Edges.Where(e=>ExistingPipeline.ResolveLabel(e.To)==name).Select(e=>(n.Name,e.Route,n.File))).ToArray();
    internal ProjectHit[] MatchesExact(string name)=>byName.GetValueOrDefault(name,[]);
    internal bool HasNode(string name)=>byName.ContainsKey(name);
    public RouteHit[] Find(ProjectTask? task,string query)
    {
        var filters=query.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries);
        bool InScope(ProjectHit n)=>task is null||task.Bundles.Length==0||n.Bundles.Any(b=>task.Bundles.Contains(b,StringComparer.Ordinal));
        ProjectHit[] Resolve(string name)=>byName.GetValueOrDefault(name,[]).Where(InScope).ToArray();
        var reached=new Dictionary<ProjectHit,(ProjectHit? Previous,string Link,int Depth,bool Ambiguous)>();
        if(task is not null){
            var q=new Queue<ProjectHit>();
            var initial=Resolve(task.Entry);
            foreach(var n in initial){reached.TryAdd(n,(null,"",0,initial.Length>1));q.Enqueue(n);}
            while(q.TryDequeue(out var n)){
                var status=reached[n];
                if(status.Depth>=65)continue;
                foreach(var e in n.Edges){
                    string target=ExistingPipeline.ResolveLabel(e.To);
                    if(target.Length==0)continue; // dynamic anchors aren't statically resolvable
                    var matches=Resolve(target);
                    var label=e.Route=="on_error"?" —失败→ ":e.To.StartsWith('[')?" —带标记→ ":" → ";
                    foreach(var x in matches)
                        if(reached.TryAdd(x,(n,label,status.Depth+1,status.Ambiguous||matches.Length>1)))q.Enqueue(x);
                }
            }
        }
        string Trail(ProjectHit n)
        {
            if(task is null)return "未选任务入口；选择一个任务可以看完整的步骤连接。";
            if(!reached.ContainsKey(n))return "未从该任务的静态配置找到；可能是其他任务、锚点或运行时改线。";
            var list=new List<string>();
            ProjectHit? at=n;
            while(at is not null){
                var r=reached[at];
                list.Add(r.Link+at.Name);
                at=r.Previous;
            }
            list.Reverse();return string.Concat(list);
        }
        return nodes.Where(n=>InScope(n)
                &&(filters.Length>0?filters.All(f=>n.Name.Contains(f,StringComparison.OrdinalIgnoreCase)||n.Search.Contains(f,StringComparison.OrdinalIgnoreCase)):task is null||reached.ContainsKey(n)))
            .Select(n=>{
                var r=reached.GetValueOrDefault(n);
                return (Node:n, Ambiguous:Resolve(n.Name).Length>1||r.Ambiguous,
                    Score:(n.Name.Equals(query,StringComparison.OrdinalIgnoreCase)?0:n.Name.Contains(query,StringComparison.OrdinalIgnoreCase)?1:2)
                    +(task is not null&&!reached.ContainsKey(n)?10:0));
            })
            .OrderBy(x=>x.Score).ThenBy(x=>reached.TryGetValue(x.Node,out var r)?r.Depth:int.MaxValue).Take(250)
            .Select(x=>new RouteHit(x.Node,Trail(x.Node),x.Ambiguous,x.Score)).ToArray();
    }
}
