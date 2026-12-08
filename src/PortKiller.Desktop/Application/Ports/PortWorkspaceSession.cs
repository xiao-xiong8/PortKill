using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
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
    internal DockerInventory Inventory => Volatile.Read(ref _inventory);
    private bool _forceRequested;
    private volatile bool _stopped;
    private ulong _fingerprint;
    private int _dockerPosted, _metadataPosted;
    private volatile bool _automatic = true;
    private volatile int _interval = 2;
    internal PortWorkspaceSession(PortToolServices services, IDesktopUi ui,
        PortWorkspaceSnapshotSource snapshots, CancellationToken lifetime)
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
    internal ScanResult? NativeSnapshot { get; private set; }
    internal IReadOnlyList<PortConnection> Items { get; private set; } = Array.Empty<PortConnection>();
    internal bool BackgroundEnrichment { get; set; }
    internal bool EnrichmentPending { get; private set; }

    internal void StartInventory()
    {
        lock (_sync) { if (_stopped || _inventoryTask != null) return; _inventoryTask = InventoryLoopAsync(); }
    }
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
                catch (Exception error) when (error is not OperationCanceledException) { next = DockerInventory.Unavailable(error.Message); }
                Volatile.Write(ref _inventory, next); OnDockerChanged();
                await Task.Delay(next.Error == null ? 2000 : 10000, _stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }
    internal void Configure(bool automatic, string interval)
    { _automatic = automatic; _interval = interval == "3 秒" ? 3 : interval == "2 秒" ? 2 : 1; }

    internal void StartWatcher()
    {
        lock (_sync) { if (_stopped || _watcher != null) return; _watcher = WatchAsync(); }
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
            if (_refresh is { IsCompleted: false }) { _forceRequested |= force; return _refresh; }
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
                    lock (_sync)
                    {
                        if (!_forceRequested || _stopped) break;
                        _forceRequested = false; force = true;
                    }
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch (Exception error)
            {
                try { await _ui.InvokeAsync(() => { if (!_stopped) ScanFailed?.Invoke(error); }); }
                catch (Exception dispatchError) { failure = dispatchError; }
            }
            finally
            {
                try { await _ui.InvokeAsync(() => { if (!_stopped) ScanningChanged?.Invoke(false); }); }
                catch (Exception error) { failure ??= error; }
            }
            // Complete only after the runner's last UI continuation; force requests share this boundary.
            lock (_sync)
            {
                bool repeat = _forceRequested && !_stopped && failure == null;
                _forceRequested = false;
                if (repeat) { force = true; continue; }
                if (failure == null) completion.TrySetResult();
                else { completion.TrySetException(failure); _ = completion.Task.Exception; }
                return;
            }
        }
    }
    internal void AcceptScan(ScanResult result, bool force)
    {
        if (_stopped) return;
        var previous = NativeSnapshot;
        bool rowsChanged = force || result.HasChanged || previous == null ||
            previous.Fingerprint != result.Fingerprint || previous.TotalCount != result.TotalCount;
        NativeSnapshot = new ScanResult
        {
            Items = rowsChanged ? Array.AsReadOnly(result.Items.Select(PortSnapshots.Copy).ToArray()) : previous!.Items,
            ElapsedMilliseconds = result.ElapsedMilliseconds, ListeningCount = result.ListeningCount,
            TcpCount = result.TcpCount, UdpCount = result.UdpCount,
            Fingerprint = result.Fingerprint, HasChanged = rowsChanged
        };
        _fingerprint = result.Fingerprint;
        ScanPublished?.Invoke(NativeSnapshot, force);
        if (rowsChanged) RequestEnrichment();
    }
    internal void RequestEnrichment()
    {
        if (_stopped || NativeSnapshot == null) return;
        var inventory = Inventory;
        _enrichmentInventory = inventory;
        if (NativeSnapshot.Items.Count == 0)
        {
            _enrichment.Invalidate();
            EnrichmentPending = false;
            PublishEnrichment(Array.Empty<PortConnection>());
            return;
        }
        if (BackgroundEnrichment)
        { EnrichmentPending = true; _enrichment.Enqueue(NativeSnapshot.Items, inventory); }
        else PublishEnrichment(DockerInventoryCoordinator.Enrich(NativeSnapshot.Items, inventory));
    }
    private void OnEnriched(DockerEnrichmentResult result) => _ui.Post(() =>
    {
        if (_stopped || result.Version != _enrichment.Version) return;
        if (result.Error != null)
        {
            _enrichmentInventory = null;
            EnrichmentFailed?.Invoke(result.Error);
        }
        EnrichmentPending = false; PublishEnrichment(result.Items);
    }, UiPriority.Background);
    private void PublishEnrichment(IReadOnlyList<PortConnection> items)
    {
        Items = items is List<PortConnection> owned ? owned.AsReadOnly() : items;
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
            // 重复的离线结果不会改变任何关联。继续轮询，错误变化或恢复时立即重新关联。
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
    internal async Task StopAsync()
    {
        Dispose();
        try { await Task.WhenAll(PendingWork, _enrichment.StopAsync()).ConfigureAwait(false); }
        finally { _stop.Dispose(); }
    }
    internal Task PendingWork
    { get { lock (_sync) return Task.WhenAll(_refresh ?? Task.CompletedTask, _watcher ?? Task.CompletedTask, _inventoryTask ?? Task.CompletedTask); } }
    public void Dispose()
    {
        lock (_sync) { if (_stopped) return; _stopped = true; }
        _stop.Cancel();
        if (_services.Metadata != null) _services.Metadata.Changed -= OnMetadataChanged;
        _enrichment.Completed -= OnEnriched; _enrichment.Dispose();
    }
}
