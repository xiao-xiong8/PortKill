using PortKiller.Models;

namespace PortKiller.Services;

/// <summary>统一串行采集：刷新、释放复检共用入口，取消时不发布过期快照。</summary>
public sealed class ScanCoordinator
{
    /// <summary>原生扫描器；只在后台线程调用。</summary>
    private readonly PortKiller.Modules.Ports.Abstractions.IPortScanner _scanner;
    /// <summary>同一时刻只允许一份原生扫描在执行。</summary>
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Func<IReadOnlyList<PortConnection>>? _readTcp4;
    private long _completedScans;
    private double _lastScanMilliseconds;
    internal long CompletedScans => Interlocked.Read(ref _completedScans);
    internal double LastScanMilliseconds => Volatile.Read(ref _lastScanMilliseconds);

    /// <summary>保存扫描依赖，不在构造期间访问系统。</summary>
    public ScanCoordinator(PortKiller.Modules.Ports.Abstractions.IPortScanner scanner) : this(scanner, null) { }

    internal ScanCoordinator(PortKiller.Modules.Ports.Abstractions.IPortScanner scanner,
        Func<IReadOnlyList<PortConnection>>? readTcp4)
    {
        _scanner = scanner;
        _readTcp4 = readTcp4;
    }

    internal async Task DrainAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        _gate.Release();
    }

    /// <summary>等待前一份扫描完成，再读取完整网络表。</summary>
    public Task<ScanResult> ScanAsync(ulong fingerprint, CancellationToken cancellationToken)
        => ReadAsync(() =>
        {
            var result = _scanner.ScanAllPorts(fingerprint);
            cancellationToken.ThrowIfCancellationRequested();
            Volatile.Write(ref _lastScanMilliseconds, result.ElapsedMilliseconds);
            result.Version = Interlocked.Increment(ref _completedScans);
            result.CapturedAt = DateTimeOffset.Now;
            return result;
        }, cancellationToken);

    internal Task<IReadOnlyList<PortConnection>> ScanTcp4Async(CancellationToken token)
        => ReadAsync(_readTcp4 ?? ReadTcpFromFullScan, token);

    private IReadOnlyList<PortConnection> ReadTcpFromFullScan() => _scanner.ScanAllPorts().Items;

    private async Task<T> ReadAsync<T>(Func<T> read, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        var scan = CompleteReadAsync(read, token);
        try { return await scan.WaitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _ = ObserveCanceledScanAsync(scan);
            throw;
        }
    }

    private static async Task ObserveCanceledScanAsync(Task scan)
        => await scan.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    // 调用方可以停止等待，扫描执行完毕后才释放串行闸口。
    private async Task<T> CompleteReadAsync<T>(Func<T> read, CancellationToken token)
    {
        try { return await Task.Run(read, token).ConfigureAwait(false); }
        finally
        {
            _gate.Release();
        }
    }
}
