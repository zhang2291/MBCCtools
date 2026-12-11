using System.Text.Json;

namespace MBCCtools.Recorder;

internal sealed record BranchInsert(string Root,ProjectHit Upstream,string Route,int Position,string? Target,byte[] SourceBytes,ProjectTask? Task=null)
{
    internal bool IsRecoveryAddition=>Position<0;
    internal static BranchInsert CreateRecovery(ProjectNavigation project,ProjectHit hit,ProjectTask task)
    {
        if(project.PathsFor(hit.Name).Length!=1)throw new InvalidDataException("有多个同名定义，暂不自动添加补救步骤。");
        var data=File.ReadAllBytes(hit.File);
        _=new ExistingPipeline(data);
        return new(project.Root,hit,"on_error",-1,null,data,task);
    }

    internal static BranchInsert Create(ProjectNavigation project,ProjectHit hit,string route,int position)
    {
        if(route is not ("next" or "on_error"))throw new InvalidDataException("只支持普通的步骤连接。");
        var root=Path.GetFullPath(project.Root);
        var data=File.ReadAllBytes(hit.File);var document=new ExistingPipeline(data);
        var field=document.Fields(hit.Name).Single(f=>f.Name==route);
        var rows=WorkbenchSession.ReadRoutes(document.GetValue(hit.Name,field).Value);
        if(position<0||position>=rows.Length)throw new InvalidDataException("请先选择一个要接回的步骤。");
        using var raw=JsonDocument.Parse(rows[position].Raw);
        var name=rows[position].Target;
        if(raw.RootElement.ValueKind!=JsonValueKind.String||string.IsNullOrEmpty(name)||raw.RootElement.GetString()!=name)
            throw new InvalidDataException("仅普通跳转可自动接线；锚点、回跳和带参数的节点不会自动改。");
        if(name==hit.Name||project.PathsFor(name).Length!=1)
            throw new InvalidDataException("自循环、同名或无法定位的目标不能自动接线。");
        return new(root,hit,route,position,name,data);
    }

    internal (ProjectWriteback Plan,string First,string Last,string Before,string After) Build(Project recording,string? recoveryExit=null)
    {
        if(recording.Steps.Count==0)throw new InvalidDataException("先录至少一步。");
        var built=Pipeline.Build(recording);
        if(built.Issues.Count>0)throw new InvalidDataException(string.Join("\n",built.Issues.Take(8)));
        var entry=recording.Entry.Trim();
        var first=recording.Start==0?recording.Steps[0]:recording.Steps.Single(s=>s.Id==recording.Start);
        if(first.Kind=="DirectHit")throw new InvalidDataException("片段第一步要有文字或模板识别条件，不能用固定坐标替换原来的识别条件。");
        if(recording.Steps.Any(s=>s.NextSteps is {Length:>1}))
            throw new InvalidDataException("加录到旧任务目前只自动接入单条主线。多分支草稿可以先保存或导出。");
        if(recording.Steps.Any(s=>s.Error!=0||s.ErrorSteps is {Length:>0}))
            throw new InvalidDataException("自动接线暂不接管片段失败出口。请先保留为停止，复杂异常路径可另存片段。");
        var ordered=new HashSet<int>();
        Step at=first;
        while(ordered.Add(at.Id)){
            if(at.Success==0||at.Success==-1&&recording.Steps.IndexOf(at)+1==recording.Steps.Count)break;
            at=at.Success==-1?recording.Steps[recording.Steps.IndexOf(at)+1]:recording.Steps.Single(s=>s.Id==at.Success);
        }
        bool ended=at.Success==0||at.Success==-1&&recording.Steps.IndexOf(at)+1==recording.Steps.Count;
        if(!ended||ordered.Count!=recording.Steps.Count)throw new InvalidDataException("请保留一条能走到末尾、覆盖所有录制步骤的主线；循环或未连接的步骤不自动接入。");
        var firstName=$"{entry}_S{first.Id}";var lastName=$"{entry}_S{at.Id}";
        var index=ProjectNavigation.Load(Root);
        if(index.SkippedCount!=0)throw new InvalidDataException("项目有文件未能索引，无法排除名字冲突。");
        var exit=IsRecoveryAddition?recoveryExit:Target;
        if(exit is not null){
            var targets=index.MatchesExact(exit);
            if(targets.Length!=1||IsRecoveryAddition&&Task is {} task&&task.Bundles.Length>0&&!targets[0].Bundles.Any(b=>task.Bundles.Contains(b,StringComparer.Ordinal)))
                throw new InvalidDataException("接回的步骤不唯一，或不在此任务的资源中。");
        }
        if(IsRecoveryAddition&&index.PathsFor(Upstream.Name).Length!=1)throw new InvalidDataException("起点现在有同名定义，请重新选择。");
        if(built.Nodes.Keys.Any(index.HasNode))throw new InvalidDataException("片段 ID 有冲突，请换一个。");
        if(!File.ReadAllBytes(Upstream.File).AsSpan().SequenceEqual(SourceBytes))
            throw new InvalidDataException("准备插录后，原文件已被修改。请保存录制工程并重新选择分支。");
        built.Nodes.Remove(entry);
        built.Nodes.Remove(firstName+"_Wait");
        // The upstream candidate must recognize the first real step, not a DirectHit wrapper.
        ((Dictionary<string,object?>)built.Nodes[lastName]!)["next"]=exit is null?Array.Empty<string>():new[]{exit};
        var document=new ExistingPipeline(SourceBytes);
        var route=document.Fields(Upstream.Name).Single(f=>f.Name==Route);
        var previous=document.GetValue(Upstream.Name,route);
        var oldRows=WorkbenchSession.ReadRoutes(previous.Value);
        var serialized=JsonSerializer.Serialize(firstName,Project.Json);
        var references=IsRecoveryAddition?new[]{serialized}.Concat(oldRows.Select(v=>v.Raw)):oldRows.Select((v,i)=>i==Position?serialized:v.Raw);
        var changed="["+string.Join(", ",references)+"]";
        document.SetValue(Upstream.Name,route,changed);
        var rel=Path.GetRelativePath(Root,Upstream.File).Split(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar);
        var pipe=Array.FindIndex(rel,x=>x=="pipeline");
        if(pipe<2||rel[0]!="resource")throw new InvalidDataException("没有定位到上游节点的资源目录。");
        var bundle=string.Join("/",rel.Take(pipe));
        var assets=new List<ProjectWriteback.Edit>{new($"{bundle}/pipeline/{entry}.json",null,JsonSerializer.SerializeToUtf8Bytes(built.Nodes,Project.Json))};
        foreach(var (name,step) in built.Templates)assets.Add(new($"{bundle}/image/{name}",null,ImageCodec.Template(step,recording)));
        var sources=ProjectWriteback.Existing(Root,Upstream.File,SourceBytes,document.Content.ToArray());
        return (ProjectWriteback.WithNewAssets(Root,assets,sources),firstName,lastName,previous.Exists?previous.Value:"（未设置）",changed);
    }
}