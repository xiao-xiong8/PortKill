using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using PortKiller.Diagnostics;

namespace PortKiller.Native;

/// <summary>单实例守卫（Global 命名互斥体 + 已有实例唤醒；支持 UAC 提权交接）。</summary>
public static class SingleInstanceGuard
{
    private const string MutexName = @"Global\PortKiller_SingleInstance";
    private static Mutex? _mutex;
    public static bool IsOwned => _mutex != null;

    public static bool TryAcquire(bool handoff = false)
    {
        if (handoff) return TryAcquireWithRetry(MutexName);
        if (TryAcquireCore(MutexName, out var error)) return true;
        if (error != null) DiagnosticLog.Write("SingleInstance", error);
        ActivateExistingInstance();
        return false;
    }

    internal static bool TryAcquireForTest(string mutexName, bool handoff = false)
        => handoff ? TryAcquireWithRetry(mutexName) : TryAcquireCore(mutexName, out _);

    private static bool TryAcquireWithRetry(string mutexName)
    {
        Exception? lastError = null;
        for (int i = 0; i < 60; i++)
        {
            if (TryAcquireCore(mutexName, out lastError)) return true;
            Thread.Sleep(50);
        }
        if (lastError != null) DiagnosticLog.Write("SingleInstanceHandoff", lastError);
        return false;
    }

    private static bool TryAcquireCore(string mutexName, out Exception? error)
    {
        error = null;
        if (!OperatingSystem.IsWindows()) { error = new PlatformNotSupportedException("单实例互斥体仅支持 Windows。"); return false; }
        if (_mutex != null) return true;
        Mutex? mutex = null;
        try
        {
            mutex = MutexAcl.Create(false, mutexName, out _, CreateMutexSecurity());
            try { if (!mutex.WaitOne(0)) return false; }
            catch (AbandonedMutexException) { }
            _mutex = mutex; mutex = null;
            return true;
        }
        catch (Exception ex) { error = ex; return false; }
        finally { try { mutex?.Dispose(); } catch { } }
    }

    [SupportedOSPlatform("windows")]
    private static MutexSecurity CreateMutexSecurity()
    {
        var security = new MutexSecurity();
        security.AddAccessRule(new MutexAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), MutexRights.FullControl, AccessControlType.Allow));
        return security;
    }

    public static void Release()
    {
        if (Interlocked.Exchange(ref _mutex, null) is not { } mutex) return;
        try { mutex.ReleaseMutex(); } catch { }
        try { mutex.Dispose(); } catch { }
    }

    private static void ActivateExistingInstance()
    {
        try
        {
            IntPtr target = IntPtr.Zero;
            EnumWindows((hwnd, _) =>
            {
                var sb = new StringBuilder(256);
                GetWindowTextW(hwnd, sb, sb.Capacity);
                if (!sb.ToString().StartsWith("PortKiller", StringComparison.Ordinal)) return true;
                target = hwnd;
                return false;
            }, IntPtr.Zero);
            if (target == IntPtr.Zero) return;
            ShowWindow(target, IsIconic(target) ? 9 : 5);
            SetForegroundWindow(target);
        }
        catch { }
    }

    private delegate bool EnumThreadWndProc(IntPtr hwnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumThreadWndProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(IntPtr hwnd, StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
}
