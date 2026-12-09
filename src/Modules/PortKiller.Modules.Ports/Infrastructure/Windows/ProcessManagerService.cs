using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using PortKiller.Models;
using PortKiller.Modules.Ports.Abstractions;
using PortKiller.Native;

namespace PortKiller.Services;

public class OperationResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public int AffectedCount { get; set; }
    public int RequestedCount { get; internal set; }
    public List<string> Failures { get; } = new();
    public HashSet<ProcessIdentity> ConfirmedExitedIdentities { get; } = new();
}

public class ProcessManagerService : ITcpConnectionResetter
{
    private const uint WaitTimeout = 258;
    private static readonly string[] DaemonWrapperHints = ["nssm", "winsw", "srvany", "firedaemon"];

    private static bool IsDaemonWrapper(string name)
        => !string.IsNullOrEmpty(name) && DaemonWrapperHints.Any(h => name.Contains(h, StringComparison.OrdinalIgnoreCase));

    public static bool IsAbsolutelyProtected(int pid, string processName) => SystemProtection.IsAbsolutelyProtected(pid, processName);

    internal OperationResult KillProcess(ProcessTerminationTarget target, CancellationToken cancellationToken = default, bool allowPrivileged = false)
        => KillTargetsCore([target], "KILL", allowPrivileged, cancellationToken);

    public OperationResult KillFamilyTargets(IReadOnlyList<ProcessTerminationTarget> targets, CancellationToken cancellationToken = default)
        => KillTargetsCore(targets, "KILL_FAMILY", false, cancellationToken);

    // 两阶段终止：整组核验后微秒级连发 TerminateProcess，再共享 1.5s 预算统一等待句柄信号，防止 master 重生 worker。
    private static OperationResult KillTargetsCore(IReadOnlyList<ProcessTerminationTarget> targets, string action,
        bool allowPrivileged, CancellationToken cancellationToken)
    {
        var verified = new List<(ProcessTerminationTarget Target, IntPtr Handle)>();
        var accepted = new List<(ProcessTerminationTarget Target, IntPtr Handle)>();
        var result = new OperationResult();
        var failures = result.Failures;
        try
        {
            var image = new StringBuilder(512);
            foreach (var target in targets.Distinct())
            {
                if (cancellationToken.IsCancellationRequested) { failures.Add("操作已取消，未发送终止请求。"); break; }
                IntPtr handle = OpenVerifiedTarget(target, ref image, allowPrivileged, failures);
                if (handle == IntPtr.Zero) break;
                verified.Add((target, handle));
            }
            if (targets.Count == 0) failures.Add("没有可核验的进程目标。");
            if (failures.Count == 0)
            {
                foreach (var (target, handle) in verified)
                {
                    if (cancellationToken.IsCancellationRequested) { failures.Add("操作已取消，剩余目标未执行。"); break; }
                    if (NativeMethods.TerminateProcess(handle, 1)) accepted.Add((target, handle));
                    else { int err = Marshal.GetLastWin32Error(); failures.Add($"PID {target.Pid}：终止失败 [Win32 {err}] {DescribeFailure(err)}"); }
                }
            }
            result.RequestedCount = accepted.Count;
            var clock = Stopwatch.StartNew();
            foreach (var (target, handle) in accepted)
            {
                uint wait = NativeMethods.WaitForSingleObject(handle, (uint)Math.Max(0, 1500 - clock.ElapsedMilliseconds));
                if (wait == 0) { result.AffectedCount++; result.ConfirmedExitedIdentities.Add(target.Identity); }
                else failures.Add($"PID {target.Pid} ({target.Name})：退出未确认，等待结果 0x{wait:X8}。");
            }
        }
        finally { foreach (var (_, handle) in verified) NativeMethods.CloseHandle(handle); }

        result.Success = result.AffectedCount > 0;
        result.Message = failures.Count == 0
            ? $"已确认退出 {result.AffectedCount} 个进程。"
            : $"已确认退出 {result.AffectedCount}/{targets.Count} 个进程；{string.Join("；", failures)}";
        OperationLog.Record(action, $"targets={targets.Count} confirmedExit={result.AffectedCount}"
            + (failures.Count > 0 ? $" failures=[{string.Join(" | ", failures)}]" : string.Empty));
        return result;
    }

    internal OperationResult RequestWindowClose(ProcessTerminationTarget target, CancellationToken token)
    {
        var result = new OperationResult();
        if (token.IsCancellationRequested) { result.Message = "操作已取消。"; return result; }
        var image = new StringBuilder(512);
        IntPtr handle = OpenVerifiedTarget(target, ref image, false, result.Failures, terminate: false);
        if (handle == IntPtr.Zero) { result.Message = result.Failures[0]; return result; }
        try
        {
            using var process = Process.GetProcessById(target.Pid);
            IntPtr window = process.MainWindowHandle;
            if (window == IntPtr.Zero || !IsWindowEnabled(window) || GetWindowThreadProcessId(window, out uint owner) == 0 || owner != (uint)target.Pid)
                return Fail(result, "目标当前没有可关闭的主窗口。服务或容器请使用对应管理入口。");
            token.ThrowIfCancellationRequested();
            if (NativeMethods.WaitForSingleObject(handle, 0) != WaitTimeout)
                return Fail(result, "原进程已退出或无法确认仍在运行。");
            if (!PostMessage(window, 0x0010, UIntPtr.Zero, IntPtr.Zero))
                return Fail(result, $"Windows 拒绝关闭窗口 [Win32 {Marshal.GetLastWin32Error()}]。");

            result.RequestedCount = 1;
            for (int attempt = 0; attempt < 20 && !token.IsCancellationRequested; attempt++)
            {
                uint wait = NativeMethods.WaitForSingleObject(handle, 100);
                if (wait == WaitTimeout) continue;
                if (wait == 0) { result.Success = true; result.AffectedCount = 1; result.ConfirmedExitedIdentities.Add(target.Identity); }
                break;
            }
            result.Message = result.Success ? "已确认原进程退出。"
                : token.IsCancellationRequested ? "已发送关闭请求，观察已取消。" : "已发送关闭请求，暂未确认退出，请查看应用窗口。";
            if (!result.Success) result.Failures.Add(result.Message);
            return result;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception or OperationCanceledException)
        { return Fail(result, token.IsCancellationRequested ? "操作已取消。" : $"关闭窗口失败：{error.Message}"); }
        finally
        {
            NativeMethods.CloseHandle(handle);
            if (result.RequestedCount > 0)
                OperationLog.Record("WINDOW_CLOSE", $"pid={target.Pid} created={target.Identity.CreationTime} confirmedExit={result.Success}");
        }
    }

    private static OperationResult Fail(OperationResult r, string msg) { r.Message = msg; r.Failures.Add(msg); return r; }

    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowEnabled(IntPtr window);
    [DllImport("user32.dll", EntryPoint = "PostMessageW", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr window, uint message, UIntPtr wParam, IntPtr lParam);

    private static IntPtr OpenVerifiedTarget(ProcessTerminationTarget target, ref StringBuilder image, bool allowPrivileged,
        List<string> failures, bool terminate = true)
    {
        int pid = target.Pid;
        if (IsAbsolutelyProtected(pid, target.Name) || pid == Environment.ProcessId || (!allowPrivileged && SystemProtection.IsPrivilegedService(target.Name)))
        { failures.Add($"PID {pid} ({target.Name})：目标受保护，请通过诊断确认影响范围。"); return IntPtr.Zero; }
        if (!target.Identity.IsVerified)
        { failures.Add($"PID {pid}：缺少可核验的进程创建时间（可能权限不足），操作未执行。"); return IntPtr.Zero; }

        IntPtr handle = terminate ? OpenForTerminate(pid)
            : NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION | NativeMethods.SYNCHRONIZE, false, pid);
        if (handle == IntPtr.Zero)
        { int err = Marshal.GetLastWin32Error(); failures.Add($"PID {pid}：打开进程失败 [Win32 {err}] {DescribeFailure(err)}"); return IntPtr.Zero; }

        bool verified = false;
        try
        {
            if (NativeMethods.WaitForSingleObject(handle, 0) != WaitTimeout || ReadCreationTime(handle) != target.Identity.CreationTime)
            { failures.Add($"PID {pid}：无法核验原进程或进程实例已变化，请刷新后重新确认。"); return IntPtr.Zero; }
            if (!TryQueryImagePath(handle, ref image, out string fullPath, out int imageError))
            { failures.Add($"PID {pid}：无法核验当前进程映像 [Win32 {imageError}]。"); return IntPtr.Zero; }
            string currentName = Path.GetFileName(fullPath);
            if (!string.Equals(currentName, target.Name, StringComparison.OrdinalIgnoreCase)
                || IsAbsolutelyProtected(pid, currentName) || (!allowPrivileged && SystemProtection.IsPrivilegedService(currentName)))
            { failures.Add($"PID {pid}：当前进程为 {currentName}，与目标 {target.Name} 不符或属于保护范围。"); return IntPtr.Zero; }
            verified = true;
            return handle;
        }
        finally { if (!verified) NativeMethods.CloseHandle(handle); }
    }

    private static bool TryQueryImagePath(IntPtr handle, ref StringBuilder buffer, out string path, out int error)
    {
        const int insufficientBuffer = 122;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            buffer.Clear();
            int length = buffer.Capacity;
            if (NativeMethods.QueryFullProcessImageName(handle, 0, buffer, ref length))
            { path = buffer.ToString(0, Math.Min(length, buffer.Length)); error = 0; return true; }
            error = Marshal.GetLastWin32Error();
            if (error != insufficientBuffer || buffer.Capacity >= 32768) { path = string.Empty; return false; }
            buffer = new StringBuilder(Math.Min(32768, buffer.Capacity * 8));
        }
        path = string.Empty; error = insufficientBuffer; return false;
    }

    private static IntPtr OpenForTerminate(int pid)
    {
        const uint access = NativeMethods.PROCESS_TERMINATE | NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION | NativeMethods.SYNCHRONIZE;
        IntPtr h = NativeMethods.OpenProcess(access, false, pid);
        if (h != IntPtr.Zero) return h;
        int err = Marshal.GetLastWin32Error();
        return (err is 5 or 1314) && PrivilegeHelper.EnableSeDebugPrivilege() ? NativeMethods.OpenProcess(access, false, pid) : IntPtr.Zero;
    }

    private static string DescribeFailure(int err)
    {
        bool admin = SecurityHelper.IsRunningAsAdministrator();
        return err switch
        {
            5 when !admin => "访问被拒绝：目标以更高权限运行（服务 / SYSTEM / 高完整性），请以管理员身份重启 PortKiller 后重试",
            5 when !PrivilegeHelper.IsSeDebugEnabled => "访问被拒绝：SeDebugPrivilege 自动启用失败，目标可能受安全软件或私有 ACL 保护",
            5 => "访问被拒绝：已持有 SeDebugPrivilege 仍失败，目标可能是 PPL 受保护进程（反作弊 / 杀软核心），Windows 禁止任何用户终止",
            87 => "PID 已不存在：进程已退出或列表数据过期。若端口仍被占用，说明套接字句柄被其他进程继承，或守护 / 服务已拉起新实例 —— 刷新后对新 PID 重试",
            1314 => "缺少 SeDebugPrivilege 且自动启用失败（通常因为非管理员运行）",
            _ => new Win32Exception(err).Message
        };
    }

    internal List<ProcessTerminationTarget> CollectTerminationTargets(IReadOnlyList<ProcessTerminationTarget> roots,
        IPortScanner scanner, bool includeAncestors, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (roots.Count == 0) return [];
        long capturedBefore = DateTime.UtcNow.ToFileTimeUtc();
        return CollectTerminationTargets(roots, scanner.GetProcessSnapshotMap(), capturedBefore, ReadProcessCreationTime, includeAncestors, token);
    }

    internal static List<ProcessTerminationTarget> CollectTerminationTargets(IReadOnlyList<ProcessTerminationTarget> roots,
        Dictionary<int, ProcessSnapshotItem> snapshot, long capturedBefore, Func<int, long> readCreationTime, bool includeAncestors, CancellationToken token)
    {
        var children = snapshot.Values.ToLookup(x => x.ParentPid);
        var creationTimes = new Dictionary<int, long>();
        var seen = new HashSet<ProcessIdentity>();
        var targets = new List<ProcessTerminationTarget>();

        foreach (var requested in roots)
        {
            if (!requested.Identity.IsVerified || !snapshot.TryGetValue(requested.Pid, out var root)
                || !string.Equals(requested.Name, root.ProcessName, StringComparison.OrdinalIgnoreCase)
                || !TryObserve(root, out var observedRoot) || observedRoot.Identity != requested.Identity) return [];

            var first = observedRoot;
            if (includeAncestors)
            {
                while (snapshot.TryGetValue(root.ParentPid, out var parent)
                    && (string.Equals(parent.ProcessName, requested.Name, StringComparison.OrdinalIgnoreCase) || IsDaemonWrapper(parent.ProcessName))
                    && TryObserve(parent, out var observedParent) && observedParent.Identity.CreationTime < first.Identity.CreationTime)
                { root = parent; first = observedParent; }
            }
            var pending = new Queue<ProcessTerminationTarget>();
            pending.Enqueue(first);
            while (pending.TryDequeue(out var target))
            {
                if (!seen.Add(target.Identity)) continue;
                targets.Add(target);
                foreach (var child in children[target.Pid])
                    if (TryObserve(child, out var observedChild) && observedChild.Identity.CreationTime > target.Identity.CreationTime)
                        pending.Enqueue(observedChild);
            }
        }

        targets.Sort((a, b) => a.Identity.CreationTime.CompareTo(b.Identity.CreationTime));
        return targets;

        bool TryObserve(ProcessSnapshotItem candidate, out ProcessTerminationTarget target)
        {
            token.ThrowIfCancellationRequested();
            target = default;
            int pid = candidate.Pid;
            if (pid == Environment.ProcessId || IsAbsolutelyProtected(pid, candidate.ProcessName) || SystemProtection.IsPrivilegedService(candidate.ProcessName))
                return false;
            if (!creationTimes.TryGetValue(pid, out long created)) creationTimes[pid] = created = readCreationTime(pid);
            if (created <= 0 || created > capturedBefore) return false;
            target = new(new ProcessIdentity(pid, created), candidate.ProcessName);
            return true;
        }
    }

    internal virtual long ReadProcessCreationTime(int pid)
    {
        IntPtr handle = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (handle == IntPtr.Zero) return 0;
        try { return ReadCreationTime(handle); }
        finally { NativeMethods.CloseHandle(handle); }
    }

    private static long ReadCreationTime(IntPtr handle)
        => NativeMethods.GetProcessTimes(handle, out var creation, out _, out _, out _) ? ((long)creation.DateTimeHigh << 32) | creation.DateTimeLow : 0;

    public OperationResult ResetTcpConnection(PortConnection item)
    {
        if (!PortReleaseService.CanRelease(item))
            return new() { Message = "此操作仅支持 IPv4 TCP TIME_WAIT；监听进程请使用终止或诊断。" };
        if (!SecurityHelper.IsRunningAsAdministrator())
            return new() { Message = DescribeResetFailure(317) };
        var row = new MIB_TCPROW
        {
            dwState = (uint)MibTcpState.DeleteTcb,
            dwLocalAddr = item.RawLocalAddr, dwLocalPort = item.RawLocalPort,
            dwRemoteAddr = item.RawRemoteAddr, dwRemotePort = item.RawRemotePort
        };
        uint result = NativeMethods.SetTcpEntry(ref row);
        OperationLog.Record("RELEASE_RST", $"{item.LocalEndpoint}->{item.RemoteEndpoint} pid={item.Pid} win32={result}");
        bool ok = result == NativeMethods.ERROR_SUCCESS;
        return new()
        {
            Success = ok, AffectedCount = ok ? 1 : 0,
            Message = ok ? "系统已接受连接删除请求，等待重新扫描确认。" : DescribeResetFailure(result)
        };
    }

    public static string DescribeResetFailure(uint code) => code switch
    {
        317 => "权限不足：当前调用未获管理员授权，请以管理员身份重启后重试 [Win32 317]。",
        5 => "系统拒绝访问：请检查管理员权限及安全软件策略 [Win32 5]。",
        87 => "连接参数无效或记录已过期，请刷新后重试 [Win32 87]。",
        50 => "当前系统不支持此连接删除操作 [Win32 50]。",
        1168 => "连接记录已不存在，请刷新确认 [Win32 1168]。",
        _ => $"系统拒绝删除连接 [Win32 {code}]：{new Win32Exception((int)code).Message}"
    };

    public string? GetProcessFullPath(int pid)
    {
        if (pid <= 4) return null;
        IntPtr hProcess = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProcess == IntPtr.Zero) return null;
        try { var sb = new StringBuilder(512); return TryQueryImagePath(hProcess, ref sb, out string path, out _) ? path : null; }
        finally { NativeMethods.CloseHandle(hProcess); }
    }

    public bool OpenProcessLocation(int pid)
    {
        string? path = GetProcessFullPath(pid);
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true }); return true; }
        catch { return false; }
    }
}
