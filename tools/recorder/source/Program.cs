using Avalonia;
#if RECORDER_HEADLESS
using Avalonia.Headless;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
#endif
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace MBCCtools.Recorder;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        #if RECORDER_HEADLESS
        if((args.Length==2||args.Length==3)&&args[0]=="--trial-preview-device-check"){
            try{
                var choice=MaaDevice.Discover().Single(d=>d.Device.AdbSerial==args[1]);
                using var device=new MaaDevice(choice);
                var first=device.Capture();
                if(args.Length==3)File.WriteAllBytes(args[2],first.Png);
                var draft=new Project{Entry="试跑只读验收"};
                var one=draft.Add(first);one.ClickAt="none";one.Delay=1100;
                var two=draft.Add(first);two.ClickAt="none";two.Delay=600;
                var built=Pipeline.Build(draft);
                if(built.Issues.Count>0||draft.Steps.Any(s=>s.ClickAt!="none"))throw new InvalidOperationException("not a read-only fixture");
                using var cts=new CancellationTokenSource(TimeSpan.FromSeconds(12));
                int frames=0;
                var status=DemoRun.Run(draft,built,draft.Entry,device,null,null,cts.Token,null,frame=>{if(frame.Valid)frames++;});
                Console.WriteLine($"{status}; frame size {first.W}x{first.H}; {frames} cached samples; no device input.");
                return frames>0&&status=="试跑完成"?0:1;
            }catch(Exception e){Console.Error.WriteLine(e);return 1;}
        }
        if(args.Length==3&&args[0]=="--integrated-check"){
            try{IntegratedChecks.Run(args[1],args[2]);return 0;}
            catch(Exception e){Console.Error.WriteLine(e);return 1;}
        }
        if(args.Length==3&&args[0]=="--single-screen-check"){
            try{SingleScreenChecks.Run(args[1],args[2]);return 0;}
            catch(Exception e){Console.Error.WriteLine(e);return 1;}
        }
        if(args.Contains("--ui-self-test")){
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
            var w=new MainWindow();w.Show();
            var add=w.FindControl<Button>("AddButton")??throw new InvalidOperationException("missing AddButton");
            add.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            var list=w.FindControl<ListBox>("Steps")??throw new InvalidOperationException("missing Steps");
            if(list.ItemCount!=1||list.SelectedItem is not Step)throw new InvalidOperationException("Adding one step did not update the UI");
            if(ToolTip.GetTip(w.FindControl<Button>("RoiMode")!) is not string)
                throw new InvalidOperationException("missing screenshot tooltip");
            var mode=w.FindControl<TextBlock>("ModeLabel")?.Text;
            if(mode is null||!mode.Contains("不发送点击"))throw new InvalidOperationException("editing state not visible");
            var p=new ExistingPipeline(System.Text.Encoding.UTF8.GetBytes("""{"A":{"next":["B"]},"B":{"action":"Click","target":[20,20]}}"""));
            var editor=new ExistingPipelineWindow(p,"example.json");
            editor.Show();Dispatcher.UIThread.RunJobs();editor.Close();
            Console.WriteLine("PASS: rendered native workspace, added one step, checked guide labels and opened existing pipeline editor.");
            return 0;
        }
#endif
        if(args.Length>=2&&args[0]=="--workbench-test"){try{WorkbenchTests.Run(args[1],args.Contains("--maa"));return 0;}catch(Exception e){Console.Error.WriteLine(e);return 1;}}
        if(args.Contains("--self-test"))return SelfTests.Run().GetAwaiter().GetResult();
        if(args.Length==2&&args[0]=="--draft-check"){
            try{
                using var stream=File.OpenRead(args[1]);
                var draft=Project.LoadAsync(stream).GetAwaiter().GetResult();
                var built=Pipeline.Build(draft);
                if(built.Issues.Count>0)throw new InvalidDataException(string.Join("; ",built.Issues));
                using var buffer=new MemoryStream();
                Pipeline.ExportAsync(draft,built,buffer).GetAwaiter().GetResult();
                Console.WriteLine($"PASS: {draft.Steps.Count} steps, {built.Templates.Count} templates, export {buffer.Length} bytes; no device.");
                return 0;
            }catch(Exception e){Console.Error.WriteLine(e);return 1;}
        }
        if(args.Contains("--discover-check")){
            try{foreach(var dev in MaaDevice.Discover())Console.WriteLine(dev);return 0;}
            catch(Exception e){Console.Error.WriteLine(e);return 1;}
        }
        App.Launch=WorkbenchLaunch.Parse(args); return MakeApp().StartWithClassicDesktopLifetime(args);
    }
    public static AppBuilder MakeApp()=>AppBuilder.Configure<App>().UsePlatformDetect();
}
public sealed partial class App:Application
{
    internal static WorkbenchLaunch? Launch;
    public override void Initialize()=>AvaloniaXamlLoader.Load(this);
    public override void OnFrameworkInitializationCompleted()
    {
        if(ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window=new MainWindow();
            desktop.MainWindow=window;
            window.Opened+=async (_,_)=>{if(Launch is {} launch){Launch=null;await window.OpenFromDesktop(launch);}};
        }
        base.OnFrameworkInitializationCompleted();
    }
}
