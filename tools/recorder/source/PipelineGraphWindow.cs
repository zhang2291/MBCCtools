using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace MBCCtools.Recorder;
internal sealed class PipelineGraphWindow:Window
{
    internal sealed record Branch(string Name,string Kind,string? Target,bool Available);
    internal static string? TargetOf(string text)
    {
        var target=ExistingPipeline.ResolveLabel(text);
        return target.Length==0?null:target;
    }
    internal PipelineGraphWindow(string selected,ExistingPipeline doc,ProjectNavigation? project,string file)
    {
        Title="流程图 · "+selected;Width=1000;Height=600;MinWidth=720;MinHeight=420;
        WorkbenchBridge.Skin(this);WindowStartupLocation=WindowStartupLocation.CenterOwner;ShowInTaskbar=false;
        var source=doc.IndexNodes();
        var current=source.Single(x=>x.Name==selected);
        var local=source.Select(x=>x.Name).ToHashSet(StringComparer.Ordinal);
        var next=current.Edges.Where(e=>e.Route=="next").ToArray();
        var errors=current.Edges.Where(e=>e.Route=="on_error").ToArray();
        var before=source.SelectMany(x=>x.Edges).Where(e=>TargetOf(e.To)==selected).Select(e=>(e.From,e.Route,file))
            .Concat(project?.Incoming(selected,file)??[]).Distinct().ToArray();
        var grid=new Grid{ColumnDefinitions=new("1*,24,.8*,24,1.18*")};
        var incoming=new StackPanel{Spacing=8};incoming.Children.Add(WorkbenchBridge.Text("上游入口",18,true));
        var outgoing=new StackPanel{Spacing=8};
        var focus=Colored(selected,"正在编辑","#ECE6FF","#493699");
        ToolTip.SetTip(focus,"双击任一相连步骤也可打开");
        var middle=new StackPanel{Spacing=10,VerticalAlignment=VerticalAlignment.Center};
        middle.Children.Add(focus);
        middle.Children.Add(WorkbenchBridge.Text("当前步骤 → 最先识别到的下一步"));
        foreach(var (sourceName,route,sourceFile) in before.Take(100)){
            var b=Colored(sourceName,route=="on_error"?"失败后跳入":"成功后跳入","#EFF2FC","#343A63");
            var pick=new Button{Content=b,HorizontalAlignment=HorizontalAlignment.Stretch,HorizontalContentAlignment=HorizontalAlignment.Stretch};
            pick.Classes.Add("SecondaryBtn");ToolTip.SetTip(pick,sourceFile);pick.Click+=(_,_)=>Close((sourceName,sourceFile));
            incoming.Children.Add(pick);
        }
        if(before.Length==0)incoming.Children.Add(WorkbenchBridge.Text("没有固定上游，可能是入口或动态跳入。"));
        void Column(string title,ExistingPipeline.Edge[] edges,string bg,string ink)
        {
            outgoing.Children.Add(WorkbenchBridge.Text(title,17,true));
            if(edges.Length==0)outgoing.Children.Add(WorkbenchBridge.Text("未设置"));
            foreach(var (edge,i) in edges.Take(100).Select((e,i)=>(e,i))){
                var target=TargetOf(edge.To);
                var paths=target is null?[]:project?.PathsFor(target)??[];
                var available=target is not null&&(local.Contains(target)||paths.Length==1);
                var label=target is null?"运行时选择锚点":edge.To.StartsWith("[JumpBack]",StringComparison.OrdinalIgnoreCase)?"执行后回跳":"第 "+(i+1)+" 个步骤";
                if(paths.Length>1)label+=" · 多个定义，请从任务搜索核对";
                var b=new Button{Content=Colored(edge.To,label,bg,ink),HorizontalAlignment=HorizontalAlignment.Stretch,
                    HorizontalContentAlignment=HorizontalAlignment.Stretch,IsEnabled=available&&(paths.Length<=1)};
                b.Classes.Add("SecondaryBtn");b.Click+=(_,_)=>Close((target!,local.Contains(target!)?file:paths[0]));outgoing.Children.Add(b);
            }
        }
        Column("成功 →",next,"#E2F4ED","#176045");Column("失败 →",errors,"#FCE9E9","#8E3232");
        grid.Children.Add(WorkbenchBridge.Card(incoming));
        var cross=new TextBlock{Text="→",VerticalAlignment=VerticalAlignment.Center,HorizontalAlignment=HorizontalAlignment.Center};
        grid.Children.Add(cross);Grid.SetColumn(cross,1);
        grid.Children.Add(middle);Grid.SetColumn(middle,2);
        var onward=new TextBlock{Text="→",VerticalAlignment=VerticalAlignment.Center,HorizontalAlignment=HorizontalAlignment.Center};
        grid.Children.Add(onward);Grid.SetColumn(onward,3);
        var right=WorkbenchBridge.Card(outgoing);grid.Children.Add(right);Grid.SetColumn(right,4);
        Content=new ScrollViewer{Content=grid,Margin=new Thickness(16)};
    }
    private static Control Colored(string name,string sub,string bg,string fg)
    {
        var stack=new StackPanel{Spacing=4};stack.Children.Add(WorkbenchBridge.Text(name,15,true));
        var hint=WorkbenchBridge.Text(sub,12);hint.Foreground=new SolidColorBrush(Color.Parse(fg));stack.Children.Add(hint);
        return new Border{Child=stack,Background=new SolidColorBrush(Color.Parse(bg)),Padding=new Thickness(9),CornerRadius=new CornerRadius(7)};
    }
}