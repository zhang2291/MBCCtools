using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;

namespace MBCCtools.Recorder;
internal sealed partial class SingleScreenWorkbench
{
    private readonly Border graphHost=new(){IsVisible=false};
    private sealed record GraphPoint(string Id,string Name,string Detail,ProjectHit? Hit,double X,double Y);
    private sealed record GraphLink(GraphPoint From,GraphPoint To,string Route,int Order,string Label);
    private sealed record Inbound(ProjectHit From,string Route,int Order,string Label);

    private void CloseGraph(){graphHost.IsVisible=false;main.IsVisible=true;}
    private static string EdgeKey(WorkbenchSession.RouteRow row)=>row.Target??row.Label;
    private Inbound[] InboundLinks(ProjectHit current)
    {
        var seen=new HashSet<(string,string)>();
        var sources=new List<ProjectHit>();
        var local=session.Document(current).IndexNodes();
        foreach(var (name,_,_) in local)if(seen.Add((current.File,name)))
            sources.Add(current with{Name=name});
        foreach(var (name,_,src) in session.Project.Incoming(current.Name,current.File))
            if(seen.Add((src,name))&&session.Project.MatchesExact(name).FirstOrDefault(x=>x.File==src) is {} remote)
                sources.Add(remote);
        var hits=new List<Inbound>();
        foreach(var src in sources){
            foreach(var type in new[]{"next","on_error"}){
                var rows=WorkbenchSession.ReadRoutes(session.RouteValue(src,type));
                foreach(var (route,i) in rows.Select((v,i)=>(v,i)))
                    if(route.Target==current.Name)hits.Add(new(src,type,i+1,route.Label));
            }
        }
        return hits.ToArray();
    }
    private void ShowRouteGraph(ProjectHit current)
    {
        HideDrawer();
        var incoming=InboundLinks(current).Where(x=>x.From.Name!=current.Name||x.From.File!=current.File).ToArray();
        var outRows=new[]{"next","on_error"}.SelectMany(route=>WorkbenchSession.ReadRoutes(session.RouteValue(current,route))
            .Select((x,i)=>(Row:x,Route:route,Order:i+1))).ToArray();
        var self=outRows.Where(x=>x.Row.Target==current.Name).ToArray();
        var downstream=outRows.Where(x=>x.Row.Target!=current.Name).ToArray();
        const int max=10;
        bool expand=downstream.Length==1&&incoming.Length<=1&&downstream[0].Row.Target is not null;
        const double w=170, h=56, rowPitch=77;
        var nodes=new List<GraphPoint>();
        var links=new List<GraphLink>();
        var sideNodes=incoming.GroupBy(x=>(x.From.File,x.From.Name)).Take(max).ToArray();
        var rightNodes=downstream.GroupBy(x=>EdgeKey(x.Row),StringComparer.Ordinal).Take(max).ToArray();
        var further=new List<(WorkbenchSession.RouteRow Row,string Route,int Order)>();
        ProjectHit? bridge=null;
        if(expand&&downstream[0].Row.Target is {} bridgeId){
            bridge=session.Resolve(bridgeId,current,CurrentTask);
            if(bridge is not null)foreach(var route in new[]{"next","on_error"})
                further.AddRange(WorkbenchSession.ReadRoutes(session.RouteValue(bridge,route)).Select((x,i)=>(x,route,i+1)));
            expand=further.Count>0;
        }
        var totalRows=Math.Max(1,Math.Max(sideNodes.Length,Math.Max(rightNodes.Length,expand?Math.Min(10,further.Count):0)));
        var bodyHeight=Math.Max(278,totalRows*rowPitch+108);
        double mid=bodyHeight/2-8;
        double x0=30,x1=279,x2=530,x3=781;
        bool startLayout=expand&&sideNodes.Length==0;
        if(startLayout){x1=x0;x2=279;x3=530;}
        double Width=expand&&!startLayout?x3+w+40:x2+w+45;
        if(expand&&startLayout)Width=x3+w+45;
        double Center(int i,int count)=>mid-h/2+(i-(count-1)/2.0)*rowPitch;
        GraphPoint Node(string id,ProjectHit? hit,string label,string detail,double x,double y){
            var n=new GraphPoint(id,label,detail,hit,x,y);nodes.Add(n);return n;
        }
        var currentTag=current.Name==CurrentTask?.Entry?"任务入口 · 当前节点":"当前节点";
        var currentPoint=Node("focus",current,Short(current.Name),currentTag,x1,Center(0,1));
        foreach(var (g,i) in sideNodes.Select((g,i)=>(g,i))){
            var src=g.First().From;
            var n=Node("in"+i,src,Short(src.Name),src.File==current.File?"上游步骤":System.IO.Path.GetFileName(src.RelativeFile),x0,Center(i,sideNodes.Length));
            foreach(var e in g)links.Add(new(n,currentPoint,e.Route,e.Order,e.Label));
        }
        GraphPoint? bridgePoint=null;
        foreach(var (g,i) in rightNodes.Select((g,i)=>(g,i))){
            var r=g.First().Row;
            var hit=r.Target is {} name?session.Resolve(name,current,CurrentTask):null;
            var desc=hit is null?(r.Target is null?"运行时目标":"目标未能唯一定位"):hit.File==current.File?"下游步骤":System.IO.Path.GetFileName(hit.RelativeFile);
            var n=Node("out"+i,hit,hit is null?r.Label:Short(hit.Name),desc,x2,Center(i,rightNodes.Length));
            if(expand&&bridge is not null&&hit?.Name==bridge.Name)bridgePoint=n;
            foreach(var e in g)links.Add(new(currentPoint,n,e.Route,e.Order,e.Row.Label));
        }
        if(expand&&bridgePoint is not null){
            var groups=further.GroupBy(x=>EdgeKey(x.Row),StringComparer.Ordinal).Take(max).ToArray();
            foreach(var (g,i) in groups.Select((g,i)=>(g,i))){
                var row=g.First().Row;
                if(row.Target==bridgePoint.Hit?.Name){foreach(var l in g)links.Add(new(bridgePoint,bridgePoint,l.Route,l.Order,l.Row.Label));continue;}
                if(row.Target==current.Name){foreach(var l in g)links.Add(new(bridgePoint,currentPoint,l.Route,l.Order,l.Row.Label));continue;}
                var hit=row.Target is {} name?session.Resolve(name,current,CurrentTask):null;
                var n=Node("second"+i,hit,hit is null?row.Label:Short(hit.Name),hit is null?"运行时目标":"再下一步",x3,Center(i,groups.Length));
                foreach(var l in g)links.Add(new(bridgePoint,n,l.Route,l.Order,l.Row.Label));
            }
        }
        foreach(var l in self)links.Add(new(currentPoint,currentPoint,l.Route,l.Order,l.Row.Label));
        var canvas=new Canvas{Width=Width,Height=bodyHeight,Background=Token("WbSurfaceSubtleBg","#F8FAFC")};
        SolidColorBrush edgeBlue=new(Color.Parse("#2563EB")), fail=new(Color.Parse("#A34D05")), special=new(Color.Parse("#7846A8"));
        static string N(double d)=>d.ToString("0.##",CultureInfo.InvariantCulture);
        static string P(double x,double y)=>N(x)+","+N(y);
        void At(Control v,double x,double y){Canvas.SetLeft(v,x);Canvas.SetTop(v,y);canvas.Children.Add(v);}
        void Heading(string title,double x){var a=Hint(title);At(a,x,16);}
        if(sideNodes.Length>0)Heading("上游来源",x0);
        Heading("选中步骤",x1);Heading("下一步与异常处理",x2);
        if(expand)Heading("再下一层",x3);
        foreach(var g in links.GroupBy(e=>(e.From.Id,e.To.Id))){
            var items=g.ToArray();
            foreach(var (e,j) in items.Select((e,j)=>(e,j))){
                bool back=e.Label.Contains("[JumpBack]",StringComparison.OrdinalIgnoreCase);
                bool symbolic=e.Label.Contains("[Anchor]",StringComparison.OrdinalIgnoreCase);
                bool error=e.Route=="on_error";
                var paint=back||symbolic?special:error?fail:edgeBlue;
                var xStart=e.From.X+w;var xEnd=e.To.X-3;
                var offset=items.Length>1?(j-(items.Length-1)/2.0)*13:0;
                var yStart=e.From.Y+h/2+offset;var yEnd=e.To.Y+h/2+offset;
                string path;double tx,ty,arrowX,arrowY;var fromLeft=true;
                if(e.From.Id==e.To.Id){
                    var top=e.From.Y-34-j*9;
                    path=$"M {P(e.From.X+w*0.75,e.From.Y+1)} C {P(e.From.X+w*0.75,top)} {P(e.From.X+w*0.24,top)} {P(e.From.X+w*0.24,e.From.Y-3)}";
                    tx=e.From.X+w*0.39;ty=top-4;arrowX=e.From.X+w*0.24;arrowY=e.From.Y-3;
                }else if(xEnd<=xStart){
                    var top=Math.Max(40,Math.Min(e.From.Y,e.To.Y)-28);
                    path=$"M {P(e.From.X+8,e.From.Y)} C {P(e.From.X-18,top)} {P(e.To.X+w+32,top)} {P(e.To.X+w+3,e.To.Y+h/2)}";
                    tx=(e.From.X+e.To.X+w)/2;ty=top-8;arrowX=e.To.X+w+3;arrowY=e.To.Y+h/2;fromLeft=false;
                }else {
                    var midX=(xStart+xEnd)/2;
                    path=$"M {P(xStart,yStart)} C {P(midX,yStart)} {P(midX,yEnd)} {P(xEnd,yEnd)}";
                    tx=midX-27;ty=(yStart+yEnd)/2-11;arrowX=xEnd;arrowY=yEnd;
                }
                var line=new Avalonia.Controls.Shapes.Path{Data=Geometry.Parse(path),Stroke=paint,StrokeThickness=1.65,IsHitTestVisible=false};
                if(error||back||symbolic)line.StrokeDashArray=new Avalonia.Collections.AvaloniaList<double>{4,3};
                canvas.Children.Add(line);
                var points=e.From.Id==e.To.Id
                    ?new[]{new Point(arrowX,arrowY),new Point(arrowX-4,arrowY-8),new Point(arrowX+4,arrowY-8)}
                    :new[]{new Point(arrowX,arrowY),new Point(arrowX+(fromLeft?-8:8),arrowY-4),new Point(arrowX+(fromLeft?-8:8),arrowY+4)};
                canvas.Children.Add(new Polygon{Points=points,Fill=paint,IsHitTestVisible=false});
                var text=Text(e.From.Id==e.To.Id?(error?"失败循环":"循环"):(back?"回跳 ":symbolic?"锚点 ":error?"失败 ":"成功 ")+e.Order,11,true);
                text.Foreground=paint;
                // Label the edge near its target when several fan out, keeping labels apart.
                if(e.From.Id!=e.To.Id&&e.To.Id!="focus"&&fromLeft){tx=xEnd-59;ty=yEnd-12;}
                At(new Border{Child=text,Background=Token("WbSurfaceBg","#FFFFFF"),CornerRadius=new CornerRadius(4),Padding=new Thickness(4,2),IsHitTestVisible=false},tx,ty);
            }
        }
        foreach(var n in nodes){
            var title=Text(n.Name,14,true);title.TextTrimming=TextTrimming.CharacterEllipsis;title.TextWrapping=TextWrapping.NoWrap;title.MaxWidth=146;
            var detail=Hint(n.Detail);
            var selected=n.Id=="focus";
            var body=V(3,title,detail);
            var card=Box(body,selected?Token("WbSelectedBg","#EFF6FF"):Token("WbSurfaceBg","#FFFFFF"),new Thickness(10,7));
            card.Width=w;card.Height=h;if(selected){card.BorderBrush=Blue;card.BorderThickness=new Thickness(1.5);}
            if(n.Hit is {} hit){
                var b=Btn("");b.Classes.Add("wbGhost");b.Padding=default;b.Content=card;
                b.Click+=(_,_)=>{CloseGraph();Select(hit,true);};
                ToolTip.SetTip(b,hit.Name+(selected?" · 返回编辑":" · 点击打开"));At(b,n.X,n.Y);
            }else At(card,n.X,n.Y);
        }
        var backButton=Btn("返回节点编辑");backButton.Click+=(_,_)=>CloseGraph();
        var header=new DockPanel{LastChildFill=true};
        DockPanel.SetDock(backButton,Dock.Right);header.Children.Add(backButton);
        header.Children.Add(V(4,Text("关系图 · "+Short(current.Name),18,true),Hint("静态连线 · 不是实机运行轨迹")));
        var legend=H(Hint("蓝色实线：下一步"),Hint("橙色虚线：异常处理"),Hint("紫色虚线：回跳或锚点"),Hint("线上数字：检查顺序"));
        var graphScroll=new ScrollViewer{Content=canvas,HorizontalScrollBarVisibility=Avalonia.Controls.Primitives.ScrollBarVisibility.Auto};
        var panel=new Grid{RowDefinitions=new("Auto,Auto,*,Auto"),Margin=new Thickness(10)};
        panel.Children.Add(Box(header));var key=Box(legend,null,new Thickness(9,5));key.Margin=new Thickness(0,5,0,5);Grid.SetRow(key,1);panel.Children.Add(key);
        Grid.SetRow(graphScroll,2);panel.Children.Add(graphScroll);
        var tail=Hint(sideNodes.Length>=max||rightNodes.Length>=max?"只显示前 10 个同类步骤；点节点可继续查看。":"点节点返回编辑；锚点的实际目标由运行时决定。");tail.Margin=new Thickness(2,7,0,0);Grid.SetRow(tail,3);panel.Children.Add(tail);
        graphHost.Child=panel;main.IsVisible=false;graphHost.IsVisible=true;
    }
}