using PortKiller.Desktop.Application.Coordination;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PortKiller.Models;
using PortKiller.Services;
using PortKiller.Desktop.Application.Ports;
using PortKiller.Desktop.Application.Capabilities;

namespace PortKiller.Features.KernelDiagnostics;

public partial class KernelDiagnosticsViewModel : PortKiller.ViewModels.ViewModelBase, PortKiller.Shell.IToolPageLifecycle, IDisposable
{
    private readonly DesktopTaskScope _tasks;
    private readonly IPortWorkspaceSnapshotSource _source;
    private readonly HttpSysDiagnosticService _diagnosticService;
    private readonly IDesktopUi _ui;
    private readonly IDesktopClipboard _clipboard;
    private readonly IDesktopSystemActions _system;
    private readonly DesktopNotifications _notifications;
    private readonly CancellationToken _lifetime;
    private bool _active, _shuttingDown;
    internal KernelDiagnosticsViewModel(IPortWorkspaceSnapshotSource source, HttpSysDiagnosticService diagnostics,
        IDesktopUi ui, IDesktopClipboard clipboard, IDesktopSystemActions system,
        DesktopNotifications notifications, CancellationToken lifetime, DesktopTaskScope tasks)
    {
        _tasks = tasks; _source = source; _diagnosticService = diagnostics; _ui = ui; _clipboard = clipboard;
        _system = system; _notifications = notifications; _lifetime = lifetime;
        _source.Changed += OnSnapshotChanged;
    }
    private void OnSnapshotChanged() => _ui.Post(() => { if (!_shuttingDown) MaybeRefreshKernelView(); });
    private void ShowToast(string title, string description, bool isError = false)
        => _notifications.Show(title, description, isError);
    private void ReportFailure(string action, Exception error) => _notifications.Failure(action, error);
    public void Activate()
    {
        if (_shuttingDown || _active) return;
        _active = true;
        MaybeRefreshKernelView();
        _ = LoadServiceStatesAsync();
    }
    public void Deactivate()
    {
        _active = false;
        if (_diagnosticCts != null) DiagnosticReport = string.Empty;
        _diagnosticCts?.Cancel();
    }
    public void Dispose()
    {
        if (_shuttingDown) return;
        _shuttingDown = true;
        Deactivate(); _source.Changed -= OnSnapshotChanged;
    }
    [RelayCommand] public void OpenServicesManager() => _system.OpenServicesManager();
    [RelayCommand] public async Task CopyReportAsync()
    {
        if (string.IsNullOrWhiteSpace(DiagnosticReport))
        { ShowToast("暂无诊断报告", "请先运行一次内核诊断。", true); return; }
        await _clipboard.SetTextAsync(DiagnosticReport);
        ShowToast("已复制诊断报告", "包含 URLACL 匹配结果与处置建议");
    }
    // ── 内核诊断视图 ────────────────────────────────────────────────────
    public ObservableCollection<PortConnectionItem> KernelItems { get; } = new();
    public ObservableCollection<DependentServiceItem> DependentServices { get; } = new();

    [ObservableProperty] private bool _kernelEmpty = true;
    [ObservableProperty] private string _kernelHeading = "未检测到内核级端口占用";
    [ObservableProperty] private string _kernelSubheading = "PID 4 (System) 当前没有持有任何 Web 端口";
    [ObservableProperty] private string _diagnosticReport = string.Empty;

    // ── 内核诊断视图 ────────────────────────────────────────────────────
    private Task? _serviceStatesTask;

    /// <summary>服务查询只在进入诊断页时执行，不阻塞首屏。</summary>
    public Task LoadServiceStatesAsync()
    {
        if (_shuttingDown) return Task.CompletedTask;
        if (_serviceStatesTask is { IsCompleted: false }) return _serviceStatesTask;
        return _serviceStatesTask = LoadServiceStatesCoreAsync();
    }

    private Task LoadServiceStatesCoreAsync()
     => _tasks.Run(() => LoadServiceStatesCoreAsyncCore());
    private async Task LoadServiceStatesCoreAsyncCore()
    {
        try
        {
            var services = await Task.Run(HttpSysDiagnosticService.GetServiceStates, _lifetime);
            if (_shuttingDown) return;
            for (int i = 0; i < services.Count; i++)
            {
                var service = services[i];
                if (i == DependentServices.Count) DependentServices.Add(service);
                else
                {
                    var previous = DependentServices[i];
                    if (previous.ServiceName != service.ServiceName || previous.DisplayName != service.DisplayName
                        || previous.IsRunning != service.IsRunning || previous.IsInstalled != service.IsInstalled)
                        DependentServices[i] = service;
                }
            }
            while (DependentServices.Count > services.Count) DependentServices.RemoveAt(DependentServices.Count - 1);
            if (_active) UpdateKernelHeading();
        }
        catch (OperationCanceledException) when (_shuttingDown) { }
        catch (Exception ex) { if (!_shuttingDown && _active) ReportFailure("服务状态读取失败", ex); }
    }

    /// <summary>内核诊断视图不在前台时只记脏标记，切到该视图再重算（省掉每 tick 的全表 LINQ + 集合重建）。</summary>

    internal void RefreshSnapshot() => MaybeRefreshKernelView();

    private void MaybeRefreshKernelView()
    {
        if (_active)
        {
            RefreshKernelView();
        }
    }

    private void RefreshKernelView()
    {
        // 只关心「被内核/特权服务持有且正在监听」的端口 —— 这类端口无法靠终止进程释放
        var kernel = _source.CopyKernelListeners();
        for (int i = 0; i < kernel.Count; i++)
        {
            var item = kernel[i];
            if (i == KernelItems.Count) KernelItems.Add(PortConnectionItem.FromSnapshot(item));
            else if (KernelItems[i].Identity == item.Identity) KernelItems[i].ApplySnapshot(item);
            else KernelItems[i] = PortConnectionItem.FromSnapshot(item);
        }
        while (KernelItems.Count > kernel.Count) KernelItems.RemoveAt(KernelItems.Count - 1);
        UpdateKernelHeading();
    }

    private void UpdateKernelHeading()
    {
        KernelEmpty = KernelItems.Count == 0;
        if (KernelEmpty)
        {
            KernelHeading = "未检测到内核级端口占用";
            KernelSubheading = "当前快照未发现受保护进程的 TCP 监听记录。";
            _diagnosticCts?.Cancel();
            DiagnosticReport = string.Empty;
        }
        else
        {
            int runningSvc = DependentServices.Count(s => s.IsRunning);
            KernelHeading = $"检测到 {KernelItems.Count} 个内核级端口占用";
            KernelSubheading = $"{string.Join(" / ", KernelItems.Select(k => k.LocalPort).Distinct())} 由内核或受保护进程持有，具体组件需进一步诊断"
                               + (runningSvc > 0 ? $" · 当前有 {runningSvc} 个 Web 依赖服务运行中" : "");
        }
    }

    [RelayCommand]
    public async Task RunKernelDiagnosticAsync()
    {
        var item = KernelItems.FirstOrDefault();
        if (item == null) { ShowToast("无需诊断", "当前没有内核监听记录。"); return; }
        await DiagnosePortAsync(item.LocalPort);
    }

    private CancellationTokenSource? _diagnosticCts;

    /// <summary>只接受最新端口的诊断；切换目标时结束上次创建的诊断命令。</summary>
    public Task DiagnosePortAsync(int port)
     => _tasks.Run(() => DiagnosePortAsyncCore(port));
    private async Task DiagnosePortAsyncCore(int port)
    {
        if (_shuttingDown) return;
        _diagnosticCts?.Cancel();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
        _diagnosticCts = request;
        DiagnosticReport = $"正在诊断端口 {port}，读取实际 HTTP 注册状态和权限规则…";
        try
        {
            var result = await _diagnosticService.DiagnosePortAsync(port, request.Token);
            if (request.IsCancellationRequested || !ReferenceEquals(_diagnosticCts, request)) return;
            DiagnosticReport = result.Summary;
            await LoadServiceStatesAsync();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (request.IsCancellationRequested || !ReferenceEquals(_diagnosticCts, request)) return;
            if (!_shuttingDown) DiagnosticReport = "诊断失败：" + ex.Message;
            ReportFailure("诊断失败", ex);
        }
        finally
        {
            if (ReferenceEquals(_diagnosticCts, request)) _diagnosticCts = null;
        }
    }
}
