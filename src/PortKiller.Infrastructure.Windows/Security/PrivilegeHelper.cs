using System.Runtime.InteropServices;

namespace PortKiller.Native;

/// <summary>幂等启用当前进程令牌的 SeDebugPrivilege（栈上直写 TOKEN_PRIVILEGES，AOT 友好）。</summary>
public static unsafe class PrivilegeHelper
{
    private static int _seDebugState;
    public static bool IsSeDebugEnabled => Volatile.Read(ref _seDebugState) == 1;

    public static bool EnableSeDebugPrivilege()
    {
        int state = Volatile.Read(ref _seDebugState);
        if (state != 0) return state == 1;
        bool ok = TryEnablePrivilege("SeDebugPrivilege");
        Interlocked.Exchange(ref _seDebugState, ok ? 1 : -1);
        return ok;
    }

    private static bool TryEnablePrivilege(string privilegeName)
    {
        if (!OperatingSystem.IsWindows()) return false;
        IntPtr hToken = IntPtr.Zero;
        try
        {
            if (!NativeMethods.OpenProcessToken(NativeMethods.GetCurrentProcess(),
                    NativeMethods.TOKEN_ADJUST_PRIVILEGES | NativeMethods.TOKEN_QUERY, out hToken)) return false;
            if (!NativeMethods.LookupPrivilegeValueW(null, privilegeName, out LUID luid)) return false;
            var tp = new TOKEN_PRIVILEGES { PrivilegeCount = 1, Luid = luid, Attributes = NativeMethods.SE_PRIVILEGE_ENABLED };
            if (!NativeMethods.AdjustTokenPresent(hToken, false, &tp, (uint)sizeof(TOKEN_PRIVILEGES), null, null)) return false;
            return Marshal.GetLastWin32Error() != 1300; // ERROR_NOT_ALL_ASSIGNED
        }
        catch { return false; }
        finally { if (hToken != IntPtr.Zero) NativeMethods.CloseHandle(hToken); }
    }
}
