
// Portions adapted from MaaPipelineEditor Recorder segmentation (kqcoxn/MaaPipelineEditor,
// c01c01376dc9c80e5a7c36768f789c87f461a38a, Editor/src/features/recorder/segmentation.ts).
// Copyright (c) 2019, Google LLC. See the complete MIT notice in MPE-Recorder-LICENSE.txt.
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using SkiaSharp;

namespace MBCCtools.Recorder;
internal static class TemplateProposal
{
    internal static Region[] Find(Frame frame,Pixel point)
    {
        if(!frame.Valid||point.X<0||point.Y<0||point.X>=frame.W||point.Y>=frame.H)return [];
        var outer=Center(frame,point,320,200);
        var fallback=Center(frame,point,96,64);
        using var png=new MemoryStream(frame.Png,false);
        using var decoder=SKCodec.Create(png)??throw new InvalidDataException("无法解码截图。");
        if((long)frame.W*frame.H>16_000_000)throw new InvalidDataException("截图太大，不能自动建议模板。");
        using var bmp=SKBitmap.Decode(decoder)??throw new InvalidDataException("无法解码截图。");
        if(bmp.Width!=frame.W||bmp.Height!=frame.H)throw new InvalidDataException("截图尺寸异常。");
        var width=outer.W;var height=outer.H;
        if(width<8||height<8)return [];
        var borderR=new List<byte>(2*(width+height));var borderG=new List<byte>(borderR.Capacity);var borderB=new List<byte>(borderR.Capacity);
        var pixels=new SKColor[width*height];
        for(int y=0;y<height;y++)for(int x=0;x<width;x++){
            var c=bmp.GetPixel(outer.X+x,outer.Y+y);pixels[y*width+x]=c;
            if(x==0||y==0||x==width-1||y==height-1){borderR.Add(c.Red);borderG.Add(c.Green);borderB.Add(c.Blue);}
        }
        byte Median(List<byte> values){values.Sort();return values[values.Count/2];}
        int r=Median(borderR),g=Median(borderG),b=Median(borderB);
        var contrast=new byte[pixels.Length];
        for(int j=0;j<pixels.Length;j++){
            var c=pixels[j];contrast[j]=(byte)Math.Max(Math.Abs(c.Red-r),Math.Max(Math.Abs(c.Green-g),Math.Abs(c.Blue-b)));
        }
        var queue=new int[pixels.Length];var visited=new byte[pixels.Length];
        var proposals=new List<(Region bounds,double score)>();
        var cx=point.X-outer.X;var cy=point.Y-outer.Y;
        foreach(int threshold in new[]{6,16,32}){
            System.Array.Clear(visited);
            for(int i=0;i<contrast.Length;i++){
                if(visited[i]!=0||contrast[i]<threshold)continue;
                int head=0,tail=1,left=width,right=0,top=height,bottom=0;queue[0]=i;visited[i]=1;
                while(head<tail){
                    int position=queue[head++],x=position%width,y=position/width;
                    left=Math.Min(left,x);right=Math.Max(right,x);top=Math.Min(top,y);bottom=Math.Max(bottom,y);
                    if(x>0)Enqueue(position-1);if(x+1<width)Enqueue(position+1);
                    if(y>0)Enqueue(position-width);if(y+1<height)Enqueue(position+width);
                }
                int w=right-left+1,h=bottom-top+1;
                if(w<8||h<8||tail<20||w>12*h||h>12*w||left==0||top==0||right==width-1||bottom==height-1)continue;
                int dx=Math.Max(0,Math.Max(left-cx,cx-right)),dy=Math.Max(0,Math.Max(top-cy,cy-bottom));
                double distance=Math.Sqrt(dx*dx+dy*dy);if(distance>24)continue;
                int xx=Math.Max(0,left-2),yy=Math.Max(0,top-2);
                var proposed=new Region(outer.X+xx,outer.Y+yy,Math.Min(width,right+3)-xx,Math.Min(height,bottom+3)-yy);
                if(!proposals.Any(p=>Close(p.bounds,proposed)))proposals.Add((proposed,distance*1000+w*h));
                void Enqueue(int next){if(visited[next]==0&&contrast[next]>=threshold){visited[next]=1;queue[tail++]=next;}}
            }
        }
        return proposals.OrderBy(p=>p.score).Select(p=>p.bounds).Where(x=>!Close(x,fallback)).Take(2).Append(fallback).ToArray();
    }

    private static bool Close(Region a,Region b)=>Math.Abs(a.X-b.X)<=4&&Math.Abs(a.Y-b.Y)<=4&&Math.Abs(a.W-b.W)<=4&&Math.Abs(a.H-b.H)<=4;
    private static Region Center(Frame f,Pixel point,int width,int height){
        int w=Math.Min(f.W,width),h=Math.Min(f.H,height);
        return new(Math.Clamp(point.X-w/2,0,f.W-w),Math.Clamp(point.Y-h/2,0,f.H-h),w,h);
    }
}

public sealed partial class MainWindow
{
    private async Task SuggestTemplateAsync()
    {
        if(current is not {} step||step.Shot is not {} frame||step.Target is not {} point)return;
        Sync();
        var boxes=await Task.Run(()=>TemplateProposal.Find(frame,point));
        if(boxes.Length==0){Feedback("截图或点击点无效。请重截或手动裁模板。");return;}
        var choice=await ChooseTemplateProposal(frame,point,boxes,step);
        if(choice is not {} crop||current!=step||step.Shot!=frame)return;
        ApplyTemplateProposal(step,crop);
    }
    private void ApplyTemplateProposal(Step step,Region crop)
    {
        step.Crop=crop;step.ImportedTemplate=null;step.Kind="TemplateMatch";dirty=true;
        Edit(step);drawing="crop";Update();
        Feedback("已采用模板。识别范围和点击位置未改；可以点「试识别」。");
    }
    private Task<Region?> ChooseTemplateProposal(Frame frame,Pixel point,Region[] boxes,Step step)
    {
        using var png=new MemoryStream(frame.Png,false);
        var bitmap=new Bitmap(png);
        var surface=new RecordingSurface{Shot=bitmap,Frame=frame,Target=point,MinHeight=230};
        var menu=new ComboBox{ItemsSource=boxes.Select((b,i)=>i==boxes.Length-1?"点击附近":"轮廓 "+(i+1)).ToArray(),SelectedIndex=0};
        void Preview(){surface.Crop=menu.SelectedIndex>=0?boxes[menu.SelectedIndex]:null;surface.InvalidateVisual();}
        menu.SelectionChanged+=(_,_)=>Preview();Preview();
        var yes=WorkbenchBridge.ActionButton("用这个模板",true);
        var no=WorkbenchBridge.ActionButton("取消");no.IsCancel=true;
        var grid=new Grid{RowDefinitions=new("Auto,*,Auto"),Margin=new Thickness(15)};
        var top=new StackPanel{Spacing=6};
        top.Children.Add(WorkbenchBridge.Text(step.Crop is not null||step.ImportedTemplate is not null||step.Kind=="OCR"
            ?"采用后将替换现有识别模板或识别方式。原识别范围和点击位置保留。":"黄框是模板建议。采用后可先试识别，不会点击游戏。",13));
        top.Children.Add(menu);grid.Children.Add(top);
        Grid.SetRow(surface,1);grid.Children.Add(surface);
        var foot=WorkbenchBridge.Row(no,yes);Grid.SetRow(foot,2);grid.Children.Add(foot);
        var w=WorkbenchBridge.Skin(new Window{Title="建议模板",Width=620,Height=455,Content=WorkbenchBridge.Card(grid),WindowStartupLocation=WindowStartupLocation.CenterOwner,ShowInTaskbar=false});
#if RECORDER_HEADLESS
        ProposalDialogForTest=w;
#endif
        w.Closed+=(_,_)=>bitmap.Dispose();
        no.Click+=(_,_)=>w.Close();yes.Click+=(_,_)=>{if(menu.SelectedIndex>=0)w.Close((Region?)boxes[menu.SelectedIndex]);};
        return w.ShowDialog<Region?>(this);
    }
}
