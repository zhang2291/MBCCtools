using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using System.Text.Json;

namespace MBCCtools.Recorder;

internal sealed class ExistingPipelineWindow : Window
{
    private readonly ExistingPipeline doc;
    private readonly string source;
    private readonly ProjectNavigation? project;
    private readonly ProjectTask? task;
    private byte[] baseline;
    private readonly TextBox filter=new(){Watermark="搜当前文件的步骤"};
    private readonly ListBox nodes=new(){Name="EditableNodes"};
    private readonly ComboBox advancedFields=new(){PlaceholderText="选择字段",HorizontalAlignment=HorizontalAlignment.Stretch};
    private readonly TextBox value=new(){AcceptsReturn=true,TextWrapping=TextWrapping.Wrap,Height=190};
    private readonly ListBox routeList=new(){Name="RouteCandidates",MinHeight=104,MaxHeight=245};
    private readonly TextBox targetSearch=new(){Watermark="搜目标节点，可跨文件",MinWidth=198};
    private readonly ComboBox targets=new(){PlaceholderText="选目标",MinWidth=150,MaxWidth=270};
    private readonly ComboBox style=new(){ItemsSource=new[]{"普通","回跳 [JumpBack]","锚点 [Anchor]"},SelectedIndex=0};
    private readonly TextBlock label=WorkbenchBridge.Text("",22,true),hint=WorkbenchBridge.Text(""),status=WorkbenchBridge.Text("");
    private readonly StackPanel routePane=new(){Spacing=8};
    private readonly Button save=new(){Content="另存副本"},write=new(){Content="更新原任务"},apply=new(){Content="应用这一项"};
    private readonly Button next=new(){Content="成功后去哪",Name="SuccessRoutes"},error=new(){Content="失败后去哪",Name="ErrorRoutes"},advanced=new(){Content="识别、动作与高级"};
    private readonly Expander rawRoutes=new(){Header="高级：编辑原始字段"};
    private readonly Button graph=new(){Content="查看流程图"};
    private readonly Button insert=new(){Content="在所选步骤前加一步"};
    private readonly Button up=new(){Content="↑ 提前"},down=new(){Content="↓ 推后"},remove=new(){Content="移除"};
    private bool syncing,dirty,closing,busy;
    private string? node;
    private string shown="";
    private string mode="next";
    private ExistingPipeline.Field? active;
    private sealed record RouteChoice(string Raw,string Display,string? Target){public override string ToString()=>Display;}
    private sealed record Candidate(string Name,string? File){public override string ToString()=>File is null?Name:Name+" · "+Path.GetFileName(File);}

    public ExistingPipelineWindow(ExistingPipeline pipeline,string sourcePath,string? focus=null,ProjectNavigation? index=null,ProjectTask? selectedTask=null)
    {
        doc=pipeline;source=sourcePath;project=index;task=selectedTask;baseline=doc.Content.ToArray();
        Title="Pipeline 工作台 · "+Path.GetFileName(source);Width=1070;Height=736;MinWidth=775;MinHeight=530;
        WindowStartupLocation=WindowStartupLocation.CenterOwner;WorkbenchBridge.Skin(this);
        var shell=new Grid{ColumnDefinitions=new("240,13,*"),RowDefinitions=new("*,Auto"),Margin=new Thickness(17)};
        var left=new Grid{RowDefinitions=new("Auto,Auto,*")};
        var leftTitle=WorkbenchBridge.Text("当前文件的步骤",16,true);leftTitle.Margin=new Thickness(0,0,0,8);left.Children.Add(leftTitle);
        left.Children.Add(filter);Grid.SetRow(filter,1);left.Children.Add(nodes);Grid.SetRow(nodes,2);
        shell.Children.Add(WorkbenchBridge.Card(left)); filter.TextChanged+=(_,_)=>Fill();
        nodes.SelectionChanged+=(_,_)=>{
            if(syncing)return;
            if(!CommitField()){syncing=true;nodes.SelectedItem=node;syncing=false;return;}
            node=nodes.SelectedItem as string;
            LoadField();
        };

        var header=new StackPanel{Spacing=6};
        header.Children.Add(WorkbenchBridge.Text("编辑已有 Pipeline",12,true));header.Children.Add(label);
        header.Children.Add(graph);
        var modes=new WrapPanel{ItemSpacing=8,LineSpacing=6};modes.Children.Add(next);modes.Children.Add(error);modes.Children.Add(advanced);
        next.Click+=(_,_)=>Switch("next");error.Click+=(_,_)=>Switch("on_error");advanced.Click+=(_,_)=>Switch("raw");
        var editor=new StackPanel{Spacing=9};
        editor.Children.Add(WorkbenchBridge.Card(header));
        var body=new StackPanel{Spacing=9};body.Children.Add(modes);body.Children.Add(hint);
        body.Children.Add(advancedFields);body.Children.Add(routePane);body.Children.Add(rawRoutes);body.Children.Add(apply);
        editor.Children.Add(WorkbenchBridge.Card(body));
        editor.Children.Add(status);
        var scroll=new ScrollViewer{Content=editor};shell.Children.Add(scroll);Grid.SetColumn(scroll,2);

        routePane.Children.Add(routeList);
        var controls=new WrapPanel{ItemSpacing=7,LineSpacing=5};
        foreach(var button in new[]{up,down,remove,insert})controls.Children.Add(button);
        routePane.Children.Add(controls);
        var add=WorkbenchBridge.ActionButton("＋ 添加步骤");
        var targetPanel=new WrapPanel{ItemSpacing=7,LineSpacing=6};
        foreach(var control in new Control[]{targetSearch,targets,style,add})targetPanel.Children.Add(control);
        routePane.Children.Add(targetPanel);
        var raw=new StackPanel{Spacing=6};raw.Children.Add(value);rawRoutes.Content=raw;
        routeList.SelectionChanged+=(_,_)=>RefreshControls();
        targetSearch.TextChanged+=(_,_)=>SearchTargets();
        add.Click+=(_,_)=>Guard(()=>{
            var selected=targets.SelectedItem as Candidate;
            var name=style.SelectedIndex==2?targetSearch.Text?.Trim():selected?.Name;
            if(string.IsNullOrWhiteSpace(name))throw new InvalidDataException("先选目标步骤；锚点直接填名字。");
            if(style.SelectedIndex!=2&&project?.PathsFor(name).Length>1)
                throw new InvalidDataException("目标有同名定义，先核对资源。也可在高级区编辑原始引用。");
            if(style.SelectedIndex==2&&name.StartsWith('['))throw new InvalidDataException("锚点名不需要前缀。");
            var parts=ReadRoutes();
            var tag=style.SelectedIndex==2?"[Anchor]":style.SelectedIndex==1?"[JumpBack]":"";
            WriteRoutes([..parts,JsonSerializer.Serialize(tag+name,Project.Json)],parts.Length);
        });
        up.Click+=(_,_)=>Guard(()=>Move(-1));down.Click+=(_,_)=>Guard(()=>Move(1));
        remove.Click+=(_,_)=>Guard(()=>{var i=routeList.SelectedIndex;if(i>=0)WriteRoutes(ReadRoutes().Where((_,j)=>i!=j).ToArray(),Math.Max(i-1,0));});
        insert.Click+=async (_,_)=>await Run(InsertStep);
        graph.Click+=async (_,_)=>await Run(ShowGraph);
        routeList.DoubleTapped+=async (_,_)=>await Run(async ()=>{
            if(routeList.SelectedItem is RouteChoice {Target:{} target})await Follow(target,null);
        });
        advancedFields.SelectionChanged+=(_,_)=>{
            if(syncing)return;
            var old=active;
            if(!CommitField()){syncing=true;advancedFields.SelectedItem=old;syncing=false;return;}
            LoadField(false);
        };
        apply.Click+=(_,_)=>CommitField();
        value.LostFocus+=(_,_)=>{if(!syncing&&mode!="raw")Guard(()=>RenderRoutes(routeList.SelectedIndex));};
        value.TextChanged+=(_,_)=>RefreshControls();
        var close=WorkbenchBridge.ActionButton("关闭");
        var addNode=WorkbenchBridge.ActionButton("新建空步骤");
        var rawFile=WorkbenchBridge.ActionButton("整份 JSON");
        rawFile.Click+=async (_,_)=>await Run(EditWholeFile);
        var footer=WorkbenchBridge.Row(close,rawFile,addNode,save,write);
        footer.Margin=new Thickness(0,12,0,0);shell.Children.Add(footer);Grid.SetRow(footer,1);Grid.SetColumnSpan(footer,3);
        write.Classes.Add("PrimaryBtn");write.IsVisible=project is not null;
        close.Click+=(_,_)=>Close();
        addNode.Click+=async (_,_)=>await Run(async ()=>{
            if(!CommitField())return;
            var name=await WorkbenchBridge.NameTask(this,"",node:true);
            if(name is null)return;
            CheckNewNode(name);
            doc.InsertNode(name,"{ \"recognition\": \"DirectHit\", \"action\": \"DoNothing\" }");dirty=true;
            filter.Text="";Fill(name);Switch("raw");status.Text="新增了空步骤，还没有接入任务。";
        });
        save.Click+=async (_,_)=>await Run(SaveCopy);
        write.Click+=async (_,_)=>await Run(WriteBack);
        Closing+=(_,e)=>{
            if(closing)return;
            if(busy){e.Cancel=true;return;}
            if(!dirty&&value.Text==shown)return;
            e.Cancel=true;
            _=ConfirmClose();
        };
        Content=shell;
        Fill(focus);
    }

    private void Fill(string? focus=null)
    {
        var previous=node;
        var items=doc.NodeNames.Where(x=>x.Contains(filter.Text?.Trim()??"",StringComparison.OrdinalIgnoreCase)).ToArray();
        syncing=true;nodes.ItemsSource=items;
        var chosen=focus??previous;
        nodes.SelectedItem=chosen is not null&&items.Contains(chosen)?chosen:items.FirstOrDefault();
        syncing=false;
        if(!CommitField()){syncing=true;nodes.SelectedItem=previous;syncing=false;return;}
        node=nodes.SelectedItem as string;LoadField();
    }
    private void Switch(string state)
    {
        if(!CommitField())return;
        mode=state;LoadField();
    }
    private void LoadField(bool rebuild=true)
    {
        syncing=true;
        try{
            active=null;
            label.Text=node is null?"未选步骤":(task?.Entry==node?"任务入口  ·  ":"")+node;
            next.Classes.Set("chosen",mode=="next");error.Classes.Set("chosen",mode=="on_error");advanced.Classes.Set("chosen",mode=="raw");
            var route=mode!="raw";
            routePane.IsVisible=route&&node is not null;
            advancedFields.IsVisible=!route&&node is not null;
            rawRoutes.Header=route?"高级：编辑原始字段":"直接编辑 · 只改选中字段或节点";
            rawRoutes.IsExpanded=!route;
            if(node is {} n){
                if(route){
                    active=doc.Fields(n).Single(f=>f.Name==mode);
                    shown=doc.GetValue(n,active).Value;value.Text=shown;RenderRoutes(-1);SearchTargets();
                    hint.Text=mode=="next"?"从上往下检查，先识别到哪个就走哪个。":"识别超时或动作失败时，依次尝试这些恢复步骤。";
                }else{
                    if(rebuild){
                        var options=doc.Fields(n).Where(f=>f.Name is not ("next" or "on_error")).ToArray();
                        advancedFields.ItemsSource=new object[]{"完整节点 JSON（包含自定义识别和动作）"}.Concat(options).ToArray();
                        advancedFields.SelectedIndex=0;
                    }
                    active=advancedFields.SelectedItem as ExistingPipeline.Field;
                    shown=active is not null?doc.GetValue(n,active).Value:doc.GetNodeJson(n);
                    value.Text=shown;
                    hint.Text=active?.Hint??"可改任意 Maa 字段。其余节点和文件不会被重排。";
                }
            }else{shown="";value.Text="";hint.Text="选择一个节点。";}
        }catch(Exception e){status.Text=e.Message;}
        finally{syncing=false;RefreshControls();}
    }
    private bool CommitField()
    {
        if(node is null||value.Text==shown)return true;
        try{
            if(active is {} f)doc.SetValue(node,f,value.Text??"");
            else doc.ReplaceNode(node,value.Text??"");
            shown=value.Text??"";dirty=true;
            status.Text="已应用到草稿。原文件未改。";
            RefreshControls();return true;
        }catch(Exception e){status.Text="未应用："+e.Message;return false;}
    }
    private void RefreshControls()
    {
        var i=routeList.SelectedIndex;
        up.IsEnabled=i>0;down.IsEnabled=i>=0&&i+1<routeList.ItemCount;remove.IsEnabled=i>=0;insert.IsEnabled=i>=0&&node is not null;
        var pending=node is not null&&value.Text!=shown;
        apply.IsEnabled=pending;save.IsEnabled=dirty||pending;write.IsEnabled=!busy&&(dirty||pending);
        graph.IsEnabled=node is not null;
    }
    private string[] ReadRoutes()
    {
        using var parser=JsonDocument.Parse(value.Text??"[]",new JsonDocumentOptions{AllowTrailingCommas=true,CommentHandling=JsonCommentHandling.Skip});
        var root=parser.RootElement;
        return root.ValueKind==JsonValueKind.Array?root.EnumerateArray().Select(x=>x.GetRawText()).ToArray():[root.GetRawText()];
    }
    private void RenderRoutes(int selected)
    {
        var entries=ReadRoutes();
        routeList.ItemsSource=entries.Select((raw,i)=>{
            using var parsed=JsonDocument.Parse(raw,new JsonDocumentOptions{AllowTrailingCommas=true,CommentHandling=JsonCommentHandling.Skip});
            var v=parsed.RootElement;
            var name=v.ValueKind==JsonValueKind.String?v.GetString()
                :v.ValueKind==JsonValueKind.Object&&v.TryGetProperty("name",out var n)&&n.ValueKind==JsonValueKind.String?n.GetString():null;
            return new RouteChoice(raw,$"{i+1}. {name??"特殊引用"}"+(v.ValueKind==JsonValueKind.Object?"  ·  保留参数":""),name is null?null:PipelineGraphWindow.TargetOf(name));
        }).ToArray();
        routeList.SelectedIndex=selected>=0&&selected<entries.Length?selected:-1;
        RefreshControls();
    }
    private void WriteRoutes(string[] entries,int index)
    {
        value.Text="["+string.Join(",\n",entries)+"]";
        RenderRoutes(index);
    }
    private void Move(int offset)
    {
        var list=ReadRoutes();var i=routeList.SelectedIndex;var j=i+offset;
        if(i<0||j<0||j>=list.Length)return;
        (list[i],list[j])=(list[j],list[i]);WriteRoutes(list,j);
    }
    private void SearchTargets()
    {
        var text=targetSearch.Text?.Trim()??"";
        var local=doc.NodeNames.Where(x=>x.Contains(text,StringComparison.OrdinalIgnoreCase)).Select(x=>new Candidate(x,null));
        var other=text.Length>0&&project is not null?project.Find(task,text).Where(x=>x.Hit.File!=source).Select(x=>new Candidate(x.Hit.Name,x.Hit.File)):[];
        targets.ItemsSource=local.Concat(other).Take(100).ToArray();
        if(targets.ItemCount==1)targets.SelectedIndex=0;
    }
    private void CheckNewNode(string name)
    {
        if(project?.HasNode(name)==true)throw new InvalidDataException("项目中已有同名节点。");
    }
    private async Task InsertStep()
    {
        if(node is null||mode=="raw"||routeList.SelectedIndex<0||!CommitField())return;
        var old=node;var index=routeList.SelectedIndex;
        var name=await WorkbenchBridge.NameTask(this,"",node:true);
        if(name is null)return;
        CheckNewNode(name);
        doc.InsertBeforeCandidate(old,mode,index,name,"{ \"recognition\": \"DirectHit\", \"action\": \"DoNothing\" }");
        dirty=true;LoadField();status.Text="已插入空步骤。设置识别或动作后再试跑；当前只在草稿中。";
    }
    private async Task ShowGraph()
    {
        if(node is null||!CommitField())return;
        var choice=await new PipelineGraphWindow(node,doc,project,source).ShowDialog<(string Name,string File)?>(this);
        if(choice is {} item)await Follow(item.Name,item.File);
    }
    private async Task Follow(string name,string? file)
    {
        if(!CommitField())return;
        var resolved=project?.PathsFor(name)??[];
        if(file is null&&resolved.Length>1){status.Text="有多个同名目标，请先用任务入口核对。";return;}
        if((file is null||file==source)&&doc.NodeNames.Contains(name,StringComparer.Ordinal)){
            if(!nodes.Items.Cast<string>().Contains(name)){filter.Text="";}
            nodes.SelectedItem=name;return;
        }
        file??=resolved.Length==1?resolved[0]:null;
        if(file is null){status.Text="没有找到这个目标。已保留原引用。";return;}
        if(new FileInfo(file).Length>ExistingPipeline.MaxBytes)throw new InvalidDataException("目标文件过大。");
        await new ExistingPipelineWindow(new ExistingPipeline(await File.ReadAllBytesAsync(file)),file,name,project,task).ShowDialog(this);
    }
    private async Task EditWholeFile()
    {
        if(!CommitField())return;
        if(doc.Content.Length>2*1024*1024)throw new InvalidDataException("文件超出整份编辑的 2 MiB 上限，仍可逐节点修改。");
        var text=System.Text.Encoding.UTF8.GetString(doc.Content.Span);
        if(text.StartsWith('\uFEFF'))text=text[1..];
        var input=new TextBox{Text=text,AcceptsReturn=true,AcceptsTab=true,TextWrapping=TextWrapping.NoWrap};
        var cancel=WorkbenchBridge.ActionButton("取消");var accept=WorkbenchBridge.ActionButton("应用到草稿");accept.Classes.Remove("SecondaryBtn");accept.Classes.Add("PrimaryBtn");
        var statusLine=WorkbenchBridge.Text("可改所有字段。重命名节点后，记得同步它的引用和任务入口。");
        var grid=new Grid{Margin=new Thickness(16),RowDefinitions=new("Auto,*,Auto")};
        grid.Children.Add(statusLine);grid.Children.Add(input);Grid.SetRow(input,1);var actions=WorkbenchBridge.Row(cancel,accept);grid.Children.Add(actions);Grid.SetRow(actions,2);
        var window=new Window{Title="高级 · 整份 Pipeline JSON",Width=970,Height=690,Content=grid,WindowStartupLocation=WindowStartupLocation.CenterOwner,ShowInTaskbar=false};
        WorkbenchBridge.Skin(window);accept.Click+=(_,_)=>{
            if(input.Text==text){window.Close();return;}
            try{doc.ReplaceFile(input.Text??"");dirty=true;window.Close();}
            catch(Exception e){statusLine.Text="未应用："+e.Message;}
        };
        cancel.Click+=(_,_)=>window.Close();
        await window.ShowDialog(this);
        Fill(node);
    }
    private async Task WriteBack()
    {
        if(project is null||!CommitField())return;
        var after=doc.Content.ToArray();
        var plan=ProjectWriteback.Existing(project.Root,source,baseline,after);
        var result=await WorkbenchBridge.Review(this,plan,"更新原任务 · "+Path.GetFileName(source));
        if(result is not null){baseline=after;dirty=false;status.Text="已更新项目。可用主窗口「撤销写回」恢复。";}
    }
    private async Task SaveCopy()
    {
        if(!CommitField())return;
        var f=await StorageProvider.SaveFilePickerAsync(new(){Title="保存审核副本",SuggestedFileName=Path.GetFileNameWithoutExtension(source)+".待审阅",DefaultExtension="json",ShowOverwritePrompt=false});
        if(f?.TryGetLocalPath() is not {} path)return;
        if(string.Equals(Path.GetFullPath(path),Path.GetFullPath(source),OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal))
            throw new InvalidDataException("另存副本不能取代原文件。使用「更新原任务」可预览写回。");
        await MainWindow.WriteAtomic(f,async s=>await s.WriteAsync(doc.Content),overwrite:false);
        status.Text="副本已保存。";dirty=project is not null&&!doc.Content.Span.SequenceEqual(baseline);
    }
    private void Guard(Action action){try{action();}catch(Exception e){status.Text=e.Message;}}
    private async Task Run(Func<Task> action){if(busy)return;busy=true;try{await action();}catch(Exception e){status.Text=e.Message;}finally{busy=false;RefreshControls();}}
    private async Task ConfirmClose()
    {
        if(closing||busy)return;
        busy=true;
        var yes=WorkbenchBridge.ActionButton("放弃草稿");var no=WorkbenchBridge.ActionButton("继续编辑");
        var pane=new StackPanel{Margin=new Thickness(18),Spacing=12};
        pane.Children.Add(WorkbenchBridge.Text("这次修改还在草稿中，是否放弃？"));pane.Children.Add(WorkbenchBridge.Row(no,yes));
        var dialog=new Window{Title="关闭编辑",Width=420,Height=145,Content=pane,WindowStartupLocation=WindowStartupLocation.CenterOwner};
        WorkbenchBridge.Skin(dialog);yes.Click+=(_,_)=>dialog.Close(true);no.Click+=(_,_)=>dialog.Close(false);
        try{if(await dialog.ShowDialog<bool>(this)){closing=true;Close();}}finally{busy=false;}
    }
}