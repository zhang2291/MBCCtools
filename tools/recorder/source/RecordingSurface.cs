using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace MBCCtools.Recorder;
public sealed class RecordingSurface:Control
{
    public Bitmap? Shot {get;set;}
    public Frame? Frame {get;set;}
    public Region? Roi {get;set;}
    public Region? Crop {get;set;}
    public Region? Drag {get;set;}
    public Region? Match {get;set;}
    public Pixel? Target {get;set;}
    public Viewport View=>Frame is {} f?Viewport.Fit(Bounds.Width,Bounds.Height,f.W,f.H):default;
    static readonly IPen Blue=new Pen(new SolidColorBrush(Color.Parse("#A5A1FF")),2);
    static readonly IPen Yellow=new Pen(new SolidColorBrush(Color.Parse("#FFD175")),2);
    static readonly IPen Green=new Pen(new SolidColorBrush(Color.Parse("#7BF6B8")),2);
    static readonly IPen White=new Pen(Brushes.White,2);
    public override void Render(DrawingContext context)
    {
        base.Render(context);
        // Background provides a hit-testable surface, including letterboxing.
        context.FillRectangle(Brushes.Transparent,new(Bounds.Size));
        if(Shot is null||Frame is not {} f)return;
        var v=View;if(v.W<=0||v.H<=0)return;
        context.DrawImage(Shot,new Rect(0,0,Shot.Size.Width,Shot.Size.Height),new Rect(v.X,v.Y,v.W,v.H));
        var fx=v.W/f.W;var fy=v.H/f.H;
        RenderRect(Roi,Blue);RenderRect(Crop,Yellow);RenderRect(Drag,White);RenderRect(Match,Green);
        if(Target is {} p)context.DrawEllipse(null,Green,new Point(v.X+p.X*fx,v.Y+p.Y*fy),6,6);
        void RenderRect(Region? r,IPen pen){
            if(r is not {} b)return;
            context.DrawRectangle(null,pen,new Rect(v.X+b.X*fx,v.Y+b.Y*fy,Math.Max(1,b.W*fx),Math.Max(1,b.H*fy)));
        }
    }
}
