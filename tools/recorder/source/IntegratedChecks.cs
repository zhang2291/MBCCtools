#if RECORDER_HEADLESS
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.Skia;
using Avalonia.Threading;
using Avalonia.VisualTree;
namespace MBCCtools.Recorder;

internal static class IntegratedChecks
{
    internal sealed class Device(Frame first,Frame second) : IRecorderDevice{
        internal readonly List<Pixel> Clicks=[];
        private int frame;
        public Frame Capture()=>frame++%2==0?first:second;
        public void Click(Pixel p)=>Clicks.Add(p);
        public void Dispose(){}
    }
    private sealed class PreviewFixture(Frame same,Frame different) : IRecorderDevice
    {
        private int captures;
        internal int Captures=>Volatile.Read(ref captures);
        public Frame Capture()
        {
            int attempt=Interlocked.Increment(ref captures);
            Thread.Sleep(90);
            if(attempt==2)throw new IOException("transient test failure");

            return attempt==1?new Frame((byte[])same.Png.Clone(),same.W,same.H):different;
        }
        public void Click(Pixel p)=>throw new InvalidOperationException("Preview sent input");
        public void Dispose(){}
    }
    private static void Require(bool value,string message){if(!value)throw new InvalidOperationException(message);}
    private static void Pump(){Dispatcher.UIThread.RunJobs();AvaloniaHeadlessPlatform.ForceRenderTimerTick();Dispatcher.UIThread.RunJobs();}
    private static void Until(Func<bool> done,string timeout){
        var watch=System.Diagnostics.Stopwatch.StartNew();
        while(!done()&&watch.ElapsedMilliseconds<6000){Pump();Thread.Sleep(10);}
        if(!done())throw new InvalidOperationException(timeout);
        Pump();
    }
    private static void Click(Button b){b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Pump();}
    private static void Shot(Window w,string outDir,string file){Pump();using var f=w.CaptureRenderedFrame()??throw new IOException("no screenshot");f.Save(Path.Combine(outDir,file));}
    private static void TestDraftBranches(MainWindow win,Project project,string outDir)
    {
        var first=project.Steps[0];var second=project.Steps[1];
        var third=project.Add(first.Shot,new(1000,550));
        var list=win.FindControl<ListBox>("Steps")!;
        win.ShowStepForTest(first);Pump();
        win.FindControl<TextBox>("TitleBox")!.Text="退出当前账号";Pump();
        Require(ReferenceEquals(list.SelectedItem,first)&&first.Title=="退出当前账号","rename lost selection or title");
        Require(list.GetVisualDescendants().OfType<TextBlock>().Any(t=>t.Text?.Contains("退出当前账号")==true),"list label failed live rename");
        var next=win.FindControl<StackPanel>("SuccessChoices")!;
        var error=win.FindControl<StackPanel>("RecoveryChoices")!;
        void Choose(StackPanel panel,string addName,string comboName,string title)
        {
            Click(panel.GetVisualDescendants().OfType<Button>().Single(b=>b.Name==addName));
            var combo=panel.GetVisualDescendants().OfType<ComboBox>().Single(b=>b.Name==comboName);
            var choice=combo.Items.Cast<object>().Single(x=>x.ToString()!.Contains(title));combo.SelectedItem=choice;Pump();
        }
        Choose(next,"AddSuccessChoice","ChooseSuccessStep",third.Title);
        Require(project.Targets(first,false,0).SequenceEqual([second.Id,third.Id]),"adding preserved default successor");
        Click(next.GetVisualDescendants().OfType<Button>().First(b=>b.IsEnabled&&b.Content as string=="↓"));
        Require(project.Targets(first,false,0).SequenceEqual([third.Id,second.Id]),"reorder must change runtime priority");
        Choose(error,"AddRecoveryChoice","ChooseRecoveryStep",third.Title);
        Require(project.Targets(first,true,0).SequenceEqual([third.Id]),"separate recovery");
        Shot(win,outDir,"录制页-分支与异常.png");
        using var memory=new MemoryStream(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(project,Project.Json));
        var opened=Project.LoadAsync(memory).GetAwaiter().GetResult();
        Require(opened.Version==3&&opened.Targets(opened.Steps[0],false,0).SequenceEqual([third.Id,second.Id]),"saved branch was lost");
        project.Remove(third);
        Require(project.Targets(first,true,0).Length==0&&project.Targets(first,false,0).SequenceEqual([second.Id]),"deleting a target erased unrelated route");
        win.ShowStepForTest(first);Pump();
        Console.WriteLine("PASS: live title in same list row, ordered branches, recovery, reopen, removal.");
    }
    internal static void Run(string fixture,string outDir)
    {
        AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
        Directory.CreateDirectory(outDir);
        var scratch=Path.Combine(Path.GetTempPath(),"mbcc-ux-accept-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        try{
            var pipeline=Path.Combine(scratch,"resource","base","pipeline");Directory.CreateDirectory(pipeline);
            File.Copy(Path.Combine(fixture,"interface.json"),Path.Combine(scratch,"interface.json"));
            foreach(var f in Directory.EnumerateFiles(Path.Combine(fixture,"resource","base","pipeline"),"*",SearchOption.AllDirectories)){
                var target=Path.Combine(pipeline,Path.GetRelativePath(Path.Combine(fixture,"resource","base","pipeline"),f));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);File.Copy(f,target);
            }
            var original=File.ReadAllBytes(Path.Combine(scratch,"interface.json"));
            var pix=SelfTests.MakeFixture();
            var a=ImageCodec.FromBytes(pix);
            byte[] secondary;
            using(var source=SkiaSharp.SKBitmap.Decode(pix)){
                source.SetPixel(40,40,SkiaSharp.SKColors.Yellow);
                using var encoded=source.Encode(SkiaSharp.SKEncodedImageFormat.Png,100);secondary=encoded.ToArray();
            }
            var b=ImageCodec.FromBytes(secondary);
            var fake=new Device(a,b);
            var win=new MainWindow();
            win.Show();Pump();
            var record=win.FindControl<Button>("RecordButton")!;
            var install=win.FindControl<Button>("InstallTask")!;
            Require(record.Classes.Contains("PrimaryBtn")&&!install.Classes.Contains("PrimaryBtn"),"begin primary action");
            foreach(var button in new[]{"OpenButton","SaveButton","RunDemo"})
            Require(win.FindControl<Button>(button) is {IsVisible:true} control&&control.GetVisualAncestors().All(x=>x.IsVisible),"draft command not visible: "+button);
        Require(!win.FindControl<Button>("RunDemo")!.IsEnabled,"empty project can run");
        using(var draft=new MemoryStream()){
            var saved=new Project{Entry="试跑草稿验收"};
            var loadedStep=saved.Add(ImageCodec.FromBytes(SelfTests.MakeFixture()),new(610,390));loadedStep.Title="载入以后才试跑";
            System.Text.Json.JsonSerializer.Serialize(draft,saved,Project.Json);
            draft.Position=0;
            var load=win.LoadDraft(draft);Until(()=>load.IsCompleted,"loading saved project did not finish");
            load.GetAwaiter().GetResult();
            Require(win.RecordingForTest.Steps.Single().Title==loadedStep.Title&&win.FindControl<Button>("RunDemo")!.IsEnabled&&fake.Clicks.Count==0,"loading draft did not restore or started device");
            var empty=new MemoryStream(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new Project(),Project.Json));
            var reset=win.LoadDraft(empty);Until(()=>reset.IsCompleted,"reset after draft load");
            reset.GetAwaiter().GetResult();empty.Dispose();
        }
        Require(win.FindControl<Button>("RecordingMore")?.Flyout is MenuFlyout menu&&menu.Items.Count==4,"secondary commands grouped");
            Shot(win,outDir,"录制页-空状态.png");
            win.Width=1100;win.Height=670;Pump();
            Shot(win,outDir,"录制页-最小尺寸.png");
            var bounds=record.TranslatePoint(new Point(record.Bounds.Width,record.Bounds.Height),win);
            Require(bounds is {} pt&&pt.X<=1100&&pt.Y<=670,"main action outside minimum window");
            win.Width=1360;win.Height=800;Pump();
            var help=new Window{Title="图解帮助",Width=800,Height=610,Content=WorkbenchGuide.Page(false,WorkbenchBridge.ActionButton("复制任务条目",false))};
            WorkbenchBridge.Skin(help);help.Show();Shot(help,outDir,"图解帮助.png");help.Close();
            Require(win.FindControl<TextBlock>("EmptySteps")!.IsVisible&&!win.FindControl<StackPanel>("Editor")!.IsVisible,"zero-step empty state");
            var previewButton=win.FindControl<Button>("PreviewButton")!;
            var status=win.FindControl<TextBlock>("Status")!;
            var preview=new PreviewFixture(a,b);int disabled=0;
            record.PropertyChanged+=(_,e)=>{if(e.Property==Button.IsEnabledProperty&&!record.IsEnabled)disabled++;};
            win.UsePreviewForTest(preview,a);
            var initialBitmap=win.FindControl<RecordingSurface>("Surface")!.Shot;
            var refreshing=win.RefreshPreviewForTest();Until(()=>refreshing.IsCompleted,"second continuous preview capture");
            Require(ReferenceEquals(initialBitmap,win.FindControl<RecordingSurface>("Surface")!.Shot),"identical frame was re-decoded");
            refreshing=win.RefreshPreviewForTest();Until(()=>refreshing.IsCompleted,"temporary preview failure");
            Require(status.Text?.Contains("正在重试")==true,"preview failure must be visible");
            Require(ReferenceEquals(initialBitmap,win.FindControl<RecordingSurface>("Surface")!.Shot),"transient issue cleared last image");
            refreshing=win.RefreshPreviewForTest();Until(()=>refreshing.IsCompleted,"recovered preview capture");
            Require(status.Text?.Contains("已恢复")==true,"preview must recover after transient error");
            Require(record.IsEnabled&&previewButton.IsEnabled&&disabled==0,"preview refresh toggled buttons");
            Require(!ReferenceEquals(initialBitmap,win.FindControl<RecordingSurface>("Surface")!.Shot),"changed screenshot was not displayed");
            win.UseDeviceForTest(fake);
            Until(()=>win.TestCanClick,"fresh initial screenshot");
            var surface=win.GetVisualDescendants().OfType<RecordingSurface>().Single();
            var position=surface.TranslatePoint(new Point(surface.Bounds.Width/2,surface.Bounds.Height/2),win)!.Value;
            win.MouseDown(position,MouseButton.Left,RawInputModifiers.None);win.MouseUp(position,MouseButton.Left,RawInputModifiers.None);
            Until(()=>win.TestCanClick&&fake.Clicks.Count==1,"first recording action");
            win.MouseDown(position,MouseButton.Left,RawInputModifiers.None);win.MouseUp(position,MouseButton.Left,RawInputModifiers.None);
            Until(()=>win.TestCanClick&&fake.Clicks.Count==2,"second recording action");
            Click(record);
            var recorded=win.RecordingForTest;
            Require(recorded.Steps.Count==2,"two steps added");
            Require(ReferenceEquals(recorded.Steps[0].Shot,a)&&ReferenceEquals(recorded.Steps[1].Shot,b)&&!a.Png.AsSpan().SequenceEqual(b.Png),"two distinct before-click screenshots");
            Require(!record.Classes.Contains("PrimaryBtn")&&!install.Classes.Contains("PrimaryBtn")&&win.FindControl<Button>("RunDemo")!.Classes.Contains("PrimaryBtn"),"single active primary action after recording");
            Shot(win,outDir,"录制页-停录后.png");
            int cancels=0;
            var trialPreview=new TrialPreviewWindow(()=>cancels++);
            trialPreview.Show();Pump();
            Require(!trialPreview.ShowsFrame,"preview should wait for its first frame");
            var previewClicks=fake.Clicks.Count;
            trialPreview.Publish(a);trialPreview.Publish(b);trialPreview.RefreshFrame();Pump();
            Require(trialPreview.ShowsFrame&&ReferenceEquals(trialPreview.Displayed,b)&&fake.Clicks.Count==previewClicks,"preview did not show newest frame safely");
            Shot(trialPreview,outDir,"试跑-模拟器画面.png");
            Click(trialPreview.StopButton);Click(trialPreview.StopButton);
            Require(cancels==1,"stop must be idempotent");
            trialPreview.Finish();Pump();Require(!trialPreview.ShowsFrame,"preview retained frame after closing");
            var first=recorded.Steps[0];var second=recorded.Steps[1];
            win.FindControl<ListBox>("Steps")!.SelectedItem=first;Pump();
            Click(win.FindControl<Button>("DownButton")!);
            Require(ReferenceEquals(recorded.Steps[0],second)&&ReferenceEquals(recorded.Steps[1],first),"move down failed");
            Click(win.FindControl<Button>("UpButton")!);
            Require(ReferenceEquals(recorded.Steps[0],first)&&ReferenceEquals(recorded.Steps[1],second),"move up failed");
            first.Roi=new(860,455,320,195);first.Crop=new(980,525,130,65);win.ShowStepForTest(first);
            var marks=win.FindControl<RecordingSurface>("Surface")!;
            Require(marks.Target is not null&&marks.Roi==first.Roi&&marks.Crop==first.Crop&&win.FindControl<WrapPanel>("MarkLegend")!.IsVisible,"three markers not displayed");
            Shot(win,outDir,"录制页-蓝黄绿标记.png");
            recorded.Entry="界面验收新任务";
            recorded.Steps[0].Kind="TemplateMatch";recorded.Steps[0].Crop=new(980,525,130,65);
            recorded.Steps[0].Roi=new(910,475,285,160);
            TestDraftBranches(win,recorded,outDir);
            var bundle=Pipeline.Build(recorded);
            Require(bundle.Issues.Count==0,"recognition fields export");
            var review=new RegistrationReview(scratch,recorded.Entry,bundle.Warnings,
                name=>Task.Run(()=>ProjectWriteback.NewTask(scratch,name,recorded,bundle)));
            var result=review.ShowDialog<ProjectWriteback?>(win);
            review.TaskName.Text="整体验收 · 新任务";
            Click(review.Next);
            Until(()=>review.Next.Content as string=="确认登记","registration preview did not load");
            Require(File.ReadAllBytes(Path.Combine(scratch,"interface.json")).AsSpan().SequenceEqual(original),"preview wrote to original");
            Shot(review,outDir,"登记任务-确认前.png");
            Click(review.Next);Until(()=>result.IsCompleted,"no registration result");
            var plan=result.GetAwaiter().GetResult()??throw new InvalidOperationException("missing registration plan");
            var history=Path.Combine(scratch,"undo-test");
            plan.Apply(history);
            var index=ProjectNavigation.Load(scratch);
            var added=index.Tasks.Single(t=>t.Name=="整体验收 · 新任务");
            Require(added.Entry==recorded.Entry,"entry not registered");
            using var newConfig=System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(Path.Combine(scratch,"interface.json")));
            Require(newConfig.RootElement.GetProperty("task").EnumerateArray().Any(t=>t.GetProperty("name").GetString()==added.Name&&!t.GetProperty("default_check").GetBoolean()),"task default must remain unchecked");
            Require(File.Exists(Path.Combine(scratch,"resource","base","image",recorded.Entry,"S1.png")),"template file missing");
            ProjectWriteback.Undo(history,scratch);
            Require(File.ReadAllBytes(Path.Combine(scratch,"interface.json")).AsSpan().SequenceEqual(original),"interface not restored byte-for-byte");
            Require(!File.Exists(Path.Combine(pipeline,recorded.Entry+".json")),"removed new pipeline");
            using var recognitionInput=new MemoryStream(a.Png,false);
            var oldFixture="""{"recognition":{"type":"TemplateMatch","param":{"template":"test.png","roi":[910,475,285,160]}},"action":"Click"}""";
            var templateDir=Path.Combine(scratch,"resource","base","image");Directory.CreateDirectory(templateDir);
            File.WriteAllBytes(Path.Combine(templateDir,"test.png"),ImageCodec.Template(recorded.Steps[0],recorded));
            var checkedFrame=OldStepPreview.Check(a,oldFixture,Path.Combine(scratch,"resource","base"));
            Require(checkedFrame.Found&&fake.Clicks.Count==2,"isolated old-step template recognition should not add clicks");
            var chosenStep=recorded.Steps[0];chosenStep.Target=new(1045,560);win.ShowStepForTest(chosenStep);Pump();
            var cropBefore=chosenStep.Crop;var roiBefore=chosenStep.Roi;var clickBefore=chosenStep.Target;
            var templates=TemplateProposal.Find(chosenStep.Shot!,clickBefore!.Value);
            Require(templates.Length is >=1 and <=3&&templates.All(t=>t.X>=0&&t.Y>=0&&t.X+t.W<=a.W&&t.Y+t.H<=a.H),"suggestions out of bounds");
            var edge=TemplateProposal.Find(a,new(0,0));
            Require(edge.Length>0&&edge.All(t=>t.X>=0&&t.Y>=0),"edge suggestions not clamped");
            Require(TemplateProposal.Find(a,new(-1,5)).Length==0,"invalid clicks should not be used");
            var sample=TemplateProposal.Find(a,new(1045,560));
            Require(sample.Length>=2,"fixture did not propose an actual image region");
            var suggestion=win.OpenTemplateProposalForTest(chosenStep,templates);
            var proposal=win.ProposalDialogForTest!;
            Shot(proposal,outDir,"录制页-建议模板.png");
            Click(proposal.GetVisualDescendants().OfType<Button>().Single(x=>x.Content as string=="取消"));
            Require(suggestion.GetAwaiter().GetResult() is null&&chosenStep.Crop==cropBefore,"cancel replaced existing crop");
            win.ApplyTemplateForTest(chosenStep,templates[0]);
            Require(chosenStep.Crop==templates[0]&&chosenStep.Roi==roiBefore&&chosenStep.Target==clickBefore&&fake.Clicks.Count==2,"proposed template affected ROI, click or device");
            Console.WriteLine("PASS: bounded candidates, explicit chooser and cancellation, preserves ROI and point.");
            var clear=win.FindControl<Button>("ClearDraftButton")!;
            Require(clear.IsEnabled,"clear action disabled with draft");
            var nextHelp=win.FindControl<Button>("NextHintButton")!;
            var errorHelp=win.FindControl<Button>("RecoveryHintButton")!;
            Click(nextHelp);
            Require(win.FindControl<Border>("NextHint")!.IsVisible,"click to show next help");
            Click(nextHelp);
            Require(!win.FindControl<Border>("NextHint")!.IsVisible,"click again to hide next help");
            Click(errorHelp);
            Require(win.FindControl<Border>("RecoveryHint")!.IsVisible,"click to show recovery help");
            Shot(win,outDir,"录制页-异常处理提示.png");
            Click(errorHelp);
            var saveAborted=win.TestAbortClearSave();Until(()=>saveAborted.IsCompleted,"cancel save before clear");
            Require(win.RecordingForTest.Steps.Count==2,"canceling save cleared draft");
            Click(clear);Until(()=>win.ClearDialogForTest is {IsVisible:true},"clear confirmation");
            var confirm=win.ClearDialogForTest!;
            Shot(confirm,outDir,"清空当前草稿确认.png");
            Click(confirm.GetVisualDescendants().OfType<Button>().Single(b=>b.Content as string=="取消"));
            Require(win.RecordingForTest.Steps.Count==2,"canceling confirmation cleared draft");
            Click(clear);Until(()=>win.ClearDialogForTest is {IsVisible:true},"second clear confirmation");
            confirm=win.ClearDialogForTest!;
            Click(confirm.GetVisualDescendants().OfType<Button>().Single(b=>b.Content as string=="直接清空"));
            Until(()=>win.RecordingForTest.Steps.Count==0,"confirm must reset draft");
            Require(!clear.IsEnabled&&win.FindControl<ListBox>("Steps")!.ItemCount==0&&win.FindControl<RecordingSurface>("Surface")!.Frame is null,"clear did not reset steps, screenshot or button state");
            Require(fake.Clicks.Count==2&&File.ReadAllBytes(Path.Combine(scratch,"interface.json")).AsSpan().SequenceEqual(original),"clear touched the device or registered tasks");
            Click(win.FindControl<Button>("AddButton")!);
            Require(win.RecordingForTest.Steps.Single().Id==1,"fresh draft did not restart numbering");
            Console.WriteLine("PASS: inline help and true confirmation, cancel/save-cancel preserves draft, reset has no device/file effects.");
            win.CloseForTest();Pump();
            Console.WriteLine("PASS: recorder input in actual Avalonia canvas (2 different before-click frames), one active primary, real registration preview + index + template + byte-identical undo; Maa old-step recognition, no device input.");
        }finally{Directory.Delete(scratch,true);}
    }
}
public sealed partial class MainWindow
{
    internal void UseDeviceForTest(IRecorderDevice fixture)
    {
        active?.Dispose();active=fixture;recording=true;startedCount=project.Steps.Count;live=false;
        var shot=fixture.Capture();Present(shot);gesture.SetPreview(shot);Update();
    }
    internal void UsePreviewForTest(IRecorderDevice fixture,Frame initial)
    {
        timer.Stop();active=fixture;Present(initial);gesture.SetPreview(initial);live=true;Update();
    }
    internal Task RefreshPreviewForTest()=>RefreshPreviewAsync();
    internal Window? ProposalDialogForTest {get;private set;}
    internal Task<Region?> OpenTemplateProposalForTest(Step s,Region[] boxes)=>ChooseTemplateProposal(s.Shot!,s.Target!.Value,boxes,s);
    internal void ApplyTemplateForTest(Step s,Region crop)=>ApplyTemplateProposal(s,crop);
    internal Window? ClearDialogForTest {get;private set;}
    internal Task TestAbortClearSave()=>ConfirmClearDraftAsync(()=>Task.FromResult(ClearDraftChoice.Save),()=>Task.FromResult(false));
    internal void ShowStepForTest(Step s)=>Select(s);
    internal Project RecordingForTest=>project;
    internal bool TestCanClick=>!busy&&gesture.Ready;
    internal void CloseForTest(){closingWithApproval=true;Close();}
}
#endif