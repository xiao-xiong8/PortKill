using System.ComponentModel;
using System.Runtime.InteropServices;
using PortKiller.Models;
using PortKiller.Native;

namespace PortKiller.Services;

internal sealed record NativeServiceRecord(
    string Name, string DisplayName, int ProcessId, string State,
    IReadOnlyList<string> Dependencies, IReadOnlyList<string> Dependents);

/// <summary>纯原生 Win32 诊断与进程/服务归属查询（零子进程、AOT 兼容）。</summary>
internal static unsafe class WindowsNativeInspection
{
    private const uint SC_MANAGER_CONNECT = 0x0001, SC_MANAGER_ENUMERATE_SERVICE = 0x0004;
    private const uint SERVICE_QUERY_CONFIG = 0x0001, SERVICE_QUERY_STATUS = 0x0004, SERVICE_ENUMERATE_DEPENDENTS = 0x0008;
    private const uint SERVICE_WIN32 = 0x30, SERVICE_ACTIVE = 1, SERVICE_STATE_ALL = 3, SC_ENUM_PROCESS_INFO = 0;
    private const int ERROR_INSUFFICIENT_BUFFER = 122, ERROR_MORE_DATA = 234, ERROR_SERVICE_DOES_NOT_EXIST = 1060;

    internal static bool TryReadProcessOwner(int pid, out string? domain, out string? user)
    {
        domain = user = null;
        if (pid <= 0) return false;
        IntPtr process = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (process == IntPtr.Zero) return false;
        IntPtr token = IntPtr.Zero;
        try
        {
            if (!NativeMethods.OpenProcessToken(process, NativeMethods.TOKEN_QUERY, out token) || token == IntPtr.Zero) return false;
            GetTokenInformation(token, 1, IntPtr.Zero, 0, out int length);
            if (length <= 0) return false;
            IntPtr buffer = Marshal.AllocHGlobal(length);
            try
            {
                if (!GetTokenInformation(token, 1, buffer, length, out _)) return false;
                IntPtr sid = Marshal.ReadIntPtr(buffer);
                int nameLen = 256, domainLen = 256;
                var nameBuf = new char[nameLen];
                var domainBuf = new char[domainLen];
                if (!LookupAccountSidW(null, sid, nameBuf, ref nameLen, domainBuf, ref domainLen, out _))
                {
                    if (Marshal.GetLastWin32Error() != ERROR_INSUFFICIENT_BUFFER) return false;
                    nameBuf = new char[nameLen]; domainBuf = new char[domainLen];
                    if (!LookupAccountSidW(null, sid, nameBuf, ref nameLen, domainBuf, ref domainLen, out _)) return false;
                }
                user = new string(nameBuf, 0, nameLen);
                domain = domainLen > 0 ? new string(domainBuf, 0, domainLen) : string.Empty;
                return true;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        finally { if (token != IntPtr.Zero) NativeMethods.CloseHandle(token); NativeMethods.CloseHandle(process); }
    }

    internal static (bool Success, List<NativeServiceRecord> Services, string Error) ReadServicesByPids(IReadOnlySet<int> pids, bool includeDependencies)
    {
        var results = new List<NativeServiceRecord>();
        if (pids.Count == 0) return (true, results, string.Empty);
        IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT | SC_MANAGER_ENUMERATE_SERVICE);
        if (scm == IntPtr.Zero) { int err = Marshal.GetLastWin32Error(); return (false, results, $"无法打开服务管理器 [Win32 {err}]：{new Win32Exception(err).Message}"); }
        try
        {
            uint bytesNeeded = 0, returned = 0, resume = 0;
            EnumServicesStatusExW(scm, SC_ENUM_PROCESS_INFO, SERVICE_WIN32, SERVICE_ACTIVE, IntPtr.Zero, 0, out bytesNeeded, out returned, ref resume, null);
            int firstError = Marshal.GetLastWin32Error();
            if (bytesNeeded == 0 && firstError is not (0 or ERROR_MORE_DATA)) return (false, results, $"枚举系统服务失败 [Win32 {firstError}]。");
            if (bytesNeeded == 0) return (true, results, string.Empty);

            IntPtr buffer = Marshal.AllocHGlobal((int)bytesNeeded);
            try
            {
                if (!EnumServicesStatusExW(scm, SC_ENUM_PROCESS_INFO, SERVICE_WIN32, SERVICE_ACTIVE, buffer, bytesNeeded, out _, out returned, ref resume, null))
                    return (false, results, $"枚举系统服务失败 [Win32 {Marshal.GetLastWin32Error()}]。");

                var entries = (ENUM_SERVICE_STATUS_PROCESS*)buffer;
                for (uint i = 0; i < returned; i++)
                {
                    int pid = (int)entries[i].ServiceStatusProcess.dwProcessId;
                    if (!pids.Contains(pid)) continue;
                    string name = Marshal.PtrToStringUni(entries[i].lpServiceName) ?? string.Empty;
                    string display = Marshal.PtrToStringUni(entries[i].lpDisplayName) ?? name;
                    IReadOnlyList<string> deps = [], dependents = [];
                    if (includeDependencies && !string.IsNullOrEmpty(name)) ReadServiceDependencies(scm, name, out deps, out dependents);
                    results.Add(new(name, display, pid, FormatServiceState(entries[i].ServiceStatusProcess.dwCurrentState), deps, dependents));
                }
                return (true, results, string.Empty);
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        finally { CloseServiceHandle(scm); }
    }

    /// <summary>查询一批已知服务的安装与运行态；拒绝访问时抛出 Win32Exception，绝不误报未安装。</summary>
    internal static List<DependentServiceItem> ReadServiceStates(IReadOnlyDictionary<string, string> knownServices)
    {
        var list = new List<DependentServiceItem>(knownServices.Count);
        IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "读取系统服务管理器失败。");
        try
        {
            foreach (var (name, description) in knownServices)
            {
                IntPtr handle = OpenServiceW(scm, name, SERVICE_QUERY_STATUS);
                if (handle == IntPtr.Zero)
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error != ERROR_SERVICE_DOES_NOT_EXIST) throw new Win32Exception(error, $"读取服务 {name} 失败 [Win32 {error}]。");
                    list.Add(new() { ServiceName = name, DisplayName = description, IsInstalled = false });
                    continue;
                }
                try
                {
                    SERVICE_STATUS status = default;
                    if (!QueryServiceStatus(handle, ref status))
                        throw new Win32Exception(Marshal.GetLastWin32Error(), $"读取服务 {name} 的运行状态失败。");
                    list.Add(new() { ServiceName = name, DisplayName = description, IsInstalled = true, IsRunning = status.dwCurrentState == 4 });
                }
                finally { CloseServiceHandle(handle); }
            }
        }
        finally { CloseServiceHandle(scm); }
        return list;
    }

    internal static bool? IsServiceRunning(string serviceName)
    {
        IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero) return null;
        try
        {
            IntPtr service = OpenServiceW(scm, serviceName, SERVICE_QUERY_STATUS);
            if (service == IntPtr.Zero) return Marshal.GetLastWin32Error() == ERROR_SERVICE_DOES_NOT_EXIST ? false : null;
            try { SERVICE_STATUS status = default; return QueryServiceStatus(service, ref status) ? status.dwCurrentState == 4 : null; }
            finally { CloseServiceHandle(service); }
        }
        finally { CloseServiceHandle(scm); }
    }

    internal static bool TryReadProcessCommandLine(int pid, out string? commandLine)
    {
        commandLine = null;
        if (pid <= 4) return false;
        IntPtr process = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (process == IntPtr.Zero) return false;
        try
        {
            int size = 512;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                IntPtr buffer = Marshal.AllocHGlobal(size);
                try
                {
                    if (NtQueryInformationProcess(process, 60, buffer, size, out int required) == 0)
                    {
                        var unicode = *(UNICODE_STRING*)buffer;
                        commandLine = unicode.Buffer != IntPtr.Zero && unicode.Length > 0 ? Marshal.PtrToStringUni(unicode.Buffer, unicode.Length / 2) : string.Empty;
                        return true;
                    }
                    if (required > size && required <= 262144) { size = required; continue; }
                    return false;
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            return false;
        }
        finally { NativeMethods.CloseHandle(process); }
    }

    internal static bool IsExecutableInPath(string fileName)
    {
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv)) return false;
        foreach (string rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string dir = rawDir.Trim('"');
            if (dir.Length == 0) continue;
            try { if (File.Exists(Path.Combine(dir, fileName))) return true; }
            catch (ArgumentException) { }
        }
        return false;
    }

    private static void ReadServiceDependencies(IntPtr scm, string serviceName, out IReadOnlyList<string> dependencies, out IReadOnlyList<string> dependents)
    {
        dependencies = []; dependents = [];
        IntPtr service = OpenServiceW(scm, serviceName, SERVICE_QUERY_CONFIG | SERVICE_ENUMERATE_DEPENDENTS);
        if (service == IntPtr.Zero) return;
        try
        {
            QueryServiceConfigW(service, IntPtr.Zero, 0, out uint cfgNeeded);
            if (cfgNeeded > 0)
            {
                IntPtr buf = Marshal.AllocHGlobal((int)cfgNeeded);
                try { if (QueryServiceConfigW(service, buf, cfgNeeded, out _)) dependencies = ReadMultiString((*(QUERY_SERVICE_CONFIG*)buf).lpDependencies); }
                finally { Marshal.FreeHGlobal(buf); }
            }
            EnumDependentServicesW(service, SERVICE_STATE_ALL, IntPtr.Zero, 0, out uint depNeeded, out uint depCount);
            if (depNeeded > 0)
            {
                IntPtr buf = Marshal.AllocHGlobal((int)depNeeded);
                try
                {
                    if (EnumDependentServicesW(service, SERVICE_STATE_ALL, buf, depNeeded, out _, out depCount) && depCount > 0)
                    {
                        var list = new List<string>((int)depCount);
                        var items = (ENUM_SERVICE_STATUS*)buf;
                        for (uint i = 0; i < depCount; i++)
                            if (Marshal.PtrToStringUni(items[i].lpServiceName) is { Length: > 0 } depName) list.Add(depName);
                        dependents = list;
                    }
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
        }
        finally { CloseServiceHandle(service); }
    }

    private static IReadOnlyList<string> ReadMultiString(IntPtr ptr)
    {
        if (ptr == IntPtr.Zero) return [];
        var list = new List<string>();
        for (char* p = (char*)ptr; *p != '\0';)
        {
            string entry = new(p);
            if (entry.Length > 0) list.Add(entry.TrimStart('+'));
            p += entry.Length + 1;
        }
        return list;
    }

    private static string FormatServiceState(uint state) => state switch
    { 1 => "Stopped", 2 => "StartPending", 3 => "StopPending", 4 => "Running", 5 => "ContinuePending", 6 => "PausePending", 7 => "Paused", _ => state.ToString() };

    [StructLayout(LayoutKind.Sequential)] private struct SERVICE_STATUS { public uint dwServiceType, dwCurrentState, dwControlsAccepted, dwWin32ExitCode, dwServiceSpecificExitCode, dwCheckPoint, dwWaitHint; }
    [StructLayout(LayoutKind.Sequential)] private struct SERVICE_STATUS_PROCESS { public uint dwServiceType, dwCurrentState, dwControlsAccepted, dwWin32ExitCode, dwServiceSpecificExitCode, dwCheckPoint, dwWaitHint, dwProcessId, dwServiceFlags; }
    [StructLayout(LayoutKind.Sequential)] private struct ENUM_SERVICE_STATUS_PROCESS { public IntPtr lpServiceName, lpDisplayName; public SERVICE_STATUS_PROCESS ServiceStatusProcess; }
    [StructLayout(LayoutKind.Sequential)] private struct ENUM_SERVICE_STATUS { public IntPtr lpServiceName, lpDisplayName; public SERVICE_STATUS ServiceStatus; }
    [StructLayout(LayoutKind.Sequential)] private struct QUERY_SERVICE_CONFIG { public uint dwServiceType, dwStartType, dwErrorControl; public IntPtr lpBinaryPathName, lpLoadOrderGroup; public uint dwTagId; public IntPtr lpDependencies, lpServiceStartName, lpDisplayName; }
    [StructLayout(LayoutKind.Sequential)] private struct UNICODE_STRING { public ushort Length, MaximumLength; public IntPtr Buffer; }

    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenClass, IntPtr info, int len, out int retLen);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool LookupAccountSidW(string? sys, IntPtr sid, [Out] char[] name, ref int nameLen, [Out] char[] dom, ref int domLen, out int use);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern IntPtr OpenSCManagerW(string? machine, string? db, uint access);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern IntPtr OpenServiceW(IntPtr scm, string name, uint access);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool QueryServiceStatus(IntPtr svc, ref SERVICE_STATUS status);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool EnumServicesStatusExW(IntPtr scm, uint infoLevel, uint type, uint state, IntPtr buf, uint bufSize, out uint needed, out uint returned, ref uint resume, string? group);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool QueryServiceConfigW(IntPtr svc, IntPtr cfg, uint bufSize, out uint needed);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool EnumDependentServicesW(IntPtr svc, uint state, IntPtr buf, uint bufSize, out uint needed, out uint returned);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool CloseServiceHandle(IntPtr obj);
    [DllImport("ntdll.dll")] private static extern int NtQueryInformationProcess(IntPtr process, int infoClass, IntPtr buf, int len, out int retLen);
}
