using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PortKiller.Desktop.Application.Capabilities;
using PortKiller.Desktop.Application.Coordination;
using PortKiller.Desktop.Application.Ports;
using PortKiller.Desktop.Application.Updates;
using PortKiller.Features.KernelDiagnostics;
using PortKiller.Features.Ports;
using PortKiller.Features.Settings;
using PortKiller.Features.Updates;
using PortKiller.Services;
using PortKiller.Updates;

namespace PortKiller.Shell;

/// <summary>跨功能交互与更新状态汇总的协调器。</summary>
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
        KernelDiagnosticsViewModel kernel, HudViewModel hud, UpdateViewModel updateUi, DesktopUpdateWorkflow updates,
        IDesktopLifetime lifetime, IDesktopSystemActions system, DesktopNotifications notifications,
        DesktopTaskScope tasks, DesktopOperationGate operations, PortWorkspaceSession workspace)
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

    public bool IsTrayPauseChecked => !_settings.IsAutoRefresh;
    public bool AutoCheckForUpdates { get => _updateUi.AutomaticCheck; set { if (!IsStopping) _updateUi.SetAutomaticCheck(value); } }
    public string UpdateStatus => _updateUi.Snapshot.Message;
    public bool IsUpdateReady => _updateUi.IsReady;
    public bool IsUpdateConfirmVisible => _updateUi.IsConfirming || _updates.IsConfirming;
    public bool IsInstallingUpdate => _updateUi.IsInstalling || _updates.IsInstalling;
    public string ApplicationVersion => "当前版本 " + UpdateService.CurrentVersion;
    public string VersionLabel => _updates.VersionLabel ?? "v" + UpdateService.CurrentVersion;
    public string VersionLabelAot => _updates.VersionLabelAot ?? VersionLabel + " · Native AOT";
    public bool IsUpdateBadgeVisible => _updateUi?.Snapshot.Stage is UpdateStage.Available or UpdateStage.Downloading or UpdateStage.Paused or UpdateStage.Verifying or UpdateStage.Ready or UpdateStage.Failed;
    public bool IsUpdateBadgeAvailable => _updateUi?.Snapshot.Stage == UpdateStage.Available;
    public bool IsUpdateBadgeDownloading => _updateUi?.Snapshot.Stage is UpdateStage.Downloading or UpdateStage.Verifying;
    public bool IsUpdateBadgePaused => _updateUi?.Snapshot.Stage == UpdateStage.Paused;
    public bool IsUpdateBadgeReady => _updateUi?.Snapshot.Stage == UpdateStage.Ready;
    public bool IsUpdateBadgeFailed => _updateUi?.Snapshot.Stage == UpdateStage.Failed;

    public string UpdateToastActionText => _updateUi?.Snapshot.Stage switch
    {
        UpdateStage.Available => "立即更新", UpdateStage.Paused => "继续下载", UpdateStage.Ready => "重启更新",
        UpdateStage.Downloading or UpdateStage.Verifying => "查看进度", UpdateStage.Failed => "重试更新", _ => "查看更新"
    };

    public string UpdateBadgeText => _updateUi?.Snapshot is { } s ? s.Stage switch
    {
        UpdateStage.Available => "新版本",
        UpdateStage.Downloading => s.Percent > 0 ? $"{Math.Round(s.Percent):0}%" : "下载中",
        UpdateStage.Paused => "继续下载", UpdateStage.Verifying => "校验中",
        UpdateStage.Ready => "重启更新", UpdateStage.Failed => "更新重试", _ => string.Empty
    } : string.Empty;

    public string UpdateBadgeTooltip => _updateUi?.Snapshot is { } s ? (s.Stage, s.Manifest?.Version) switch
    {
        (UpdateStage.Available, { } v) => $"发现新版本 v{v}，点击开始下载", (UpdateStage.Available, null) => "发现新版本，点击开始下载",
        (UpdateStage.Downloading, { } v) => $"正在下载 v{v}，点击查看进度", (UpdateStage.Downloading, null) => "正在下载更新，点击查看进度",
        (UpdateStage.Paused, _) => "更新下载已暂停，点击继续", (UpdateStage.Verifying, _) => "正在校验更新包，点击查看进度",
        (UpdateStage.Ready, { } v) => $"v{v} 已准备好，点击重启安装", (UpdateStage.Ready, null) => "更新已准备好，点击重启安装",
        (UpdateStage.Failed, _) => "更新遇到问题，点击查看详情并重试", _ => "打开软件更新"
    } : "打开软件更新";

    public string UpdateBadgeMenuText => _updateUi?.Snapshot is { } s ? (s.Stage, s.Manifest?.Version) switch
    {
        (UpdateStage.Available, { } v) => $"发现新版本 v{v}", (UpdateStage.Available, null) => "发现新版本",
        (UpdateStage.Downloading or UpdateStage.Verifying, _) => "查看更新进度", (UpdateStage.Paused, _) => "继续下载更新",
        (UpdateStage.Ready, { } v) => $"重启并更新到 v{v}", (UpdateStage.Ready, null) => "重启并更新",
        (UpdateStage.Failed, _) => "重试更新", _ => "打开软件更新"
    } : "打开软件更新";

    internal void NotifyUpdateEnvironmentChanged() { if (!IsStopping) _updates.NotifyEnvironmentChanged(); }
    private void OnShutdownRequested() { if (!IsStopping) RequestShutdown?.Invoke(); }
    private void OnAdministratorStatusChanged(bool isAdmin) { if (!IsStopping) _settings.IsAdmin = isAdmin; }
    private void OnToastActionRequested() => OpenUpdateEntryCommand.Execute(null);
    private void OnInstallationChanged() { if (!IsStopping) { OnPropertyChanged(nameof(IsUpdateConfirmVisible)); OnPropertyChanged(nameof(IsInstallingUpdate)); } }

    private void OnHostRequested(DesktopHostAction action)
    {
        if (IsStopping) return;
        if (action == DesktopHostAction.ShowMain) RequestShowMainWindow?.Invoke();
        else if (action == DesktopHostAction.ShowUpdates) RequestShowUpdates?.Invoke();
        else if (action == DesktopHostAction.Shutdown) RequestShutdown?.Invoke();
    }

    private void OnPortsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (IsStopping) return;
        if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(PortsViewModel.TotalCount)) _shell.UpdatePortCount(_ports.TotalCount);
        if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(PortsViewModel.LastScanSummary)) _settings.LastScanSummary = _ports.LastScanSummary;
    }

    private void OnInspectorChanged(object? sender, PropertyChangedEventArgs e)
    { if (!IsStopping && (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(ProcessInspectorViewModel.InspectorVisible))) _shell.NotifyInspectorVisibilityChanged(); }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (IsStopping) return;
        if (e.PropertyName is nameof(SettingsViewModel.IsAutoRefresh) or nameof(SettingsViewModel.SelectedInterval))
            _workspace.Configure(_settings.IsAutoRefresh, _settings.SelectedInterval);
        if (e.PropertyName == nameof(SettingsViewModel.IsAutoRefresh)) OnPropertyChanged(nameof(IsTrayPauseChecked));
    }

    private void OnUpdateUiChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (IsStopping) return;
        if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(_updateUi.Snapshot))
        {
            _ports.ToastActionText = UpdateToastActionText;
            foreach (string name in new[] { nameof(UpdateStatus), nameof(IsUpdateReady), nameof(IsUpdateBadgeVisible),
                nameof(IsUpdateBadgeAvailable), nameof(IsUpdateBadgeDownloading), nameof(IsUpdateBadgePaused),
                nameof(IsUpdateBadgeReady), nameof(IsUpdateBadgeFailed), nameof(UpdateBadgeText),
                nameof(UpdateBadgeTooltip), nameof(UpdateBadgeMenuText), nameof(UpdateToastActionText) })
                OnPropertyChanged(name);
        }
        if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName is nameof(_updateUi.IsConfirming) or nameof(_updateUi.IsInstalling)) OnInstallationChanged();
        if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(_updateUi.AutomaticCheck)) OnPropertyChanged(nameof(AutoCheckForUpdates));
    }

    private async Task DiagnosePortAsync(int port) { if (!IsStopping && _shell.Select("kernel-diagnostics")) await _kernel.DiagnosePortAsync(port); }

    [RelayCommand] private void ToggleHud() { if (!IsStopping) _hud.IsHudVisible = !_hud.IsHudVisible; }
    [RelayCommand] private void ToggleWatch() => ToggleWatchFromTray();
    [RelayCommand] private void ShowMainFromTray() { if (!IsStopping) RequestShowMainWindow?.Invoke(); }
    [RelayCommand] private void OpenSettingsFromTray() { if (!IsStopping) { _shell.Select("settings"); RequestShowMainWindow?.Invoke(); } }
    [RelayCommand] private void OpenUpdates() { if (!IsStopping) RequestShowUpdates?.Invoke(); }
    [RelayCommand] private void CancelInstallUpdate(Guid? requestId = null) { if (!IsStopping) _updateUi.CancelConfirmationCommand.Execute(requestId); }

    [RelayCommand]
    private void ToggleWatchFromTray()
    {
        if (IsStopping) return;
        _settings.IsAutoRefresh = !_settings.IsAutoRefresh;
        _notifications.Show(_settings.IsAutoRefresh ? "已恢复后台实时监听" : "已暂停后台实时监听",
            _settings.IsAutoRefresh ? $"低开销增量监听已恢复 · 间隔 {_settings.SelectedInterval}" : "实时监听已暂停，可随时从状态栏或托盘恢复");
    }

    [RelayCommand]
    public async Task ReleaseAllFromTrayAsync()
    { if (!IsStopping) { RequestShowMainWindow?.Invoke(); await _ports.ReleaseAllTimeWaitAsync(); } }

    [RelayCommand]
    private void RestartAsAdmin()
    {
        if (IsStopping || _settings.IsAdmin || !_settings.PrepareAdministratorRestart()) return;
        if (_system.RestartAsAdministrator()) RequestShutdown?.Invoke();
        else _notifications.Show("未完成管理员授权", "授权已取消或启动失败；当前窗口继续运行，管理员启动偏好已保存。", true);
    }

    [RelayCommand]
    private Task OpenUpdateEntryAsync()
    {
        if (IsStopping || _ports.IsExitConfirmVisible || IsInstallingUpdate) return Task.CompletedTask;
        RequestShowUpdates?.Invoke();
        if (!IsStopping) _ = _tasks.Run(_updateUi.OpenOrRunUpdateAsync);
        return Task.CompletedTask;
    }

    [RelayCommand]
    private async Task CheckForUpdatesAsync()
    {
        if (IsStopping) return;
        RequestShowUpdates?.Invoke();
        if (!IsStopping && !IsUpdateConfirmVisible && !IsInstallingUpdate) await _updateUi.CheckAsync();
    }

    [RelayCommand]
    private void RequestInstallUpdate()
    {
        if (IsStopping) return;
        if (_operations.HasRequest || _ports.IsExitConfirmVisible || IsInstallingUpdate)
        { _notifications.Show("请先完成当前操作", "关闭待确认操作或等待端口释放结束后，再安装更新。", true); return; }
        if (IsUpdateReady) { RequestShowUpdates?.Invoke(); _updateUi.RequestRestartConfirmation(); }
    }

    internal MemoryDiagnosticState CaptureMemoryDiagnosticState() => _ports.CaptureMemoryDiagnosticState() with
    {
        HudRows = _hud.HudRows.Count, KernelRows = _kernel.KernelItems.Count,
        AutoRefresh = _settings.IsAutoRefresh, CurrentView = _shell.IsPortsViewVisible ? 0 : _shell.IsKernelViewVisible ? 1 : 2,
        HudVisible = _hud.IsHudVisible
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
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
