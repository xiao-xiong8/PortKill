using System.Net.NetworkInformation;
using PortKiller.Desktop.Application.Capabilities;
using PortKiller.Desktop.Application.Coordination;
using PortKiller.Desktop.Application.Settings;
using PortKiller.Updates;

namespace PortKiller.Desktop.Application.Updates;

/// <summary>更新、维护、安装租约与报告任务的唯一所有者，不持有窗口或页面。</summary>
internal sealed class DesktopUpdateWorkflow(DesktopOperationGate gate, SettingsCoordinator settings,
    DesktopNotifications notices, DesktopTaskScope tasks, IDesktopUi ui, CancellationToken lifetime, DesktopUpdatePaths paths)
    : IDesktopUpdateSource, IDisposable
{
    private UpdateService? _service;
    private ClientReportService? _reports;
    private UpdateService.InstallationLease? _installation;
    private DesktopOperationGate.Lease? _request;
    private UpdateSnapshot _snapshot = new(UpdateStage.Idle, "等待检查应用更新");
    private bool _started, _disposed;
    private string? _available, _ready;

    public UpdateSnapshot Snapshot => _snapshot;
    public event Action<UpdateSnapshot>? Changed;
    internal event Action? InstallationChanged;
    internal bool IsConfirming => _installation != null && !IsInstalling;
    internal bool IsInstalling { get; private set; }
    internal string VersionLabel => _service?.VersionLabel ?? "v" + UpdateService.CurrentVersion;
    internal string VersionLabelAot => _service?.VersionLabelAot ?? VersionLabel + " · Native AOT";

    internal void ConfirmStartupHealth()
    {
        if (Path.GetFullPath(paths.InstallDirectory).TrimEnd(Path.DirectorySeparatorChar)
            .Equals(Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            UpdateInstaller.ConfirmHealth();
    }

    internal void Start()
    {
        if (_started || _disposed) return;
        _started = true;
        try
        {
            string install = paths.InstallDirectory;
            var options = UpdateOptions.Load(install);
            try
            {
                if (options.GetClientReportUri() is { } uri)
                    _reports = new ClientReportService(uri, options.UseSystemProxy,
                        store: new ClientIdentityStore(installDirectory: install),
                        log: code => notices.Log("ClientReport", new InvalidOperationException(code)));
            }
            catch (Exception error) { notices.Log("ClientReportConfiguration", error); }
            _service = new UpdateService(options, paths.CacheDirectory, installDirectory: install);
            _service.Changed += OnChanged;
            OnChanged(_service.Snapshot);
            _ = tasks.Run(() => _service.RunAsync(lifetime, () => settings.Snapshot.AutoCheckForUpdates));
            NetworkChange.NetworkAvailabilityChanged += OnNetworkChanged;
            _ = tasks.Run(() => MaintainAsync(install));
        }
        catch (Exception error)
        {
            notices.Failure("UpdateConfiguration", error);
            OnChanged(new(UpdateStage.Failed, "更新配置无效，请检查 update-settings.json", Failure: UpdateFailure.Configuration, ErrorDetail: error.Message));
        }
    }

    private async Task MaintainAsync(string install)
    {
        UpdateCompletionNotice? notice = null;
        try
        {
            bool health = Array.IndexOf(Environment.GetCommandLineArgs(), "--update-health") >= 0;
            notice = await UpdateMaintenance.RunAsync(install, paths.CacheDirectory, UpdateService.CurrentVersion, lifetime, health).ConfigureAwait(false);
            if (_reports != null) await _reports.QueueAsync(UpdateService.CurrentVersion, notice?.Outcome ?? "started", lifetime).ConfigureAwait(false);
            if (notice != null)
            {
                var completion = notice;
                await ui.InvokeAsync(() =>
                {
                    if (_disposed || lifetime.IsCancellationRequested) return;
                    notices.Show(completion.IsError ? "更新已恢复" : "软件更新完成", completion.Message, completion.IsError);
                    _ = tasks.Run(() => Task.Run(() => UpdateMaintenance.MarkConsumed(install, paths.CacheDirectory, completion, UpdateService.CurrentVersion)));
                });
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error) { notices.Failure("UpdateStartupMaintenance", error); }
        if (_reports != null && !lifetime.IsCancellationRequested)
        {
            if (notice == null) await _reports.ReportAsync(UpdateService.CurrentVersion, "started", lifetime).ConfigureAwait(false);
            else await _reports.RetryPendingAsync(lifetime).ConfigureAwait(false);
        }
    }

    private void OnChanged(UpdateSnapshot snapshot) => ui.Post(() =>
    {
        if (_disposed || lifetime.IsCancellationRequested) return;
        _snapshot = snapshot; Changed?.Invoke(snapshot);
        string? version = snapshot.Manifest?.Version;
        if (snapshot.Stage == UpdateStage.Ready && _ready != version)
        { _ready = version; notices.Show("应用更新已下载", "更新已准备好，确认重启后安装。", isUpdate: true); }
        else if (snapshot.Stage == UpdateStage.Available && _available != version)
        { _available = version; notices.Show("发现应用新版本", $"v{version} 已发布，可以开始下载更新。", isUpdate: true); }
    }, UiPriority.Background);

    private void OnNetworkChanged(object? sender, NetworkAvailabilityEventArgs args)
    {
        if (!args.IsAvailable || _disposed) return;
        NotifyEnvironmentChanged();
        if (_reports is { } reports) _ = tasks.Run(() => reports.RetryPendingAsync(lifetime, networkAvailable: true));
    }

    internal void NotifyEnvironmentChanged() => _service?.NotifyEnvironmentChanged();
    public Task CheckAsync(CancellationToken token) => _disposed ? Task.CompletedTask : _service?.CheckAsync(token, download: false) ?? Task.CompletedTask;
    public Task DownloadAsync(CancellationToken token) => _disposed ? Task.CompletedTask : _service?.DownloadAvailableAsync(token) ?? Task.CompletedTask;
    public void Pause() => _service?.PauseDownload();

    internal bool BeginInstallation(bool exitPending)
    {
        if (_disposed || exitPending || _installation != null || _service == null) return false;
        if (gate.TryBegin(DesktopOperationKind.Update) is not { } request) return false;
        if (_service.TryAcquireInstallation() is not { } installation) { request.Dispose(); return false; }
        _request = request; _installation = installation; gate.Pause(request);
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
        if (_disposed || exitPending || _installation == null || !gate.TryResume(_request, _request?.Id))
            return "当前操作尚未完成或更新请求已失效。";
        try { if (!settings.Save()) { gate.Pause(_request!); return "设置保存失败，请检查配置目录权限。"; } }
        catch (Exception error) { gate.Pause(_request!); notices.Log("UpdateSettingsSave", error); return "设置保存失败：" + error.Message; }

        IsInstalling = true; InstallationChanged?.Invoke();
        try
        {
            string package = _installation.Update.PackagePath;
            await Task.Run(() => UpdateInstaller.ArmAsync(paths.InstallDirectory, package, lifetime));
            ui.Post(() => notices.RequestHost(DesktopHostAction.Shutdown));
            return null;
        }
        catch (Exception error)
        {
            if (_reports is { } reports) _ = tasks.Run(() => reports.ReportAsync(UpdateService.CurrentVersion, "failed", lifetime));
            notices.Failure("更新安装未启动", error);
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
