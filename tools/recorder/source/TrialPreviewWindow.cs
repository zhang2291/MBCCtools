using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace MBCCtools.Recorder;

internal sealed class TrialPreviewWindow : Window
{
    private readonly Image screen=new(){Name="TrialScreen",Stretch=Stretch.Uniform,IsHitTestVisible=false};
    private readonly TextBlock placeholder=WorkbenchBridge.Text("正在连接模拟器并等待第一帧…");
    private readonly TextBlock caption=WorkbenchBridge.Text("只读画面，跟随试跑截图刷新。",13);
    private readonly DispatcherTimer timer=new(){Interval=TimeSpan.FromMilliseconds(180)};
    private readonly Button stop=WorkbenchBridge.ActionButton("停止试跑",true);
    private Frame? pending;
    private Frame? displayed;
    private Bitmap? bitmap;
    private bool closed,stopping;
    internal TrialPreviewWindow(Action cancel)
    {
        WorkbenchBridge.Skin(this);
        Title="试跑中";Width=920;Height=680;MinWidth=540;MinHeight=390;ShowInTaskbar=false;
        WindowStartupLocation=WindowStartupLocation.CenterOwner;
        var layout=new Grid{RowDefinitions=new("Auto,*,Auto"),Margin=new Thickness(18),RowSpacing=12};
        var title=new StackPanel{Spacing=4};
        title.Children.Add(WorkbenchBridge.Text("模拟器画面",20,true));title.Children.Add(caption);
        layout.Children.Add(title);
        var preview=new Grid{ClipToBounds=true};
        placeholder.HorizontalAlignment=HorizontalAlignment.Center;placeholder.VerticalAlignment=VerticalAlignment.Center;
        preview.Children.Add(screen);preview.Children.Add(placeholder);
        var surface=WorkbenchBridge.Card(preview);Grid.SetRow(surface,1);layout.Children.Add(surface);
        var foot=WorkbenchBridge.Row(stop);Grid.SetRow(foot,2);layout.Children.Add(foot);
        Content=layout;
        void Stop(){
            if(stopping)return;
            stopping=true;stop.IsEnabled=false;stop.Content="正在停止…";caption.Text="正在停止试跑，请稍等。";
            cancel();
        }
        stop.Click+=(_,_)=>Stop();Closing+=(_,e)=>{if(!closed){e.Cancel=true;Stop();}};
        timer.Tick+=(_,_)=>RefreshFrame();
        Opened+=(_,_)=>timer.Start();
        Closed+=(_,_)=>{timer.Stop();screen.Source=null;bitmap?.Dispose();bitmap=null;displayed=null;Interlocked.Exchange(ref pending,null);};
    }
    internal void Publish(Frame f)=>Interlocked.Exchange(ref pending,f);
    internal void RefreshFrame()
    {
        var frame=Interlocked.Exchange(ref pending,null);
        if(frame is null||!frame.Valid||displayed is {} prior&&prior.Png.AsSpan().SequenceEqual(frame.Png))return;
        Bitmap next;
        try{using var s=new MemoryStream(frame.Png,false);next=new Bitmap(s);}
        catch(ArgumentException){return;}
        catch(IOException){return;}
        catch(InvalidOperationException){return;}
        var old=bitmap;bitmap=next;displayed=frame;
        screen.Source=next;placeholder.IsVisible=false;old?.Dispose();
    }
    internal bool ShowsFrame=>screen.Source is not null;
    internal Frame? Displayed=>displayed;
    internal Button StopButton=>stop;
    internal void Finish(){closed=true;Close();}
}
