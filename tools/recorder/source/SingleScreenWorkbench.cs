using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using System.Text;
using System.Text.Json;

namespace MBCCtools.Recorder;

internal sealed partial class SingleScreenWorkbench : Window
{
    private static IBrush C(string x)=>new SolidColorBrush(Color.Parse(x));
    private static IBrush Token(string key,string fallback)=>Application.Current?.TryFindResource(key,out var sampled)==true&&sampled is IBrush b?b:C(fallback);
    private static IBrush Soft=>Token("WbCanvasBg","#F5F7FA");
    private static IBrush Blue=>Token("WbAccent","#2563EB");
    private static IBrush Ink=>Token("WbTextPrimary","#111827");
    private static IBrush Muted=>Token("WbTextMuted","#6B7280");
    private static IBrush Line=>Token("WbBorderSubtle","#E5E7EB");
    private static IBrush Green=>Token("WorkbenchSuccess","#21775B");
    private static IBrush Gold=>Token("WorkbenchWarning","#865612");
    private readonly WorkbenchSession session;
    private readonly ComboBox task=new(){Name="WorkbenchTask",MinWidth=210,MaxWidth=400,PlaceholderText="选择任务"};
    private readonly TextBox find=new(){Watermark="搜任务、节点、OCR 或模板"};
    private readonly ListBox list=new(){Name="WorkbenchSteps",Background=Brushes.Transparent};
    private readonly TextBlock listHint=Text("未找到步骤，换个关键词试试。",12);
    private readonly StackPanel body=V(8),drawerBody=V(10),crumb=V(0);
    private readonly Border drawer,main;
    private readonly TextBlock state=Text("",12);
    private readonly Button review=Btn("预览写回"),undo=Btn("撤销");
    private ProjectHit? current;
    private ProjectTask? CurrentTask=>(task.SelectedItem as TaskMode)?.Task;
    private readonly List<ProjectHit> trail=[];
    private readonly Func<Task> changeProject,openFile;
    private readonly DispatcherTimer searchTimer=new(){Interval=TimeSpan.FromMilliseconds(160)};
    private int? selectedOrder;
    private string selectedRoute="next";
    private bool ignoreSelection,closing,busy;
    private string? lastHistory;
    private sealed record TaskMode(string Name,ProjectTask? Task){public override string ToString()=>Name;}
    private sealed record DropRow(string Route,int Index);
    private readonly string dragToken=Guid.NewGuid().ToString("N");
    private DropRow? DecodeDrop(DragEventArgs e)
    {
        var parts=e.DataTransfer.TryGetValue(DataFormat.Text)?.Split(':');
        return parts is {Length:3}&&parts[0]==dragToken&&int.TryParse(parts[2],out var i)?new DropRow(parts[1],i):null;
    }
    private static TextBlock Text(string value,double size=14,bool bold=false)=>new(){Text=value,FontSize=size,Foreground=Ink,FontWeight=bold?FontWeight.SemiBold:FontWeight.Normal,TextWrapping=TextWrapping.Wrap};
    private static TextBlock Hint(string value){var t=Text(value,12);t.Foreground=Muted;return t;}
    private static Button Btn(string value){var b=new Button{Content=value};b.Classes.Add("SecondaryBtn");return b;}
    private static StackPanel V(double spacing,params Control[] cs){var p=new StackPanel{Spacing=spacing};foreach(var c in cs)p.Children.Add(c);return p;}
    private static WrapPanel H(params Control[] cs){var p=new WrapPanel{ItemSpacing=7,LineSpacing=6};foreach(var c in cs)p.Children.Add(c);return p;}
    private static Border Box(Control c,IBrush? fill=null,Thickness? padding=null)=>new(){Child=c,Background=fill??Brushes.White,BorderBrush=Line,BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(8),Padding=padding??new Thickness(13)};
    private static Control Badge(string s,IBrush? ink=null,IBrush? fill=null){var t=Text(s,11,true);t.Foreground=ink??Blue;return new Border{Child=t,Background=fill??C("#E9F1FF"),CornerRadius=new CornerRadius(4),Padding=new Thickness(5,1),HorizontalAlignment=HorizontalAlignment.Left};}
    private static ScrollViewer Scroll(Control c)=>new(){Content=c,HorizontalScrollBarVisibility=Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled};

    internal SingleScreenWorkbench(ProjectNavigation project,string? initialEntry,Func<Task> change,Func<Task> open,Func<Window,string,BranchInsert?,Task>? record=null,Func<Task<Frame>>? capture=null)
    {
        session=new(project);changeProject=change;openFile=open;recordFlow=record;captureFrame=capture;
        Name="SingleScreenWorkbench";Title="MBCCtools · Pipeline 工作台";Width=1300;Height=810;
        MinWidth=1100;MinHeight=700;WindowStartupLocation=WindowStartupLocation.CenterOwner;Background=Soft;
        list.Classes.Add("StepList");
        var shell=new Grid{RowDefinitions=new("Auto,*,Auto")};
        var header=new DockPanel{LastChildFill=true};
        var more=Btn("···");
        var options=new MenuFlyout();
        MenuItem Item(string label,Func<Task> action){var m=new MenuItem{Header=label};m.Click+=async (_,_)=>await Execute(action);options.Items.Add(m);return m;}
        Item("切换项目",()=>CloseAnd(changeProject));
        Item("打开单个 Pipeline JSON…",()=>CloseAnd(openFile));
        Item("查看整份 JSON（只读）",()=>{if(current is {} h){var box=new TextBox{Text=Encoding.UTF8.GetString(session.Document(h).Content.Span),IsReadOnly=true,AcceptsReturn=true,TextWrapping=TextWrapping.NoWrap,MinHeight=420};ShowDrawer("源文件 · "+h.RelativeFile,box);}return Task.CompletedTask;});
        Item("恢复到上次写回前",Restore);
        more.Flyout=options;
        var recording=Btn("录制新任务");recording.IsEnabled=recordFlow is not null;recording.Click+=async (_,_)=>await StartNewRecording();
        var run=Btn("试识别");run.Click+=async (_,_)=>await CheckSelected();ToolTip.SetTip(run,"只测画面识别，不点击设备。");
        review.Click+=(_,_)=>PrepareReview();
        undo.Click+=async (_,_)=>{if(session.CanUndo){session.Undo();RefreshRows();Render();}else await Execute(Restore);};
        var actions=H(recording,run,review,undo,more);actions.HorizontalAlignment=HorizontalAlignment.Right;
        DockPanel.SetDock(actions,Dock.Right);header.Children.Add(actions);
        var unknown=(Border)Badge("当前选项未知",Gold,C("#FFF2D9"));unknown.VerticalAlignment=VerticalAlignment.Center;unknown.Padding=new Thickness(8,3);
        header.Children.Add(H(Text("Pipeline 工作台",18,true),task,unknown));
        var headerBox=Box(header,Brushes.White,new Thickness(12,9));headerBox.CornerRadius=new CornerRadius(0);shell.Children.Add(headerBox);

        var layout=new Grid{ColumnDefinitions=new("280,6,*"),Margin=new Thickness(12,10,12,9)};
        layout.ColumnDefinitions[0].MinWidth=220;layout.ColumnDefinitions[0].MaxWidth=400;
        var nav=new Grid{RowDefinitions=new("Auto,Auto,*")};
        nav.Children.Add(V(7,Text("任务步骤",16,true),find));
        listHint.Margin=new Thickness(0,7,0,5);Grid.SetRow(listHint,1);nav.Children.Add(listHint);
        list.ItemTemplate=new FuncDataTemplate<ProjectHit>((h,_)=>{
            if(h is null)return null;
            var label=Text(Short(h.Name),14,true);ToolTip.SetTip(label,h.Name);
            var row=V(2,H(label,h.Name==CurrentTask?.Entry?Badge("入口"):Hint(""),session.Dirty(h)?Badge("● 已改"):Hint("")));
            var home=CurrentTask is {} cur?session.Project.PathsFor(cur.Entry).FirstOrDefault():null;
            if(home is null||!string.Equals(home,h.File,StringComparison.OrdinalIgnoreCase))row.Children.Add(Hint(Path.GetFileName(h.RelativeFile)));
            return row;
        });
        nav.Children.Add(list);Grid.SetRow(list,2);layout.Children.Add(Box(nav));
        var splitter=new GridSplitter{ResizeDirection=GridResizeDirection.Columns,ResizeBehavior=GridResizeBehavior.PreviousAndNext,Width=6,Background=Brushes.Transparent};
        Grid.SetColumn(splitter,1);layout.Children.Add(splitter);
        var editor=new Grid();
        var column=new Grid{RowDefinitions=new("Auto,*")};
        var top=Box(crumb,Brushes.White,new Thickness(12,8));column.Children.Add(top);
        var scroll=Scroll(body);scroll.Margin=new Thickness(0,8,0,0);Grid.SetRow(scroll,1);column.Children.Add(scroll);
        main=new Border{Child=column};editor.Children.Add(main);editor.Children.Add(graphHost);
        drawer=Box(Scroll(drawerBody),Brushes.White,new Thickness(14));
        HideDrawer();drawer.Width=485;drawer.HorizontalAlignment=HorizontalAlignment.Right;
        drawer.BoxShadow=BoxShadows.Parse("-6 0 26 #240A1E3F");
        editor.Children.Add(drawer);
        Grid.SetColumn(editor,2);layout.Children.Add(editor);Grid.SetRow(layout,1);shell.Children.Add(layout);
        state.Margin=new Thickness(13,0,13,8);state.Foreground=Muted;Grid.SetRow(state,2);shell.Children.Add(state);
        Content=shell;
        task.ItemsSource=project.Tasks.Select(t=>new TaskMode(t.Name+"  ·  "+t.Entry,t)).Prepend(new TaskMode("所有任务",null)).ToArray();
        task.SelectionChanged+=(_,_)=>{trail.Clear();current=null;RefreshList();};
        list.SelectionChanged+=(_,_)=>{if(ignoreSelection)return;if(list.SelectedItem is ProjectHit h){trail.Clear();Select(h,false);}};
        find.TextChanged+=(_,_)=>{searchTimer.Stop();searchTimer.Start();};
        searchTimer.Tick+=(_,_)=>{searchTimer.Stop();RefreshList();};
        KeyDown+=(_,e)=>{
            if(e.Key==Key.Escape&&drawer.IsVisible){HideDrawer();e.Handled=true;}
            else if(e.Key==Key.Escape&&graphHost.IsVisible){CloseGraph();e.Handled=true;}
            else if(!drawer.IsVisible&&e.KeyModifiers.HasFlag(KeyModifiers.Alt)&&e.Key is Key.Up or Key.Down&&selectedOrder is {} i){
                ChangeOrder(selectedRoute,i,i+(e.Key==Key.Up?-1:1));e.Handled=true;
            }
        };
        Closing+=(_,e)=>{if(!closing&&session.DirtyCount>0){e.Cancel=true;_ = ConfirmClose();}};
        Closed+=(_,_)=>{searchTimer.Stop();workbenchBitmap?.Dispose();};
        var entry=Array.FindIndex(project.Tasks,t=>t.Entry==initialEntry);
        if(entry<0&&project.Tasks.Length==1)entry=0;
        task.SelectedIndex=entry>=0?entry+1:0;
        RefreshList();
    }
    private string Short(string name)=>CurrentTask is {} t&&name.StartsWith(t.Entry+"_",StringComparison.Ordinal)?name[(t.Entry.Length+1)..]:name;
    private void RefreshList()
    {
        var query=find.Text?.Trim()??"";
        var rows=session.Project.Find(CurrentTask,query).Select(x=>x.Hit).ToArray();
        if(rows.Length==0&&query.Length>0&&session.Project.Tasks.Any(t=>t.Name.Contains(query,StringComparison.OrdinalIgnoreCase))){
            var matched=session.Project.Tasks.First(t=>t.Name.Contains(query,StringComparison.OrdinalIgnoreCase));
            rows=session.Project.Find(matched,"").Select(x=>x.Hit).ToArray();
        }
        ignoreSelection=true;list.ItemsSource=rows;
        if(current is {} c)list.SelectedItem=rows.FirstOrDefault(h=>h.Name==c.Name&&h.File==c.File);
        else if(rows.Length>0)list.SelectedIndex=0;
        ignoreSelection=false;
        if(current is null&&list.SelectedItem is ProjectHit h)Select(h,false);
        else Render();
        listHint.IsVisible=rows.Length==0;
    }
    internal void Select(ProjectHit h,bool fromLink)
    {
        if(fromLink&&current is {} a&&a!=h){if(trail.Count==12)trail.RemoveAt(0);trail.Add(a);}
        current=h;selectedOrder=null;HideDrawer();CloseGraph();
        ignoreSelection=true;
        if(list.Items.Cast<ProjectHit>().Any(x=>x==h)){list.SelectedItem=h;list.ScrollIntoView(h);}
        ignoreSelection=false;Render();
    }
    private void RefreshChrome()
    {
        var count=session.DirtyCount;
        review.Content=count>0?$"预览写回 ({count})":"预览写回";
        review.IsEnabled=count>0&&!busy&&!drawer.IsVisible;
        review.Classes.Set("PrimaryBtn",count>0&&!drawer.IsVisible);review.Classes.Set("SecondaryBtn",count==0||drawer.IsVisible);
        undo.IsEnabled=!busy;
        state.Text=Path.GetFileName(session.Project.Root)+"   /   "+(current?.RelativeFile??"未选步骤")+"     ·     离线编辑"+(count>0?$"     ·     {count} 个步骤未写回":"");
    }
    private void RefreshRows()
    {
        var prev=list.SelectedItem as ProjectHit;
        var old=list.Items.Cast<ProjectHit>().ToArray();
        ignoreSelection=true;list.ItemsSource=old;list.SelectedItem=prev;ignoreSelection=false;
    }
    private void Render()
    {
        RefreshChrome();crumb.Children.Clear();body.Children.Clear();
        if(current is not {} h){crumb.Children.Add(Text("选择任务和步骤",17,true));body.Children.Add(Box(Hint("先选入口，或按名称、OCR、模板查找。")));return;}
        var graph=Btn("查看关系图");graph.Click+=(_,_)=>ShowRouteGraph(h);
        var top=new DockPanel{LastChildFill=true};DockPanel.SetDock(graph,Dock.Right);top.Children.Add(graph);
        var name=CurrentTask?.Name??"项目";
        var taskHome=Btn(name);taskHome.Classes.Add("LinkTitleBtn");
        var entry=CurrentTask is {} t?session.Project.MatchesExact(t.Entry).FirstOrDefault():null;
        taskHome.IsEnabled=entry is not null;
        taskHome.Click+=(_,_)=>{if(entry is not null){trail.Clear();Select(entry,false);}};
        var crumbs=H(taskHome,Hint("/"));
        foreach(var (previous,i) in trail.Select((previous,i)=>(previous,i))) {
            var link=Btn(Short(previous.Name));link.Classes.Add("LinkTitleBtn");
            link.Click+=(_,_)=>{trail.RemoveRange(i,trail.Count-i);Select(previous,false);};
            crumbs.Children.Add(link);crumbs.Children.Add(Hint("/"));
        }
        crumbs.Children.Add(Text(Short(h.Name),18,true));top.Children.Add(crumbs);crumb.Children.Add(top);
        try{
            body.Children.Add(Overview(h));
            body.Children.Add(RouteGroup(h,"next","成功后，执行下一步","按顺序检查，先识别到哪个就走哪个"));
            body.Children.Add(RouteGroup(h,"on_error","超时或失败时的处理","等不到下一步或动作失败时，按顺序尝试以下补救步骤"));
            body.Children.Add(Advanced(h));
        }catch(Exception ex){body.Children.Add(Box(Hint(ex.Message)));}
    }
    private Control RouteGroup(ProjectHit h,string route,string title,string note)
    {
        var rows=session.RouteValue(h,route);
        var edges=WorkbenchSession.ReadRoutes(rows);
        var sectionTitle=H(Text(title,17,true),Badge(edges.Length.ToString()));
        var p=V(5,sectionTitle,Hint(note));
        if(route=="on_error"){
            var timeout=session.Fields(h).Single(f=>f.Name=="timeout");
            var shown=session.Value(h,timeout);
            var timeoutLabel=Text("等待下一步超时",13,true);
            var input=new TextBox{Text=session.Document(h).GetValue(h.Name,timeout).Exists||session.Changes().Any(x=>x.File==h.File&&x.Node==h.Name&&x.Field=="timeout")?shown:"",Watermark="默认 (20000)",Width=150};
            ToolTip.SetTip(input,"等待下一步识别，非当前动作耗时。单位：毫秒。这里显示框架默认；资源默认配置可能覆盖。");
            input.LostFocus+=(_,_)=>{if(!string.IsNullOrWhiteSpace(input.Text)&&input.Text!=shown)Mutate(()=>session.Set(h,timeout,input.Text!),false);};
            p.Children.Add(H(timeoutLabel,input,Hint("ms")));
        }
        if(edges.Length==0)p.Children.Add(Hint(route=="on_error"?"未设置（超时或异常时直接停止）":"未设置（执行完本步后将结束当前流程）"));
        foreach(var (edge,i) in edges.Select((x,k)=>(x,k))){
            var target=edge.Target is {} id?session.Resolve(id,h,CurrentTask):null;
            var grid=new Grid{ColumnDefinitions=new("Auto,*,Auto"),Margin=new Thickness(1)};
            var handle=Btn($"≡ {i+1}");handle.Padding=new Thickness(5);handle.Classes.Add("GhostIconBtn");handle.Cursor=new Cursor(StandardCursorType.SizeAll);
            ToolTip.SetTip(handle,"拖动排序，也可用 Alt + ↑ / ↓。");
            handle.Click+=(_,_)=>{selectedOrder=i;selectedRoute=route;handle.Focus();};
            handle.PointerPressed+=async (_,e)=>{
                if(!e.GetCurrentPoint(handle).Properties.IsLeftButtonPressed)return;
                selectedOrder=i;selectedRoute=route;
                var data=new DataTransfer();data.Add(DataTransferItem.CreateText(dragToken+":"+route+":"+i));
                await DragDrop.DoDragDropAsync(e,data,DragDropEffects.Move);
            };
            grid.Children.Add(handle);
            var link=Btn("");
            var linkText=Text(target is not null?Short(target.Name):edge.Label,14,true);
            linkText.Foreground=C("#111827");link.Content=linkText;link.Padding=new Thickness(2,2);
            link.Classes.Add("LinkTitleBtn");link.IsEnabled=target is not null;
            if(target is not null){
                link.PointerEntered+=(_,_)=>{linkText.Foreground=C("#2563EB");linkText.TextDecorations=TextDecorations.Underline;};
                link.PointerExited+=(_,_)=>{linkText.Foreground=C("#111827");linkText.TextDecorations=null;};
            }
            ToolTip.SetTip(link,"打开此步骤，不更改指向。");
            link.Click+=(_,_)=>{if(target is {} node)Select(node,true);};
            var linked=edge.Target is {} refName?session.References(refName,h):0;
            var labels=H(link);
            var special=SpecialEdgeLabel(edge,h,target);
            if(special is not null){
                var tag=Badge(special,C("#15803D"),C("#DCFCE7"));
                ToolTip.SetTip(tag,"回跳、锚点和循环暂不支持在前面自动加录。");labels.Children.Add(tag);
            }
            if(linked>1){
                var refs=Hint($"· 被 {linked} 处引用");refs.VerticalAlignment=VerticalAlignment.Center;
                ToolTip.SetTip(refs,"更改这个目标的识别或动作，也会影响引用它的其他步骤。");labels.Children.Add(refs);
            }
            var sub=H();
            if(target is null)sub.Children.Add(Hint(edge.Target is null?"动态或特殊引用":"未定位或有同名定义"));
            else {
                var item=session.Details(target);
                sub.Children.Add(RecBadge(item.Recognition));sub.Children.Add(ShortValue(item.Details));
                sub.Children.Add(Hint("|"));sub.Children.Add(Hint("动作："+ActionName(item.Action)));
            }
            var info=V(1,labels,sub);info.Margin=new Thickness(7,0,4,0);Grid.SetColumn(info,1);grid.Children.Add(info);
            var up=Btn("↑");up.IsEnabled=i>0;up.Click+=(_,_)=>ChangeOrder(route,i,i-1);
            var down=Btn("↓");down.IsEnabled=i+1<edges.Length;down.Click+=(_,_)=>ChangeOrder(route,i,i+1);
            up.Classes.Add("GhostIconBtn");down.Classes.Add("GhostIconBtn");
            var remove=Btn("×");remove.Classes.Add("GhostIconBtn");ToolTip.SetTip(remove,"移除此连接，不删除对应步骤。");
            remove.Click+=(_,_)=>Mutate(()=>session.SetRoute(h,route,edges.Where((_,k)=>k!=i).Select(x=>x.Raw)));
            var replace=Btn("更换节点");replace.IsEnabled=edge.Target is not null;replace.Click+=(_,_)=>ChooseTarget(h,route,i);
            ToolTip.SetTip(replace,"改为指向另一个步骤，不修改原步骤。");
            var insert=Btn("在此步前加录");
            insert.IsVisible=recordFlow is not null&&CurrentTask is not null&&target is not null&&special is null&&edge.Label==edge.Target;
            ToolTip.SetTip(insert,"录几步加在这个步骤前。录完仍接回这个步骤，不新增任务。");
            insert.Click+=async (_,_)=>await RecordThisEdge(h,route,i);
            var buttons=H(up,down,insert,replace,remove);Grid.SetColumn(buttons,2);grid.Children.Add(buttons);
            var card=Box(grid,Brushes.White,new Thickness(8,4));card.Classes.Add("CandidateRowCard");
            card.PointerEntered+=(_,_)=>{up.Opacity=1;down.Opacity=1;};
            card.PointerExited+=(_,_)=>{up.Opacity=0;down.Opacity=0;};up.Opacity=down.Opacity=0;
            DragDrop.SetAllowDrop(card,true);
            card.AddHandler(DragDrop.DragOverEvent,(_,e)=>{e.DragEffects=DecodeDrop(e) is DropRow x&&x.Route==route?DragDropEffects.Move:DragDropEffects.None;e.Handled=true;});
            card.AddHandler(DragDrop.DropEvent,(_,e)=>{if(DecodeDrop(e) is DropRow x&&x.Route==route){ChangeOrder(route,x.Index,i);e.Handled=true;}});
            p.Children.Add(card);
        }
        var add=Btn(route=="on_error"?"＋ 添加补救步骤":"＋ 添加下一步");add.Click+=(_,_)=>ChooseTarget(h,route);
        var sectionActions=H(add);
        if(route=="on_error"&&recordFlow is not null&&CurrentTask is {} task){
            var record=Btn("录制补救步骤");
            ToolTip.SetTip(record,"录一段新补救，选择录完后接回哪里。现有补救步骤保留。");
            record.Click+=async (_,_)=>await RecordRecovery(h,task);
            sectionTitle.Children.Add(record);
        }
        p.Children.Add(sectionActions);
        return Box(p);
    }
    private Control Advanced(ProjectHit h)
    {
        var pane=V(6,Hint("未编辑的字段与注释原样保留。常用字段在这里作为草稿编辑。"));
        foreach(var f in session.Fields(h).Where(f=>f.Name is not ("next" or "on_error" or "timeout"))){
            var baseline=session.Value(h,f);
            var b=new TextBox{Text=baseline,TextWrapping=TextWrapping.Wrap};
            b.LostFocus+=(_,_)=>{if(b.Text!=baseline)Mutate(()=>session.Set(h,f,b.Text??""),false);};
            pane.Children.Add(Text(f.Label,13,true));pane.Children.Add(b);ToolTip.SetTip(b,f.Hint);
        }
        var raw=new Expander{Header="原始字段",Content=new TextBox{Text=session.NodeJson(h),AcceptsReturn=true,IsReadOnly=true,TextWrapping=TextWrapping.Wrap,MaxHeight=275}};
        pane.Children.Add(raw);return Box(new Expander{Header="高级参数与原始字段",Content=pane});
    }
    private void ChangeOrder(string route,int from,int to)
    {
        if(current is not {} h)return;
        Mutate(()=>{
            var a=WorkbenchSession.ReadRoutes(session.RouteValue(h,route)).Select(x=>x.Raw).ToList();
            if(from<0||to<0||from>=a.Count||to>=a.Count||from==to)return;
            var move=a[from];a.RemoveAt(from);a.Insert(to,move);selectedOrder=to;selectedRoute=route;
            session.SetRoute(h,route,a);
        });
    }
    private void ChooseTarget(ProjectHit h,string route,int? replaceIndex=null)
    {
        var input=new TextBox{Watermark="按节点名 / OCR / 模板搜目标"};
        var result=new ListBox{MinHeight=135,MaxHeight=435};
        var add=Btn("添加到草稿");add.IsEnabled=false;
        void Filter(){var q=input.Text?.Trim()??"";result.ItemsSource=session.Project.Find(q.Length==0?CurrentTask:null,q).Select(x=>x.Hit).Take(140).ToArray();}
        input.TextChanged+=(_,_)=>Filter();result.SelectionChanged+=(_,_)=>add.IsEnabled=result.SelectedItem is ProjectHit;
        add.Click+=(_,_)=>{
            if(result.SelectedItem is not ProjectHit target)return;
            if(session.Project.PathsFor(target.Name).Length!=1){drawerBody.Children.Add(Hint("目标存在多个定义，不能自动选。"));return;}
            Mutate(()=>{
                var updated=WorkbenchSession.ReadRoutes(session.RouteValue(h,route)).Select(r=>r.Raw).ToList();
                if(replaceIndex is {} pos){
                    using var raw=JsonDocument.Parse(updated[pos],new JsonDocumentOptions{AllowTrailingCommas=true,CommentHandling=JsonCommentHandling.Skip});
                    if(raw.RootElement.ValueKind==JsonValueKind.String){
                        string oldName=raw.RootElement.GetString()??"";
                        var oldTarget=ExistingPipeline.ResolveLabel(oldName);
                        var prefix=oldTarget.Length==0?"":oldName[..(oldName.Length-oldTarget.Length)];
                        updated[pos]=JsonSerializer.Serialize(prefix+target.Name,Project.Json);
                    }else throw new InvalidDataException("带参数的引用不能在普通目标选择器改名，避免丢字段。");
                }else updated.Add(JsonSerializer.Serialize(target.Name,Project.Json));
                session.SetRoute(h,route,updated);
            });
            HideDrawer();
        };
        Filter();ShowDrawer("选择步骤",input,result,add);
    }
    private void PrepareReview()
    {
        if(session.DirtyCount==0)return;
        var notes=V(8);
        foreach(var c in session.Changes()){
            var info=V(5,Text(c.Node+"  /  "+c.Field,14,true),Hint(Path.GetFileName(c.File)),Text("− "+c.Before),Text("+ "+c.After));
            notes.Children.Add(Box(info,C("#F6F8FC")));
        }
        var message=Hint("逐字段显示改动，确认后才写回底层 Pipeline。");
        var act=Btn("确认写回");act.Classes.Remove("SecondaryBtn");act.Classes.Add("PrimaryBtn");
        act.Click+=async (_,_)=>await Execute(async ()=>{
            var plan=session.Plan();var history=WorkbenchBridge.NewHistory();
            await Task.Run(()=>plan.Apply(history));WorkbenchBridge.SignalDesktop();lastHistory=history;
            session.ResetAfterWrite();HideDrawer();RefreshRows();Render();
            state.Text="写回完成；可通过「撤销」恢复。";
        },message);
        var diff=new Expander{Header="查看逐文件文本差异"};
        diff.Expanded+=(_,_)=>{
            try{
                var views=V(7);
                foreach(var edit in session.Plan().Edits){
                    views.Children.Add(Text(edit.Relative,13,true));
                    views.Children.Add(new TextBox{Text=TextDiff(edit.Before??[],edit.After),AcceptsReturn=true,IsReadOnly=true,MaxHeight=260,TextWrapping=TextWrapping.Wrap});
                }
                diff.Content=views;
            }catch(Exception e){diff.Content=Hint(e.Message);}
        };
        ShowDrawer("预览写回",message,notes,diff,act);
    }
    private static string TextDiff(byte[] before,byte[] after)
    {
        var a=Encoding.UTF8.GetString(before).Split('\n');
        var b=Encoding.UTF8.GetString(after).Split('\n');
        int start=0,end=0;
        while(start<Math.Min(a.Length,b.Length)&&a[start]==b[start])start++;
        while(end<Math.Min(a.Length,b.Length)-start&&a[^(end+1)]==b[^(end+1)])end++;
        string Block(string[] src,string sign){
            var count=src.Length-end-start;
            return string.Join("\n",src.Skip(start).Take(Math.Min(80,count)).Select(l=>sign+l.TrimEnd('\r')))+(count>80?"\n…（其余请核对源文件）":"");
        }
        return $"@@ 第 {start+1} 行 @@\n"+Block(a,"− ")+"\n"+Block(b,"+ ");
    }
    private async Task Restore()
    {
        if(session.DirtyCount>0){session.Undo();RefreshRows();Render();return;}
        var history=lastHistory??await WorkbenchBridge.ChooseHistory(this,session.Project.Root);
        if(history is null){state.Text="当前项目没有撤销记录。";return;}
        var hint=Hint("仅撤销工作台写回且后来未被修改的文件。");
        var go=Btn("确认撤销");go.Click+=async (_,_)=>await Execute(async ()=>{
            await Task.Run(()=>ProjectWriteback.Undo(history,session.Project.Root));WorkbenchBridge.SignalDesktop();
            lastHistory=null;session.ResetAfterWrite();HideDrawer();Render();state.Text="已撤销上次写回。";
        },hint);
        ShowDrawer("撤销写回",hint,go);
    }
    private void ShowDrawer(string title,params Control[] content)
    {
        drawerBody.Children.Clear();var close=Btn("关闭 ×");close.Click+=(_,_)=>HideDrawer();
        drawerBody.Children.Add(H(Text(title,19,true),close));foreach(var item in content)drawerBody.Children.Add(item);drawer.IsVisible=true;main.IsHitTestVisible=false;RefreshChrome();
    }
    private void HideDrawer(){drawer.IsVisible=false;main.IsHitTestVisible=true;RefreshChrome();}
    private void Mutate(Action action,bool redraw=true)
    {
        try{action();RefreshRows();if(redraw)Render();else RefreshChrome();}
        catch(Exception ex){state.Text=ex.Message;}
    }
    private async Task Execute(Func<Task> f,TextBlock? message=null)
    {
        if(busy)return;
        busy=true;RefreshChrome();
        try{await f();}
        catch(Exception ex){if(message is not null)message.Text=ex.Message;else state.Text=ex.Message;}
        finally{busy=false;RefreshChrome();}
    }
    private Task<bool> PermitClose()
    {
        if(session.DirtyCount==0){closing=true;return Task.FromResult(true);}
        ShowDrawer("草稿还没写回",Hint("先预览写回，或按 Esc 返回继续改。"));
        return Task.FromResult(false);
    }
    private async Task CloseAnd(Func<Task> f){if(await PermitClose()){Close();await f();}}
    private Task ConfirmClose()
    {
        var drop=Btn("放弃草稿并关闭");drop.Click+=(_,_)=>{closing=true;Close();};
        ShowDrawer("还有未写回的草稿",Hint("项目原文件没有改。"),drop);
        return Task.CompletedTask;
    }
}