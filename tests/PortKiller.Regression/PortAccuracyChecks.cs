using PortKiller.Desktop.Application.Ports;
using PortKiller.Desktop.Application.Capabilities;
using PortKiller.Docker;
using PortKiller.Models;
using PortKiller.Native;
using PortKiller.Services;

namespace PortKiller.Regression;

internal static class PortAccuracyChecks
{
    internal static async Task ReleaseVerification()
    {
        PortConnection original = TestRow(10);
        PortConnection replacement = TestRow(11);
        replacement.RawState = MibTcpState.CloseWait;
        var probe = new Probe();
        var scanner = new Scanner { Read = () => new() { Items = [replacement] } };
        var service = new EndpointVerificationService(new(scanner), probe);
        var results = await service.VerifyAsync([original], default);
        Program.Assert(results.Single().State == EndpointVerificationState.Reoccupied && probe.Calls == 0,
            "端口被同 PID 新实例占用时误报已释放。");

        replacement.LocalAddress = "127.0.0.2";
        results = await service.VerifyAsync([original], default);
        Program.Assert(results.Single().State == EndpointVerificationState.Available && probe.Calls == 1,
            "不相交的地址误判占用，或未进行独占绑定探测。");

        replacement.LocalAddress = original.LocalAddress;
        scanner.Read = () => new() { Items = [replacement, original] };
        results = await service.VerifyAsync([original], default);
        Program.Assert(results.Single().State == EndpointVerificationState.Held,
            "原实例仍在时，将另一进程的并存误报为已经接管。");

        scanner.Read = () => throw new System.ComponentModel.Win32Exception(5);
        results = await service.VerifyAsync([original], default);
        Program.Assert(results.Single().State == EndpointVerificationState.Unknown, "扫描失败误报释放成功。");

        // 四维结论：已确认退出 + 瞬态滞留收敛为连接消失 + 端口可独占绑定
        int transientCalls = 0;
        var exitedSet = new HashSet<ProcessIdentity> { original.ProcessIdentity };
        scanner.Read = () => new() { Items = ++transientCalls == 1 ? [original] : [] };
        probe.Calls = 0;
        results = await service.VerifyAsync([original], default, exitedSet, allowTransientSettle: true);
        var settled = results.Single();
        Program.Assert(settled.State == EndpointVerificationState.Available
            && settled.ProcessExit == ProcessExitVerdict.ConfirmedExited
            && settled.Connection == ConnectionVerdict.Disappeared
            && settled.PortBind == PortBindVerdict.Bindable && transientCalls == 2 && probe.Calls == 1,
            "进程已退出后的内核瞬态释放未收敛，或四维结论不准确。");

        // 占用者实例未核验（如权限不足读不到 CreationTime）：证据不足必须明确标为未确认
        var unverifiedHolder = TestRow(0);
        unverifiedHolder.Pid = 999;
        scanner.Read = () => new() { Items = [unverifiedHolder] };
        results = await service.VerifyAsync([original], default, exitedSet);
        var unknown = results.Single();
        Program.Assert(unknown.State == EndpointVerificationState.Unknown
            && unknown.ProcessExit == ProcessExitVerdict.ConfirmedExited
            && unknown.Connection == ConnectionVerdict.UnverifiedHolder
            && unknown.ToString().Contains("未确认"),
            "缺少可核验实例信息时未明确标记为未确认。");

        // 进程已退出但被新实例重占：区分进程退出与端口易主
        scanner.Read = () => new() { Items = [replacement] };
        results = await service.VerifyAsync([original], default, exitedSet);
        var reoccupied = results.Single();
        Program.Assert(reoccupied.State == EndpointVerificationState.Reoccupied
            && reoccupied.ProcessExit == ProcessExitVerdict.ConfirmedExited
            && reoccupied.Connection == ConnectionVerdict.Reoccupied
            && reoccupied.ToString().Contains("进程已退出") && reoccupied.ToString().Contains("重新占用"),
            "未清晰区分原进程退出与端口被重新占用。");

        var timeWait = TestRow(0);
        timeWait.RawState = MibTcpState.TimeWait;
        timeWait.RawLocalPort = 123;
        var current = PortOperationWorkflow.Freeze([timeWait]).Single();
        current.RawLocalPort = 456;
        using var cancellation = new CancellationTokenSource();
        var reset = new Resetter(cancellation);
        scanner.Read = () => new() { Items = [current] };
        var report = await new PortReleaseService(reset, new(scanner)).ReleaseAsync([timeWait], cancellation.Token);
        Program.Assert(report.Released == 0 && report.VerificationUnknown == 1 && reset.RawPort == 456,
            "取消复检丢失已接受的请求，或使用了过期原生参数。");

        var active = PortOperationWorkflow.Freeze([current]).Single();
        active.RawState = MibTcpState.Established;
        scanner.Read = () => new() { Items = [current, active] };
        var blocker = new Resetter(cancellation);
        report = await new PortReleaseService(blocker, new(scanner)).ReleaseAsync([timeWait], default);
        Program.Assert(report.NotExecuted == 1 && report.AlreadyGone == 0 && blocker.RawPort == 0,
            "四元组重复或已经变为活跃连接时仍提交删除请求。");
    }

    internal static void DiagnosticSources()
    {
        const string http = """
            Request queue name: first
                Process IDs:
                    3456
                Registered URLs:
                    HTTP://[::1]:8080/
            Request queue name: second
                Process IDs:
                    8901
                Registered URLs:
                    HTTP://+:8081/
            """;
        var queues = HttpSysDiagnosticService.ParseQueues(http, 8080);
        Program.Assert(queues.Single().ProcessIds.SequenceEqual([3456]), "HTTP.sys 关联了其他队列的 PID。");
        Program.Assert(HttpSysDiagnosticService.MatchPortLines("http://x:99999999999999999/", 8080).Count == 0,
            "畸形 URL 端口导致误匹配。");
        Program.Assert(WindowsPortDiagnostics.ParseProxyRules(":: 8080 127.0.0.1 7777\n127.0.0.1 8081 ::1 8080", 8080).Length == 1,
            "PortProxy 将目标端口误作监听端口。");
        Program.Assert(WindowsPortDiagnostics.ParseExcludedRanges("7999 8080 *\n8081 8888\n9000 9001", 8080).Length == 1,
            "排除范围边界未精确匹配。");
        Program.Assert(WindowsPortDiagnostics.ParseWslSockets("tcp LISTEN 0 128 [::]:8080 [::]:*\nudp UNCONN 0 0 *:8081 *:*", 8080).Length == 1,
            "WSL 监听未按本地端点匹配。");
        var ordinary = TestRow(100);
        var evidence = WindowsPortDiagnostics.DescribePortRows(ordinary.LocalPort, [ordinary], DateTimeOffset.Now);
        Program.Assert(evidence.State == PortDiagnosticState.Observed && evidence.Details.Single().Contains("mock.exe"),
            "端口诊断丢失普通 Windows 进程。");
        string[] bound = WindowsPortDiagnostics.ParseBoundTcp(" TCP [::1]:8080 [::]:0 BOUND 42\n"
            + " TCP 127.0.0.1:18080 0.0.0.0:0 BOUND 43\n TCP 127.0.0.1:8080 0.0.0.0:0 LISTENING 44", 8080);
        Program.Assert(bound.Length == 1 && bound[0].Contains("[::1]:8080") && bound[0].EndsWith("42"),
            "BOUND 诊断误匹配了 TCP 状态、相似端口或遗漏 IPv6。");
        var failed = WindowsPortDiagnostics.ParseJsonEvidence("NAT", 8080, new(false, "权限不足"), _ => "match");
        var invalid = WindowsPortDiagnostics.ParseJsonEvidence("NAT", 8080, new(true, "[42]"), _ => "match");
        Program.Assert(failed.State == PortDiagnosticState.Unavailable && invalid.State == PortDiagnosticState.Unavailable,
            "缺少权限或格式错误被解释为没有规则。");
    }

    internal static async Task ScanRecoveryAndCancellation()
    {
        var scanner = new Scanner { Read = () => new() { Items = [TestRow(10)], Fingerprint = 5 } };
        using var services = new PortKiller.Modules.Ports.PortToolServices(scanner, new ProcessManagerService(), new ProcessDetailService(),
            new HttpSysDiagnosticService());
        using var workspace = new PortWorkspaceSession(services, new InlineUi(), new PortWorkspaceSnapshotSource(), default);
        await workspace.RefreshAsync(true);
        var baseline = workspace.NativeSnapshot!;
        Program.Assert(baseline.Version == 1 && baseline.CapturedAt != default, "成功快照没有序号或时间。");

        scanner.Read = () => throw new System.ComponentModel.Win32Exception(5);
        await workspace.RefreshAsync(false);
        Program.Assert(workspace.IsSnapshotStale && ReferenceEquals(baseline, workspace.NativeSnapshot) && workspace.Items.Count == 1,
            "扫描失败覆盖了仍可展示的快照。");
        scanner.Read = () => new() { Items = [TestRow(10)], Fingerprint = 5, HasChanged = false };
        await workspace.RefreshAsync(false);
        Program.Assert(!workspace.IsSnapshotStale && workspace.NativeSnapshot!.Version > baseline.Version,
            "相同端点的成功快照未清除陈旧状态。");
        workspace.AcceptScan(baseline, true);
        Program.Assert(workspace.NativeSnapshot!.Version > baseline.Version, "旧版本快照覆盖了新快照。");

        using var unblock = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scanner.Read = () =>
        {
            entered.TrySetResult();
            if (!unblock.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("测试扫描未及时释放。");
            return new ScanResult();
        };
        try
        {
            var refresh = workspace.RefreshAsync(true);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Program.Assert(ReferenceEquals(refresh, workspace.RefreshAsync(true)), "连续强制刷新未合并。");
            unblock.Set();
            await refresh.WaitAsync(TimeSpan.FromSeconds(3));
            Program.Assert(workspace.NativeSnapshot!.Version == 3 && workspace.Items.Count == 0,
                "重复强制刷新额外采集，或有效空列表未清空。");

            unblock.Reset();
            entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using var cancel = new CancellationTokenSource();
            var interrupted = services.Scans.ScanAsync(0, cancel.Token);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            cancel.Cancel();
            bool cancelled = false;
            try { await interrupted.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (OperationCanceledException) { cancelled = true; }
            var next = services.Scans.ScanAsync(0, default);
            Program.Assert(cancelled && !next.IsCompleted, "取消未按时返回，或系统采集未结束就放开串行闸口。");
            unblock.Set();
            var observation = await next.WaitAsync(TimeSpan.FromSeconds(3));
            Program.Assert(observation.Version == 4, "取消的扫描获得了成功快照序号。");
        }
        finally { unblock.Set(); await workspace.StopAsync(); }
    }

    private static PortConnection TestRow(long start) => new()
    {
        LocalAddress = "127.0.0.1", LocalPort = 18081, Pid = 128,
        ProcessName = "mock.exe", ProcessCreationTime = start, RawState = MibTcpState.Listen, State = "LISTENING"
    };

    private sealed class InlineUi : IDesktopUi
    {
        public void Post(Action action, UiPriority priority = UiPriority.Normal) => action();
        public Task InvokeAsync(Action action, UiPriority priority = UiPriority.Normal)
        {
            action();
            return Task.CompletedTask;
        }
    }

    private sealed class Scanner : NetworkScannerService
    {
        internal required Func<ScanResult> Read { get; set; }
        public override ScanResult ScanAllPorts(ulong previousFingerprint = 0) => Read();
    }

    private sealed class Probe : IEndpointAvailabilityProbe
    {
        internal int Calls;
        public Task<(bool? Available, string Evidence)> ProbeAsync(HostEndpoint endpoint, CancellationToken token)
        { Calls++; return Task.FromResult<(bool?, string)>((true, "独占绑定模拟通过")); }
    }

    private sealed class Resetter(CancellationTokenSource cancellation) : PortKiller.Modules.Ports.Abstractions.ITcpConnectionResetter
    {
        internal uint RawPort;
        public OperationResult ResetTcpConnection(PortConnection item)
        {
            RawPort = item.RawLocalPort;
            cancellation.Cancel();
            return new() { Success = true };
        }
    }
}
