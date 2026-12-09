using PortKiller.Desktop.Application.Capabilities;
using PortKiller.Desktop.Application.Coordination;
using PortKiller.Desktop.Application.Ports;
using PortKiller.Desktop.Application.Settings;
using PortKiller.Features.Ports;
using PortKiller.Models;
using PortKiller.Services;

namespace PortKiller.Regression;

internal static class DesktopCoordinationChecks
{
    internal static void ConfirmationAndSnapshotIsolation()
    {
        var confirmations = new ConfirmationCoordinator();
        var row = new PortConnection { Pid = 123456, ProcessName = "frozen.exe", LocalPort = 18080,
            RawLocalPort = 123, ProcessCreationTime = 456, State = "LISTENING" };
        var frozen = PortOperationWorkflow.Freeze(new[] { row });
        confirmations.Publish(new InterceptOperationRequest(frozen.AsReadOnly(), "single"));
        var old = confirmations.Id;
        row.Pid = 999999; row.RawLocalPort = 999;
        Program.Assert(frozen[0].Pid == 123456 && frozen[0].RawLocalPort == 123 && frozen[0].ProcessCreationTime == 456,
            "准备后的目标随可变输入更新，或丢失进程实例与原生端口参数。");
        confirmations.Publish(new FamilyOperationRequest([], [], 0, frozen.AsReadOnly()));
        var current = confirmations.Id;
        Program.Assert(current != old && confirmations.Take<InterceptOperationRequest>(old) == null
            && !confirmations.Cancel(old) && confirmations.Take<InterceptOperationRequest>(current) == null
            && confirmations.Id == current, "旧 ID 或错误载荷消费了当前确认。");
        Program.Assert(confirmations.Take<FamilyOperationRequest>(current) != null
            && confirmations.Take<FamilyOperationRequest>(current) == null && !confirmations.Cancel(null),
            "确认可被重复消费，或空身份可取消请求。");

        var clock = new ConfirmationClock();
        var timed = new ConfirmationCoordinator(clock);
        timed.Publish(new FamilyOperationRequest([], [], 0, []), TimeSpan.FromMinutes(2));
        var pending = timed.Id;
        clock.Advance(TimeSpan.FromMinutes(2));
        Program.Assert(timed.IsExpired(pending) && timed.Take<FamilyOperationRequest>(pending) == null && timed.Id == null,
            "超时确认仍可执行，或超时后未清理请求。");
        timed.Publish(new ExitConfirmationRequest());
        clock.Advance(TimeSpan.FromMinutes(2));
        Program.Assert(timed.Take<ExitConfirmationRequest>(timed.Id) != null,
            "进程操作的超时设置影响了普通退出确认。");

        var source = new PortWorkspaceSnapshotSource();
        int publications = 0;
        source.Changed += () => publications++;
        source.Publish(frozen);
        frozen[0].LocalPort = 42;
        var read = source.Snapshot;
        read[0].ProcessName = "mutated.exe";
        Program.Assert(publications == 1 && source.Snapshot.Single().LocalPort == 18080
            && source.Snapshot.Single().ProcessName == "frozen.exe", "发布或读取边界未隔离跨页面可变对象。");
        var settings = new SettingsCoordinator(new EmptySettingsStore(), new AutoStartPreference(() => false, _ => true));
        using var hud = new HudViewModel(source, settings, new DesktopNotifications((_, _) => { }, new ImmediateUi()));
        hud.IsHudVisible = true;
        Program.Assert(hud.HudRows.Single().Port == "18080", "HUD 没有读取共享工作区。");
        var filtered = source.Snapshot.Where(x => x.LocalPort == 42).ToArray();
        Program.Assert(filtered.Length == 0 && hud.HudRows.Count == 1, "列表筛选影响了共享 HUD 状态。");
        source.Publish([]);
        Program.Assert(hud.HudRows.Count == 0, "共享空快照没有清空 HUD。");
    }

    internal static void TerminationScopeAndStaleOrigins()
    {
        var row = new PortConnection { Pid = 10001, ProcessCreationTime = 20, ProcessName = "server.exe",
            LocalAddress = "127.0.0.1", LocalPort = 18080, State = "LISTENING" };
        var newer = PortOperationWorkflow.Freeze(new[] { row }).Single();
        newer.ProcessCreationTime++;
        Program.Assert(PortOperationWorkflow.FindChangedOrigins(new[] { row }, new[] { newer }).Count == 1,
            "同名 PID 复用的监听仍被视作原目标。");
        newer.ProcessCreationTime = row.ProcessCreationTime;
        newer.LocalAddress = "0.0.0.0";
        Program.Assert(PortOperationWorkflow.FindChangedOrigins(new[] { row }, new[] { newer }).Count == 1,
            "通配监听替代原绑定后仍通过终止前复检。");
        newer.LocalAddress = row.LocalAddress;
        Program.Assert(PortOperationWorkflow.FindChangedOrigins(new[] { row }, new[] { newer }).Count == 0,
            "身份与端点一致的监听未通过核验。");
        newer.ProcessCreationTime = 0;
        Program.Assert(PortOperationWorkflow.FindChangedOrigins(new[] { row }, new[] { newer }).Count == 1,
            "创建时间缺失的进程被允许执行。");
        newer.ProcessCreationTime = row.ProcessCreationTime;
        newer.ProcessName = "svchost.exe";
        Program.Assert(!PortOperationWorkflow.CanConfirmIntercept(newer, "single"), "共享服务宿主允许被终止。");

        var snapshot = new Dictionary<int, ProcessSnapshotItem>
        {
            [10001] = new() { Pid = 10001, ParentPid = 10000, ProcessName = "server.exe" },
            [10000] = new() { Pid = 10000, ProcessName = "server.exe" },
            [10002] = new() { Pid = 10002, ParentPid = 10001, ProcessName = "app-worker.exe" },
            [10003] = new() { Pid = 10003, ParentPid = 10001, ProcessName = "svchost.exe" }
        };
        var times = new Dictionary<int, long> { [10000] = 35, [10001] = 20, [10002] = 30, [10003] = 30 };
        var roots = new[] { new ProcessTerminationTarget(row.ProcessIdentity, row.ProcessName) };
        var targets = ProcessManagerService.CollectTerminationTargets(roots, snapshot, 40, pid => times[pid], true, default);
        Program.Assert(targets.Select(x => x.Pid).SequenceEqual(new[] { 10001, 10002 }),
            "较新父 PID 或共享服务宿主进入终止范围。");
        times[10002] = 41;
        targets = ProcessManagerService.CollectTerminationTargets(roots, snapshot, 40, pid => times[pid], false, default);
        Program.Assert(targets.Select(x => x.Pid).SequenceEqual(new[] { 10001 }),
            "快照后创建的进程进入终止范围。");
    }

    internal static async Task TaskScopeDrainsAndObservesFailures()
    {
        var failures = new List<Exception>();
        var scope = new DesktopTaskScope(failures.Add);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool entered = false;
        var pending = scope.Run(async () => { entered = true; await release.Task; });
        var drain = scope.CloseAndDrainAsync();
        Program.Assert(entered && !pending.IsCompleted && !drain.IsCompleted, "任务入口未登记在途任务或停止未等待。");
        int rejected = 0;
        await scope.Run(() => { rejected++; return Task.CompletedTask; });
        Program.Assert(rejected == 0, "停止后仍执行新任务。");
        release.TrySetResult(); await drain; await pending;

        var failing = new DesktopTaskScope(failures.Add);
        var error = new InvalidOperationException("expected coordination failure");
        bool propagated = false;
        try { await failing.Run(() => throw error); }
        catch (InvalidOperationException caught) when (ReferenceEquals(caught, error)) { propagated = true; }
        await failing.CloseAndDrainAsync();
        Program.Assert(propagated && failures.Count == 1 && ReferenceEquals(failures[0], error),
            "任务失败没有被记录，或等待调用方丢失原异常。");
    }

    private sealed class EmptySettingsStore : IDesktopSettingsStore
    {
        public AppSettings Load() => new();
        public bool Save(AppSettings settings) => true;
    }
    private sealed class ConfirmationClock : TimeProvider
    {
        private long _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;
        internal void Advance(TimeSpan duration) => _timestamp += duration.Ticks;
    }

    private sealed class ImmediateUi : IDesktopUi
    {
        public void Post(Action action, UiPriority priority = UiPriority.Normal) => action();
        public Task InvokeAsync(Action action, UiPriority priority = UiPriority.Normal)
        { action(); return Task.CompletedTask; }
    }
}
