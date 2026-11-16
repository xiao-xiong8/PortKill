using PortKiller.Bootstrap;
using PortKiller.Docker;
using PortKiller.Models;
using PortKiller.Modules.Ports;
using PortKiller.Services;
using PortKiller.Desktop.Application.Settings;
using PortKiller.Presentation;

namespace PortKiller.Regression;

internal static class DesktopRuntimeChecks
{
    internal static async Task OwnershipAndShutdown()
    {
        foreach (bool ownsMetadata in new[] { false, true })
        {
            var metadata = new TrackingMetadata();
            var engine = new TrackingEngine();
            var services = new PortToolServices(new NetworkScannerService(), new ProcessManagerService(),
                new ProcessDetailService(), new HttpSysDiagnosticService(), metadata, ownsMetadata, dockerEngine: engine);
            var store = new TrackingSettingsStore();
            var settings = new SettingsCoordinator(store, new AutoStartPreference(() => true, _ => true));
            var appearance = new TrackingAppearance();
            using var runtime = DesktopTestRuntime.Create(services, settings, appearance);
            var lifetime = runtime.Lifetime;
            Program.Assert(ReferenceEquals(runtime.PortServices, services) && !runtime.HasStarted && !runtime.IsStopping,
                "组合根没有使用传入服务，或构造期间提前进入启动/退出状态。");
            Program.Assert(engine.Requests == 0 && metadata.Observations == 0 && metadata.SessionCount == 1,
                "构造期间启动了采集或重复创建元数据会话。");
            Program.Assert(metadata.SubscriberCount == 1, "工作区没有唯一订阅共享元数据。");
            Program.Assert(ReferenceEquals(runtime.Settings, settings) && !settings.IsLoaded && store.Loads == 0,
                "装配没有使用注入的配置协调器，或构造期间读取配置。");
            runtime.SettingsViewModel.SetTheme("浅色模式");
            runtime.Hud.SavePosition(120, 240);
            runtime.ViewModel.SaveColumnState();
            Program.Assert(appearance.Theme == "浅色模式" && store.Saves == 0 && store.Loads == 0,
                "主题未调用注入的呈现能力，或启动前将默认配置写入存储。");
            runtime.SettingsViewModel.Restore(settings.Load());
            runtime.SettingsViewModel.CompleteRestore();
            Program.Assert(store.Loads == 1 && store.Saves == 0,
                "独立设置页恢复时回写了未完成的默认配置。");
            Program.Assert(runtime.SettingsViewModel.PrepareAdministratorRestart() && store.Saves == 1 &&
                settings.Snapshot.AlwaysRunAsAdmin && runtime.SettingsViewModel.AlwaysRunAsAdmin,
                "管理员重启偏好未由设置页单次保存，或旧端口抑制状态影响了新设置页。");

            int exits = 0;
            runtime.ViewModel.RequestShutdown += () => exits++;
            runtime.ViewModel.IsExitConfirmVisible = true;
            var oldExit = runtime.ViewModel.ExitConfirmationId;
            runtime.ViewModel.IsExitConfirmVisible = false;
            runtime.ViewModel.IsExitConfirmVisible = true;
            runtime.ViewModel.ConfirmExit(oldExit);
            runtime.ViewModel.CancelExit(oldExit);
            Program.Assert(runtime.ViewModel.IsExitConfirmVisible && exits == 0,
                "旧退出事件消费了新的退出确认。");
            runtime.ViewModel.CancelExit(runtime.ViewModel.ExitConfirmationId);

            int cancellations = 0;
            using var registration = lifetime.Register(() => cancellations++);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = runtime.Tasks.Run(() => release.Task);
            var stop = runtime.StopAsync();
            try
            {
                Program.Assert(ReferenceEquals(stop, runtime.StopAsync()) && !stop.IsCompleted,
                    "重复停止未返回同一任务，或未等待在途任务。");
                Program.Assert(engine.Disposals == 0 && metadata.SessionDisposals == 0,
                    "在途任务完成前释放了共享服务。");
            }
            finally { release.TrySetResult(); await stop; }
            runtime.Dispose();
            runtime.ViewModel.PrepareShutdown();

            Program.Assert(runtime.IsStopping && lifetime.IsCancellationRequested && cancellations == 1,
                "重复退出没有保持同一取消所有权。");
            Program.Assert(engine.Disposals == 1 && metadata.SessionDisposals == 1 && metadata.SubscriberCount == 0,
                "共享服务/会话被重复释放，或页面订阅没有解绑。");
            Program.Assert(metadata.Disposals == (ownsMetadata ? 1 : 0), "误释放借用的元数据提供者或遗漏自有提供者。");
            Program.Assert(runtime.ViewModel.StartAsync().IsCompletedSuccessfully && !runtime.HasStarted
                && engine.Requests == 0 && metadata.Observations == 0,
                "退出后仍能重新启动后台服务。");
            if (!ownsMetadata) metadata.Dispose();
        }
    }

    private sealed class TrackingSettingsStore : IDesktopSettingsStore
    {
        internal int Loads, Saves;
        public AppSettings Load() { Loads++; return new AppSettings(); }
        public bool Save(AppSettings settings) { Saves++; return true; }
    }

    private sealed class TrackingAppearance : IDesktopAppearance
    {
        internal string? Theme;
        public void ApplyTheme(string theme) => Theme = theme;
        public void ApplyTypography(double uiSize, double monoSize, bool scaleHeadings, string uiFont, string monoFont) { }
    }

    private sealed class TrackingMetadata : IProcessMetadataProvider
    {
        private Action? _changed;
        public int SessionCount, Observations, SessionDisposals, Disposals;
        public int SubscriberCount => _changed?.GetInvocationList().Length ?? 0;
        public event Action? Changed { add => _changed += value; remove => _changed -= value; }
        public IReadOnlyDictionary<ProcessIdentity, ProcessMetadata> Snapshot { get; } =
            new Dictionary<ProcessIdentity, ProcessMetadata>();
        public IProcessMetadataSession CreateSession() { SessionCount++; return new Session(this); }
        public void Dispose() => Disposals++;

        private sealed class Session(TrackingMetadata owner) : IProcessMetadataSession
        {
            public IReadOnlyDictionary<int, ProcessObservation> Observe(IReadOnlyList<ProcessReference> processes)
            { owner.Observations++; return new Dictionary<int, ProcessObservation>(); }
            public void Dispose() => owner.SessionDisposals++;
        }
    }

    private sealed class TrackingEngine : IDockerEngineClient
    {
        public int Requests, Disposals;
        private InvalidOperationException UnexpectedRequest()
        { Requests++; return new InvalidOperationException("未启动的 Runtime 不应访问 Docker。"); }
        public Task<DockerInventory> ReadInventoryAsync(CancellationToken token) => throw UnexpectedRequest();
        public Task<DockerContainer?> InspectAsync(ContainerIdentity identity, CancellationToken token) => throw UnexpectedRequest();
        public Task StopGracefullyAsync(ContainerIdentity identity, CancellationToken token) => throw UnexpectedRequest();
        public Task KillAsync(ContainerIdentity identity, CancellationToken token) => throw UnexpectedRequest();
        public Task UpdateRestartPolicyAsync(ContainerIdentity identity, RestartPolicy policy, CancellationToken token) => throw UnexpectedRequest();
        public void Dispose() => Disposals++;
    }
}
