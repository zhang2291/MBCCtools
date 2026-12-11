using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MBCCtools.Recorder;

internal sealed class ProjectWriteback
{
    internal sealed record Edit(string Relative,byte[]? Before,byte[] After);
    internal string Root {get;}
    internal IReadOnlyList<Edit> Edits {get;}
    private static readonly JsonDocumentOptions Docs=new(){AllowTrailingCommas=true,CommentHandling=JsonCommentHandling.Skip};
    private static readonly JsonReaderOptions Reader=new(){AllowTrailingCommas=true,CommentHandling=JsonCommentHandling.Skip};
    private static readonly StringComparison PathComparison=OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal;
    private ProjectWriteback(string root,IReadOnlyList<Edit> edits){Root=Path.GetFullPath(root);Edits=edits;}
    private static int Bom(byte[] bytes)=>bytes.AsSpan().StartsWith(new byte[]{239,187,191})?3:0;
    private static JsonDocument Parse(byte[] bytes)=>JsonDocument.Parse(bytes.AsMemory(Bom(bytes)),Docs);
    private static string Str(JsonElement e,string k)=>e.TryGetProperty(k,out var v)&&v.ValueKind==JsonValueKind.String?v.GetString()??"":"";
    private static string CheckedPath(string root,string relative)
    {
        if(relative.Length==0||Path.IsPathRooted(relative)||relative.Contains(':')||
           relative.Split('/','\\').Any(x=>x is "." or ".." or ""||x.EndsWith('.')||x.EndsWith(' ')))
            throw new InvalidDataException("项目路径无效。");
        var fullRoot=Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var full=Path.GetFullPath(Path.Combine(fullRoot,relative));
        if(!full.StartsWith(fullRoot+Path.DirectorySeparatorChar,PathComparison))throw new InvalidDataException("目标不在项目内。");
        for(string? cursor=full;cursor is not null;cursor=Path.GetDirectoryName(cursor)){
            if((File.Exists(cursor)||Directory.Exists(cursor))&&(File.GetAttributes(cursor)&FileAttributes.ReparsePoint)!=0)
                throw new InvalidDataException("目标经过符号链接或目录联接，未写入。");
            if(cursor.Equals(fullRoot,PathComparison))break;
        }
        return full;
    }
    internal static ProjectWriteback NewTask(string root,string displayName,Project project,BuildResult plan)
    {
        if(plan.Issues.Count>0)throw new InvalidDataException(plan.Issues[0]);
        var entry=project.Entry.Trim();
        if(!Regex.IsMatch(entry,@"^\p{L}[\p{L}\p{N}_]{0,63}$",RegexOptions.CultureInvariant))throw new InvalidDataException("入口名称不合法。");
        displayName=displayName.Trim();
        if(displayName.Length is <1 or >100||displayName.Any(char.IsControl))throw new InvalidDataException("填写 1–100 字的任务名称。");
        var path=CheckedPath(root,"interface.json");
        if(new FileInfo(path).Length>4*1024*1024)throw new InvalidDataException("interface.json 过大。");
        var before=File.ReadAllBytes(path);
        using var doc=Parse(before);
        var top=doc.RootElement;
        if(!Str(top,"name").Equals("MBCCtools",StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择 MBCCtools 项目或客户端资源目录。");
        var taskDefinitions=top.GetProperty("task");
        if(taskDefinitions.EnumerateArray().Any(x=>Str(x,"entry")==entry||Str(x,"name")==displayName))
            throw new InvalidDataException("已有同名任务或入口，请换个名字。");
        var bundles=top.GetProperty("resource").EnumerateArray().Where(x=>Str(x,"name")=="官服").ToArray();
        if(bundles.Length!=1||!bundles[0].GetProperty("path").EnumerateArray().Any(x=>x.GetString()?.Replace('\\','/').TrimStart('.')?.TrimStart('/')=="resource/base"))
            throw new InvalidDataException("没有找到「官服」的 resource/base；未猜测写入目录。");
        var index=ProjectNavigation.Load(root);
        if(index.SkippedCount!=0)throw new InvalidDataException("有资源未能索引，无法排除同名节点；仍可导出 ZIP。");
        var collisions=plan.Nodes.Keys.Where(n=>index.HasNode(n)).Take(3).ToArray();
        if(collisions.Length>0)throw new InvalidDataException("已有同名节点："+string.Join("、",collisions));
        var edits=new List<Edit>();
        void Add(string relative,byte[] data){
            var p=CheckedPath(root,relative);
            if(File.Exists(p)||Directory.Exists(p))throw new InvalidDataException("不覆盖已有资源："+relative);
            edits.Add(new(relative,null,data));
        }
        Add($"resource/base/pipeline/{entry}.json",JsonSerializer.SerializeToUtf8Bytes(plan.Nodes,Project.Json));
        foreach(var (name,step) in plan.Templates)Add("resource/base/image/"+name,ImageCodec.Template(step,project));
        var row=JsonSerializer.Serialize(new {name=displayName,entry,resource=new[]{"官服"},default_check=false},new JsonSerializerOptions{Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping});
        var after=InsertTask(before,row,taskDefinitions.GetArrayLength()>0);
        using var verified=Parse(after);
        if(verified.RootElement.GetProperty("task").GetArrayLength()!=taskDefinitions.GetArrayLength()+1)throw new InvalidDataException("未能核对任务列表。");
        edits.Add(new("interface.json",before,after)); // Register only after all dependent assets exist.
        return new(root,edits);
    }
    internal static byte[] InsertTask(byte[] input,string row,bool existing)
    {
        var off=Bom(input);
        var reader=new Utf8JsonReader(input.AsSpan(off),Reader);
        int at=-1;
        while(reader.Read()){
            if(reader.TokenType!=JsonTokenType.PropertyName||reader.CurrentDepth!=1||!reader.ValueTextEquals("task"))continue;
            if(at>=0||!reader.Read()||reader.TokenType!=JsonTokenType.StartArray)throw new InvalidDataException("任务列表不存在或重复。");
            at=checked((int)reader.BytesConsumed)+off;
        }
        if(at<0)throw new InvalidDataException("任务列表不存在。");
        var newline=input.AsSpan().IndexOf("\r\n"u8)>=0?"\r\n":"\n";
        var insert=Encoding.UTF8.GetBytes(newline+"    "+row+(existing?",":"")+newline);
        var result=new byte[input.Length+insert.Length];
        input.AsSpan(0,at).CopyTo(result);insert.CopyTo(result,at);input.AsSpan(at).CopyTo(result.AsSpan(at+insert.Length));
        return result;
    }
    internal static ProjectWriteback WithNewAssets(string root,List<Edit> assets,ProjectWriteback update)
    {
        foreach(var a in assets){
            var path=CheckedPath(root,a.Relative);
            if(a.Before is not null||File.Exists(path)||Directory.Exists(path))throw new InvalidDataException("不覆盖已有资源："+a.Relative);
        }
        return Combine(root,[new ProjectWriteback(root,assets),update]);
    }
    internal static ProjectWriteback Combine(string root,IEnumerable<ProjectWriteback> plans)
    {
        var edits=plans.SelectMany(p=>p.Edits).ToArray();
        if(edits.Length==0||edits.Select(e=>e.Relative).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=edits.Length)
            throw new InvalidDataException("写回计划为空或含重复文件。");
        return new(root,edits);
    }
    internal static ProjectWriteback Existing(string root,string source,byte[] before,byte[] after)
    {
        var rel=Path.GetRelativePath(root,source);
        var parts=rel.Split(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar);
        if(parts.Length<4||parts[0]!="resource"||!parts.Contains("pipeline",StringComparer.OrdinalIgnoreCase))throw new InvalidDataException("只允许写回项目中的 Pipeline。");
        _=CheckedPath(root,rel);_=new ExistingPipeline(after);
        if(before.AsSpan().SequenceEqual(after))throw new InvalidDataException("没有修改。");
        return new(root,[new(rel,before,after)]);
    }
    private static bool Matches(string path,byte[]? expected)
    {
        if(expected is null)return !File.Exists(path)&&!Directory.Exists(path);
        return File.Exists(path)&&new FileInfo(path).Length==expected.Length&&File.ReadAllBytes(path).AsSpan().SequenceEqual(expected);
    }
    private static void Atomic(string path,byte[] bytes,bool replace)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp=path+".workbench-"+Guid.NewGuid().ToString("N")+".tmp";
        try{using(var f=new FileStream(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None)){f.Write(bytes);f.Flush(true);}File.Move(tmp,path,replace);}
        finally{if(File.Exists(tmp))File.Delete(tmp);}
    }
    internal void Apply(string history)
    {
        var paths=Edits.Select(x=>CheckedPath(Root,x.Relative)).ToArray();
        for(var i=0;i<paths.Length;i++)if(!Matches(paths[i],Edits[i].Before))
            throw new InvalidDataException("项目有新改动。请重开并核对："+Edits[i].Relative);
        Directory.CreateDirectory(history);
        var items=Edits.Select((e,i)=>new UndoRow(e.Relative,e.Before is not null,i,Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(e.After)))).ToArray();
        for(var i=0;i<Edits.Count;i++)if(Edits[i].Before is {} original)Atomic(Path.Combine(history,i+".bak"),original,false);
        var applied=new List<int>();
        try{
            for(var i=0;i<paths.Length;i++){
                if(!Matches(paths[i],Edits[i].Before))throw new InvalidDataException("写入前检测到文件变动："+Edits[i].Relative);
                Atomic(paths[i],Edits[i].After,Edits[i].Before is not null);applied.Add(i);
            }
            Atomic(Path.Combine(history,"undo.json"),JsonSerializer.SerializeToUtf8Bytes(new UndoPlan(Root,items),Project.Json),false);
        }catch{
            foreach(var i in applied.AsEnumerable().Reverse()){
                if(!Matches(paths[i],Edits[i].After))continue;
                if(Edits[i].Before is {} original)Atomic(paths[i],original,true);else File.Delete(paths[i]);
            }
            throw;
        }
    }
    private sealed record UndoPlan(string Root,UndoRow[] Rows);
    private sealed record UndoRow(string Relative,bool HadBefore,int Slot,string AfterHash);
    internal static void Undo(string history,string projectRoot)
    {
        var file=Path.Combine(history,"undo.json");
        var plan=JsonSerializer.Deserialize<UndoPlan>(File.ReadAllBytes(file),Project.Json)??throw new InvalidDataException("没有撤销记录。");
        if(!Path.GetFullPath(projectRoot).Equals(plan.Root,PathComparison))throw new InvalidDataException("撤销记录属于不同项目。");
        var entries=plan.Rows.Reverse().Select(r=>{
            string path=CheckedPath(projectRoot,r.Relative);
            var after=File.ReadAllBytes(path);
            if(!Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(after)).Equals(r.AfterHash,StringComparison.Ordinal))
                throw new InvalidDataException("文件在应用后有新修改，未撤销："+r.Relative);
            return (path,after,before:r.HadBefore?File.ReadAllBytes(Path.Combine(history,r.Slot+".bak")):null);
        }).ToArray();
        var changed=new List<int>();
        try{
            for(int i=0;i<entries.Length;i++){
                var (path,after,before)=entries[i];
                if(!Matches(path,after))throw new InvalidDataException("文件有更新，撤销已停止。");
                if(before is null)File.Delete(path);else Atomic(path,before,true);
                changed.Add(i);
            }
            File.Move(file,Path.Combine(history,"undone.json"),false);
        }catch{
            foreach(var i in changed.AsEnumerable().Reverse()){
                var (path,after,before)=entries[i];
                if(Matches(path,before))Atomic(path,after,before is not null);
            }
            throw;
        }
    }
}