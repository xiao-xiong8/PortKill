using CommunityToolkit.Mvvm.Input;
using PortKiller.Desktop.Application.Coordination;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using PortKiller.Models;
using PortKiller.Services;
namespace PortKiller.Features.Ports;
public partial class ProcessInspectorViewModel : PortKiller.ViewModels.ViewModelBase, IDisposable
{
    private readonly DesktopTaskScope _tasks;
    private readonly NetworkScannerService _scannerService;
    private readonly ProcessManagerService _processService;
    private readonly ProcessDetailService _detailService;
    private readonly DesktopNotifications _notifications;
    private readonly CancellationToken _lifetime;
    private CancellationTokenSource? _request;
    private bool _shuttingDown;
    private int _inspectorVersion;
    private long _inspectorQueries, _inspectorPending;
    private PortConnectionItem? _focusedItem;
    private IReadOnlyList<PortConnection> _allItems = Array.Empty<PortConnection>();
    internal ProcessInspectorViewModel(PortKiller.Modules.Ports.PortToolServices services,
        DesktopNotifications notifications, CancellationToken lifetime, DesktopTaskScope tasks)
    {
        _tasks = tasks; _scannerService = services.Scanner; _processService = services.Processes;
        _detailService = services.Details; _notifications = notifications; _lifetime = lifetime;
        InspPorts.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasInspPorts));
        InspChildren.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasInspChildren));
    }
    internal long Queries => Interlocked.Read(ref _inspectorQueries);
    internal long Pending => Interlocked.Read(ref _inspectorPending);
    [ObservableProperty] private string _inspectorDockerText = "";
    public string InspectorActionText => _focusedItem?.RequiresDockerResolution == true ? "核验并停止整个容器" : "终止进程树（含全部子进程）";
    private void ReportFailure(string action, Exception error) { if (!_shuttingDown) _notifications.Failure(action, error); }
    public void Dispose() { _shuttingDown = true; _request?.Cancel(); _inspectorVersion++; }
    // ── 右侧详情面板 ────────────────────────────────────────────────────
    [ObservableProperty]
    private bool _inspectorVisible;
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
    [ObservableProperty] private string _inspParent = "—";
    [ObservableProperty] private string _inspChildCountText = "子进程树";
    [ObservableProperty] private int _inspCommandLinePort;
    [ObservableProperty] private bool _inspCanKill;
    [ObservableProperty] private bool _inspCanDiagnose;

    public ObservableCollection<PortChipItem> InspPorts { get; } = new();
    public ObservableCollection<ProcessTreeNodeViewModel> InspChildren { get; } = new();
    public bool HasInspPorts => InspPorts.Count > 0;
    public bool HasInspChildren => InspChildren.Count > 0;

    internal void Show(PortConnectionItem? selected, IReadOnlyList<PortConnection> items, bool full)
    {
        _focusedItem = selected; _allItems = items;
        RecomputeInspector(full);
    }
    internal void Invalidate() => _inspectorProcess = null;
    private void RecomputeInspector(bool full = true)
    {
        var item = _focusedItem;
        if (item == null)
        {
            InspApplicationName = "—";
            InspectorVisible = false;
            _inspectorProcess = null;
            _inspectorVersion++;
            _request?.Cancel();
            return;
        }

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
            // 容器以 Engine + 完整 ID 区分，不能按共享的宿主 PID 装配路径或进程树。
            var container = item.DockerOwnership?.Container;
            _inspectorProcess = null; _inspectorVersion++;
            InspName = container?.Name ?? "Docker 发布记录（归属待确认）";
            InspMeta = $"容器 {container?.ShortId ?? "未确认"} · {item.Protocol}/{item.IpVersion} {item.LocalEndpoint}";
            InspExePath = "—";
            InspStartTime = container == null ? "—" : DateTime.TryParse(container.StartedAt, out var start)
                ? ProcessDetailService.FormatStartTime(start) : container.StartedAt;
            InspParent = container?.ComposeProject is { } project ? $"Compose：{project} / {container.ComposeService}" : "未提供 Compose 信息";
            InspApplicationName = item.ApplicationNameDisplay;
            InspChildren.Clear(); InspChildCountText = "操作范围：整个容器及其全部服务";
            InspPorts.Clear();
            foreach (var binding in container?.Bindings ?? Array.Empty<PortKiller.Docker.PublishedBinding>())
                InspPorts.Add(new PortChipItem { Port = binding.Host.Port.ToString(), StateText = binding.Host.ToString(), IsListening = false });
            return;
        }

        var ports = _detailService.GetListeningPorts(item.Pid, _allItems);
        for (int i = 0; i < ports.Count; i++)
        {
            var chip = ports[i];
            if (i >= InspPorts.Count) InspPorts.Add(chip);
            else if (InspPorts[i].Port != chip.Port || InspPorts[i].StateText != chip.StateText ||
                     InspPorts[i].IsListening != chip.IsListening)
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
        // 新进程加载期间不能把旧进程路径/子树挂在新标题下，复制路径也必须等待新结果。
        InspExePath = "正在读取…";
        InspStartTime = InspParent = "—";
        InspChildren.Clear();
        InspChildCountText = "子进程树 · 正在读取…";
        _request?.Cancel();
        _ = LoadInspectorAsync(PortConnectionItem.FromSnapshot(PortKiller.Desktop.Application.Ports.PortSnapshots.Copy(item)), ++_inspectorVersion);
    }

    private (int Pid, string Name, long CreationTime)? _inspectorProcess;

    /// <summary>进程路径与进程树放到后台查询；只接受当前焦点对应的结果。</summary>
    private Task LoadInspectorAsync(PortConnectionItem item, int version)
     => _tasks.Run(() => LoadInspectorAsyncCore(item, version));
    private async Task LoadInspectorAsyncCore(PortConnectionItem item, int version)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
        _request = request;
        Interlocked.Increment(ref _inspectorQueries);
        Interlocked.Increment(ref _inspectorPending);
        try
        {
            var details = await Task.Run(() =>
            {
                // 键盘按住 ↑/↓ 时按键重复（~30 次/秒）会连发本任务；开工前先作废检查，
                // 过期任务直接返回，不再跑 Toolhelp32 全量快照。返回值随后仍会被下方校验丢弃。
                if (_shuttingDown || version != _inspectorVersion) return default!;
                request.Token.ThrowIfCancellationRequested();
                var before = _detailService.GetStartTime(item.Pid);
                var snapshot = _scannerService.GetProcessSnapshotMap();
                var path = _processService.GetProcessFullPath(item.Pid);
                var parent = _detailService.GetParent(item.Pid, snapshot);
                var children = _detailService.BuildProcessTree(item.Pid, item.ProcessName, snapshot);
                var after = _detailService.GetStartTime(item.Pid);
                return (Path: path, Start: before, End: after, Parent: parent, Children: children);
            }, request.Token);
            if (_shuttingDown || version != _inspectorVersion || _focusedItem?.Pid != item.Pid ||
                _focusedItem.ProcessName != item.ProcessName || _focusedItem.ProcessCreationTime != item.ProcessCreationTime
                || request.IsCancellationRequested) return;
            if (details.Start != details.End || item.ProcessCreationTime > 0 && details.Start?.ToFileTimeUtc() != item.ProcessCreationTime)
            { InspExePath = "进程已退出或实例身份已变化"; InspChildren.Clear(); return; }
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
    internal event Action<PortChipItem>? FilterRequested;
    internal event Action? KillRequested;
    internal event Action? DiagnosisRequested;
    private PortKiller.Desktop.Application.Capabilities.IDesktopClipboard _clipboard = null!;
    internal void SetClipboard(PortKiller.Desktop.Application.Capabilities.IDesktopClipboard clipboard) => _clipboard = clipboard;
    [RelayCommand] private void FilterPort(PortChipItem? chip) { if (chip != null) FilterRequested?.Invoke(chip); }
    [RelayCommand] private void Kill() => KillRequested?.Invoke();
    [RelayCommand] private void Diagnose() => DiagnosisRequested?.Invoke();
    [RelayCommand] private void Close() => InspectorVisible = false;
    [RelayCommand] public async Task CopyInspectorAsync()
    {
        var item = _focusedItem; if (item == null) return;
        await _clipboard.SetTextAsync($"对象: {InspName}\n宿主 PID: {item.PidDisplay}\n可执行文件: {InspExePath}\n启动时间: {InspStartTime}\n所属项目/父进程: {InspParent}\n端口: {item.LocalEndpoint}\n状态: {item.State}\n{InspectorDockerText}");
        _notifications.Show("已复制进程详情", "可直接粘贴到工单或排查报告中");
    }
    [RelayCommand] public async Task CopyExePathAsync()
    {
        string path = InspExePath;
        if (string.IsNullOrWhiteSpace(path) || path is "—" or "正在读取…" || path.StartsWith("连接已关闭", StringComparison.Ordinal) || path.StartsWith("进程已退出", StringComparison.Ordinal))
        { _notifications.Show("没有可复制的路径", "路径尚未加载完成，或该进程无读取权限。", true); return; }
        await _clipboard.SetTextAsync(path); _notifications.Show("已复制可执行文件路径", path);
    }
}
