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
        if(args.Contains("--self-test"))return SelfTests.Run().GetAwaiter().GetResult();
        if(args.Contains("--discover-check")){
            try{foreach(var dev in MaaDevice.Discover())Console.WriteLine(dev);return 0;}
            catch(Exception e){Console.Error.WriteLine(e);return 1;}
        }
        return MakeApp().StartWithClassicDesktopLifetime(args);
    }
    public static AppBuilder MakeApp()=>AppBuilder.Configure<App>().UsePlatformDetect();
}
public sealed partial class App:Application
{
    public override void Initialize()=>AvaloniaXamlLoader.Load(this);
    public override void OnFrameworkInitializationCompleted()
    {
        if(ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
           desktop.MainWindow=new MainWindow();
        base.OnFrameworkInitializationCompleted();
    }
}
