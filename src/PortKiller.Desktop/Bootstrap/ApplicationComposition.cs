using PortKiller.Modules.Ports;
using PortKiller.Services;
using PortKiller.Shell;
using PortKiller.Adapters.Settings;
using PortKiller.Desktop.Application.Settings;
using PortKiller.Native;
using PortKiller.Presentation;

namespace PortKiller.Bootstrap;

/// <summary>桌面宿主的显式组合入口；构造依赖时不执行系统查询。</summary>
internal static class ApplicationComposition
{
    /// <summary>显式创建桌面依赖；传入的服务集合将其释放责任转交 Runtime。</summary>
    internal static DesktopRuntime CreateDesktopRuntime(PortToolServices? services = null,
        SettingsCoordinator? settings = null, IDesktopAppearance? appearance = null,
        PortKiller.Desktop.Application.Updates.DesktopUpdatePaths? updatePaths = null)
    {
        var ports = services ?? CreatePortServices();
        try
        {
            var system = new PortKiller.Adapters.Windows.DesktopSystemActions(ports.Processes);
            return new DesktopRuntime(ports,
                settings ?? new SettingsCoordinator(new DesktopSettingsStore(),
                    new AutoStartPreference(AutoStartHelper.IsAutoStartEnabled, AutoStartHelper.SetAutoStart)),
                appearance ?? new DesktopAppearance(), new DesktopUi(), system, system,
                updatePaths ?? new(System.AppContext.BaseDirectory,
                    System.IO.Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData), "PortKiller", "updates")));
        }
        catch
        {
            DesktopRuntime.TryCleanup("DesktopCompositionPorts", ports.Dispose);
            throw;
        }
    }

    internal static DesktopRuntime CreateDesktopRuntime(
        HttpSysDiagnosticService diagnosticService, NetworkScannerService? scannerService = null)
        => CreateDesktopRuntime(CreatePortServices(diagnosticService, scannerService));

    internal static PortKiller.Features.Updates.UpdateViewModel CreateUpdateViewModel(DesktopRuntime runtime)
        => new(runtime.Lifetime,
            beginInstall: () => runtime.Updates.BeginInstallation(runtime.ViewModel.IsExitConfirmVisible),
            install: () => runtime.Updates.InstallAsync(runtime.ViewModel.IsExitConfirmVisible),
            cancelInstall: runtime.Updates.CancelInstallation,
            saveAutomaticCheck: value =>
            {
                bool saved = !runtime.Settings.IsLoaded || runtime.Settings.Update(s => s.AutoCheckForUpdates = value, rollbackOnFailure: true);
                if (saved) runtime.Updates.NotifyEnvironmentChanged();
                return saved;
            }, ui: runtime.Ui);

    internal static PortKiller.Shell.ToolRegistration[] CreateToolCatalog(PortKiller.Features.Ports.PortsViewModel ports,
        PortKiller.Features.KernelDiagnostics.KernelDiagnosticsViewModel kernel, PortKiller.Features.Settings.SettingsViewModel settings) =>
    [
        new("ports", "端口监控", "M3 4h18v7H3z M3 14h18v7H3z", () => ports, OwnsPage: false),
        new("kernel-diagnostics", "内核诊断", "M12 21s7-3.2 7-9V5.6L12 3 5 5.6V12c0 5.8 7 9 7 9Z M9 12l2 2 4-4", () => kernel, OwnsPage: false),
        new("settings", "系统设置", "M12 3v3 M12 18v3 M3 12h3 M18 12h3 M6 6l2 2 M16 16l2 2 M6 18l2-2 M16 8l2-2 M15 12a3 3 0 1 1-6 0 3 3 0 0 1 6 0", () => settings, OwnsPage: false)
    ];

    internal static PortToolServices CreatePortServices(
        HttpSysDiagnosticService? diagnostics = null, NetworkScannerService? scanner = null,
        PortKiller.Models.IProcessMetadataProvider? metadata = null)
        => new(scanner ?? new NetworkScannerService(), new ProcessManagerService(),
            new ProcessDetailService(), diagnostics ?? new HttpSysDiagnosticService(),
            metadata ?? new PortKiller.Processes.WindowsProcessMetadataProvider(), ownsMetadata: metadata == null);
}
