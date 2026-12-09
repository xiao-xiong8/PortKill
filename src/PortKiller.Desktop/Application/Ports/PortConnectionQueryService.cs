using System.Net;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using PortKiller.Docker;
using PortKiller.Models;

namespace PortKiller.Desktop.Application.Ports;

internal sealed record PortQuery(IReadOnlyList<PortConnection> Items,
    IReadOnlyDictionary<ProcessIdentity, ProcessMetadata> Metadata,
    string Search, string Category, string State, int SortColumn, bool Ascending,
    bool RespectInteractionHold = false, bool RefreshInspector = false, DockerEndpointFilter? EndpointFilter = null,
    Func<PortConnection, bool>? FavoriteFilter = null, DateTimeOffset? ObservedAt = null, bool IndexSnapshot = false);

internal sealed record PortQueryResult(long Version, PortQuery Query, List<PortConnection> Items);

internal sealed class DockerEndpointFilter
{
    private readonly int _port;
    private readonly IPAddress? _address;
    private readonly string? _addressCanonical;
    private readonly bool _valid;
    private readonly string _protocol, _family, _owner;

    internal DockerEndpointFilter(string port, string address, string protocol, string family, string owner)
    {
        _protocol = protocol; _family = family; _owner = owner;
        _valid = (port.Length == 0 || (int.TryParse(port, out _port) && _port is >= 1 and <= 65535))
            && (address.Length == 0 || IPAddress.TryParse(address, out _address));
        _addressCanonical = _address?.ToString();
    }

    internal int ExactPort => _port;
    internal bool IsValid => _valid;

    public bool Matches(PortConnection row)
    {
        if (!_valid || (_port != 0 && row.LocalPort != _port)) return false;
        if (_protocol != "全部协议" && _protocol != row.Protocol) return false;
        if (_family != "全部地址族" && _family != row.IpVersion) return false;
        if (_address != null && !string.Equals(row.LocalAddress, _addressCanonical, StringComparison.Ordinal)
            && (!IPAddress.TryParse(row.LocalAddress, out var cur) || !_address.Equals(cur))) return false;
        return _owner switch
        {
            "Docker 容器" => row.DockerOwnership?.Kind == OwnershipKind.Docker,
            "Windows 进程" => !row.IsDockerPublication && !row.RequiresDockerResolution,
            "待确认" => row.RequiresDockerResolution && row.DockerOwnership?.Kind != OwnershipKind.Docker,
            _ => true
        };
    }
}

/// <summary>单后台消费者筛选与排序服务，只保留最新请求。</summary>
internal sealed class PortConnectionQueryService : IDisposable
{
    private static readonly ConditionalWeakTable<IReadOnlyList<PortConnection>, LocalPortSelection> PortSelections = new();

    private sealed class LocalPortSelection
    {
        private sealed record Selection(int Port, IReadOnlyList<PortConnection> Rows);
        private volatile Selection? _current;
        internal IReadOnlyList<PortConnection> Read(IReadOnlyList<PortConnection> snapshot, int port, CancellationToken token)
        {
            if (_current is { } selected && selected.Port == port) return selected.Rows;
            var rows = new List<PortConnection>();
            foreach (var row in snapshot) { token.ThrowIfCancellationRequested(); if (row.LocalPort == port) rows.Add(row); }
            _current = new(port, rows);
            return rows;
        }
    }

    private readonly Channel<(long Version, PortQuery Query)> _requests = Channel.CreateBounded<(long, PortQuery)>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly CancellationTokenSource _stop = new();
    private CancellationTokenSource? _running;
    private readonly object _sync = new();
    private long _version;
    private bool _started, _disposed;
    private Task _worker = Task.CompletedTask;

    internal Task Completion { get { lock (_sync) return _worker; } }
    public long Version => Interlocked.Read(ref _version);
    public event Action<PortQueryResult>? Completed;

    internal async Task StopAsync() { Dispose(); await Completion.ConfigureAwait(false); _stop.Dispose(); }

    public void Enqueue(PortQuery query)
    {
        lock (_sync)
        {
            if (_disposed) return;
            long version = Interlocked.Increment(ref _version);
            _running?.Cancel();
            _requests.Writer.TryWrite((version, query));
            if (!_started) { _started = true; _worker = Task.Run(RunAsync); }
        }
    }

    public void Invalidate() { lock (_sync) { Interlocked.Increment(ref _version); _running?.Cancel(); } }

    private async Task RunAsync()
    {
        try
        {
            await foreach (var request in _requests.Reader.ReadAllAsync(_stop.Token).ConfigureAwait(false))
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                lock (_sync) { if (_disposed) return; if (request.Version != Version) continue; _running = cts; }
                try
                {
                    var rows = Evaluate(request.Query, cts.Token);
                    if (request.Version == Version && !cts.IsCancellationRequested)
                        Completed?.Invoke(new(request.Version, request.Query, rows));
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
                finally { lock (_sync) if (ReferenceEquals(_running, cts)) _running = null; }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    internal static List<PortConnection> Evaluate(PortQuery request, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (request.EndpointFilter is { IsValid: false }) return [];
        IEnumerable<PortConnection> candidates = request.Items;
        if (request.IndexSnapshot && request.Items.Count >= 512 && request.EndpointFilter is { ExactPort: > 0 } endpoint)
            candidates = PortSelections.GetValue(request.Items, static _ => new()).Read(request.Items, endpoint.ExactPort, token);

        string keyword = request.Search.Trim();
        int min = 0, max = 0;
        bool range = keyword.Length > 0 && keyword.Contains('-') && TryRange(keyword, out min, out max);
        (string Word, bool IsNumber, int Value)[] tokens = keyword.Length == 0 || range ? [] :
            keyword.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(w => (w, int.TryParse(w.AsSpan(w.StartsWith(':') ? 1 : 0), out int n), n)).ToArray();

        int cap = candidates is IReadOnlyCollection<PortConnection> col ? col.Count : request.Items.Count;
        var result = new List<PortConnection>(cap);
        bool filterCat = request.Category != "全部分类";
        int stateMode = request.State switch { "LISTENING" => 1, "ESTABLISHED" => 2, "TIME_WAIT" => 3, _ => 0 };
        var sortKeys = request.SortColumn is 5 or 7 ? new Dictionary<PortConnection, string>(cap, ReferenceEqualityComparer.Instance) : null;

        foreach (var item in candidates)
        {
            token.ThrowIfCancellationRequested();
            if (request.EndpointFilter != null && !request.EndpointFilter.Matches(item)) continue;
            if (request.FavoriteFilter != null && !request.FavoriteFilter(item)) continue;
            if (filterCat && item.ServiceCategory != request.Category) continue;
            if (stateMode != 0 && stateMode switch { 1 => !item.IsListening, 2 => !item.IsEstablished, _ => !item.IsTimeWait }) continue;
            if (range) { if (item.LocalPort < min || item.LocalPort > max) continue; }
            else if (tokens.Length != 0)
            {
                var md = GetMetadata(item, request.Metadata);
                var c = item.DockerOwnership?.Container;
                bool ok = true;
                foreach (var (word, isNum, num) in tokens)
                {
                    bool named = Contains(item.ProcessName, word) || Contains(md?.ApplicationName, word)
                        || Contains(md?.FileDescription, word) || Contains(md?.ProductName, word)
                        || Contains(c?.Name, word) || Contains(c?.Image, word) || Contains(c?.Identity.Id, word)
                        || Contains(c?.ComposeProject, word) || Contains(c?.ComposeService, word);
                    if (isNum ? !named && item.LocalPort != num && item.RemotePort != num && item.Pid != num
                        : !named && !Contains(item.ServiceCategory, word) && !Contains(item.State, word)
                            && !Contains(item.LocalAddress, word) && !Contains(item.Protocol, word))
                    { ok = false; break; }
                }
                if (!ok) continue;
            }
            result.Add(item);
            if (sortKeys != null)
                sortKeys[item] = request.SortColumn == 5 ? item.LocalEndpoint
                    : item.DockerOwnership?.Container?.Name ?? GetMetadata(item, request.Metadata)?.ApplicationName ?? "";
        }
        if (result.Count <= 1) return result;

        var cultureCmp = StringComparer.CurrentCulture;
        var asciiCmp = StringComparer.OrdinalIgnoreCase;
        int colIdx = request.SortColumn, dir = request.Ascending ? 1 : -1;
        result.Sort((a, b) =>
        {
            int v;
            if (colIdx == 7)
            {
                string an = sortKeys![a], bn = sortKeys[b];
                if ((v = (an.Length == 0).CompareTo(bn.Length == 0)) != 0) return v;
                v = dir * cultureCmp.Compare(an, bn);
            }
            else v = dir * (colIdx switch
            {
                1 => asciiCmp.Compare(a.State, b.State),
                2 => cultureCmp.Compare(a.ServiceCategory, b.ServiceCategory),
                3 => asciiCmp.Compare(a.ProcessName, b.ProcessName),
                4 => a.Pid.CompareTo(b.Pid),
                5 => asciiCmp.Compare(sortKeys![a], sortKeys[b]),
                _ => a.LocalPort.CompareTo(b.LocalPort)
            });
            if (v != 0) return v;
            if (colIdx == 7 && (v = asciiCmp.Compare(a.ProcessName, b.ProcessName)) != 0) return v;
            if ((v = a.Pid.CompareTo(b.Pid)) != 0) return v;
            if ((v = a.LocalPort.CompareTo(b.LocalPort)) != 0) return v;
            if ((v = a.RemotePort.CompareTo(b.RemotePort)) != 0) return v;
            if ((v = string.CompareOrdinal(a.Protocol, b.Protocol)) != 0) return v;
            if ((v = string.CompareOrdinal(a.IpVersion, b.IpVersion)) != 0) return v;
            if ((v = string.CompareOrdinal(a.LocalAddress, b.LocalAddress)) != 0) return v;
            if ((v = string.CompareOrdinal(a.RemoteAddress, b.RemoteAddress)) != 0) return v;
            if ((v = string.CompareOrdinal(a.ProcessName, b.ProcessName)) != 0) return v;
            return a.ProcessCreationTime.CompareTo(b.ProcessCreationTime);
        });
        token.ThrowIfCancellationRequested();
        return result;
    }

    internal static ProcessMetadata? GetMetadata(PortConnection item, IReadOnlyDictionary<ProcessIdentity, ProcessMetadata> metadata)
        => !item.IsTimeWait && item.ProcessIdentity.IsVerified && metadata.TryGetValue(item.ProcessIdentity, out var v) ? v : null;

    private static bool Contains(string? text, string word) => text?.Contains(word, StringComparison.OrdinalIgnoreCase) == true;

    private static bool TryRange(string text, out int min, out int max)
    {
        min = max = 0;
        var parts = text.Split('-', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 2 || !int.TryParse(parts[0], out min) || !int.TryParse(parts[1], out max)) return false;
        if (min > max) (min, max) = (max, min);
        return true;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true; Invalidate(); _stop.Cancel(); _requests.Writer.TryComplete(); Completed = null;
        }
    }
}
