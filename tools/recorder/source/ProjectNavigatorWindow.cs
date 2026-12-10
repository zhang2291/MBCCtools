using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace MBCCtools.Recorder;
internal sealed class ProjectNavigatorWindow:Window
{
    private readonly ProjectNavigation project;
    private readonly TextBox query=new(){Watermark="输节点名、按钮文字或模板名，例如 领取"};
    private readonly ComboBox task=new(){MinWidth=248,MaxWidth=440};
    private readonly ListBox hits=new();
    private readonly TextBlock route=new(){TextWrapping=TextWrapping.Wrap,LineHeight=24};
    private readonly TextBlock location=new(){TextWrapping=TextWrapping.Wrap};
    private readonly TextBlock hint=new(){TextWrapping=TextWrapping.Wrap};
    private readonly Button open=new(){Content="直接打开这个节点",IsEnabled=false};
    private sealed record Mode(string Label,ProjectTask? Task){public override string ToString()=>Label;}
    private readonly DispatcherTimer searchTimer=new(){Interval=TimeSpan.FromMilliseconds(180)};
    public ProjectNavigatorWindow(ProjectNavigation data,string initialName,Func<Task> chooseProject,Func<Task> chooseFile)
    {
        project=data;Title="在 MBCCtools 找步骤";Width=1050;Height=705;MinWidth=800;MinHeight=545;
        WindowStartupLocation=WindowStartupLocation.CenterOwner;ShowInTaskbar=false;
        var container=new Grid{Margin=new Thickness(20),RowDefinitions=new("Auto,*,Auto"),ColumnDefinitions=new("*,14,1.05*")};
        var header=new StackPanel{Spacing=7,Margin=new Thickness(0,0,0,13)};
        header.Children.Add(new TextBlock{Text="从任务入口自动找节点",FontSize=23,FontWeight=FontWeight.SemiBold});
        header.Children.Add(new TextBlock{Text=project.Root,TextWrapping=TextWrapping.Wrap});
        var top=new WrapPanel{ItemSpacing=8,LineSpacing=5};
        var projectButton=new Button{Content="换项目"};var fileButton=new Button{Content="直接打开单个 JSON"};
        top.Children.Add(projectButton);top.Children.Add(fileButton);top.Children.Add(task);
        header.Children.Add(top);header.Children.Add(query);
        Grid.SetColumnSpan(header,3);container.Children.Add(header);
        container.Children.Add(hits);Grid.SetRow(hits,1);
        var detail=new StackPanel{Spacing=10};
        detail.Children.Add(new TextBlock{Text="从入口走到这里",FontWeight=FontWeight.SemiBold,FontSize=19});
        detail.Children.Add(new Border{Background=new SolidColorBrush(Color.Parse("#ECE8FA")),Padding=new Thickness(10),CornerRadius=new CornerRadius(8),Child=route});
        detail.Children.Add(location);
        detail.Children.Add(hint);
        detail.Children.Add(new TextBlock{Text="普通箭头表示 next。失败、带标记的跳转会单独标出。路径是静态分析，不表示实机一定经过这里。",TextWrapping=TextWrapping.Wrap});
        var scroll=new ScrollViewer{Content=detail};container.Children.Add(scroll);Grid.SetRow(scroll,1);Grid.SetColumn(scroll,2);
        var footer=new StackPanel{HorizontalAlignment=HorizontalAlignment.Right,Orientation=Orientation.Horizontal,Spacing=9,Margin=new Thickness(0,11,0,0)};
        footer.Children.Add(open);var done=new Button{Content="关闭"};footer.Children.Add(done);
        container.Children.Add(footer);Grid.SetRow(footer,2);Grid.SetColumnSpan(footer,3);
        Content=container;open.Classes.Add("primary");
        projectButton.Click+=async (_,_)=>{Close();await chooseProject();};
        fileButton.Click+=async (_,_)=>{Close();await chooseFile();};
        open.Click+=async (_,_)=>await OpenSelected();
        done.Click+=(_,_)=>Close();
        var modes=new[]{new Mode("全部节点",null)}.Concat(project.Tasks.Select(t=>new Mode(t.ToString(),t))).ToArray();
        task.ItemsSource=modes;
        task.SelectedIndex=0;
        query.Text=initialName;
        query.TextChanged+=(_,_)=>{searchTimer.Stop();searchTimer.Start();};
        task.SelectionChanged+=(_,_)=>Refresh();
        searchTimer.Tick+=(_,_)=>{searchTimer.Stop();Refresh();};
        hits.SelectionChanged+=(_,_)=>Preview();
        Closed+=(_,_)=>searchTimer.Stop();
        Refresh();
    }
    private void Refresh()
    {
        var matches=project.Find((task.SelectedItem as Mode)?.Task,query.Text??"");
        hits.ItemsSource=matches;
        hits.SelectedIndex=matches.Length>0?0:-1;
        Preview();
    }
    private void Preview()
    {
        if(hits.SelectedItem is not RouteHit hit)
        {
            open.IsEnabled=false;route.Text="没有匹配的节点。试试选「全部节点」或换一个关键词。";location.Text="";
            hint.Text=$"已索引 {project.FileCount} 个 Pipeline 文件"+(project.SkippedCount>0?$"；有 {project.SkippedCount} 个项目未能读取或触及索引上限。":"。");return;
        }
        open.IsEnabled=true;
        route.Text=hit.Trail;location.Text="所在文件："+hit.Hit.RelativeFile;
        hint.Text=hit.Ambiguous?"有同名节点或同名路径候选，请核对文件后再打开。工具不会替你定一个。":"打开后可改节点常用字段，另存副本。";
    }
    private async Task OpenSelected()
    {
        if(hits.SelectedItem is not RouteHit hit)return;
        try{
            open.IsEnabled=false;
            var f=hit.Hit.File;
            if(new FileInfo(f).Length>ExistingPipeline.MaxBytes)throw new InvalidDataException("现有文件超过 16 MiB，请重开项目查看。");
            var bytes=await File.ReadAllBytesAsync(f);
            var d=new ExistingPipeline(bytes);
            if(!d.NodeNames.Contains(hit.Hit.Name,StringComparer.Ordinal)){hint.Text="节点在索引后改名了。请重新打开项目。";return;}
            await new ExistingPipelineWindow(d,f,hit.Hit.Name).ShowDialog(this);
        }catch(Exception e){hint.Text=e.Message;}
        finally{open.IsEnabled=true;}
    }
}
