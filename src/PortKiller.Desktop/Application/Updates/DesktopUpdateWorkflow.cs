using System;
using System.IO;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;
using PortKiller.Updates;
using PortKiller.Desktop.Application.Capabilities;
using PortKiller.Desktop.Application.Coordination;
using PortKiller.Desktop.Application.Settings;

namespace PortKiller.Desktop.Application.Updates;

/// <summary>更新、维护、安装租约与报告任务的唯一所有者，不持有窗口或页面。</summary>
internal sealed class DesktopUpdateWorkflow : IDesktopUpdateSource, IDisposable
{
    private readonly DesktopOperationGate _gate;
    private readonly SettingsCoordinator _settings;
    private readonly DesktopNotifications _notices;
    private readonly DesktopTaskScope _tasks;
    private readonly IDesktopUi _ui;
    private readonly CancellationToken _lifetime;
    private readonly DesktopUpdatePaths _paths;
    private UpdateService? _service;
    private ClientReportService? _reports;
    private UpdateService.InstallationLease? _installation;
    private DesktopOperationGate.Lease? _request;
    private UpdateSnapshot _snapshot = new(UpdateStage.Idle, "等待检查应用更新");
    private bool _started, _disposed;
    private string? _available, _ready;
    internal DesktopUpdateWorkflow(DesktopOperationGate gate, SettingsCoordinator settings,
        DesktopNotifications notices, DesktopTaskScope tasks, IDesktopUi ui, CancellationToken lifetime, DesktopUpdatePaths paths)
    { _gate = gate; _settings = settings; _notices = notices; _tasks = tasks; _ui = ui; _lifetime = lifetime; _paths = paths; }
    public UpdateSnapshot Snapshot => _snapshot;
    public event Action<UpdateSnapshot>? Changed;
    internal event Action? InstallationChanged;
    internal bool IsConfirming => _installation != null && !IsInstalling;
    internal bool IsInstalling { get; private set; }
    internal string VersionLabel => _service?.VersionLabel ?? "v" + UpdateService.CurrentVersion;
    internal string VersionLabelAot => _service?.VersionLabelAot ?? VersionLabel + " · Native AOT";
    internal void ConfirmStartupHealth()
    {
        if (Path.GetFullPath(_paths.InstallDirectory).TrimEnd(Path.DirectorySeparatorChar)
            .Equals(Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            UpdateInstaller.ConfirmHealth();
    }
    internal void Start()
    {
        if (_started || _disposed) return;
        _started = true;
        try
        {
            string install = _paths.InstallDirectory;
            var options = UpdateOptions.Load(install);
            try
            {
                if (options.GetClientReportUri() is { } uri)
                    _reports = new ClientReportService(uri, options.UseSystemProxy,
                        store: new ClientIdentityStore(installDirectory: install),
                        log: code => _notices.Log("ClientReport", new InvalidOperationException(code)));
            }
            catch (Exception error) { _notices.Log("ClientReportConfiguration", error); }
            _service = new UpdateService(options, CacheDirectory, installDirectory: install);
            _service.Changed += OnChanged;
            OnChanged(_service.Snapshot);
            _ = _tasks.Run(() => _service.RunAsync(_lifetime, () => _settings.Snapshot.AutoCheckForUpdates));
            NetworkChange.NetworkAvailabilityChanged += OnNetworkChanged;
            _ = _tasks.Run(() => MaintainAsync(install));
        }
        catch (Exception error)
        {
            _notices.Failure("UpdateConfiguration", error);
            OnChanged(new(UpdateStage.Failed, "更新配置无效，请检查 update-settings.json", Failure: UpdateFailure.Configuration, ErrorDetail: error.Message));
        }
    }
    private string CacheDirectory => _paths.CacheDirectory;
    private async Task MaintainAsync(string install)
    {
        UpdateCompletionNotice? notice = null;
        try
        {
            bool health = Array.IndexOf(Environment.GetCommandLineArgs(), "--update-health") >= 0;
            notice = await UpdateMaintenance.RunAsync(install, CacheDirectory, UpdateService.CurrentVersion, _lifetime, health).ConfigureAwait(false);
            if (_reports != null) await _reports.QueueAsync(UpdateService.CurrentVersion, notice?.Outcome ?? "started", _lifetime).ConfigureAwait(false);
            if (notice != null)
            {
                var completion = notice;
                await _ui.InvokeAsync(() =>
                {
                    if (_disposed || _lifetime.IsCancellationRequested) return;
                    _notices.Show(completion.IsError ? "更新已恢复" : "软件更新完成", completion.Message, completion.IsError);
                    _ = _tasks.Run(() => Task.Run(() => UpdateMaintenance.MarkConsumed(install, CacheDirectory, completion, UpdateService.CurrentVersion)));
                });
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) { _notices.Failure("UpdateStartupMaintenance", error); }
        if (_reports != null && !_lifetime.IsCancellationRequested)
        {
            if (notice == null) await _reports.ReportAsync(UpdateService.CurrentVersion, "started", _lifetime).ConfigureAwait(false);
            else await _reports.RetryPendingAsync(_lifetime).ConfigureAwait(false);
        }
    }
    private void OnChanged(UpdateSnapshot snapshot) => _ui.Post(() =>
    {
        if (_disposed || _lifetime.IsCancellationRequested) return;
        _snapshot = snapshot; Changed?.Invoke(snapshot);
        string? version = snapshot.Manifest?.Version;
        if (snapshot.Stage == UpdateStage.Ready && _ready != version)
        { _ready = version; _notices.Show("应用更新已下载", "更新已准备好，确认重启后安装。", isUpdate: true); }
        else if (snapshot.Stage == UpdateStage.Available && _available != version)
        { _available = version; _notices.Show("发现应用新版本", $"v{version} 已发布，可以开始下载更新。", isUpdate: true); }
    }, UiPriority.Background);
    private void OnNetworkChanged(object? sender, NetworkAvailabilityEventArgs args)
    {
        if (!args.IsAvailable || _disposed) return;
        NotifyEnvironmentChanged();
        if (_reports is { } reports) _ = _tasks.Run(() => reports.RetryPendingAsync(_lifetime, networkAvailable: true));
    }
    internal void NotifyEnvironmentChanged() => _service?.NotifyEnvironmentChanged();
    public Task CheckAsync(CancellationToken token) => _disposed ? Task.CompletedTask : _service?.CheckAsync(token, download: false) ?? Task.CompletedTask;
    public Task DownloadAsync(CancellationToken token) => _disposed ? Task.CompletedTask : _service?.DownloadAvailableAsync(token) ?? Task.CompletedTask;
    public void Pause() => _service?.PauseDownload();
    internal bool BeginInstallation(bool exitPending)
    {
        if (_disposed || exitPending || _installation != null || _service == null) return false;
        var request = _gate.TryBegin(DesktopOperationKind.Update);
        if (request == null) return false;
        var installation = _service.TryAcquireInstallation();
        if (installation == null) { request.Dispose(); return false; }
        _request = request; _installation = installation; _gate.Pause(request);
        InstallationChanged?.Invoke(); return true;
    }
    internal void CancelInstallation()
    {
        if (IsInstalling) return;
        _installation?.Dispose(); _installation = null;
        _request?.Dispose(); _request = null;
        NotifyEnvironmentChanged(); InstallationChanged?.Invoke();
    }
    internal async Task<string?> InstallAsync(bool exitPending)
    {
        if (_disposed || exitPending || _installation == null || !_gate.TryResume(_request, _request?.Id))
            return "当前操作尚未完成或更新请求已失效。";
        try
        {
            if (!_settings.Save()) { _gate.Pause(_request!); return "设置保存失败，请检查配置目录权限。"; }
        }
        catch (Exception error)
        {
            _gate.Pause(_request!);
            _notices.Log("UpdateSettingsSave", error);
            return "设置保存失败：" + error.Message;
        }
        IsInstalling = true; InstallationChanged?.Invoke();
        try
        {
            string package = _installation.Update.PackagePath;
            await Task.Run(() => UpdateInstaller.ArmAsync(_paths.InstallDirectory, package, _lifetime));
            // 通知交给宿主排队处理，避免安装任务等待包含自身的 StopAsync。
            _ui.Post(() => _notices.RequestHost(DesktopHostAction.Shutdown));
            return null;
        }
        catch (Exception error)
        {
            if (_reports is { } reports) _ = _tasks.Run(() => reports.ReportAsync(UpdateService.CurrentVersion, "failed", _lifetime));
            _notices.Failure("更新安装未启动", error);
            IsInstalling = false; CancelInstallation(); return "更新安装未启动：" + error.Message;
        }
        finally { IsInstalling = false; InstallationChanged?.Invoke(); }
    }
    public void Dispose()
    {
        if (_disposed) return; _disposed = true;
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkChanged;
        if (_service != null) _service.Changed -= OnChanged;
        _installation?.Dispose(); _installation = null; _request?.Dispose(); _request = null;
    }
    internal void ReleaseAfterDrain() => _reports?.Dispose();
}
