using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
namespace MBCCtools.Recorder;
internal static class WorkbenchGuide
{
    private static Border Chip(string text,string bg="#EDE8FA",string fg="#49369A")
    {
        var v=WorkbenchBridge.Text(text,13,true);v.Foreground=new SolidColorBrush(Color.Parse(fg));
        return new Border{Background=new SolidColorBrush(Color.Parse(bg)),CornerRadius=new CornerRadius(6),Padding=new Thickness(8,4),Child=v};
    }
    private static Control Flow(params string[] labels)
    {
        var row=new WrapPanel{ItemSpacing=7,LineSpacing=6};
        foreach(var text in labels){if(row.Children.Count>0)row.Children.Add(new TextBlock{Text="→",VerticalAlignment=VerticalAlignment.Center});row.Children.Add(Chip(text));}
        return row;
    }
    private static Control Card(string label,params Control[] content)
    {
        var p=new StackPanel{Spacing=8};p.Children.Add(WorkbenchBridge.Text(label,17,true));
        foreach(var c in content)p.Children.Add(c);return WorkbenchBridge.Card(p);
    }
    private static Control Diagram()
    {
        var scene=new Canvas{Width=260,Height=104,Background=new SolidColorBrush(Color.Parse("#252238"))};
        void Put(Control c,int x,int y){Canvas.SetLeft(c,x);Canvas.SetTop(c,y);scene.Children.Add(c);}
        var label=WorkbenchBridge.Text("示意：领取任务奖励",14,true);label.Foreground=Brushes.White;
        Put(label,16,10);
        Put(new Border{Width=195,Height=58,BorderThickness=new Thickness(2),BorderBrush=new SolidColorBrush(Color.Parse("#64B9FF")),CornerRadius=new CornerRadius(6)},25,34);
        Put(new Border{Width=94,Height=34,Background=new SolidColorBrush(Color.Parse("#2563EB")),Child=new TextBlock{Text="领取",Foreground=Brushes.White,HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center}},64,45);
        Put(new Border{Width=58,Height=30,BorderThickness=new Thickness(2),BorderBrush=new SolidColorBrush(Color.Parse("#FFCF50"))},83,47);
        Put(new Border{Width=11,Height=11,CornerRadius=new CornerRadius(6),Background=new SolidColorBrush(Color.Parse("#69E39D"))},191,56);
        var legend=new StackPanel{Spacing=5};
        legend.Children.Add(Chip("蓝框 · 去哪里找","#E1F0FF","#245C93"));
        legend.Children.Add(Chip("黄框 · 拿哪块图去找","#FBEDCB","#7C5700"));
        legend.Children.Add(Chip("绿点 · 找到后点哪里","#DAF4E4","#195B3C"));
        var row=new WrapPanel{ItemSpacing=12,LineSpacing=7};row.Children.Add(scene);row.Children.Add(legend);return row;
    }
    public static Control Page(bool project,Button copy)
    {
        var panel=new StackPanel{Spacing=10,Margin=new Thickness(6)};
        if(!project){
            panel.Children.Add(Card("01  录一段",Flow("连接模拟器","开始录制","点右侧画面","停止")));
            panel.Children.Add(Card("02  在截图上标记",Diagram(),WorkbenchBridge.Text("试识别只看截图；从此步试跑会操作模拟器。",13)));
            panel.Children.Add(Card("03  改旧任务",Flow("选入口","搜步骤","编辑下一步","更新原任务")));
        }else{
            panel.Children.Add(Card("保存给自己",Flow("保存录制工程","下次从录制台打开")));
            panel.Children.Add(Card("加到主程序",Flow("登记到 MBCCtools","预览并确认","重开 MBCCtools")));
            panel.Children.Add(Card("修改已有任务",Flow("右键任务打开工作台","编辑步骤","更新原任务")));
            panel.Children.Add(new Expander{Header="高级：手动安装 ZIP",Content=Card("保留原目录结构",Flow("pipeline /","resource/base/pipeline /"),Flow("image /","resource/base/image /"),WorkbenchBridge.Text("把任务条目加到 interface.json 的 task 列表。",13),copy)});
        }
        return new ScrollViewer{Content=panel};
    }
}