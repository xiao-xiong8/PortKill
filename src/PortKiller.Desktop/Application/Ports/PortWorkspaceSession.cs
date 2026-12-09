using PortKiller.Desktop.Application.Capabilities;
using PortKiller.Docker;
using PortKiller.Models;
using PortKiller.Modules.Ports;

namespace PortKiller.Desktop.Application.Ports;

/// <summary>唯一桌面采集/关联会话；页面停用只影响呈现，隐藏窗口不停止采集。</summary>
internal sealed class PortWorkspaceSession : IDisposable
{
    private readonly PortToolServices _services;
    private readonly IDesktopUi _ui;
    private readonly PortWorkspaceSnapshotSource _snapshots;
    private readonly CancellationTokenSource _stop;
    private readonly object _sync = new();
    private readonly DesktopDockerEnrichment _enrichment = new();
    private Task? _refresh, _watcher, _inventoryTask;
    private DockerInventory _inventory = DockerInventory.Unavailable("Docker 尚未查询。");
    private DockerInventory? _enrichmentInventory;
    private ulong _fingerprint;
    private int _dockerPosted, _metadataPosted;
    private volatile bool _stopped, _automatic = true;
    private volatile int _interval = 2;
    private bool _forceRequested, _runningForced;

    internal PortWorkspaceSession(PortToolServices services, IDesktopUi ui, PortWorkspaceSnapshotSource snapshots, CancellationToken lifetime)
    {
        _services = services; _ui = ui; _snapshots = snapshots;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        if (_services.Metadata != null) _services.Metadata.Changed += OnMetadataChanged;
        _enrichment.Completed += OnEnriched;
    }

    internal event Action<ScanResult, bool>? ScanPublished;
    internal event Action<IReadOnlyList<PortConnection>>? Enriched;
    internal event Action<bool>? DockerChanged;
    internal event Action? MetadataChanged;
    internal event Action<bool>? ScanningChanged;
    internal event Action<Exception>? ScanFailed;
    internal event Action<string>? EnrichmentFailed;

    internal DockerInventory Inventory => Volatile.Read(ref _inventory);
    internal ScanResult? NativeSnapshot { get; private set; }
    internal bool IsSnapshotStale { get; private set; }
    internal DateTimeOffset? ItemsObservedAt { get; private set; }
    internal IReadOnlyList<PortConnection> Items { get; private set; } = [];
    internal bool BackgroundEnrichment { get; set; }
    internal bool EnrichmentPending { get; private set; }

    internal void Configure(bool automatic, string interval) { _automatic = automatic; _interval = interval == "3 秒" ? 3 : interval == "2 秒" ? 2 : 1; }
    internal void StartInventory() { lock (_sync) { if (!_stopped && _inventoryTask == null) _inventoryTask = InventoryLoopAsync(); } }
    internal void StartWatcher() { lock (_sync) { if (!_stopped && _watcher == null) _watcher = WatchAsync(); } }

    private async Task InventoryLoopAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                DockerInventory next;
                try { next = await _services.DockerEngine.ReadInventoryAsync(timeout.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!_stop.IsCancellationRequested) { next = DockerInventory.Unavailable("Docker 完整采集超时。"); }
                catch (Exception e) when (e is not OperationCanceledException) { next = DockerInventory.Unavailable(e.Message); }
                Volatile.Write(ref _inventory, next);
                OnDockerChanged();
                await Task.Delay(next.Error == null ? 2000 : 10000, _stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    private async Task WatchAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(_interval), _stop.Token).ConfigureAwait(false);
                if (_automatic) await RefreshAsync(false).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    internal Task RefreshAsync(bool force)
    {
        TaskCompletionSource completion;
        lock (_sync)
        {
            if (_stopped) return Task.CompletedTask;
            if (_refresh is { IsCompleted: false }) { _forceRequested |= force && !_runningForced; return _refresh; }
            _runningForced = force;
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _refresh = completion.Task;
        }
        _ = RefreshLoopAsync(force, completion);
        return completion.Task;
    }

    private async Task RefreshLoopAsync(bool force, TaskCompletionSource completion)
    {
        Exception? failure = null;
        while (true)
        {
            try
            {
                await _ui.InvokeAsync(() => { if (!_stopped) ScanningChanged?.Invoke(true); });
                while (!_stopped)
                {
                    var result = await _services.Scans.ScanAsync(force ? 0 : _fingerprint, _stop.Token).ConfigureAwait(false);
                    bool publishForce = force;
                    await _ui.InvokeAsync(() => AcceptScan(result, publishForce), UiPriority.Background);
                    lock (_sync) { if (!_forceRequested || _stopped) break; _forceRequested = false; force = _runningForced = true; }
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch (Exception error)
            {
                try { await _ui.InvokeAsync(() => AcceptScanFailure(error)); }
                catch (Exception dispatchError) { failure = dispatchError; }
            }
            finally
            {
                try { await _ui.InvokeAsync(() => { if (!_stopped) ScanningChanged?.Invoke(false); }); }
                catch (Exception error) { failure ??= error; }
            }
            lock (_sync)
            {
                bool repeat = _forceRequested && !_stopped && failure == null;
                _forceRequested = false;
                if (repeat) { force = _runningForced = true; continue; }
                _runningForced = false;
                if (failure == null) completion.TrySetResult();
                else { completion.TrySetException(failure); _ = completion.Task.Exception; }
                return;
            }
        }
    }

    private void AcceptScanFailure(Exception error)
    {
        if (_stopped) return;
        IsSnapshotStale = NativeSnapshot != null;
        _enrichment.Invalidate();
        EnrichmentPending = false;
        ScanFailed?.Invoke(error);
    }

    internal void AcceptScan(ScanResult result, bool force)
    {
        if (_stopped) return;
        var previous = NativeSnapshot;
        if (result.Version > 0 && previous is { Version: > 0 } && result.Version < previous.Version) return;
        bool recovered = IsSnapshotStale;
        IsSnapshotStale = false;
        bool rowsChanged = force || result.HasChanged || previous == null
            || previous.Fingerprint != result.Fingerprint || previous.TotalCount != result.TotalCount;

        IReadOnlyList<PortConnection> frozenItems;
        if (rowsChanged)
        {
            int count = result.Items.Count;
            if (count == 0) frozenItems = [];
            else
            {
                var copy = new PortConnection[count];
                for (int i = 0; i < count; i++) copy[i] = PortSnapshots.Copy(result.Items[i]);
                frozenItems = Array.AsReadOnly(copy);
            }
        }
        else frozenItems = previous!.Items;

        NativeSnapshot = new ScanResult
        {
            Items = frozenItems, ElapsedMilliseconds = result.ElapsedMilliseconds, ListeningCount = result.ListeningCount,
            TcpCount = result.TcpCount, UdpCount = result.UdpCount, Fingerprint = result.Fingerprint, HasChanged = rowsChanged,
            Version = result.Version, CapturedAt = result.CapturedAt == default ? DateTimeOffset.Now : result.CapturedAt
        };
        _fingerprint = result.Fingerprint;
        ScanPublished?.Invoke(NativeSnapshot, force);
        if (rowsChanged || recovered) RequestEnrichment();
    }

    internal void RequestEnrichment()
    {
        if (_stopped || NativeSnapshot == null || IsSnapshotStale) return;
        var inventory = _enrichmentInventory = Inventory;
        if (NativeSnapshot.Items.Count == 0)
        { _enrichment.Invalidate(); EnrichmentPending = false; PublishEnrichment([]); return; }
        if (BackgroundEnrichment) { EnrichmentPending = true; _enrichment.Enqueue(NativeSnapshot.Items, inventory); }
        else PublishEnrichment(DockerInventoryCoordinator.Enrich(NativeSnapshot.Items, inventory));
    }

    private void OnEnriched(DockerEnrichmentResult result) => _ui.Post(() =>
    {
        if (_stopped || result.Version != _enrichment.Version) return;
        if (result.Error != null) { _enrichmentInventory = null; EnrichmentFailed?.Invoke(result.Error); }
        EnrichmentPending = false;
        PublishEnrichment(result.Items);
    }, UiPriority.Background);

    private void PublishEnrichment(IReadOnlyList<PortConnection> items)
    {
        Items = items is List<PortConnection> owned ? owned.AsReadOnly() : items;
        ItemsObservedAt = NativeSnapshot?.CapturedAt;
        _snapshots.PublishOwned(Items);
        Enriched?.Invoke(Items);
    }

    private void OnDockerChanged()
    {
        if (Interlocked.Exchange(ref _dockerPosted, 1) != 0) return;
        _ui.Post(() =>
        {
            Interlocked.Exchange(ref _dockerPosted, 0);
            if (_stopped) return;
            bool needsEnrichment = _enrichmentInventory?.Error is not { } error || Inventory.Error != error;
            DockerChanged?.Invoke(needsEnrichment);
            if (needsEnrichment) RequestEnrichment();
        });
    }

    private void OnMetadataChanged()
    {
        if (Interlocked.Exchange(ref _metadataPosted, 1) != 0) return;
        _ui.Post(() => { Interlocked.Exchange(ref _metadataPosted, 0); if (!_stopped) MetadataChanged?.Invoke(); });
    }

    internal Task PendingWork { get { lock (_sync) return Task.WhenAll(_refresh ?? Task.CompletedTask, _watcher ?? Task.CompletedTask, _inventoryTask ?? Task.CompletedTask); } }

    internal async Task StopAsync()
    {
        Dispose();
        try { await Task.WhenAll(PendingWork, _enrichment.StopAsync()).ConfigureAwait(false); }
        finally { _stop.Dispose(); }
    }

    public void Dispose()
    {
        lock (_sync) { if (_stopped) return; _stopped = true; }
        _stop.Cancel();
        if (_services.Metadata != null) _services.Metadata.Changed -= OnMetadataChanged;
        _enrichment.Completed -= OnEnriched;
        _enrichment.Dispose();
    }
}
