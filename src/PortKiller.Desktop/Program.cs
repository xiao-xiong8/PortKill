using Avalonia;
using Avalonia.Media;
using PortKiller.Diagnostics;
using PortKiller.Native;
using PortKiller.Services;
using PortKiller.Updates;

namespace PortKiller;

sealed class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        DiagnosticLog.Sink = App.WriteLog;
        UpdateLog.Sink = App.WriteLog;
        if (args.Length == 3 && args[0] is "--apply-update" or "--recover-update" && int.TryParse(args[2], out int parentPid))
        {
            Environment.ExitCode = args[0] == "--apply-update"
                ? UpdateInstaller.RunWorker(args[1], parentPid) : UpdateInstaller.RunRecoveryWorker(args[1], parentPid);
            return;
        }
        try { if (!UpdateInstaller.RecoverBeforeStartup(AppContext.BaseDirectory, args)) return; }
        catch (Exception ex) { App.WriteLog("UpdateRecovery", ex); Environment.ExitCode = 1; return; }

        if (args.Length > 0 && (args.Contains("--verify") || args.Contains("--bench")))
        {
            App.WriteLog("Verification", new InvalidOperationException("验证已迁移到独立测试项目，请运行 dotnet run --project tests/PortKiller.Regression/PortKiller.Regression.csproj -- --ui。"));
            Environment.ExitCode = 2;
            return;
        }

        bool elevationHandoff = args.Contains(SecurityHelper.ElevationHandoffArgument, StringComparer.Ordinal);
        if (!elevationHandoff && !SingleInstanceGuard.TryAcquire()) return;
        try
        {
            var settings = SettingsService.Load();
            if (elevationHandoff && !SecurityHelper.IsRunningAsAdministrator())
            { App.WriteLog("Elevation", new InvalidOperationException("提权接管副本未获得管理员令牌，已停止启动，避免循环重启。")); return; }
            if (!elevationHandoff && settings.AlwaysRunAsAdmin && !SecurityHelper.IsRunningAsAdministrator() && SecurityHelper.RestartAsAdministrator()) return;
            if (!SingleInstanceGuard.IsOwned && !SingleInstanceGuard.TryAcquire(elevationHandoff)) return;
            if (!AutoStartHelper.SetAutoStart(settings.IsAutoStart))
                App.WriteLog("AutoStartSync", new InvalidOperationException("无法同步开机自动启动设置。"));
            PrivilegeHelper.EnableSeDebugPrivilege();
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        finally { SingleInstanceGuard.Release(); }
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UsePlatformDetect()
        .ConfigureFonts(m => m.AddFontCollection(new AppFontCollection()))
        .With(new FontManagerOptions
        {
            DefaultFamilyName = AppFontCollection.LatinFamily,
            FontFallbacks = [new FontFallback { FontFamily = new FontFamily(AppFontCollection.ChineseFamily) }]
        })
        .With(new Win32PlatformOptions
        {
            RenderingMode = [Win32RenderingMode.AngleEgl, Win32RenderingMode.Vulkan, Win32RenderingMode.Wgl, Win32RenderingMode.Software],
            CompositionMode = [Win32CompositionMode.WinUIComposition, Win32CompositionMode.DirectComposition, Win32CompositionMode.RedirectionSurface],
            WinUICompositionBackdropCornerRadius = 0,
            OverlayPopups = true
        })
        .LogToTrace();
}
