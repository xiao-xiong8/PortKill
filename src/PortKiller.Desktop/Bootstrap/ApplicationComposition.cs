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
        new("ports", "端口监控", "M4 4.5h16v6H4z M4 13.5h16v6H4z", () => ports, OwnsPage: false),
        new("kernel-diagnostics", "内核诊断", "M12 3L4 6.2V11.8C4 16.5 7.4 19.8 12 21C16.6 19.8 20 16.5 20 11.8V6.2L12 3Z M9 12.2L11.1 14.3L15.3 10.1", () => kernel, OwnsPage: false),
        new("settings", "系统设置", "M12.21 2.4h-.42a1.92 1.92 0 0 0-1.92 1.92v.17a1.92 1.92 0 0 1-.96 1.66l-.41.24a1.92 1.92 0 0 1-1.92 0l-.14-.08a1.92 1.92 0 0 0-2.62.7l-.21.36a1.92 1.92 0 0 0 .7 2.62l.14.1a1.92 1.92 0 0 1 .96 1.65v.49a1.92 1.92 0 0 1-.96 1.67l-.14.09a1.92 1.92 0 0 0-.7 2.62l.21.36a1.92 1.92 0 0 0 2.62.7l.14-.08a1.92 1.92 0 0 1 1.92 0l.41.24a1.92 1.92 0 0 1 .96 1.66V19.68a1.92 1.92 0 0 0 1.92 1.92h.42a1.92 1.92 0 0 0 1.92-1.92v-.17a1.92 1.92 0 0 1 .96-1.66l.41-.24a1.92 1.92 0 0 1 1.92 0l.14.08a1.92 1.92 0 0 0 2.62-.7l.21-.37a1.92 1.92 0 0 0-.7-2.62l-.14-.08a1.92 1.92 0 0 1-.96-1.67v-.48a1.92 1.92 0 0 1 .96-1.67l.14-.09a1.92 1.92 0 0 0 .7-2.62l-.21-.36a1.92 1.92 0 0 0-2.62-.7l-.14.08a1.92 1.92 0 0 1-1.92 0l-.41-.24a1.92 1.92 0 0 1-.96-1.66V4.32a1.92 1.92 0 0 0-1.92-1.92z M14.9 12a2.9 2.9 0 1 1-5.8 0a2.9 2.9 0 0 1 5.8 0z", () => settings, OwnsPage: false)
    ];

    internal static PortToolServices CreatePortServices(
        HttpSysDiagnosticService? diagnostics = null, NetworkScannerService? scanner = null,
        PortKiller.Models.IProcessMetadataProvider? metadata = null)
        => new(scanner ?? new NetworkScannerService(), new ProcessManagerService(),
            new ProcessDetailService(), diagnostics ?? new HttpSysDiagnosticService(),
            metadata ?? new PortKiller.Processes.WindowsProcessMetadataProvider(), ownsMetadata: metadata == null);
}
