
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Layout;

namespace MBCCtools.Recorder;
public sealed partial class MainWindow
{
    private sealed record RecoveryExit(string? Target)
    {
        public override string ToString()=>Target??"结束流程（不再接其他步骤）";
    }
    private async Task<RecoveryExit?> ChooseRecoveryExit(BranchInsert route)
    {
        var index=await Task.Run(()=>ProjectNavigation.Load(route.Root));
        var pool=index.RecoveryDestinations(route.Task??throw new InvalidOperationException("未选择已有任务。"));
        var find=new TextBox{Watermark="按步骤名搜索"};
        var results=new ListBox{MinHeight=185};
        var next=WorkbenchBridge.ActionButton("预览差异",true);next.IsEnabled=false;
        var cancel=WorkbenchBridge.ActionButton("返回草稿");
        var chosen=new TextBlock{Text="请选择结束后的去向。",TextWrapping=TextWrapping.Wrap};
        var stop=new RecoveryExit(null);
        void Filter(){
            string term=find.Text?.Trim()??"";
            results.ItemsSource=new[]{stop}.Concat(pool.Where(x=>term.Length==0||x.Name.Contains(term,StringComparison.OrdinalIgnoreCase)).Take(150).Select(x=>new RecoveryExit(x.Name))).ToArray();
            results.SelectedItem=null;
        }
        find.TextChanged+=(_,_)=>Filter();
        results.SelectionChanged+=(_,_)=>{
            var target=results.SelectedItem as RecoveryExit;
            next.IsEnabled=target is not null;
            chosen.Text=target?.Target is {} id
                ?id==route.Upstream.Name?"会回到出错步骤重试；请确认重试能退出。":"补救成功后接回「"+id+"」。"
                :target is null?"请选择结束后的去向。":"补救成功后结束当前任务。";
        };
        var pane=new Grid{RowDefinitions=new("Auto,*,Auto"),Margin=new Thickness(15)};
        var top=new StackPanel{Spacing=7};
        top.Children.Add(WorkbenchBridge.Text("补救完成后去哪？",20,true));
        top.Children.Add(WorkbenchBridge.Text("用于「"+route.Upstream.Name+"」的异常处理。",13));
        top.Children.Add(find);pane.Children.Add(top);
        Grid.SetRow(results,1);pane.Children.Add(results);
        var footer=new StackPanel{Spacing=8};footer.Children.Add(chosen);
        footer.Children.Add(WorkbenchBridge.Row(cancel,next));Grid.SetRow(footer,2);pane.Children.Add(footer);
        var win=WorkbenchBridge.Skin(new Window{Title="补救结束后的去向",Width=570,Height=460,Content=WorkbenchBridge.Card(pane),WindowStartupLocation=WindowStartupLocation.CenterOwner,ShowInTaskbar=false});
        cancel.IsCancel=true;cancel.Click+=(_,_)=>win.Close();next.Click+=(_,_)=>{if(results.SelectedItem is RecoveryExit exit)win.Close(exit);};
        Filter();return await win.ShowDialog<RecoveryExit?>(this);
    }
}
