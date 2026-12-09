using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PortKiller.Desktop.Application.Capabilities;
using PortKiller.Desktop.Application.Coordination;
using PortKiller.Desktop.Application.Ports;
using PortKiller.Desktop.Application.Settings;
using PortKiller.Models;
using PortKiller.Services;
using PortKiller.Shell;
using PortKiller.ViewModels;

namespace PortKiller.Features.Ports;

public partial class PortsViewModel : ViewModelBase, IToolPageLifecycle
{
    private static readonly TimeSpan ProcessConfirmationLifetime = TimeSpan.FromMinutes(2);

    private readonly PortsViewModelDependencies _dependencies;
    private readonly IDesktopUi _ui;
    private readonly IDesktopSystemActions _system;
    private readonly IDesktopClipboard _clipboard;
    private readonly SettingsCoordinator _settings;
    private readonly PortOperationWorkflow _workflow;
    private readonly ConfirmationCoordinator _confirmations;
    private readonly ScanCoordinator _scans;
    private readonly CancellationToken _lifetime;

    private DesktopOperationGate.Lease? _operationRequest;
    private CancellationTokenSource? _searchDebounceCts, _toastCancellation;
    private PortConnectionItem? _focusedItem;
    private string _lastOperationReport = string.Empty;
    private string _toastActionText = string.Empty;
    private long _publishedScans, _changedPublishes, _mergeCount;
    private bool _suppressSettingsSave, _isActive, _updatingChecks;

    private DesktopOperationGate Operations => _dependencies.Operations;
    private bool _operationBusy => Operations.IsExecuting;
    private bool _shuttingDown => _dependencies.Lifecycle.IsStopping;
    private IReadOnlyList<PortConnection> _allItems => _dependencies.Workspace.Items;
    private bool CanStageSettings => _dependencies.Lifecycle.HasStarted && _settings.IsLoaded && !_shuttingDown;
    private bool IsOperationBlocked => Operations.HasRequest || _shuttingDown || IsDockerConfirmVisible || IsFamilyConfirmVisible || IsInterceptVisible;

    public ProcessInspectorViewModel Inspector { get; }
    public ConnectionCollection FilteredItems { get; } = new();
    public List<string> CategoryOptions { get; } = ["全部分类", "Web / API", "数据库", "开发工具", "代理工具", "内核服务"];
    public List<string> StateOptions { get; } = ["全部状态", "LISTENING", "ESTABLISHED", "TIME_WAIT"];

    public string LastOperationReport => _lastOperationReport;
    public PortConnectionItem? FocusedItem => _focusedItem;
    public Guid? ConfirmationId => _confirmations.Id;
    public bool HasCheckedRows => IsAllChecked || IsPartialChecked;
    public bool? HeaderCheckState => IsAllChecked ? true : (IsPartialChecked ? null : false);
    public string ToastActionText { get => _toastActionText; internal set => SetProperty(ref _toastActionText, value); }
    public string LastScanSummary => $"{LastScanAtText} · {TotalCount} 端口 · {ScanDurationText}";
    public string SkeletonSubText => $"GetExtendedTcpTable / UdpTable · 上一次快照 {ScanDurationText}";
    public bool HasRows => FilteredCount > 0;
    public bool HasSelection => SelectedCount > 0;
    public string PortSummaryText => FilteredCount == TotalCount ? $"共 {TotalCount} 个端口" : $"已筛选 {FilteredCount} / {TotalCount} 个端口";
    public bool ShowEmptyState => !HasScanError && !ShowSkeleton && FilteredCount == 0 && TotalCount > 0;
    public bool ShowAllClearState => !HasScanError && !ShowSkeleton && FilteredCount == 0 && TotalCount == 0;
    public bool ShowSkeleton => IsScanning && TotalCount == 0 && !HasScanError;

    internal event Func<int, Task>? DiagnosisRequested;
    internal event Action? AdministratorRestartRequested;
    internal event Action<bool>? AdministratorStatusChanged;
    internal event Action? ToastActionRequested;
    public event Action? RequestShutdown;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRows))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState))]
    [NotifyPropertyChangedFor(nameof(ShowAllClearState))]
    [NotifyPropertyChangedFor(nameof(PortSummaryText))]
    private int _filteredCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    [NotifyPropertyChangedFor(nameof(SelectionSummary))]
    private int _selectedCount;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HeaderCheckState))] private bool _isAllChecked;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HeaderCheckState))] private bool _isPartialChecked;

    [ObservableProperty] private bool _hasScanError;
    [ObservableProperty] private string _scanErrorTitle = string.Empty;
    [ObservableProperty] private string _scanErrorDescription = string.Empty;
    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private string _selectedCategory = "全部分类";
    [ObservableProperty] private string _selectedState = "全部状态";
    [ObservableProperty] private int _totalCount;
    [ObservableProperty] private int _listeningCount;
    [ObservableProperty] private int _establishedCount;
    [ObservableProperty] private int _timeWaitCount;
    [ObservableProperty] private int _kernelCount;
    [ObservableProperty] private string _scanDurationText = "0.0 ms";
    [ObservableProperty] private string _lastScanAtText = "尚未扫描";
    [ObservableProperty] private bool _isScanning;
    [ObservableProperty] private string _statusMessage = "就绪。已开启实时监听与增量感知。";
    [ObservableProperty] private bool _isUpdateToast;
    [ObservableProperty] private bool _isToastVisible;
    [ObservableProperty] private string _toastTitle = string.Empty;
    [ObservableProperty] private string _toastDescription = string.Empty;
    [ObservableProperty] private bool _toastIsError;
    [ObservableProperty] private bool _toastHasDetailAction;

    public string SelectionSummary
    {
        get
        {
            var pids = new HashSet<int>();
            var ports = new HashSet<int>();
            foreach (var x in FilteredItems)
            {
                if (!x.IsChecked) continue;
                if (x.Pid > 0) pids.Add(x.Pid);
                ports.Add(x.LocalPort);
            }
            return $"已选中 {pids.Count} 个进程 · 预计释放 {ports.Count} 个端口";
        }
    }

    internal PortsViewModel(PortsViewModelDependencies dependencies)
    {
        _dependencies = dependencies;
        _workflow = dependencies.Workflow;
        _dockerWorkflow = dependencies.Docker;
        _confirmations = dependencies.Confirmations;
        _ui = dependencies.Ui;
        _system = dependencies.System;
        _clipboard = dependencies.Clipboard;
        _settings = dependencies.Settings;
        _lifetime = dependencies.Lifecycle.Lifetime;
        _portServices = dependencies.Services;
        _scans = dependencies.Services.Scans;
        Inspector = dependencies.Inspector;

        _confirmations.Changed += OnConfirmationChanged;
        _dockerWorkflow.Changed += SynchronizeDocker;
        _dockerWorkflow.NativeConfirmationRequested += OpenDockerNativeConfirmation;
        dependencies.Notifications.Published += OnDesktopNotice;
        Inspector.FilterRequested += OnInspectorFilter;
        Inspector.KillRequested += OnInspectorKill;
        Inspector.DiagnosisRequested += OnInspectorDiagnosis;
        _dependencies.Workspace.ScanPublished += ApplyPublishedScan;
        _dependencies.Workspace.ScanningChanged += OnWorkspaceScanning;
        _dependencies.Workspace.ScanFailed += OnWorkspaceScanFailed;
        InitializeProcessMetadata();
        InitializeDocker();
    }

    public void Activate() { _isActive = true; if (!_shuttingDown) ResumePortQueries(); }
    public void Deactivate() { _isActive = false; PausePortQueries(); Inspector.CancelResourceQuery(); }
    public Task StartAsync() => _dependencies.Lifecycle.StartAsync();
    public Task StopAsync() => _dependencies.Lifecycle.StopAsync();
    public void PrepareShutdown() => _ = _dependencies.Lifecycle.StopAsync();
    internal void SealOperationEntries() => Operations.Stop();

    private void OnInspectorFilter(PortChipItem chip) => FilterByPortChipCommand.Execute(chip);
    private void OnInspectorKill() => KillFocusedTreeCommand.Execute(null);
    private void OnInspectorDiagnosis() => DiagnoseFocusedCommand.Execute(null);
    private void OnConfirmationChanged() => OnPropertyChanged(nameof(ConfirmationId));

    private void OnDesktopNotice(DesktopNotice notice)
    { ShowToast(notice.Title, notice.Description, notice.IsError, recordReport: false); IsUpdateToast = notice.IsUpdate; }

    private void ReportFailure(string action, Exception error)
    {
        _dependencies.Notifications.Log(action, error);
        if (_shuttingDown) return;
        string reason = error is AggregateException agg
            ? string.Join("；", agg.Flatten().InnerExceptions.Select(x => x.Message)) : error.Message;
        ShowToast(action, reason, true);
        StatusMessage = action + "：" + reason;
    }

    // ── 设置持久化辅助 ──────────────────────────────────────────────────
    private bool UpdateSettings(Action<AppSettings> change, bool rollbackOnFailure = false)
    {
        if (!CanStageSettings) return true;
        if (_suppressSettingsSave) { _settings.Stage(change); return true; }
        bool saved = _settings.Update(change, rollbackOnFailure);
        if (!saved) ShowToast("设置保存失败", "配置文件无法写入，本次设置未持久保存。请检查目录权限并查看 error.log。", true);
        return saved;
    }

    private void StageSettings(Action<AppSettings> change) { if (CanStageSettings) _settings.Stage(change); }

    // ── 宿主请求命令 ────────────────────────────────────────────────────
    [RelayCommand] public void RestartAsAdmin() { if (!_shuttingDown) AdministratorRestartRequested?.Invoke(); }
    [RelayCommand] private void OpenToastAction() { if (!_shuttingDown && IsUpdateToast) ToastActionRequested?.Invoke(); }

    // ── 操作闸门与确认协调 ──────────────────────────────────────────────
    private void PresentConfirmation<T>(T request, TimeSpan? lifetime = null) where T : class
    { _confirmations.Publish(request, lifetime); OnPropertyChanged(nameof(ConfirmationId)); }

    private T? ContinueConfirmation<T>(Guid? id) where T : class
    {
        if (_confirmations.Peek<T>(id) == null || _shuttingDown || IsExitConfirmVisible
            || !Operations.TryResume(_operationRequest, _operationRequest?.Id)) return null;
        var request = _confirmations.Take<T>(id);
        OnPropertyChanged(nameof(ConfirmationId));
        if (request != null) return request;

        IsFamilyConfirmVisible = IsInterceptVisible = false;
        CompleteOperation(_operationRequest?.Id);
        ShowToast("确认已超时", "请刷新端口列表后重新发起操作。", true);
        return null;
    }

    private bool CancelConfirmation(Guid? id)
    {
        if (_operationBusy || !_confirmations.Cancel(id)) return false;
        CompleteOperation(_operationRequest?.Id);
        return true;
    }

    private bool TryBeginOperation(DesktopOperationKind kind = DesktopOperationKind.Ports)
    {
        if (IsOperationBlocked || IsExitConfirmVisible) return false;
        _operationRequest = Operations.TryBegin(kind);
        OnPropertyChanged(nameof(ConfirmationId));
        return _operationRequest != null;
    }

    private void FinishOperationStep()
    {
        if (_operationRequest is not { } request) return;
        if (!_shuttingDown && (IsFamilyConfirmVisible || IsInterceptVisible || IsDockerConfirmVisible || Docker.HasSession))
            Operations.Pause(request);
        else { _confirmations.Clear(); CompleteOperation(request.Id); }
    }

    private void CompleteOperation(Guid? id)
    {
        if (_operationRequest is not { } request || id != request.Id) return;
        request.Dispose();
        _operationRequest = null;
        OnPropertyChanged(nameof(ConfirmationId));
    }

    // ── 行选择与焦点 ────────────────────────────────────────────────────
    public void ToggleCheck(PortConnectionItem item) => item.IsChecked = !item.IsChecked;

    [RelayCommand]
    private void FilterByPortChip(PortChipItem? chip)
    {
        if (chip == null || !int.TryParse(chip.Port, out _)) return;
        string target = $":{chip.Port}";
        SearchText = string.Equals(SearchText.Trim(), target, StringComparison.OrdinalIgnoreCase) ? string.Empty : target;
    }

    public void FocusRow(PortConnectionItem item)
    {
        if (ReferenceEquals(_focusedItem, item)) return;
        if (_focusedItem != null) _focusedItem.IsFocused = false;
        _focusedItem = item;
        item.IsFocused = true;
        RecomputeInspector();
    }

    public int MoveFocusIndex(int delta)
    {
        if (FilteredItems.Count == 0) return -1;
        int index = _focusedItem != null ? FilteredItems.IndexOf(_focusedItem) : -1;
        int next = index < 0 ? (delta > 0 ? 0 : FilteredItems.Count - 1) : Math.Clamp(index + delta, 0, FilteredItems.Count - 1);
        FocusRow(FilteredItems[next]);
        return next;
    }

    public void ClearFocus()
    {
        if (_focusedItem == null) return;
        _focusedItem.IsFocused = false;
        _focusedItem = null;
        RecomputeInspector();
    }

    [RelayCommand] public void ToggleCheckAll() => SetAllChecks(!(FilteredItems.Count > 0 && FilteredItems.All(x => x.IsChecked)));
    [RelayCommand] public void ClearSelection() { SetAllChecks(false); StatusMessage = "已取消全部选择。"; }

    private void SetAllChecks(bool value)
    {
        _updatingChecks = true;
        try { foreach (var item in FilteredItems) item.IsChecked = value; }
        finally { _updatingChecks = false; RecomputeSelection(); }
    }

    private void RecomputeSelection()
    {
        int count = 0;
        foreach (var x in FilteredItems) if (x.IsChecked) count++;
        SelectedCount = count;
        bool allChecked = FilteredItems.Count > 0 && count == FilteredItems.Count;
        IsAllChecked = allChecked;
        IsPartialChecked = count > 0 && !allChecked;
    }

    private void RecomputeInspector(bool full = true) => Inspector.Show(_focusedItem, _allItems, full);

    internal MemoryDiagnosticState CaptureMemoryDiagnosticState() => new(
        _allItems.Count, FilteredItems.Count, Inspector.InspChildren.Count, Inspector.InspPorts.Count, 0, 0,
        false, IsScanning, HasScanError, _listHoldCount, _mergePending, 0, false,
        false, false, 0, _scans.CompletedScans, _scans.LastScanMilliseconds, _publishedScans,
        _changedPublishes, _mergeCount, Inspector.Queries, Inspector.Pending);
}
