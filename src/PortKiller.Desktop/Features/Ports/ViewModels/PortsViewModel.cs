using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PortKiller.Models;
using PortKiller.Native;
using PortKiller.Services;

namespace PortKiller.Features.Ports;

public partial class PortsViewModel : PortKiller.ViewModels.ViewModelBase, PortKiller.Shell.IToolPageLifecycle
{
    private readonly PortsViewModelDependencies _dependencies;
    private readonly PortKiller.Desktop.Application.Capabilities.IDesktopUi _ui;
    private readonly PortKiller.Desktop.Application.Capabilities.IDesktopSystemActions _system;
    private readonly PortKiller.Desktop.Application.Capabilities.IDesktopClipboard _clipboard;
    /// <summary>刷新和复检共享扫描队列。</summary>
    private readonly ScanCoordinator _scans;
    /// <summary>窗口退出后取消在途查询和尚未执行的操作。</summary>
    private readonly CancellationToken _lifetime;
    /// <summary>准备、执行与待确认范围共用入口保护，防止快捷键覆盖待确认目标。</summary>
    private bool IsOperationBlocked => Operations.HasRequest || _shuttingDown || IsDockerConfirmVisible || IsFamilyConfirmVisible || IsInterceptVisible;
    /// <summary>最近一次操作报告，复制时不再误用当前行数据。</summary>
    private string _lastOperationReport = string.Empty;
    public string LastOperationReport => _lastOperationReport;
    private readonly PortKiller.Desktop.Application.Ports.PortOperationWorkflow _workflow;

    private IReadOnlyList<PortConnection> _allItems => _dependencies.Workspace.Items;
    private CancellationTokenSource? _searchDebounceCts;
    private bool _suppressSettingsSave;
    private CancellationTokenSource? _toastCancellation;

    private bool _isActive;
    public void Activate() { _isActive = true; if (!_shuttingDown) ResumePortQueries(); }
    public void Deactivate() { _isActive = false; PausePortQueries(); }

    // ── 列表与筛选 ──────────────────────────────────────────────────────
    public ConnectionCollection FilteredItems { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRows))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState))]
    [NotifyPropertyChangedFor(nameof(ShowAllClearState))]
    [NotifyPropertyChangedFor(nameof(PortSummaryText))]
    private int _filteredCount;

    public bool HasRows => FilteredCount > 0;
    public string PortSummaryText => FilteredCount == TotalCount
        ? $"共 {TotalCount} 个端口"
        : $"已筛选 {FilteredCount} / {TotalCount} 个端口";

    // ── 系统状态（系统状态规范：任何数据界面都不得「空白无解释」）────────
    /// <summary>空状态 · 无匹配：系统有端口，只是被筛选条件过滤干净了。</summary>
    public bool ShowEmptyState => !HasScanError && !ShowSkeleton && FilteredCount == 0 && TotalCount > 0;

    /// <summary>空状态 · 全清：系统本来就没有活跃占用，属于正向结果。</summary>
    public bool ShowAllClearState => !HasScanError && !ShowSkeleton && FilteredCount == 0 && TotalCount == 0;

    /// <summary>加载中 · 骨架屏：首屏或强制刷新且尚无任何数据时占位。</summary>
    public bool ShowSkeleton => IsScanning && TotalCount == 0 && !HasScanError;

    /// <summary>错误态：底层内核 API 调用失败（如 ACCESS_DENIED）。</summary>
    [ObservableProperty] private bool _hasScanError;
    [ObservableProperty] private string _scanErrorTitle = string.Empty;
    [ObservableProperty] private string _scanErrorDescription = string.Empty;

    public string SkeletonSubText => $"GetExtendedTcpTable / UdpTable · 上一次快照 {ScanDurationText}";

    [ObservableProperty]
    private string _searchText = string.Empty;

    public List<string> CategoryOptions { get; } = new()
    {
        "全部分类", "Web / API", "数据库", "开发工具", "代理工具", "内核服务"
    };

    [ObservableProperty]
    private string _selectedCategory = "全部分类";

    public List<string> StateOptions { get; } = new()
    {
        "全部状态", "LISTENING", "ESTABLISHED", "TIME_WAIT"
    };

    [ObservableProperty]
    private string _selectedState = "全部状态";

    // ── 顶部统计条 ──────────────────────────────────────────────────────
    [ObservableProperty] private int _totalCount;
    [ObservableProperty] private int _listeningCount;
    [ObservableProperty] private int _establishedCount;
    [ObservableProperty] private int _timeWaitCount;
    [ObservableProperty] private int _kernelCount;

    [ObservableProperty] private string _scanDurationText = "0.0 ms";
    [ObservableProperty] private bool _isScanning;
    [ObservableProperty] private string _statusMessage = "就绪。已开启实时监听与增量感知。";

    // ── 批量选择 ────────────────────────────────────────────────────────
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    [NotifyPropertyChangedFor(nameof(SelectionSummary))]
    private int _selectedCount;

    public bool HasSelection => SelectedCount > 0;

    public string SelectionSummary
    {
        get
        {
            // 单次遍历同时去重 PID 与端口（原先三次 LINQ 枚举）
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

    // ── Toast 反馈 ──────────────────────────────────────────────────────
    [ObservableProperty] private bool _isUpdateToast;
    [ObservableProperty] private bool _isToastVisible;
    [ObservableProperty] private string _toastTitle = string.Empty;
    [ObservableProperty] private string _toastDescription = string.Empty;
    [ObservableProperty] private bool _toastIsError;
    [ObservableProperty] private bool _toastHasDetailAction;

    private PortConnectionItem? _focusedItem;

    /// <summary>只接收组合根依赖；不隐式创建系统服务或启动后台循环。</summary>
    internal PortsViewModel(PortsViewModelDependencies dependencies)
    {
        _dependencies = dependencies;
        _workflow = dependencies.Workflow;
        _dockerWorkflow = dependencies.Docker;
        _confirmations = dependencies.Confirmations;
        _confirmations.Changed += OnConfirmationChanged;
        _dockerWorkflow.Changed += SynchronizeDocker;
        _dockerWorkflow.NativeConfirmationRequested += OpenDockerNativeConfirmation;
        _ui = dependencies.Ui;
        _system = dependencies.System;
        _clipboard = dependencies.Clipboard;
        _settings = dependencies.Settings;
        dependencies.Notifications.Published += OnDesktopNotice;
        _lifetime = dependencies.Lifecycle.Lifetime;
        var services = dependencies.Services;
        _portServices = services;
        _scans = services.Scans;
        Inspector = dependencies.Inspector;
        Inspector.FilterRequested += OnInspectorFilter;
        Inspector.KillRequested += OnInspectorKill;
        Inspector.DiagnosisRequested += OnInspectorDiagnosis;
        _dependencies.Workspace.ScanPublished += ApplyPublishedScan;
        _dependencies.Workspace.ScanningChanged += OnWorkspaceScanning;
        _dependencies.Workspace.ScanFailed += OnWorkspaceScanFailed;
        InitializeProcessMetadata();
        InitializeDocker();
    }

    /// <summary>首帧之后加载设置与数据，避免构造函数阻塞窗口显示。</summary>
    public Task StartAsync() => _dependencies.Lifecycle.StartAsync();

    /// <summary>异步操作最外层统一记录异常并保留完整原因。</summary>
    private void ReportFailure(string action, Exception error)
    {
        _dependencies.Notifications.Log(action, error);
        if (_shuttingDown) return;
        string reason = error is AggregateException aggregate
            ? string.Join("；", aggregate.Flatten().InnerExceptions.Select(x => x.Message)) : error.Message;
        ShowToast(action, reason, true);
        StatusMessage = action + "：" + reason;
    }
    private void OnDesktopNotice(PortKiller.Desktop.Application.Coordination.DesktopNotice notice)
    { ShowToast(notice.Title, notice.Description, notice.IsError, recordReport: false); IsUpdateToast = notice.IsUpdate; }
}
