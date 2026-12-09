using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PortKiller.Desktop.Application.Capabilities;
using PortKiller.Desktop.Application.Coordination;
using PortKiller.Desktop.Application.Ports;
using PortKiller.Models;
using PortKiller.Services;
using PortKiller.Shell;
using PortKiller.ViewModels;

namespace PortKiller.Features.KernelDiagnostics;

public partial class KernelDiagnosticsViewModel : ViewModelBase, IToolPageLifecycle, IDisposable
{
    private readonly DesktopTaskScope _tasks;
    private readonly IPortWorkspaceSnapshotSource _source;
    private readonly HttpSysDiagnosticService _diagnosticService;
    private readonly WindowsPortDiagnostics _portDiagnostics;
    private readonly IDesktopUi _ui;
    private readonly IDesktopClipboard _clipboard;
    private readonly IDesktopSystemActions _system;
    private readonly DesktopNotifications _notifications;
    private readonly CancellationToken _lifetime;
    private CancellationTokenSource? _diagnosticCts;
    private Task? _serviceStatesTask;
    private DateTimeOffset? _reportObserved;
    private int? _reportPort;
    private string _reportStatus = "";
    private bool _active, _shuttingDown;

    internal KernelDiagnosticsViewModel(IPortWorkspaceSnapshotSource source, HttpSysDiagnosticService diagnostics,
        WindowsPortDiagnostics portDiagnostics, IDesktopUi ui, IDesktopClipboard clipboard, IDesktopSystemActions system,
        DesktopNotifications notifications, CancellationToken lifetime, DesktopTaskScope tasks)
    {
        _tasks = tasks; _source = source; _diagnosticService = diagnostics; _portDiagnostics = portDiagnostics;
        _ui = ui; _clipboard = clipboard; _system = system; _notifications = notifications; _lifetime = lifetime;
        _source.Changed += OnSnapshotChanged;
    }

    public ObservableCollection<PortConnectionItem> KernelItems { get; } = new();
    public ObservableCollection<DependentServiceItem> DependentServices { get; } = new();
    public bool HasDiagnosticReport => !string.IsNullOrWhiteSpace(DiagnosticReport);
    internal CancellationToken ExportToken => _lifetime;

    [ObservableProperty] private bool _kernelEmpty = true;
    [ObservableProperty] private string _kernelHeading = "未检测到内核级端口占用";
    [ObservableProperty] private string _kernelSubheading = "PID 4 (System) 当前没有持有任何 Web 端口";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasDiagnosticReport))] private string _diagnosticReport = string.Empty;
    [ObservableProperty] private bool _canExportReport;
    [ObservableProperty] private string _diagnosticPortText = string.Empty;

    private void OnSnapshotChanged() => _ui.Post(() => { if (!_shuttingDown && _active) RefreshKernelView(); });
    internal void RefreshSnapshot() { if (_active) RefreshKernelView(); }
    internal void NotifyExport(string title, string description, bool error) => _notifications.Show(title, description, error);
    internal PortReport CaptureDiagnosticReport() => new(DateTimeOffset.Now, _reportObserved, $"本机端口 {_reportPort}", _reportStatus, [], DiagnosticReport);

    public void Activate()
    {
        if (_shuttingDown || _active) return;
        _active = true;
        RefreshKernelView();
        _ = LoadServiceStatesAsync();
    }

    public void Deactivate()
    {
        _active = false;
        if (_diagnosticCts != null && !CanExportReport) DiagnosticReport = string.Empty;
        _diagnosticCts?.Cancel();
    }

    public void Dispose()
    {
        if (_shuttingDown) return;
        _shuttingDown = true;
        Deactivate();
        _source.Changed -= OnSnapshotChanged;
    }

    [RelayCommand] public void OpenServicesManager() => _system.OpenServicesManager();

    [RelayCommand]
    public async Task CopyReportAsync()
    {
        if (string.IsNullOrWhiteSpace(DiagnosticReport)) { _notifications.Show("暂无诊断报告", "请先运行一次内核诊断。", true); return; }
        await _clipboard.SetTextAsync(DiagnosticReport);
        _notifications.Show("已复制诊断报告", "包含端口占用、服务和转发证据");
    }

    public Task LoadServiceStatesAsync()
    {
        if (_shuttingDown) return Task.CompletedTask;
        if (_serviceStatesTask is { IsCompleted: false }) return _serviceStatesTask;
        return _serviceStatesTask = _tasks.Run(async () =>
        {
            try
            {
                var services = await Task.Run(HttpSysDiagnosticService.GetServiceStates, _lifetime);
                if (_shuttingDown) return;
                for (int i = 0; i < services.Count; i++)
                {
                    var svc = services[i];
                    if (i == DependentServices.Count) DependentServices.Add(svc);
                    else if (DependentServices[i] is var prev && (prev.ServiceName != svc.ServiceName || prev.DisplayName != svc.DisplayName
                        || prev.IsRunning != svc.IsRunning || prev.IsInstalled != svc.IsInstalled))
                        DependentServices[i] = svc;
                }
                while (DependentServices.Count > services.Count) DependentServices.RemoveAt(DependentServices.Count - 1);
                if (_active) UpdateKernelHeading();
            }
            catch (OperationCanceledException) when (_shuttingDown) { }
            catch (Exception ex) { if (!_shuttingDown && _active) _notifications.Failure("服务状态读取失败", ex); }
        });
    }

    private void RefreshKernelView()
    {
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
            return;
        }
        int runningSvc = DependentServices.Count(s => s.IsRunning);
        KernelHeading = $"检测到 {KernelItems.Count} 个内核级端口占用";
        KernelSubheading = $"{string.Join(" / ", KernelItems.Select(k => k.LocalPort).Distinct())} 由内核或受保护进程持有，具体组件需进一步诊断"
            + (runningSvc > 0 ? $" · 当前有 {runningSvc} 个 Web 依赖服务运行中" : "");
    }

    [RelayCommand]
    public Task RunKernelDiagnosticAsync()
    {
        if (string.IsNullOrWhiteSpace(DiagnosticPortText) && KernelItems.FirstOrDefault() is { } item)
            return DiagnosePortAsync(item.LocalPort);
        if (!int.TryParse(DiagnosticPortText, out int port) || port is < 1 or > 65535)
        { _notifications.Show("请输入端口", "端口范围为 1 到 65535。", true); return Task.CompletedTask; }
        return DiagnosePortAsync(port);
    }

    private void SetCompletedReport(int port, string report, string status)
    {
        _reportPort = port; _reportObserved = DateTimeOffset.Now; _reportStatus = status;
        DiagnosticReport = report; CanExportReport = true;
    }

    public Task DiagnosePortAsync(int port) => _tasks.Run(async () =>
    {
        if (_shuttingDown) return;
        _diagnosticCts?.Cancel();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
        _diagnosticCts = request;
        DiagnosticPortText = port.ToString(CultureInfo.InvariantCulture);
        CanExportReport = false;
        DiagnosticReport = $"正在诊断端口 {port}…";
        try
        {
            var result = await _diagnosticService.DiagnosePortAsync(port, request.Token);
            string report = result.RequestQueueQuerySucceeded.HasValue
                ? await _portDiagnostics.DiagnoseAsync(port, result, request.Token) : result.Summary;
            if (request.IsCancellationRequested || !ReferenceEquals(_diagnosticCts, request)) return;
            SetCompletedReport(port, report, "查询完成，详见各来源状态");
            await LoadServiceStatesAsync();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (request.IsCancellationRequested || !ReferenceEquals(_diagnosticCts, request)) return;
            if (!_shuttingDown) SetCompletedReport(port, "诊断失败：" + ex.Message, "查询失败");
            _notifications.Failure("诊断失败", ex);
        }
        finally { if (ReferenceEquals(_diagnosticCts, request)) _diagnosticCts = null; }
    });
}
