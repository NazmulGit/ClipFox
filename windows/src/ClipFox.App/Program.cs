using System.Threading;
using System.Windows;
using ClipFox.App.Infrastructure;

namespace ClipFox.App;

/// <summary>
/// Entry point. Order matters: the self-test runs before anything touches the user's data folder or the single
/// instance mutex; a second launch only signals the running instance and exits.
/// </summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Any(a => a.Equals("--self-test", StringComparison.OrdinalIgnoreCase)))
            return SelfTest.SelfTestRunner.Run(args);

        bool background = args.Any(a => a.Equals("--background", StringComparison.OrdinalIgnoreCase));

        try { Paths.EnsureDataDir(); } catch { /* reported again (with UI) during startup */ }
        Log.Init();
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            var path = Log.WriteCrash("AppDomain", e.ExceptionObject as Exception);
            if (e.IsTerminating)
            {
                try
                {
                    MessageBox.Show("ClipFox hit an unexpected error and has to close." + (path is null ? "" : $"\n\nA crash report was saved to:\n{path}"),
                        "ClipFox", MessageBoxButton.OK, MessageBoxImage.Error);
                }
                catch { }
            }
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log.Error("Unobserved task exception", e.Exception);
            e.SetObserved();
        };

        using var instance = SingleInstance.Acquire();
        if (!instance.IsFirstInstance)
        {
            Log.Info("Another instance is running" + (background ? "; exiting quietly" : "; asking it to open Quick Paste"));
            if (!background) instance.SignalFirstInstance();
            return 0;
        }

        try
        {
            System.Windows.Forms.Application.EnableVisualStyles();
            System.Windows.Forms.Application.SetCompatibleTextRenderingDefault(false);
        }
        catch (InvalidOperationException) { }

        Log.Info($"ClipFox {typeof(Program).Assembly.GetName().Version} starting{(background ? " (background)" : "")}");
        var app = new App { StartInBackground = background, Instance = instance };
        app.InitializeComponent();
        int code = app.Run();
        Log.Info("ClipFox exited");
        return code;
    }
}
