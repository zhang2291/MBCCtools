#if RECORDER_HEADLESS
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Skia;
using Avalonia.Threading;
using Avalonia.VisualTree;
using System.Text.Json;
namespace MBCCtools.Recorder;
internal static class SingleScreenChecks
{
    private static void Check(bool condition,string item){if(!condition)throw new InvalidOperationException(item);}
    internal static void Run(string fixture,string deliver)
    {
        var scratch=Path.Combine(Path.GetTempPath(),"mbcc-single-screen-check-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);Directory.CreateDirectory(deliver);
        try{
            File.Copy(Path.Combine(fixture,"interface.json"),Path.Combine(scratch,"interface.json"));
            var folder=Path.Combine(scratch,"resource","base","pipeline");Directory.CreateDirectory(folder);
            foreach(var f in Directory.EnumerateFiles(Path.Combine(fixture,"resource","base","pipeline"),"*",SearchOption.AllDirectories)){
                var relative=Path.GetRelativePath(Path.Combine(fixture,"resource","base","pipeline"),f);
                var dest=Path.Combine(folder,relative);Directory.CreateDirectory(Path.GetDirectoryName(dest)!);File.Copy(f,dest);
            }
            var project=ProjectNavigation.Load(scratch);
            var task=project.Tasks.Single(t=>t.Entry=="仓库识别");
            var hit=project.Find(task,"保存汇总").Single(e=>e.Hit.Name=="仓库识别_保存汇总").Hit;
            var before=File.ReadAllBytes(hit.File);
            var codec=new ExistingPipeline(before);
            var field=codec.Fields(hit.Name).Single(f=>f.Name=="next");
            var verbatim=codec.GetValue(hit.Name,field).Value;
            var originalRows=WorkbenchSession.ReadRoutes(verbatim);
            var session=new WorkbenchSession(project);
            Check(session.EffectiveSummary(session.Resolve(originalRows[0].Target!,hit,task)!).Contains("公告"),"OCR summary");
            Check(session.EffectiveSummary(session.Resolve(originalRows[1].Target!,hit,task)!).Contains("主菜单.png"),"template summary");
            Check(WorkbenchSession.ReadRoutes(session.RouteValue(hit,"on_error")).Length==0,"error-free original");
            session.SetRoute(hit,"next",new[]{originalRows[1].Raw,originalRows[0].Raw,originalRows[2].Raw});
            Check(session.DirtyCount==1&&session.Changes().Single().Before==verbatim&&File.ReadAllBytes(hit.File).AsSpan().SequenceEqual(before),"draft changed original");
            session.Undo();Check(session.DirtyCount==0,"memory undo");
            session.SetRoute(hit,"next",new[]{originalRows[1].Raw,originalRows[0].Raw,originalRows[2].Raw});
            var plan=session.Plan();var dir=Path.Combine(scratch,"history");
            var roundtrip=new ExistingPipeline(plan.Edits.Single().After);
            roundtrip.SetValue(hit.Name,field,verbatim);
            Check(roundtrip.Content.Span.SequenceEqual(before),"unrelated bytes changed");
            plan.Apply(dir);
            Check(WorkbenchSession.ReadRoutes(new ExistingPipeline(File.ReadAllBytes(hit.File)).GetValue(hit.Name,field).Value)[0].Target==originalRows[1].Target,"write did not change priority");
            ProjectWriteback.Undo(dir,scratch);
            Check(File.ReadAllBytes(hit.File).AsSpan().SequenceEqual(before),"write undo not byte-identical");
            File.AppendAllText(hit.File,"\n ");
            bool rejected=false;try{plan.Apply(Path.Combine(scratch,"stale"));}catch(InvalidDataException){rejected=true;}
            Check(rejected,"stale preview should block");
            File.WriteAllBytes(hit.File,before);
            Console.WriteLine("PASS: real warehouse test, candidate metadata, in-memory undo, field diff, byte-identical untouched data, apply/rollback, external conflict.");


            var link=BranchInsert.Create(project,hit,"next",0);
            var recorded=new Project{Entry="离线验收片段"};
            var img=ImageCodec.FromBytes(SelfTests.MakeFixture());
            var first=recorded.Add(img,new(1050,560));first.Kind="TemplateMatch";first.Crop=new(980,525,135,62);first.Roi=new(910,475,285,160);
            var last=recorded.Add(img,new(1020,560));
            var insertion=link.Build(recorded);
            var ih=Path.Combine(scratch,"insert-history");insertion.Plan.Apply(ih);
            var linked=new ExistingPipeline(File.ReadAllBytes(hit.File));
            Check(WorkbenchSession.ReadRoutes(linked.GetValue(hit.Name,field).Value)[0].Target==insertion.First,"wrong head target");
            Check(WorkbenchSession.ReadRoutes(linked.GetValue(hit.Name,field).Value)[1].Target==originalRows[1].Target,"neighbor branch changed");
            var inserted=Path.Combine(folder,recorded.Entry+".json");var insertedDoc=new ExistingPipeline(File.ReadAllBytes(inserted));
            Check(WorkbenchSession.ReadRoutes(insertedDoc.GetValue(insertion.Last,insertedDoc.Fields(insertion.Last).Single(f=>f.Name=="next")).Value)[0].Target==link.Target,"wrong tail");
            Check(!ProjectNavigation.Load(scratch).Tasks.Any(t=>t.Entry==recorded.Entry),"splice registered standalone task");
            ProjectWriteback.Undo(ih,scratch);
            Check(!File.Exists(inserted)&&File.ReadAllBytes(hit.File).AsSpan().SequenceEqual(before),"splice undo not byte identical");
            var errorField=codec.Fields(hit.Name).Single(f=>f.Name=="on_error");
            var recover=BranchInsert.CreateRecovery(project,hit,task);
            var rescue=recover.Build(recorded,originalRows[0].Target);
            var standalone=recover.Build(recorded,null);
            var completion=new ExistingPipeline(standalone.Plan.Edits.Single(x=>x.Relative.EndsWith(recorded.Entry+".json")).After);
            Check(WorkbenchSession.ReadRoutes(completion.GetValue(standalone.Last,completion.Fields(standalone.Last).Single(x=>x.Name=="next")).Value).Length==0,"rescue must stop when no exit selected");
            Check(rescue.Before=="（未设置）"&&rescue.After.Contains(rescue.First)&&File.ReadAllBytes(hit.File).AsSpan().SequenceEqual(before),"recovery preview wrote to source");
            var registered=File.ReadAllBytes(Path.Combine(scratch,"interface.json"));
            string ei=Path.Combine(scratch,"save-recovery-history");
            rescue.Plan.Apply(ei);
            var recovered=new ExistingPipeline(File.ReadAllBytes(hit.File));
            Check(recovered.GetValue(hit.Name,field).Value==verbatim,"normal route changed");
            Check(WorkbenchSession.ReadRoutes(recovered.GetValue(hit.Name,errorField).Value).Single().Target==rescue.First,"recovery entry missing");
            var output=new ExistingPipeline(File.ReadAllBytes(inserted));
            Check(WorkbenchSession.ReadRoutes(output.GetValue(rescue.Last,output.Fields(rescue.Last).Single(x=>x.Name=="next")).Value).Single().Target==originalRows[0].Target,"recovery did not reconnect");
            Check(File.ReadAllBytes(Path.Combine(scratch,"interface.json")).AsSpan().SequenceEqual(registered),"rescue registered new task");
            ProjectWriteback.Undo(ei,scratch);
            Check(!File.Exists(inserted)&&File.ReadAllBytes(hit.File).AsSpan().SequenceEqual(before),"rescue undo fidelity");
            var oldRecovery=new ExistingPipeline(before);
            oldRecovery.SetValue(hit.Name,errorField,"[\"[JumpBack]仓库识别_返回主页\", {\"name\":\"仓库识别_确认主页\",\"jump_back\":true}]");
            try{
                File.WriteAllBytes(hit.File,oldRecovery.Content.ToArray());
                var updated=BranchInsert.CreateRecovery(ProjectNavigation.Load(scratch),hit,task).Build(recorded,null);
                var order=WorkbenchSession.ReadRoutes(updated.After);
                Check(order.Length==3&&order[0].Target==updated.First&&order[1].Label=="[JumpBack]仓库识别_返回主页"&&order[2].Raw.Contains("jump_back"),"existing recovery order or metadata lost");
                File.AppendAllText(hit.File,"\n ");
                bool conflict=false;try{updated.Plan.Apply(Path.Combine(scratch,"stale-rescue"));}catch(InvalidDataException){conflict=true;}
                Check(conflict&&!File.Exists(inserted),"stale recovery wrote assets");
            }finally{File.WriteAllBytes(hit.File,before);}
            Console.WriteLine("PASS: append rescue, preserve normal route and existing tagged recovery, explicit exit and exact rollback.");
            var hitPreview=OldStepPreview.Check(img,"{\"recognition\":\"DirectHit\",\"action\":\"Click\"}",Path.Combine(scratch,"resource","base"));
            Check(hitPreview.Found&&hitPreview.Detail.Contains("没有画面识别"),"DirectHit tested incorrectly");
            Console.WriteLine("PASS: guarded recorded segment, preserved neighboring candidate, return to original target, no independent task entry, atomic undo.");

            AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
            var win=new SingleScreenWorkbench(project,task.Entry,()=>Task.CompletedTask,()=>Task.CompletedTask,(_,_,_)=>Task.CompletedTask,()=>Task.FromResult(img));
            win.Show();Dispatcher.UIThread.RunJobs();
            win.Select(hit,false);Dispatcher.UIThread.RunJobs();
            void Pump(){AvaloniaHeadlessPlatform.ForceRenderTimerTick();Dispatcher.UIThread.RunJobs();}
            void Shot(string name){Pump();using var b=win.CaptureRenderedFrame()??throw new InvalidOperationException("frame unavailable");b.Save(Path.Combine(deliver,name));}
            void Click(Button b){b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Pump();}
            IEnumerable<TextBlock> Texts()=>win.GetVisualDescendants().OfType<TextBlock>();
            IEnumerable<Button> Buttons()=>win.GetVisualDescendants().OfType<Button>();
            Check(Texts().Any(x=>x.Text?.Contains("公告")==true),"same-screen OCR missing");
            Check(Texts().Any(x=>x.Text?.Contains("返回按钮.png")==true),"same-screen image missing");
            Check(Texts().Any(x=>x.Text=="未设置（超时或异常时直接停止）"),"on_error not visible simultaneously");
            Shot("v1.3-同屏分支.png");
            Click(Buttons().First(b=>b.Content as string=="↓"&&b.IsEnabled));
            var review=Buttons().Single(b=>b.Content as string=="预览写回 (1)");
            Check(review.IsEnabled,"draft count badge did not update");
            Click(review);
            Check(Buttons().Count(x=>x.IsVisible&&x.Classes.Contains("PrimaryBtn"))==1,"only drawer confirmation should be blue");
            Check(Texts().Any(x=>x.Text?.Contains(hit.Name+"  /  next")==true),"field diff not shown");
            Shot("v1.3-写回抽屉.png");
            Click(Buttons().First(b=>b.Content as string=="撤销"));
            Check(File.ReadAllBytes(hit.File).AsSpan().SequenceEqual(before),"unconfirmed UI changed file");
            win.Close();
            var startup=project.Tasks.Single(t=>t.Entry=="启动");
            var opening=project.Find(startup,"等待基础资源下载").First(x=>x.Hit.Name.Contains("等待基础资源下载",StringComparison.Ordinal)).Hit;
            BranchInsert? actualSeed=null;int launches=0;
            var startupWin=new SingleScreenWorkbench(project,startup.Entry,()=>Task.CompletedTask,()=>Task.CompletedTask,(_,_,seed)=>{launches++;actualSeed=seed;return Task.CompletedTask;},()=>Task.FromResult(img));
            startupWin.Show();Dispatcher.UIThread.RunJobs();startupWin.Select(opening,false);Pump();
            void Save(Window x,string name){Pump();using var bitmap=x.CaptureRenderedFrame()??throw new InvalidOperationException("no screenshot");bitmap.Save(Path.Combine(deliver,name));}
            Save(startupWin,"旧任务编辑.png");
            var record=startupWin.GetVisualDescendants().OfType<Button>().First(b=>b.Content as string=="录制新任务");
            Check(record.Flyout is null&&record.IsEnabled,"new recording must be direct");
            record.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Pump();
            Check(launches==1&&actualSeed is null,"new recording must not receive a branch");
            var recoveryButton=startupWin.GetVisualDescendants().OfType<Button>().Single(b=>b.Content as string=="录制补救步骤");
            recoveryButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Pump();
            Check(launches==2&&actualSeed is {IsRecoveryAddition:true}&&actualSeed.Upstream.Name==opening.Name,"recovery button needs selected source");
            Save(startupWin,"旧任务-录制补救入口.png");
            var used=startupWin.GetVisualDescendants().OfType<Button>().First(b=>b.Content as string=="在此步前加录"&&b.IsVisible);
            used.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Pump();
            Check(actualSeed is not null&&actualSeed.Upstream.Name==opening.Name&&actualSeed.Position==0,"inline insert did not use clicked branch");
            Check(startupWin.GetVisualDescendants().OfType<TextBlock>().Any(t=>t.Text=="回跳"),"special edge badge missing");
            Check(startupWin.GetVisualDescendants().OfType<TextBlock>().Any(t=>t.Text=="循环等待"),"self loop badge missing");
            Console.WriteLine("PASS: direct recording entry, inline insertion captures correct edge, special-edge semantics.");
            var graph=startupWin.GetVisualDescendants().OfType<Button>().First(b=>b.Content as string=="查看关系图");
            graph.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Pump();
            Check(startupWin.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().Count(x=>x.IsVisible&&x.StrokeThickness==1.65)>=5,"graph has no visible paths");
            Save(startupWin,"下载等待-关系图.png");
            var entry=project.Find(startup,"启动").First(x=>x.Hit.Name=="启动").Hit;
            startupWin.Select(entry,false);Pump();
            graph=startupWin.GetVisualDescendants().OfType<Button>().First(b=>b.Content as string=="查看关系图");
            graph.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Pump();
            Check(startupWin.GetVisualDescendants().OfType<TextBlock>().Any(x=>x.IsVisible&&x.Text=="再下一层"),"entry should show next-next branch");
            Save(startupWin,"启动-关系图.png");
            Console.WriteLine("PASS: graph renders native arrows, cycles and two-hop startup view.");
            startupWin.Close();
            var recorder=new MainWindow();recorder.Show();Save(recorder,"录制新任务.png");recorder.Close();
            Console.WriteLine("PASS: actual Avalonia views render both branch groups and field diff in the one window.");
        }finally{Directory.Delete(scratch,true);}
    }
}
#endif