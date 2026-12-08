using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using PortKiller.Modules.Ports;
using PortKiller.Shell;
using PortKiller.ViewModels;
using PortKiller.Desktop.Application.Settings;
using PortKiller.Presentation;

namespace PortKiller.Bootstrap;

/// <summary>
/// 桌面应用的生命周期所有者。显式装配共享会话与独立页面，先封入口并等待任务，再释放服务。
/// </summary>
internal sealed class DesktopRuntime : IDisposable, PortKiller.Desktop.Application.Capabilities.IDesktopLifetime
{
    private readonly object _lifecycle = new();
    private readonly CancellationTokenSource _lifetime = new();
    private PortKiller.Services.AppSettings? _preloadedPreferences;
    private Task? _startTask;
    private Task? _stopTask;
    private int _stopping;

    internal DesktopRuntime(PortToolServices portServices,
        SettingsCoordinator settings, IDesktopAppearance appearance,
        PortKiller.Desktop.Application.Capabilities.IDesktopUi ui,
        PortKiller.Desktop.Application.Capabilities.IDesktopSystemActions system,
        PortKiller.Desktop.Application.Capabilities.IDesktopClipboard clipboard,
        PortKiller.Desktop.Application.Updates.DesktopUpdatePaths updatePaths)
    {
        ArgumentNullException.ThrowIfNull(portServices);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(appearance);
        PortServices = portServices;
        Settings = settings;
        Ui = ui; System = system; Clipboard = clipboard;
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
            Kernel = new(Snapshots, portServices.Diagnostics, ui, clipboard, system, Notifications, Lifetime, Tasks);
            cleanup.Push(Kernel.Dispose);
            var workflow = new PortKiller.Desktop.Application.Ports.PortOperationWorkflow(portServices);
            var confirmations = Confirmations;
            var docker = new PortKiller.Desktop.Application.Ports.DockerOperationWorkflow(portServices, workflow, Workspace,
                Notifications, request => confirmations.Publish(request), Lifetime);
            var dependencies = new PortKiller.Features.Ports.PortsViewModelDependencies(this, portServices, Workspace, workflow,
                docker, confirmations, settings, ui, system, clipboard, Notifications, Tasks, Operations, Inspector);
            ViewModel = new PortKiller.Features.Ports.PortsViewModel(dependencies);
            cleanup.Push(ViewModel.StopCore);
            Shell = new ShellViewModel(ApplicationComposition.CreateToolCatalog(ViewModel, Kernel, SettingsViewModel));
            cleanup.Push(Shell.Dispose);
            Shell.Compose(ViewModel, SettingsViewModel, Kernel, Inspector, UpdateUi, Hud);
            SettingsViewModel.Updates = UpdateUi;
            Desktop = new(Shell, ViewModel, SettingsViewModel, Kernel, Hud, UpdateUi, Updates, this, system,
                Notifications, Tasks, Operations, Workspace);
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

    /// <summary>Runtime 唯一拥有；VM 和后续 Session/Workflow 均借用。</summary>
    internal PortToolServices PortServices { get; }
    internal SettingsCoordinator Settings { get; }
    internal PortKiller.Desktop.Application.Capabilities.IDesktopUi Ui { get; }
    internal PortKiller.Desktop.Application.Capabilities.IDesktopSystemActions System { get; }
    internal PortKiller.Desktop.Application.Capabilities.IDesktopClipboard Clipboard { get; }
    internal PortKiller.Desktop.Application.Coordination.DesktopOperationGate Operations { get; } = new();
    internal PortKiller.Desktop.Application.Coordination.ConfirmationCoordinator Confirmations { get; } = new();
    internal DesktopCoordinator Desktop { get; }
    internal ShellViewModel Shell { get; }
    internal PortKiller.Features.Settings.SettingsViewModel SettingsViewModel { get; }
    internal PortKiller.Features.Ports.ProcessInspectorViewModel Inspector { get; }
    internal PortKiller.Features.KernelDiagnostics.KernelDiagnosticsViewModel Kernel { get; }
    internal PortKiller.Features.Updates.UpdateViewModel UpdateUi { get; }
    internal PortKiller.Features.Ports.PortsViewModel ViewModel { get; }
    internal PortKiller.Features.Ports.HudViewModel Hud { get; }
    internal PortKiller.Desktop.Application.Coordination.DesktopTaskScope Tasks { get; }
    internal PortKiller.Desktop.Application.Updates.DesktopUpdateWorkflow Updates { get; }
    internal PortKiller.Desktop.Application.Ports.PortWorkspaceSession Workspace { get; }
    internal PortKiller.Desktop.Application.Ports.PortWorkspaceSnapshotSource Snapshots { get; } = new();
    internal PortKiller.Desktop.Application.Coordination.DesktopNotifications Notifications { get; }
    public CancellationToken Lifetime { get; }
    public bool HasStarted => Volatile.Read(ref _startTask) != null;
    public bool IsStopping => Volatile.Read(ref _stopping) != 0;

    /// <summary>由 UI 生命周期调用；重复调用等待同一次初始化，不重复启动后台服务。</summary>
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

        // 先发布任务，再进入可能同步触发属性回调的初始化；不持锁执行或等待 UI 工作。
        _ = StartCoreAsync(completion);
        return completion.Task;
    }

    private async Task StartCoreAsync(TaskCompletionSource completion)
    {
        try
        {
            if (!IsStopping) await InitializeAsync();
            completion.TrySetResult();
        }
        catch (Exception error) { completion.TrySetException(error); }
    }

    /// <summary>
    /// 正式桌面启动在主窗首帧显示前同步预热轻量配置（~1.5KB），
    /// 让首帧直接按用户保存的主题、字号、侧栏、列宽与窗口尺寸渲染，避免首帧后再全窗重建闪烁。
    /// 仅由 App 正式入口调用，测试运行时不触发磁盘读取。
    /// </summary>
    internal void PreloadPreferencesForStartup()
    {
        if (_preloadedPreferences != null || IsStopping) return;
        try
        {
            var preferences = Settings.Load();
            _preloadedPreferences = preferences;
            SettingsViewModel.Restore(preferences);
            ViewModel.RestoreColumnPreferences(preferences);
            SettingsViewModel.CompleteRestore();
        }
        catch (Exception error)
        {
            App.WriteLog("StartupPreload", error);
            SettingsViewModel.EndRestore();
        }
    }

    private async Task InitializeAsync()
    {
        try
        {
            var preloaded = Interlocked.Exchange(ref _preloadedPreferences, null);
            var preferences = preloaded ?? await Task.Run(Settings.Load, Lifetime);
            if (IsStopping) return;
            if (preloaded is null)
            {
                SettingsViewModel.Restore(preferences);
                ViewModel.RestoreColumnPreferences(preferences);
            }
            Hud.Restore(preferences);
            UpdateUi.SetAutomaticCheck(preferences.AutoCheckForUpdates);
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

    /// <summary>所有调用者等待同一次停止；先封入口，再取消和等待，最后释放共享服务。</summary>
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
            TryCleanup("DesktopUpdateReportsShutdown", Updates.ReleaseAfterDrain);
            TryCleanup("DesktopPortServicesShutdown", PortServices.Dispose);
            _lifetime.Dispose();
            completion.TrySetResult();
        }
    }
    /// <summary>系统会话结束的尽力取消入口，不同步阻塞 UI 消息循环。</summary>
    public void Dispose() => _ = StopAsync();

    /// <summary>一个清理动作失败时继续释放其他资源，完整异常写入现有日志。</summary>
    internal static void TryCleanup(string source, Action cleanup)
    {
        try { cleanup(); }
        catch (Exception error) { App.WriteLog(source, error); }
    }
}
