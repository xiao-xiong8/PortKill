using System.Diagnostics;
using System.Security.Principal;
using PortKiller.Diagnostics;

namespace PortKiller.Native;

public static class SecurityHelper
{
    public const string ElevationHandoffArgument = "--elevated-restart";

    public static bool IsRunningAsAdministrator()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try { using var identity = WindowsIdentity.GetCurrent(); return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator); }
        catch { return false; }
    }

    public static bool RestartAsAdministrator()
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(Environment.ProcessPath)) return false;
        bool owned = SingleInstanceGuard.IsOwned;
        try
        {
            var startInfo = new ProcessStartInfo { FileName = Environment.ProcessPath, UseShellExecute = true, Verb = "runas", WorkingDirectory = AppContext.BaseDirectory };
            startInfo.ArgumentList.Add(ElevationHandoffArgument);
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "--memory-log") >= 0) startInfo.ArgumentList.Add("--memory-log");
            using var child = Process.Start(startInfo) ?? throw new InvalidOperationException("Windows 未创建管理员进程。");
            SingleInstanceGuard.Release();
            return true;
        }
        catch (Exception ex) { DiagnosticLog.Write("Elevation", ex); if (owned) SingleInstanceGuard.TryAcquire(); return false; }
    }
}
