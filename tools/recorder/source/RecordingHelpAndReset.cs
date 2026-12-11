
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace MBCCtools.Recorder;
public sealed partial class MainWindow
{
    private void BindHelp(string name,string content)
    {
        var toggle=Get<Button>(name);
        var help=Get<Border>(content);
        toggle.Click+=(_,_)=>{
            help.IsVisible=!help.IsVisible;
            toggle.Classes.Set("chosen",help.IsVisible);
        };
    }

    private enum ClearDraftChoice { Cancel, Save, Discard }
    private Task ConfirmClearDraftAsync()=>ConfirmClearDraftAsync(AskToClearDraft,TrySaveProjectAsync);

    private async Task ConfirmClearDraftAsync(Func<Task<ClearDraftChoice>> choose,Func<Task<bool>> save)
    {
        if(recording||project.Steps.Count==0)return;
        Sync();
        var choice=await choose();
        if(choice==ClearDraftChoice.Cancel)return;
        // Canceling the file picker or a failed save must leave the draft in place.
        if(choice==ClearDraftChoice.Save&&!await save())return;
        ResetDraft();
    }

    private Task<ClearDraftChoice> AskToClearDraft()
    {
        var cancel=WorkbenchBridge.ActionButton("取消");
        var save=WorkbenchBridge.ActionButton("保存后清空",true);
        var clear=WorkbenchBridge.ActionButton("直接清空");
        cancel.IsCancel=true;
        var status=dirty?"有未保存的修改。建议先保存录制工程。":"已保存的录制工程不会被删除。";
        var layout=new StackPanel{Spacing=12,Margin=new Thickness(18)};
        layout.Children.Add(WorkbenchBridge.Text($"清空这 {project.Steps.Count} 步？",20,true));
        layout.Children.Add(WorkbenchBridge.Text(status+" 已登记到 MBCCtools 的任务不受影响。"));
        layout.Children.Add(WorkbenchBridge.Row(cancel,clear,save));
        var window=WorkbenchBridge.Skin(new Window{
            Title="清空当前草稿",Width=480,SizeToContent=SizeToContent.Height,
            Content=layout,WindowStartupLocation=WindowStartupLocation.CenterOwner,ShowInTaskbar=false
        });
        cancel.Click+=(_,_)=>window.Close(ClearDraftChoice.Cancel);
        clear.Click+=(_,_)=>window.Close(ClearDraftChoice.Discard);
        save.Click+=(_,_)=>window.Close(ClearDraftChoice.Save);
        window.Opened+=(_,_)=>cancel.Focus();
#if RECORDER_HEADLESS
        ClearDialogForTest=window;
#endif
        return window.ShowDialog<ClearDraftChoice>(this);
    }

    private void ResetDraft()
    {
        // Keep the device, project connection and add-before context, not the old steps or screenshots.
        var previous=project;
        project=new Project{Scale=previous.Scale,Pixels=previous.Pixels};
        if(insertion is not null)project.Entry="片段_"+Guid.NewGuid().ToString("N")[..10];
        Get<TextBox>("Entry").Text=project.Entry;
        Get<Expander>("Advanced").IsExpanded=false;
        startedCount=0;recordAfterIndex=null;previewFailures=0;
        drawing="roi";dragStart=null;checkedBox=null;gesture.Clear();
        Feedback("");dirty=false;Select(null);
        Note("草稿已清空。可以开始录制新步骤。");
    }
}
