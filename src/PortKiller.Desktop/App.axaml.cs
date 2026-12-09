using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using PortKiller.Bootstrap;
using PortKiller.Native;
using PortKiller.Services;
using PortKiller.Views;

namespace PortKiller;

public partial class App : Application
{
    private DesktopRuntime? _runtime;

    public override void Initialize()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) => { WriteLog("AppDomain", e.ExceptionObject as Exception); TryRemoveTrayIconsBestEffort(); };
        TaskScheduler.UnobservedTaskException += (_, e) => { WriteLog("Task", e.Exception); e.SetObserved(); };
        Dispatcher.UIThread.UnhandledException += (_, e) => WriteLog("UIThread", e.Exception);
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _runtime = ApplicationComposition.CreateDesktopRuntime();
            _runtime.PreloadPreferencesForStartup();
            var mainWindow = new MainWindow { DataContext = _runtime.Shell };
            mainWindow.PreapplyRestoredWindowGeometry();
            desktop.MainWindow = mainWindow;
            desktop.ShutdownRequested += (_, _) => PrepareShutdown(desktop);
            desktop.Exit += (_, _) => { PrepareShutdown(desktop); SingleInstanceGuard.Release(); };
        }
        base.OnFrameworkInitializationCompleted();
    }

    private void PrepareShutdown(IClassicDesktopStyleApplicationLifetime desktop)
    {
        try { (desktop.MainWindow as MainWindow)?.PrepareClose(); }
        finally { _runtime?.Dispose(); }
    }

    private static void TryRemoveTrayIconsBestEffort()
    {
        try
        {
            if (Current is { } app && TrayIcon.GetIcons(app) is { } icons)
                foreach (var icon in icons) try { icon?.Dispose(); } catch { }
        }
        catch { }
    }

    internal static void WriteLog(string source, Exception? ex)
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PortKiller");
            Directory.CreateDirectory(dir);
            string logPath = Path.Combine(dir, "error.log");
            OperationLog.TrimIfNeeded(logPath);
            File.AppendAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{source}] {ex}{Environment.NewLine}{Environment.NewLine}", Encoding.UTF8);
        }
        catch { }
    }
}
