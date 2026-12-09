using System.Diagnostics;
using CommunityToolkit.Mvvm.Input;
using PortKiller.Desktop.Application.Capabilities;
using PortKiller.Desktop.Application.Ports;
using PortKiller.Features.Ports.Models;
using PortKiller.Features.Ports.Services;
using PortKiller.Models;
using PortKiller.Modules.Ports;
using PortKiller.Services;

namespace PortKiller.Features.Ports;

/// <summary>PortsViewModel 分部类：实时扫描、后台筛选、增量归并与进程元数据补全。</summary>
public partial class PortsViewModel
{
    private const int SurgicalMergeLimit = 48;

    private readonly PortConnectionQueryService _connectionQueries = new();
    private readonly ConnectionRowCache _connectionRowCache = new();
    private readonly PortToolServices _portServices;
    private readonly Dictionary<PortConnectionItem.ConnectionIdentity, int> _mergeReuse = new();
    private readonly List<PortConnectionItem> _mergeTarget = new();
    private readonly List<PortConnectionItem> _mergeFresh = new();
    private readonly HashSet<PortConnectionItem> _mergeTargetSet = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<PortConnectionItem> _mergeFreshSet = new(ReferenceEqualityComparer.Instance);

    private int[] _mergeNextDuplicate = [];
    private (int Col, bool Asc) _mergeSortSignature = (-1, true);
    private int _listHoldCount, _metadataPostPending;
    private bool _mergePending, _initialFocusApplied, _backgroundQueriesEnabled, _queryInFlight, _queryDirty;
    private bool _queryBypassesHold, _refreshInspectorPending, _hadMetadataApplied, _isApplicationMetadataPending;

    private IProcessMetadataProvider? MetadataProvider => _portServices.Metadata;
    private IReadOnlyDictionary<ProcessIdentity, ProcessMetadata> MetadataSnapshot => MetadataProvider?.Snapshot ?? PortsProcessMetadataAdapter.Empty;
    private bool IsMergeHeld => _listHoldCount > 0;

    internal double LastConnectionCommitMilliseconds { get; private set; }
    internal double LastConnectionMergeMilliseconds { get; private set; }
    internal double LastMetadataPublishMilliseconds { get; private set; }

    public bool IsApplicationMetadataPending
    {
        get => _isApplicationMetadataPending;
        private set
        {
            if (_isApplicationMetadataPending == value) return;
            _isApplicationMetadataPending = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(EmptySearchDescription));
        }
    }

    public string EmptySearchDescription => IsApplicationMetadataPending
        ? "应用名称补全中，结果将自动更新" : "试试减少关键词，或清除「服务分类 / 状态」筛选条件后重试";

    public bool IsStatAllActive => SelectedState == "全部状态" && SelectedCategory == "全部分类";
    public bool IsStatListenActive => SelectedState == "LISTENING";
    public bool IsStatEstablishedActive => SelectedState == "ESTABLISHED";
    public bool IsStatTimeWaitActive => SelectedState == "TIME_WAIT";
    public bool IsStatKernelActive => SelectedCategory == "内核服务";

    [RelayCommand] public Task Refresh() => RefreshCoreAsync(true);
    [RelayCommand] public Task RetryScanAsync() => RefreshCoreAsync(true);
    [RelayCommand] public void ApplyFilter() => RequestConnectionFilter();
    public Task RefreshCoreAsync(bool force) => _dependencies.Workspace.RefreshAsync(force);
    internal void ApplyScanResult(ScanResult result, bool force) => _dependencies.Workspace.AcceptScan(result, force);
    internal void EnableBackgroundConnectionQueries() => _backgroundQueriesEnabled = true;
    internal Task DrainQueriesAsync() => _connectionQueries.StopAsync();

    private void InitializeProcessMetadata()
    {
        _dependencies.Workspace.MetadataChanged += OnProcessMetadataChanged;
        _connectionQueries.Completed += OnConnectionQueryCompleted;
    }

    private void OnWorkspaceScanning(bool scanning) { if (!_shuttingDown) IsScanning = scanning; }

    private void OnWorkspaceScanFailed(Exception error)
    {
        if (_shuttingDown) return;
        _watch.MarkGap();
        HasScanError = true;
        var lastGood = _dependencies.Workspace.NativeSnapshot?.CapturedAt;
        ScanErrorTitle = lastGood.HasValue ? "扫描失败，正在显示上次有效快照" : "扫描失败，尚未取得有效快照";
        string reason = error.GetBaseException().Message;
        string detail = lastGood.HasValue ? $"上次成功 {lastGood.Value:HH:mm:ss}。{reason}" : reason;
        if (ScanErrorDescription != detail) { ScanErrorDescription = detail; ReportFailure("扫描失败", error); }
    }

    public void SetListInteractionHold(bool held)
    {
        int before = _listHoldCount;
        _listHoldCount = Math.Max(0, _listHoldCount + (held ? 1 : -1));
        if (before > 0 && _listHoldCount == 0 && _mergePending) { _mergePending = false; ApplyFilter(); }
    }

    private void ApplyPublishedScan(ScanResult result, bool force)
    {
        if (_shuttingDown) return;
        bool changed = result.HasChanged || HasScanError || force;
        ObserveWatchedPorts(result);
        _publishedScans++;
        if (changed) _changedPublishes++;
        TotalCount = result.TotalCount;
        ListeningCount = result.ListeningCount;
        if (changed)
        {
            int est = 0, tw = 0, kern = 0;
            foreach (var x in result.Items)
            {
                if (x.IsEstablished) est++;
                else if (x.IsTimeWait) tw++;
                if (x.IsKernelHeld && (x.IsListening || x.IsHttpSys)) kern++;
            }
            EstablishedCount = est;
            TimeWaitCount = tw;
            KernelCount = kern;
        }
        ScanDurationText = $"{result.ElapsedMilliseconds:F1} ms";
        LastScanAtText = result.CapturedAt.ToLocalTime().ToString("HH:mm:ss");
        OnPropertyChanged(nameof(LastScanSummary));
        HasScanError = false;
        ScanErrorTitle = ScanErrorDescription = string.Empty;
        if (changed)
        {
            if (force) Inspector.Invalidate();
            _queryBypassesHold |= force;
            _refreshInspectorPending |= force;
            _connectionQueries.Invalidate();
            _dependencies.Workspace.BackgroundEnrichment = _backgroundQueriesEnabled;
        }
        StatusMessage = $"扫描完成：{TotalCount} 条连接，监听 {ListeningCount}，采集耗时 {ScanDurationText}";
    }

    partial void OnSearchTextChanged(string value)
    {
        _connectionQueries.Invalidate();
        _searchDebounceCts?.Cancel();
        _searchDebounceCts?.Dispose();
        var cts = _searchDebounceCts = new CancellationTokenSource();
        _ = _dependencies.Tasks.Run(async () =>
        {
            try { await Task.Delay(80, cts.Token); if (!_shuttingDown) ApplyFilter(); }
            catch (OperationCanceledException) { }
        });
    }

    partial void OnSelectedCategoryChanged(string value) { ApplyFilter(); SyncStatActives(); }
    partial void OnSelectedStateChanged(string value) { ApplyFilter(); SyncStatActives(); }
    partial void OnTotalCountChanged(int value) { NotifySystemStates(); OnPropertyChanged(nameof(PortSummaryText)); }
    partial void OnFilteredCountChanged(int value) => NotifySystemStates();
    partial void OnIsScanningChanged(bool value) => NotifySystemStates();
    partial void OnHasScanErrorChanged(bool value) => NotifySystemStates();
    partial void OnScanDurationTextChanged(string value) => OnPropertyChanged(nameof(SkeletonSubText));

    [RelayCommand]
    private void FilterByStat(string? kind)
    {
        switch (kind)
        {
            case "listen": SelectedState = IsStatListenActive ? "全部状态" : "LISTENING"; break;
            case "established": SelectedState = IsStatEstablishedActive ? "全部状态" : "ESTABLISHED"; break;
            case "timewait": SelectedState = IsStatTimeWaitActive ? "全部状态" : "TIME_WAIT"; break;
            case "kernel": SelectedCategory = IsStatKernelActive ? "全部分类" : "内核服务"; break;
            default: SelectedState = "全部状态"; SelectedCategory = "全部分类"; break;
        }
    }

    private void SyncStatActives()
    {
        OnPropertyChanged(nameof(IsStatAllActive));
        OnPropertyChanged(nameof(IsStatListenActive));
        OnPropertyChanged(nameof(IsStatEstablishedActive));
        OnPropertyChanged(nameof(IsStatTimeWaitActive));
        OnPropertyChanged(nameof(IsStatKernelActive));
    }

    private void NotifySystemStates()
    {
        OnPropertyChanged(nameof(ShowSkeleton));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(ShowAllClearState));
        OnPropertyChanged(nameof(SkeletonSubText));
    }

    private void RequestConnectionFilter(bool respectHold = false, bool refreshInspector = false)
    {
        if (_shuttingDown) return;
        _queryBypassesHold |= !respectHold;
        _refreshInspectorPending |= refreshInspector;
        if (_dockerEnrichmentPending) return;
        if (_backgroundQueriesEnabled && !_isActive) { _queryDirty = true; return; }
        if (!_queryBypassesHold && IsMergeHeld) { _mergePending = true; return; }
        var query = new PortQuery(_allItems, MetadataSnapshot,
            SearchText, SelectedCategory, SelectedState, _sortCol, _sortAsc, !_queryBypassesHold, _refreshInspectorPending,
            new(ExactLocalPort.Trim(), ExactLocalAddress.Trim(), ExactProtocol, ExactFamily, ExactOwner),
            FavoritesOnly ? _watch.CreateFilter() : null, _dependencies.Workspace.ItemsObservedAt, IndexSnapshot: true);
        if (_backgroundQueriesEnabled) { _queryInFlight = true; _connectionQueries.Enqueue(query); }
        else CommitConnectionQuery(query, PortConnectionQueryService.Evaluate(query));
    }

    private void OnProcessMetadataChanged()
    {
        if (Interlocked.Exchange(ref _metadataPostPending, 1) != 0) return;
        _ui.Post(() =>
        {
            Interlocked.Exchange(ref _metadataPostPending, 0);
            if (_shuttingDown) return;
            if (!_isActive) { _queryDirty = true; return; }
            ApplyProcessMetadata(MetadataSnapshot);
            if (_queryInFlight || !string.IsNullOrWhiteSpace(SearchText) || _sortCol == 7)
            { _connectionQueries.Invalidate(); RequestConnectionFilter(respectHold: true); }
        }, UiPriority.Background);
    }

    private void ApplyProcessMetadata(IReadOnlyDictionary<ProcessIdentity, ProcessMetadata> snapshot)
    {
        long start = Stopwatch.GetTimestamp();
        if (snapshot.Count > 0 || _hadMetadataApplied)
        {
            PortsProcessMetadataAdapter.Apply(FilteredItems, snapshot);
            _hadMetadataApplied = snapshot.Count > 0;
            IsApplicationMetadataPending = snapshot.Count > 0 && PortsProcessMetadataAdapter.IsPending(_allItems, snapshot);
        }
        else if (IsApplicationMetadataPending) IsApplicationMetadataPending = false;
        Inspector.InspApplicationName = _focusedItem?.ApplicationNameDisplay ?? "—";
        LastMetadataPublishMilliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }

    private void OnConnectionQueryCompleted(PortQueryResult result) => _ui.Post(() =>
    {
        if (_shuttingDown || result.Version != _connectionQueries.Version) return;
        _queryInFlight = false;
        if (!_isActive) { _queryDirty = true; return; }
        if (result.Query.RespectInteractionHold && IsMergeHeld) { _mergePending = true; return; }
        CommitConnectionQuery(result.Query, result.Items);
    }, UiPriority.Background);

    private void CommitConnectionQuery(PortQuery query, List<PortConnection> rows)
    {
        _queryBypassesHold = _refreshInspectorPending = false;
        long start = Stopwatch.GetTimestamp();
        var signature = (query.SortColumn, query.Ascending);
        bool sortChanged = signature != _mergeSortSignature;
        _mergeSortSignature = signature;
        _filteredObservation = query.ObservedAt;
        MergeFilteredItems(rows, sortChanged, query.RefreshInspector);
        LastConnectionMergeMilliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        ApplyProcessMetadata(MetadataSnapshot);
        LastConnectionCommitMilliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }

    private void ResumePortQueries() { if (_isActive && _queryDirty) { _queryDirty = false; ApplyFilter(); } }

    private void PausePortQueries()
    {
        _queryDirty |= _queryInFlight || _mergePending || _refreshInspectorPending;
        _connectionQueries.Invalidate();
        _queryInFlight = false;
    }

    private void DisposeProcessMetadata()
    {
        _dependencies.Workspace.DockerChanged -= OnDockerInventoryChanged;
        _dependencies.Workspace.Enriched -= ApplyDockerEnrichment;
        _dependencies.Workspace.EnrichmentFailed -= OnEnrichmentFailed;
        _dependencies.Workspace.MetadataChanged -= OnProcessMetadataChanged;
        _connectionQueries.Completed -= OnConnectionQueryCompleted;
        _dependencies.Notifications.TryCleanup("ConnectionQueriesShutdown", _connectionQueries.Dispose);
        _connectionRowCache.Clear();
    }

    // ── 增量归并（同序原地更新 / 前后缀连续差分 / 复用缓冲常规归并）────
    private void DetachRemovedRow(PortConnectionItem item)
    {
        item.PropertyChanged -= OnItemPropertyChanged;
        if (ReferenceEquals(_focusedItem, item)) { item.IsFocused = false; _focusedItem = null; }
        _connectionRowCache.Store(item);
    }

    private void AttachRow(PortConnectionItem row)
    {
        row.PropertyChanged -= OnItemPropertyChanged;
        row.PropertyChanged += OnItemPropertyChanged;
    }

    private void MergeFilteredItems(List<PortConnection> ordered, bool sortChanged, bool refreshInspector)
    {
        _mergeCount++;
        var old = FilteredItems;
        if (TryUpdateRowsInPlace(ordered))
        {
            FilteredCount = old.Count;
            RecomputeInspector(full: refreshInspector);
            return;
        }

        var focusBefore = _focusedItem;
        if (!sortChanged && old.Count > 0 && ordered.Count > 0
            && TryApplyContiguousDiff(old, ordered, focusBefore, refreshInspector))
            return;

        if (ordered.Count == 0)
        {
            for (int i = 0; i < old.Count; i++) DetachRemovedRow(old[i]);
            old.ApplySnapshot(Array.Empty<PortConnectionItem>());
            FinalizeMerge(old, focusBefore, refreshInspector);
            return;
        }

        if (old.Count == 0)
        {
            _mergeTarget.Clear();
            _mergeTarget.EnsureCapacity(ordered.Count);
            _updatingChecks = true;
            try
            {
                for (int i = 0; i < ordered.Count; i++)
                {
                    var row = _connectionRowCache.Take(ordered[i]) ?? PortConnectionItem.FromSnapshot(ordered[i]);
                    AttachRow(row);
                    _mergeTarget.Add(row);
                }
            }
            finally { _updatingChecks = false; }
            old.ApplySnapshot(_mergeTarget);
            FinalizeMerge(_mergeTarget, focusBefore, refreshInspector);
            _mergeTarget.Clear();
            return;
        }

        _mergeReuse.Clear();
        _mergeReuse.EnsureCapacity(old.Count);
        if (_mergeNextDuplicate.Length < old.Count) _mergeNextDuplicate = new int[old.Count];
        for (int i = old.Count - 1; i >= 0; i--)
        {
            var key = old[i].Identity;
            _mergeNextDuplicate[i] = _mergeReuse.TryGetValue(key, out int next) ? next : -1;
            _mergeReuse[key] = i;
        }

        _mergeTarget.Clear();
        _mergeTarget.EnsureCapacity(ordered.Count);
        _mergeFresh.Clear();
        bool orderChanged = false;
        int previousIndex = -1;
        _updatingChecks = true;
        try
        {
            for (int i = 0; i < ordered.Count; i++)
            {
                var desired = ordered[i];
                var key = desired.Identity;
                if (_mergeReuse.TryGetValue(key, out int index) && index >= 0)
                {
                    var item = old[index];
                    orderChanged |= index < previousIndex;
                    previousIndex = index;
                    _mergeReuse[key] = _mergeNextDuplicate[index];
                    item.ApplySnapshot(desired);
                    _mergeTarget.Add(item);
                }
                else
                {
                    var row = _connectionRowCache.Take(desired) ?? PortConnectionItem.FromSnapshot(desired);
                    _mergeTarget.Add(row);
                    _mergeFresh.Add(row);
                }
            }
        }
        finally { _updatingChecks = false; }

        _mergeTargetSet.Clear();
        _mergeTargetSet.EnsureCapacity(_mergeTarget.Count);
        for (int i = 0; i < _mergeTarget.Count; i++) _mergeTargetSet.Add(_mergeTarget[i]);

        int removedCount = 0;
        for (int i = 0; i < old.Count; i++)
            if (!_mergeTargetSet.Contains(old[i])) { DetachRemovedRow(old[i]); removedCount++; }

        if (sortChanged || orderChanged || removedCount + _mergeFresh.Count > SurgicalMergeLimit)
        {
            for (int i = 0; i < _mergeFresh.Count; i++) AttachRow(_mergeFresh[i]);
            old.ApplySnapshot(_mergeTarget);
        }
        else
        {
            for (int i = old.Count - 1; i >= 0; i--)
                if (!_mergeTargetSet.Contains(old[i])) old.RemoveAt(i);
            if (_mergeFresh.Count > 0)
            {
                _mergeFreshSet.Clear();
                for (int i = 0; i < _mergeFresh.Count; i++) _mergeFreshSet.Add(_mergeFresh[i]);
                for (int i = 0; i < _mergeTarget.Count; i++)
                {
                    var row = _mergeTarget[i];
                    if (!_mergeFreshSet.Contains(row)) continue;
                    old.Insert(i, row);
                    AttachRow(row);
                }
                _mergeFreshSet.Clear();
            }
        }

        FinalizeMerge(_mergeTarget, focusBefore, refreshInspector);
        _mergeReuse.Clear();
        _mergeTarget.Clear();
        _mergeFresh.Clear();
        _mergeTargetSet.Clear();
    }

    private void FinalizeMerge(IReadOnlyList<PortConnectionItem> target, PortConnectionItem? focusBefore, bool refreshInspector)
    {
        FilteredCount = target.Count;
        if (!_initialFocusApplied && _focusedItem == null && target.Count > 0)
        {
            var seed = target.FirstOrDefault(x => x.IsListening) ?? target[0];
            seed.IsFocused = true;
            _focusedItem = seed;
            _initialFocusApplied = true;
        }
        RecomputeInspector(full: refreshInspector || !ReferenceEquals(focusBefore, _focusedItem));
        RecomputeSelection();
    }

    private bool TryApplyContiguousDiff(ConnectionCollection old, List<PortConnection> ordered,
        PortConnectionItem? focusBefore, bool refreshInspector)
    {
        int oldCount = old.Count, newCount = ordered.Count, minCount = Math.Min(oldCount, newCount);
        int diff = Math.Abs(oldCount - newCount);
        if (diff == 0 || diff > SurgicalMergeLimit) return false;

        int prefix = 0;
        while (prefix < minCount && old[prefix].Identity.Matches(ordered[prefix])) prefix++;
        int suffix = 0, maxSuffix = minCount - prefix;
        while (suffix < maxSuffix && old[oldCount - 1 - suffix].Identity.Matches(ordered[newCount - 1 - suffix])) suffix++;
        if (prefix + suffix != minCount) return false;

        _updatingChecks = true;
        try
        {
            for (int i = 0; i < prefix; i++) old[i].ApplySnapshot(ordered[i]);
            for (int j = 0; j < suffix; j++) old[oldCount - 1 - j].ApplySnapshot(ordered[newCount - 1 - j]);
            if (oldCount > newCount)
            {
                for (int i = prefix + diff - 1; i >= prefix; i--) { DetachRemovedRow(old[i]); old.RemoveAt(i); }
            }
            else
            {
                for (int i = 0; i < diff; i++)
                {
                    var row = _connectionRowCache.Take(ordered[prefix + i]) ?? PortConnectionItem.FromSnapshot(ordered[prefix + i]);
                    old.Insert(prefix + i, row);
                    AttachRow(row);
                }
            }
        }
        finally { _updatingChecks = false; }

        FinalizeMerge(old, focusBefore, refreshInspector);
        return true;
    }

    private bool TryUpdateRowsInPlace(IReadOnlyList<PortConnection> ordered)
    {
        if (FilteredItems.Count != ordered.Count) return false;
        for (int i = 0; i < ordered.Count; i++)
            if (!FilteredItems[i].Identity.Matches(ordered[i])) return false;

        bool selectionChanged = false;
        _updatingChecks = true;
        try
        {
            for (int i = 0; i < ordered.Count; i++)
            {
                var item = FilteredItems[i];
                bool wasChecked = item.IsChecked;
                item.ApplySnapshot(ordered[i]);
                selectionChanged |= wasChecked != item.IsChecked;
            }
        }
        finally { _updatingChecks = false; }
        if (selectionChanged) RecomputeSelection();
        return true;
    }

    private void OnItemPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    { if (!_updatingChecks && e.PropertyName == nameof(PortConnectionItem.IsChecked)) RecomputeSelection(); }
}
