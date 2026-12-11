using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;

namespace MBCCtools.Recorder;

internal sealed class RegistrationReview : Window
{
    internal TextBox TaskName {get;}
    internal Button Next {get;}
    private readonly TextBlock status=WorkbenchBridge.Text("");
    private readonly Func<string,Task<ProjectWriteback>> build;
    private readonly StackPanel preview=new(){Spacing=7};
    private ProjectWriteback? prepared;
    private bool busy;
    internal RegistrationReview(string root,string entry,IReadOnlyList<string> warnings,Func<string,Task<ProjectWriteback>> buildPlan)
    {
        build=buildPlan;
        Title="登记到 MBCCtools";Width=660;Height=515;MinWidth=520;MinHeight=420;
        WindowStartupLocation=WindowStartupLocation.CenterOwner;ShowInTaskbar=false;WorkbenchBridge.Skin(this);
        TaskName=new TextBox{Text=entry,MaxLength=100,Watermark="任务列表里的显示名称"};
        Next=WorkbenchBridge.ActionButton("预览登记",true);
        var stop=WorkbenchBridge.ActionButton("取消");
        var panel=new StackPanel{Spacing=10};
        panel.Children.Add(WorkbenchBridge.Text("登记新任务",21,true));
        panel.Children.Add(WorkbenchBridge.Text("任务名称",14,true));panel.Children.Add(TaskName);
        panel.Children.Add(WorkbenchBridge.Text($"项目：{root}\n入口：{entry} · 默认不勾选",13));
        foreach(var warn in warnings.Take(5))panel.Children.Add(WorkbenchBridge.Text(warn,13));
        panel.Children.Add(preview);panel.Children.Add(status);
        var grid=new Grid{Margin=new Thickness(16),RowDefinitions=new("*,Auto")};
        grid.Children.Add(WorkbenchBridge.Card(new ScrollViewer{Content=panel}));
        var row=WorkbenchBridge.Row(stop,Next);row.Margin=new Thickness(0,8,0,0);Grid.SetRow(row,1);grid.Children.Add(row);Content=grid;
        TaskName.TextChanged+=(_,_)=>Reset();
        stop.Click+=(_,_)=>Close(null);
        Next.Click+=async (_,_)=>await Advance();
        Reset();
    }
    private void Reset(){prepared=null;preview.Children.Clear();status.Text="此时还没有改项目文件。";Next.Content="预览登记";Next.IsEnabled=!busy&&!string.IsNullOrWhiteSpace(TaskName.Text);}
    private async Task Advance()
    {
        if(busy||string.IsNullOrWhiteSpace(TaskName.Text))return;
        if(prepared is not null){Close(prepared);return;}
        var name=TaskName.Text.Trim();
        busy=true;Next.IsEnabled=false;status.Text="正在检查重名和资源目录…";
        try{
            var result=await build(name);
            if(name!=TaskName.Text?.Trim()){Reset();return;}
            prepared=result;
            preview.Children.Add(WorkbenchBridge.Text("确认后会修改",15,true));
            foreach(var e in result.Edits.Take(9))preview.Children.Add(WorkbenchBridge.Text((e.Before is null?"新增  ":"修改  ")+e.Relative,13));
            if(result.Edits.Count>9)preview.Children.Add(WorkbenchBridge.Text($"还有 {result.Edits.Count-9} 个文件。",13));
            Next.Content="确认登记";
            status.Text="确认后才写入；写入后重新打开 MBCCtools，即可在主页添加。";
        }catch(Exception ex){status.Text=ex.Message;}
        finally{busy=false;Next.IsEnabled=!string.IsNullOrWhiteSpace(TaskName.Text);}
    }
}
