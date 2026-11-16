using PortKiller.Bootstrap;
using PortKiller.Desktop.Application.Capabilities;
using PortKiller.Desktop.Application.Coordination;
using PortKiller.Desktop.Application.Settings;
using PortKiller.Modules.Ports;
using PortKiller.Models;
using PortKiller.Presentation;
using PortKiller.Services;
using PortKiller.Shell;
using PortKiller.Updates;

namespace PortKiller.Regression;

internal static class DesktopCoordinatorChecks
{
    internal static void PageOwnership()
    {
        var owned = new TrackingPage();
        var borrowed = new TrackingPage();
        int unusedCreations = 0;
        var shell = new ShellViewModel(new[]
        {
            new ToolRegistration("owned", "自有", "", () => owned),
            new ToolRegistration("borrowed", "借用", "", () => borrowed, OwnsPage: false),
            new ToolRegistration("unused", "未访问", "", () => { unusedCreations++; return new TrackingPage(); })
        });
        shell.Select("borrowed");
        shell.Dispose();
        shell.Dispose();
        Program.Assert(owned.Disposals == 1 && borrowed.Disposals == 0 && unusedCreations == 0,
            "Shell 重复释放自有页面、释放借用页面，或为清理而创建未访问页面。");
        Program.Assert(borrowed.Deactivations == 1 && !shell.Select("owned"),
            "Shell 停止时没有停用借用页面，或停止后仍接受导航。");
        borrowed.Dispose();
        Program.Assert(borrowed.Disposals == 1, "外部所有者无法独立释放借用页面。");
    }

    /// <summary>不启动 Runtime；系统操作和调度均替换为 Mock，不创建窗口或访问网络。</summary>
    internal static async Task RoutingAndShutdown()
    {
        var ui = new ImmediateUi();
        var system = new MockSystem();
        var settings = new SettingsCoordinator(new MemorySettings(), new AutoStartPreference(() => false, _ => true));
        var services = new PortToolServices(new NetworkScannerService(), new ProcessManagerService(),
            new ProcessDetailService(), new HttpSysDiagnosticService());
        string unusedDirectory = Path.Combine(Path.GetTempPath(), "PortKiller.Coordinator-" + Guid.NewGuid().ToString("N"));
        using var runtime = new DesktopRuntime(services, settings, new NoOpAppearance(), ui, system, system,
            new(unusedDirectory, Path.Combine(unusedDirectory, "cache")));
        try
        {
            var desktop = runtime.Desktop;
            var ports = runtime.ViewModel;
            int mainRequests = 0, updateRequests = 0, shutdownRequests = 0, changes = 0, inspectorChanges = 0;
            desktop.RequestShowMainWindow += () => mainRequests++;
            desktop.RequestShowUpdates += () => updateRequests++;
            desktop.RequestShutdown += () => shutdownRequests++;
            desktop.PropertyChanged += (_, _) => changes++;
            runtime.Shell.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ShellViewModel.ShowInspector)) inspectorChanges++; };
            runtime.Notifications.RequestHost(DesktopHostAction.ShowMain);
            runtime.Notifications.RequestHost(DesktopHostAction.ShowUpdates);
            Program.Assert(mainRequests == 1 && updateRequests == 1, "应用宿主请求没有经过 Shell 协调对象路由。");

            ports.TotalCount = 7;
            Program.Assert(runtime.Shell.Tools.Single(t => t.Id == "ports").Badge == "7",
                "端口计数没有联动导航徽章。");
            ports.ApplyScanResult(new ScanResult { Items = [] }, true);
            Program.Assert(runtime.SettingsViewModel.LastScanSummary == ports.LastScanSummary,
                "扫描摘要没有联动独立设置页面。");
            desktop.ToggleWatchFromTrayCommand.Execute(null);
            Program.Assert(!runtime.SettingsViewModel.IsAutoRefresh && desktop.IsTrayPauseChecked,
                "托盘暂停没有同步设置页和勾选状态。");
            desktop.ToggleHudCommand.Execute(null);
            runtime.Inspector.InspectorVisible = true;
            Program.Assert(runtime.Hud.IsHudVisible && runtime.Shell.ShowInspector && inspectorChanges == 1,
                "HUD 或详情可见性没有经过独立状态所有者联动。");

            runtime.UpdateUi.Apply(new(UpdateStage.Downloading, "mock", new UpdateManifest { Size = 1000 }, 380));
            Program.Assert(desktop.UpdateBadgeText == "38%" && ports.ToastActionText == "查看进度",
                "更新进度或反馈动作文案没有同步。");
            ports.IsUpdateToast = true;
            ports.OpenToastActionCommand.Execute(null);
            Program.Assert(updateRequests == 2, "页面反馈动作没有路由到 Shell 更新入口。");
            desktop.AutoCheckForUpdates = false;
            Program.Assert(!runtime.UpdateUi.AutomaticCheck, "自动检查设置没有转交更新模型。");
            ports.RestartAsAdmin();
            Program.Assert(system.Restarts == 1 && shutdownRequests == 0,
                "管理员重启意图丢失，或取消授权后退出了当前程序。");
            ports.IsExitConfirmVisible = true;
            ports.ConfirmExit(ports.ExitConfirmationId);
            Program.Assert(shutdownRequests == 1, "端口页面退出请求未路由到宿主。");

            desktop.Dispose();
            desktop.Dispose();
            int beforeChanges = changes, beforeInspector = inspectorChanges;
            string badge = runtime.Shell.Tools.Single(t => t.Id == "ports").Badge;
            string toastAction = ports.ToastActionText;
            ports.TotalCount = 9;
            runtime.Inspector.InspectorVisible = false;
            runtime.SettingsViewModel.IsAutoRefresh = true;
            runtime.UpdateUi.Apply(new(UpdateStage.Ready, "mock"));
            runtime.Notifications.RequestHost(DesktopHostAction.ShowMain);
            runtime.Notifications.RequestHost(DesktopHostAction.ShowUpdates);
            runtime.Notifications.RequestHost(DesktopHostAction.Shutdown);
            ports.OpenToastActionCommand.Execute(null);
            ports.RestartAsAdmin();
            desktop.ShowMainFromTrayCommand.Execute(null);
            desktop.OpenSettingsFromTrayCommand.Execute(null);
            desktop.OpenUpdatesCommand.Execute(null);
            await desktop.OpenUpdateEntryCommand.ExecuteAsync(null);
            await desktop.CheckForUpdatesCommand.ExecuteAsync(null);
            await desktop.ReleaseAllFromTrayCommand.ExecuteAsync(null);
            desktop.RequestInstallUpdateCommand.Execute(null);
            desktop.CancelInstallUpdateCommand.Execute(null);
            desktop.RestartAsAdminCommand.Execute(null);
            desktop.ToggleHudCommand.Execute(null);
            desktop.ToggleWatchFromTrayCommand.Execute(null);
            desktop.AutoCheckForUpdates = true;
            Program.Assert(changes == beforeChanges && inspectorChanges == beforeInspector
                && runtime.Shell.Tools.Single(t => t.Id == "ports").Badge == badge && ports.ToastActionText == toastAction,
                "协调对象释放后仍接收页面事件或发布跨页面状态。");
            Program.Assert(mainRequests == 1 && updateRequests == 2 && shutdownRequests == 1 && system.Restarts == 1
                && runtime.Hud.IsHudVisible && runtime.SettingsViewModel.IsAutoRefresh && !runtime.UpdateUi.AutomaticCheck
                && runtime.Shell.Selected.Id == "ports" && !runtime.HasStarted,
                "协调对象释放后仍能导航、调用宿主、修改设置或启动后台操作。");
        }
        finally { await runtime.StopAsync(); }
    }

    private sealed class TrackingPage : IToolPageLifecycle, IDisposable
    {
        internal int Disposals, Deactivations;
        public void Activate() { }
        public void Deactivate() => Deactivations++;
        public void Dispose() => Disposals++;
    }
    private sealed class ImmediateUi : IDesktopUi
    {
        public void Post(Action action, UiPriority priority = UiPriority.Normal) => action();
        public Task InvokeAsync(Action action, UiPriority priority = UiPriority.Normal) { action(); return Task.CompletedTask; }
    }
    private sealed class MockSystem : IDesktopSystemActions, IDesktopClipboard
    {
        internal int Restarts;
        public bool IsAdministrator() => false;
        public bool RestartAsAdministrator() { Restarts++; return false; }
        public void OpenServicesManager() { }
        public bool OpenProcessLocation(int pid) => false;
        public Task SetTextAsync(string text) => Task.CompletedTask;
    }
    private sealed class MemorySettings : IDesktopSettingsStore
    {
        public AppSettings Load() => new();
        public bool Save(AppSettings settings) => true;
    }
    private sealed class NoOpAppearance : IDesktopAppearance
    {
        public void ApplyTheme(string theme) { }
        public void ApplyTypography(double uiSize, double monoSize, bool scaleHeadings, string uiFont, string monoFont) { }
    }
}
