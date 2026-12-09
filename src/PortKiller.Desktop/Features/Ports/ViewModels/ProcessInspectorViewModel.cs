using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PortKiller.Desktop.Application.Capabilities;
using PortKiller.Desktop.Application.Coordination;
using PortKiller.Desktop.Application.Ports;
using PortKiller.Docker;
using PortKiller.Models;
using PortKiller.Modules.Ports;
using PortKiller.Services;
using PortKiller.ViewModels;

namespace PortKiller.Features.Ports;

public partial class ProcessInspectorViewModel : ViewModelBase, IDisposable
{
    private readonly DesktopTaskScope _tasks;
    private readonly NetworkScannerService _scannerService;
    private readonly ProcessManagerService _processService;
    private readonly ProcessDetailService _detailService;
    private readonly DesktopNotifications _notifications;
    private readonly CancellationToken _lifetime;
    private IDesktopClipboard _clipboard = null!;
    private CancellationTokenSource? _request, _resourceRequest;
    private PortConnectionItem? _focusedItem;
    private (int Pid, string Name, long CreationTime)? _inspectorProcess;
    private bool _shuttingDown;
    private int _inspectorVersion;
    private long _inspectorQueries, _inspectorPending;

    internal ProcessInspectorViewModel(PortToolServices services, DesktopNotifications notifications, CancellationToken lifetime, DesktopTaskScope tasks)
    {
        _tasks = tasks; _scannerService = services.Scanner; _processService = services.Processes;
        _detailService = services.Details; _notifications = notifications; _lifetime = lifetime;
        InspPorts.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasInspPorts));
        InspChildren.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasInspChildren));
    }

    internal event Action<PortChipItem>? FilterRequested;
    internal event Action? KillRequested;
    internal event Action? DiagnosisRequested;

    internal long Queries => Interlocked.Read(ref _inspectorQueries);
    internal long Pending => Interlocked.Read(ref _inspectorPending);
    public ObservableCollection<PortChipItem> InspPorts { get; } = new();
    public ObservableCollection<ProcessTreeNodeViewModel> InspChildren { get; } = new();
    public bool HasInspPorts => InspPorts.Count > 0;
    public bool HasInspChildren => InspChildren.Count > 0;
    public string InspectorActionText => _focusedItem?.RequiresDockerResolution == true ? "核验并停止整个容器" : "终止进程树（含全部子进程）";

    [ObservableProperty] private bool _inspectorVisible;
    [ObservableProperty] private string _inspectorDockerText = "";
    [ObservableProperty] private string _inspName = "—";
    [ObservableProperty] private string _inspApplicationName = "—";
    [ObservableProperty] private string _inspMeta = "未选中任何进程";
    [ObservableProperty] private string _inspPillText = "—";
    [ObservableProperty] private bool _inspPillListening;
    [ObservableProperty] private bool _inspPillEstablished;
    [ObservableProperty] private bool _inspPillTimeWait;
    [ObservableProperty] private bool _inspPillKernel;
    [ObservableProperty] private bool _inspPillIdle = true;
    [ObservableProperty] private string _inspExePath = "—";
    [ObservableProperty] private string _inspStartTime = "—";
    [ObservableProperty] private string _inspResourceText = "";
    [ObservableProperty] private string _inspAccountText = "";
    [ObservableProperty] private string _inspServiceText = "";
    [ObservableProperty] private string _inspResourceStatus = "";
    [ObservableProperty] private bool _showProcessResources;
    [ObservableProperty] private string _inspParent = "—";
    [ObservableProperty] private string _inspChildCountText = "子进程树";
    [ObservableProperty] private int _inspCommandLinePort;
    [ObservableProperty] private bool _inspCanKill;
    [ObservableProperty] private bool _inspCanDiagnose;

    internal void SetClipboard(IDesktopClipboard clipboard) => _clipboard = clipboard;
    internal void Show(PortConnectionItem? selected, IReadOnlyList<PortConnection> items, bool full) { _focusedItem = selected; RecomputeInspector(items, full); }
    internal void Invalidate() { _inspectorProcess = null; _resourceRequest?.Cancel(); }
    internal void CancelResourceQuery() { if (_resourceRequest == null) return; _resourceRequest.Cancel(); InspResourceStatus = "读取已取消"; }
    public void Dispose() { _shuttingDown = true; ResetPendingLoads(); }

    private void ResetPendingLoads() { _inspectorProcess = null; _inspectorVersion++; _request?.Cancel(); _resourceRequest?.Cancel(); }
    private void ReportFailure(string action, Exception error) { if (!_shuttingDown) _notifications.Failure(action, error); }

    private void RecomputeInspector(IReadOnlyList<PortConnection> items, bool full)
    {
        var item = _focusedItem;
        if (item == null) { InspApplicationName = "—"; InspectorVisible = false; ResetPendingLoads(); return; }

        InspectorVisible = true;
        InspPillText = item.StatusBadge;
        InspPillListening = item.IsPillListen;
        InspPillEstablished = item.IsPillEstablished;
        InspPillTimeWait = item.IsPillTimeWait;
        InspPillKernel = item.IsPillKernel;
        InspPillIdle = item.IsPillIdle;
        InspCanKill = !item.IsKernelHeld || item.RequiresDockerResolution;
        InspCanDiagnose = item.IsKernelHeld && !item.RequiresDockerResolution;
        InspectorDockerText = item.RequiresDockerResolution
            ? (item.DockerOwnership?.Container?.Description ?? "未确认容器归属") + "\n" + item.DockerOwnership?.Evidence : "";
        OnPropertyChanged(nameof(InspectorActionText));

        if (item.IsDockerPublication || item.DockerOwnership?.Container != null)
        {
            var container = item.DockerOwnership?.Container;
            ShowProcessResources = false;
            ResetPendingLoads();
            InspName = container?.Name ?? "Docker 发布记录（归属待确认）";
            InspMeta = $"容器 {container?.ShortId ?? "未确认"} · {item.Protocol}/{item.IpVersion} {item.LocalEndpoint}";
            InspExePath = "—";
            InspStartTime = container == null ? "—" : DateTime.TryParse(container.StartedAt, out var start)
                ? ProcessDetailService.FormatStartTime(start) : container.StartedAt;
            InspParent = container?.ComposeProject is { } project ? $"Compose：{project} / {container.ComposeService}" : "未提供 Compose 信息";
            InspApplicationName = item.ApplicationNameDisplay;
            InspChildren.Clear();
            InspChildCountText = "操作范围：整个容器及其全部服务";
            InspPorts.Clear();
            foreach (var b in container?.Bindings ?? Array.Empty<PublishedBinding>())
                InspPorts.Add(new PortChipItem { Port = b.Host.Port.ToString(), StateText = b.Host.ToString(), IsListening = false });
            return;
        }

        var ports = _detailService.GetListeningPorts(item.Pid, items);
        for (int i = 0; i < ports.Count; i++)
        {
            var chip = ports[i];
            if (i >= InspPorts.Count) InspPorts.Add(chip);
            else if (InspPorts[i].Port != chip.Port || InspPorts[i].StateText != chip.StateText || InspPorts[i].IsListening != chip.IsListening)
                InspPorts[i] = chip;
        }
        while (InspPorts.Count > ports.Count) InspPorts.RemoveAt(InspPorts.Count - 1);

        InspApplicationName = item.ApplicationNameDisplay;
        if (!full) return;

        InspName = string.IsNullOrWhiteSpace(item.ProcessName) ? "（未知进程）" : item.ProcessName;
        InspMeta = $"PID {item.Pid} · 端口 {item.LocalPort}";
        var process = (item.Pid, item.ProcessName, item.ProcessCreationTime);
        if (_inspectorProcess == process) return;
        _inspectorProcess = process;

        InspExePath = "正在读取…";
        ShowProcessResources = true;
        InspResourceText = InspAccountText = InspServiceText = InspStartTime = InspParent = "—";
        _resourceRequest?.Cancel();
        InspResourceStatus = "可按需读取 CPU、内存、用户和关联服务。";
        InspChildren.Clear();
        InspChildCountText = "子进程树 · 正在读取…";
        _request?.Cancel();
        int version = ++_inspectorVersion;
        var copy = PortConnectionItem.FromSnapshot(PortSnapshots.Copy(item));
        _ = _tasks.Run(() => LoadInspectorCoreAsync(copy, version));
    }

    private async Task LoadInspectorCoreAsync(PortConnectionItem item, int version)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
        _request = request;
        Interlocked.Increment(ref _inspectorQueries);
        Interlocked.Increment(ref _inspectorPending);
        try
        {
            var details = await Task.Run(() =>
            {
                if (_shuttingDown || version != _inspectorVersion) return default!;
                request.Token.ThrowIfCancellationRequested();
                var before = _detailService.GetStartTime(item.Pid);
                if (before == null || (item.ProcessCreationTime > 0 && before.Value.ToFileTimeUtc() != item.ProcessCreationTime))
                    return (Path: (string?)null, Start: before, End: (DateTime?)null, Parent: (Pid: 0, Name: "—"), Children: new List<ProcessTreeNode>());
                var snapshot = _scannerService.GetProcessSnapshotMap();
                request.Token.ThrowIfCancellationRequested();
                var path = item.ProcessPath ?? _processService.GetProcessFullPath(item.Pid);
                var parent = _detailService.GetParent(item.Pid, snapshot);
                var children = _detailService.BuildProcessTree(item.Pid, item.ProcessName, snapshot);
                return (Path: path, Start: before, End: _detailService.GetStartTime(item.Pid), Parent: parent, Children: children);
            }, request.Token);

            if (_shuttingDown || version != _inspectorVersion || _focusedItem?.Pid != item.Pid
                || _focusedItem.ProcessName != item.ProcessName || _focusedItem.ProcessCreationTime != item.ProcessCreationTime
                || request.IsCancellationRequested) return;
            if (details.Start == null || details.Start != details.End)
            {
                InspExePath = "进程已退出、实例身份已变化或无读取权限";
                InspChildren.Clear();
                InspChildCountText = "子进程树 · 未核验";
                InspResourceStatus = "无法核验进程实例";
                _inspectorProcess = null;
                return;
            }
            InspExePath = details.Path ?? (item.IsTimeWait ? "连接已关闭，无关联可执行文件" : "进程已退出或无读取权限");
            InspStartTime = ProcessDetailService.FormatStartTime(details.Start);
            InspParent = details.Parent.Pid > 0 ? $"{details.Parent.Name} (PID {details.Parent.Pid})" : "已退出 / 无父进程";
            InspChildren.Clear();
            foreach (var node in details.Children) InspChildren.Add(ProcessTreeNodeViewModel.FromSnapshot(node));
            InspChildCountText = $"子进程树 · 共 {Math.Max(0, InspChildren.Count - 1)} 个";
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) { ReportFailure("进程详情读取失败", ex); }
        finally { if (ReferenceEquals(_request, request)) _request = null; Interlocked.Decrement(ref _inspectorPending); }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task ReadResourcesAsync() => _tasks.Run(async () =>
    {
        if (_shuttingDown || !InspectorVisible || !ShowProcessResources || _focusedItem is not { } item) return;
        _resourceRequest?.Cancel();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
        _resourceRequest = request;
        int version = _inspectorVersion;
        InspResourceStatus = "正在读取…";
        try
        {
            var resources = await Task.Run(() => WindowsProcessResources.ReadAsync(item.ProcessIdentity, _detailService, request.Token), request.Token);
            if (_shuttingDown || version != _inspectorVersion || request.IsCancellationRequested) return;
            InspResourceText = resources.Summary;
            InspAccountText = resources.Account;
            InspServiceText = resources.Services;
            InspResourceStatus = resources.Status;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error) { if (!request.IsCancellationRequested) { InspResourceStatus = "查询失败"; ReportFailure("资源详情读取失败", error); } }
        finally { if (ReferenceEquals(_resourceRequest, request)) _resourceRequest = null; }
    });

    [RelayCommand] private void FilterPort(PortChipItem? chip) { if (chip != null) FilterRequested?.Invoke(chip); }
    [RelayCommand] private void Kill() => KillRequested?.Invoke();
    [RelayCommand] private void Diagnose() => DiagnosisRequested?.Invoke();
    [RelayCommand] private void Close() { InspectorVisible = false; ResetPendingLoads(); InspChildren.Clear(); }

    [RelayCommand]
    public async Task CopyInspectorAsync()
    {
        if (_focusedItem is not { } item) return;
        await _clipboard.SetTextAsync($"对象: {InspName}\n宿主 PID: {item.PidDisplay}\n可执行文件: {InspExePath}\n启动时间: {InspStartTime}\n所属项目/父进程: {InspParent}\n端口: {item.LocalEndpoint}\n状态: {item.State}\n{InspectorDockerText}");
        _notifications.Show("已复制进程详情", "可直接粘贴到工单或排查报告中");
    }

    [RelayCommand]
    public async Task CopyExePathAsync()
    {
        string path = InspExePath;
        if (string.IsNullOrWhiteSpace(path) || path is "—" or "正在读取…" || path.StartsWith("连接已关闭", StringComparison.Ordinal) || path.StartsWith("进程已退出", StringComparison.Ordinal))
        { _notifications.Show("没有可复制的路径", "路径尚未加载完成，或该进程无读取权限。", true); return; }
        await _clipboard.SetTextAsync(path);
        _notifications.Show("已复制可执行文件路径", path);
    }
}
