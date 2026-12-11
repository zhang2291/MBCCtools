using Avalonia.Controls;

namespace MBCCtools.Recorder;
public sealed partial class MainWindow
{
    private BranchInsert? insertion;
    private void BuildRecordingMenu()
    {
        var menu=new MenuFlyout{Placement=PlacementMode.BottomEdgeAlignedRight};
        foreach(var name in new[]{"ExportButton","RecordAfterButton","UndoWritebackButton","HelpButton"}){
            var source=Get<Button>(name);
            var item=new MenuItem{Header=source.Content};
            item.Click+=(_,_)=>source.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            menu.Opening+=(_,_)=>{item.Header=source.Content;item.IsEnabled=source.IsEnabled&&source.IsVisible;};
            menu.Items.Add(item);
        }
        Get<Button>("RecordingMore").Flyout=menu;
    }
    private void RefreshRecordingPrimary()
    {
        bool canRegister=!busy&&!recording&&project.Steps.Count>0;
        var record=Get<Button>("RecordButton");var run=Get<Button>("RunDemo");
        record.Classes.Set("PrimaryBtn",!canRegister||recording);record.Classes.Set("SecondaryBtn",canRegister&&!recording);
        run.Classes.Set("PrimaryBtn",canRegister);run.Classes.Set("SecondaryBtn",!canRegister);
    }
    internal Task ShowRecording(Window owner,string root,BranchInsert? route)
    {
        live=false;gesture.Clear();
        var child=new MainWindow{linkedRoot=root,insertion=route,pickedAdb=pickedAdb};
        if(DeviceList.SelectedItem is DeviceChoice selected){
            child.DeviceList.ItemsSource=new[]{selected};
            child.DeviceList.SelectedIndex=0;
        }
        if(route is not null){
            child.Title="录制补充片段 · "+route.Upstream.Name;
            child.project.Entry="片段_"+Guid.NewGuid().ToString("N")[..10];
            child.Get<TextBox>("Entry").Text=child.project.Entry;
            child.Get<TextBlock>("RecordingTitle").Text=route.IsRecoveryAddition?"录制补救步骤":"在已有步骤前加录";
            child.Get<TextBlock>("RecordingPurpose").Text=route.IsRecoveryAddition
                ?$"用于「{route.Upstream.Name}」超时或失败时。停录后选择接回的位置。"
                :$"{route.Upstream.Name} → 新录片段 → {route.Target}。停录后预览接入，不新增任务。";
            child.Get<Button>("ExistingButton").IsVisible=false;
            child.Get<Button>("ExportButton").IsVisible=route.IsRecoveryAddition;
        }
        if(DeviceList.SelectedItem is DeviceChoice)
            child.Opened+=async (_,_)=>await child.Run(()=>child.ConnectPreviewAsync(false));
        child.Update();
        return child.ShowDialog(owner);
    }
    internal async Task<Frame> CaptureForWorkbench()
    {
        live=false;gesture.Clear();
        if(DeviceList.SelectedItem is DeviceChoice currentDevice)
            return await Task.Run(()=>{using var device=new MaaDevice(currentDevice);return device.Capture();});
        if(openedFromDesktop)throw new InvalidOperationException("没有选定模拟器。请先在录制页连接模拟器，或导入截图。");
        var found=await Task.Run(()=>MaaDevice.Discover(pickedAdb));
        if(found.Length!=1)throw new InvalidOperationException(found.Length==0?"没找到模拟器。可先导入截图。":"有多个设备。请先在录制台选定模拟器，再回到旧任务。");
        return await Task.Run(()=>{using var device=new MaaDevice(found[0]);return device.Capture();});
    }
    private async Task ConfirmRecordedOutput()
    {
        if(insertion is null){await AddToProject();return;}
        Sync();
        var route=insertion;
        var chosen=route.IsRecoveryAddition?await ChooseRecoveryExit(route):new RecoveryExit(route.Target);
        if(chosen is null)return;
        var planned=await Task.Run(()=>route.Build(project,chosen.Target));
        var field=route.Route=="on_error"?"异常处理":"下一步";
        var lines=$"{route.Upstream.Name} · {field}\n修改前：{planned.Before}\n修改后：{planned.After}\n"
            +$"录制片段：{project.Steps.Count} 步，入口「{planned.First}」负责识别。\n"
            +$"补救完成后：{chosen.Target??"结束流程"}。\n"
            +(route.IsRecoveryAddition?"优先识别新片段，原有补救保留原顺序。任务选项若覆盖异常处理，以生效选项为准。\n":"")
            +"不新增任务；补救步骤自身失败时不会自动接回。";
        var rollback=await WorkbenchBridge.Review(this,planned.Plan,"接入已有任务",lines);
        if(rollback is null)return;
        lastWriteback=rollback;insertion=null;
        Note("旧分支已接入。不会在任务列表新增条目；可撤销。");
        closingWithApproval=true;Close();
    }
}