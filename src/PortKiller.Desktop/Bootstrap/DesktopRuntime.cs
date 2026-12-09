using PortKiller.Desktop.Application.Capabilities;
using PortKiller.Desktop.Application.Coordination;
using PortKiller.Desktop.Application.Ports;
using PortKiller.Desktop.Application.Settings;
using PortKiller.Desktop.Application.Updates;
using PortKiller.Features.KernelDiagnostics;
using PortKiller.Features.Ports;
using PortKiller.Features.Settings;
using PortKiller.Features.Updates;
using PortKiller.Modules.Ports;
using PortKiller.Presentation;
using PortKiller.Services;
using PortKiller.Shell;

namespace PortKiller.Bootstrap;

/// <summary>桌面应用唯一生命周期所有者：装配共享会话与独立页面，关停时按序封口、排空并释放。</summary>
internal sealed class DesktopRuntime : IDisposable, IDesktopLifetime
{
    private readonly object _lifecycle = new();
    private readonly CancellationTokenSource _lifetime = new();
    private AppSettings? _preloadedPreferences;
    private Task? _startTask, _stopTask;
    private int _stopping;

    internal DesktopRuntime(PortToolServices portServices, SettingsCoordinator settings, IDesktopAppearance appearance,
        IDesktopUi ui, IDesktopSystemActions system, IDesktopClipboard clipboard, DesktopUpdatePaths updatePaths)
    {
        ArgumentNullException.ThrowIfNull(portServices);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(appearance);
        PortServices = portServices; Settings = settings; Ui = ui; System = system; Clipboard = clipboard;
        Lifetime = _lifetime.Token;
        Notifications = new(App.WriteLog, ui);
        Tasks = new(error => App.WriteLog("DesktopTask", error));
        var cleanup = new Stack<Action>();
        try
        {
            Workspace = new(portServices, ui, Snapshots, Lifetime);
            cleanup.Push(() => Workspace.StopAsync().GetAwaiter().GetResult());
            Updates = new(Operations, settings, Notifications, Tasks, ui, Lifetime, updatePaths);
            cleanup.Push(Updates.Dispose);
            Hud = new(Snapshots, settings, Notifications);
            cleanup.Push(Hud.Dispose);
            UpdateUi = ApplicationComposition.CreateUpdateViewModel(this);
            cleanup.Push(UpdateUi.Dispose);
            UpdateUi.Attach(Updates);
            SettingsViewModel = new(settings, appearance, ui, system, Notifications, new DesktopTypography(), Tasks);
            cleanup.Push(SettingsViewModel.Dispose);
            Inspector = new(portServices, Notifications, Lifetime, Tasks);
            cleanup.Push(Inspector.Dispose);
            Inspector.SetClipboard(clipboard);
            Kernel = new(Snapshots, portServices.Diagnostics, portServices.PortDiagnostics, ui, clipboard, system, Notifications, Lifetime, Tasks);
            cleanup.Push(Kernel.Dispose);
            var workflow = new PortOperationWorkflow(portServices);
            var docker = new DockerOperationWorkflow(portServices, workflow, Workspace, Notifications, request => Confirmations.Publish(request), Lifetime);
            ViewModel = new(new(this, portServices, Workspace, workflow, docker, Confirmations, settings, ui, system, clipboard, Notifications, Tasks, Operations, Inspector));
            cleanup.Push(ViewModel.StopCore);
            Shell = new(ApplicationComposition.CreateToolCatalog(ViewModel, Kernel, SettingsViewModel));
            cleanup.Push(Shell.Dispose);
            Shell.Compose(ViewModel, SettingsViewModel, Kernel, Inspector, UpdateUi, Hud);
            SettingsViewModel.Updates = UpdateUi;
            Desktop = new(Shell, ViewModel, SettingsViewModel, Kernel, Hud, UpdateUi, Updates, this, system, Notifications, Tasks, Operations, Workspace);
            cleanup.Push(Desktop.Dispose);
            Shell.AttachDesktop(Desktop);
        }
        catch
        {
            TryCleanup("DesktopConstructionCancellation", _lifetime.Cancel);
            while (cleanup.TryPop(out var release)) TryCleanup("DesktopConstructionCleanup", release);
            _lifetime.Dispose();
            throw;
        }
    }

    internal PortToolServices PortServices { get; }
    internal SettingsCoordinator Settings { get; }
    internal IDesktopUi Ui { get; }
    internal IDesktopSystemActions System { get; }
    internal IDesktopClipboard Clipboard { get; }
    internal DesktopOperationGate Operations { get; } = new();
    internal ConfirmationCoordinator Confirmations { get; } = new();
    internal PortWorkspaceSnapshotSource Snapshots { get; } = new();
    internal DesktopCoordinator Desktop { get; }
    internal ShellViewModel Shell { get; }
    internal SettingsViewModel SettingsViewModel { get; }
    internal ProcessInspectorViewModel Inspector { get; }
    internal KernelDiagnosticsViewModel Kernel { get; }
    internal UpdateViewModel UpdateUi { get; }
    internal PortsViewModel ViewModel { get; }
    internal HudViewModel Hud { get; }
    internal DesktopTaskScope Tasks { get; }
    internal DesktopUpdateWorkflow Updates { get; }
    internal PortWorkspaceSession Workspace { get; }
    internal DesktopNotifications Notifications { get; }
    public CancellationToken Lifetime { get; }
    public bool HasStarted => Volatile.Read(ref _startTask) != null;
    public bool IsStopping => Volatile.Read(ref _stopping) != 0;

    public Task StartAsync()
    {
        TaskCompletionSource completion;
        lock (_lifecycle)
        {
            if (IsStopping) return Task.CompletedTask;
            if (_startTask != null) return _startTask;
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _startTask = completion.Task;
        }
        _ = StartCoreAsync(completion);
        return completion.Task;
    }

    private async Task StartCoreAsync(TaskCompletionSource completion)
    {
        try { if (!IsStopping) await InitializeAsync(); completion.TrySetResult(); }
        catch (Exception error) { completion.TrySetException(error); }
    }

    internal void PreloadPreferencesForStartup()
    {
        if (_preloadedPreferences != null || IsStopping) return;
        try
        {
            var prefs = Settings.Load();
            _preloadedPreferences = prefs;
            SettingsViewModel.Restore(prefs);
            ViewModel.RestoreColumnPreferences(prefs);
            SettingsViewModel.CompleteRestore();
        }
        catch (Exception error) { App.WriteLog("StartupPreload", error); SettingsViewModel.EndRestore(); }
    }

    private async Task InitializeAsync()
    {
        try
        {
            var preloaded = Interlocked.Exchange(ref _preloadedPreferences, null);
            var prefs = preloaded ?? await Task.Run(Settings.Load, Lifetime);
            if (IsStopping) return;
            if (preloaded is null) { SettingsViewModel.Restore(prefs); ViewModel.RestoreColumnPreferences(prefs); }
            ViewModel.RestoreWatch(prefs);
            Hud.Restore(prefs);
            UpdateUi.SetAutomaticCheck(prefs.AutoCheckForUpdates);
            SettingsViewModel.IsAdmin = System.IsAdministrator();
            SettingsViewModel.IsAutoStart = await Task.Run(() => Settings.IsAutoStartEnabled, Lifetime);
            if (IsStopping) return;
            if (preloaded is null) SettingsViewModel.CompleteRestore();
            ViewModel.EnableBackgroundConnectionQueries();
            await Workspace.RefreshAsync(true);
            if (IsStopping) return;
            Workspace.Configure(SettingsViewModel.IsAutoRefresh, SettingsViewModel.SelectedInterval);
            Workspace.StartWatcher(); Workspace.StartInventory();
            Updates.ConfirmStartupHealth();
            Updates.Start();
        }
        catch (OperationCanceledException) when (IsStopping) { }
        catch (Exception error) { Notifications.Failure("初始化失败", error); }
        finally { SettingsViewModel.EndRestore(); }
    }

    public Task StopAsync()
    {
        TaskCompletionSource completion;
        lock (_lifecycle)
        {
            if (_stopTask != null) return _stopTask;
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _stopTask = completion.Task;
            Volatile.Write(ref _stopping, 1);
        }
        Operations.Stop();
        TryCleanup("DesktopCancellation", _lifetime.Cancel);
        TryCleanup("DesktopWorkspaceShutdown", Workspace.Dispose);
        TryCleanup("DesktopUpdatesShutdown", Updates.Dispose);
        TryCleanup("DesktopCoordinatorShutdown", Desktop.Dispose);
        TryCleanup("DesktopViewModelShutdown", ViewModel.StopCore);
        TryCleanup("DesktopShellShutdown", Shell.Dispose);
        TryCleanup("DesktopKernelShutdown", Kernel.Dispose);
        TryCleanup("DesktopSettingsShutdown", SettingsViewModel.Dispose);
        TryCleanup("DesktopInspectorShutdown", Inspector.Dispose);
        TryCleanup("DesktopUpdateUiShutdown", UpdateUi.Dispose);
        TryCleanup("DesktopHudShutdown", Hud.Dispose);
        _ = StopCoreAsync(completion);
        return completion.Task;
    }

    private async Task StopCoreAsync(TaskCompletionSource completion)
    {
        try
        {
            await Task.WhenAll(_startTask ?? Task.CompletedTask, Tasks.CloseAndDrainAsync(),
                Workspace.StopAsync(), ViewModel.DrainQueriesAsync(), UpdateUi.DrainAsync());
        }
        catch (Exception error) { App.WriteLog("DesktopStop", error); }
        finally
        {
            await PortServices.Scans.DrainAsync().ConfigureAwait(false);
            TryCleanup("DesktopUpdateReportsShutdown", Updates.ReleaseAfterDrain);
            TryCleanup("DesktopPortServicesShutdown", PortServices.Dispose);
            _lifetime.Dispose();
            completion.TrySetResult();
        }
    }

    public void Dispose() => _ = StopAsync();
    internal static void TryCleanup(string source, Action cleanup) { try { cleanup(); } catch (Exception e) { App.WriteLog(source, e); } }
}
