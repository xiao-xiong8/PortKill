using System;
using System.ComponentModel;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PortKiller.Desktop.Application.Capabilities;
using PortKiller.Desktop.Application.Coordination;
using PortKiller.Desktop.Application.Ports;
using PortKiller.Desktop.Application.Updates;
using PortKiller.Features.Ports;
using PortKiller.Features.Settings;
using PortKiller.Features.KernelDiagnostics;
using PortKiller.Features.Updates;
using PortKiller.Services;

namespace PortKiller.Shell;

/// <summary>跨功能交互的所有者；端口页面只发布请求，不持有导航、设置、诊断或更新模型。</summary>
public sealed partial class DesktopCoordinator : ObservableObject, IDisposable
{
    private readonly ShellViewModel _shell;
    private readonly PortsViewModel _ports;
    private readonly SettingsViewModel _settings;
    private readonly KernelDiagnosticsViewModel _kernel;
    private readonly HudViewModel _hud;
    private readonly UpdateViewModel _updateUi;
    private readonly DesktopUpdateWorkflow _updates;
    private readonly IDesktopLifetime _lifetime;
    private readonly IDesktopSystemActions _system;
    private readonly DesktopNotifications _notifications;
    private readonly DesktopTaskScope _tasks;
    private readonly DesktopOperationGate _operations;
    private readonly PortWorkspaceSession _workspace;
    private bool _disposed;

    internal DesktopCoordinator(ShellViewModel shell, PortsViewModel ports, SettingsViewModel settings,
        KernelDiagnosticsViewModel kernel, HudViewModel hud, UpdateViewModel updateUi,
        DesktopUpdateWorkflow updates, IDesktopLifetime lifetime, IDesktopSystemActions system,
        DesktopNotifications notifications, DesktopTaskScope tasks, DesktopOperationGate operations,
        PortWorkspaceSession workspace)
    {
        _shell = shell; _ports = ports; _settings = settings; _kernel = kernel; _hud = hud;
        _updateUi = updateUi; _updates = updates; _lifetime = lifetime; _system = system;
        _notifications = notifications; _tasks = tasks; _operations = operations; _workspace = workspace;
        _ports.PropertyChanged += OnPortsChanged;
        _ports.DiagnosisRequested += DiagnosePortAsync;
        _ports.AdministratorRestartRequested += RestartAsAdmin;
        _ports.AdministratorStatusChanged += OnAdministratorStatusChanged;
        _ports.ToastActionRequested += OnToastActionRequested;
        _ports.RequestShutdown += OnShutdownRequested;
        _ports.Inspector.PropertyChanged += OnInspectorChanged;
        _settings.PropertyChanged += OnSettingsChanged;
        _notifications.HostRequested += OnHostRequested;
        _updateUi.PropertyChanged += OnUpdateUiChanged;
        _updates.InstallationChanged += OnInstallationChanged;
        _shell.UpdatePortCount(_ports.TotalCount);
        _settings.LastScanSummary = _ports.LastScanSummary;
        _ports.ToastActionText = UpdateToastActionText;
    }

    private bool IsStopping => _disposed || _lifetime.IsStopping;
    public event Action? RequestShowMainWindow;
    public event Action? RequestShowUpdates;
    public event Action? RequestShutdown;
    private void OnShutdownRequested() { if (!IsStopping) RequestShutdown?.Invoke(); }
    private void OnHostRequested(DesktopHostAction action)
    {
        if (IsStopping) return;
        switch (action)
        {
            case DesktopHostAction.ShowMain: RequestShowMainWindow?.Invoke(); break;
            case DesktopHostAction.ShowUpdates: RequestShowUpdates?.Invoke(); break;
            case DesktopHostAction.Shutdown: RequestShutdown?.Invoke(); break;
        }
    }
    private void OnPortsChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (IsStopping) return;
        if (string.IsNullOrEmpty(args.PropertyName) || args.PropertyName == nameof(PortsViewModel.TotalCount))
            _shell.UpdatePortCount(_ports.TotalCount);
        if (string.IsNullOrEmpty(args.PropertyName) || args.PropertyName == nameof(PortsViewModel.LastScanSummary))
            _settings.LastScanSummary = _ports.LastScanSummary;
    }
    private void OnInspectorChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!IsStopping && (string.IsNullOrEmpty(args.PropertyName) || args.PropertyName == nameof(ProcessInspectorViewModel.InspectorVisible)))
            _shell.NotifyInspectorVisibilityChanged();
    }
    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (IsStopping) return;
        if (args.PropertyName is nameof(SettingsViewModel.IsAutoRefresh) or nameof(SettingsViewModel.SelectedInterval))
            _workspace.Configure(_settings.IsAutoRefresh, _settings.SelectedInterval);
        if (args.PropertyName == nameof(SettingsViewModel.IsAutoRefresh)) OnPropertyChanged(nameof(IsTrayPauseChecked));
    }
    private void OnAdministratorStatusChanged(bool isAdmin) { if (!IsStopping) _settings.IsAdmin = isAdmin; }
    private void OnToastActionRequested() => OpenUpdateEntryCommand.Execute(null);
    private async Task DiagnosePortAsync(int port)
    {
        if (IsStopping || !_shell.Select("kernel-diagnostics")) return;
        await _kernel.DiagnosePortAsync(port);
    }
    public bool IsTrayPauseChecked => !_settings.IsAutoRefresh;
    [RelayCommand] private void ToggleHud() { if (!IsStopping) _hud.IsHudVisible = !_hud.IsHudVisible; }
    [RelayCommand] private void ToggleWatch() => ToggleWatchFromTray();
    [RelayCommand] private void ToggleWatchFromTray()
    {
        if (IsStopping) return;
        _settings.IsAutoRefresh = !_settings.IsAutoRefresh;
        _notifications.Show(_settings.IsAutoRefresh ? "已恢复后台实时监听" : "已暂停后台实时监听",
            _settings.IsAutoRefresh ? $"低开销增量监听已恢复 · 间隔 {_settings.SelectedInterval}" : "实时监听已暂停，可随时从状态栏或托盘恢复");
    }
    [RelayCommand] private void ShowMainFromTray() { if (!IsStopping) RequestShowMainWindow?.Invoke(); }
    [RelayCommand] private void OpenSettingsFromTray()
    {
        if (IsStopping) return;
        _shell.Select("settings"); RequestShowMainWindow?.Invoke();
    }
    [RelayCommand] public async Task ReleaseAllFromTrayAsync()
    {
        if (IsStopping) return;
        RequestShowMainWindow?.Invoke(); await _ports.ReleaseAllTimeWaitAsync();
    }
    [RelayCommand] private void RestartAsAdmin()
    {
        if (IsStopping || _settings.IsAdmin || !_settings.PrepareAdministratorRestart()) return;
        if (_system.RestartAsAdministrator()) RequestShutdown?.Invoke();
        else _notifications.Show("未完成管理员授权", "授权已取消或启动失败；当前窗口继续运行，管理员启动偏好已保存。", true);
    }
    internal MemoryDiagnosticState CaptureMemoryDiagnosticState() => _ports.CaptureMemoryDiagnosticState() with
    {
        HudRows = _hud.HudRows.Count, KernelRows = _kernel.KernelItems.Count,
        AutoRefresh = _settings.IsAutoRefresh, CurrentView = _shell.IsPortsViewVisible ? 0 : _shell.IsKernelViewVisible ? 1 : 2,
        HudVisible = _hud.IsHudVisible
    };
    public void Dispose()
    {
        if (_disposed) return; _disposed = true;
        _ports.PropertyChanged -= OnPortsChanged;
        _ports.DiagnosisRequested -= DiagnosePortAsync;
        _ports.AdministratorRestartRequested -= RestartAsAdmin;
        _ports.AdministratorStatusChanged -= OnAdministratorStatusChanged;
        _ports.ToastActionRequested -= OnToastActionRequested;
        _ports.RequestShutdown -= OnShutdownRequested;
        _ports.Inspector.PropertyChanged -= OnInspectorChanged;
        _settings.PropertyChanged -= OnSettingsChanged;
        _notifications.HostRequested -= OnHostRequested;
        _updateUi.PropertyChanged -= OnUpdateUiChanged;
        _updates.InstallationChanged -= OnInstallationChanged;
    }
}
