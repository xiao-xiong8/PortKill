using System.Net;
using PortKiller.Models;

namespace PortKiller.Desktop.Application.Ports;

public sealed record PortFavorite(int Port, string Protocol, string Address, string Note)
{
    public override string ToString() => $"{Protocol} {Port} · {(Address.Length == 0 ? "所有地址" : Address)}" + (Note.Length == 0 ? "" : $" · {Note}");

    internal static PortFavorite? Create(int port, string? protocol, string? address, string? note)
    {
        protocol = protocol?.Trim().ToUpperInvariant();
        if (port is < 1 or > 65535 || protocol is not ("TCP" or "UDP")) return null;
        address = address?.Trim() ?? "";
        if (IPAddress.TryParse(address, out var ip)) address = ip.ToString();
        else if (IPNetwork.TryParse(address, out var network)) address = network.ToString();
        else if (address.Length != 0) return null;
        note = note?.Trim() ?? "";
        return new(port, protocol, address, note[..Math.Min(120, note.Length)]);
    }
}

internal sealed record PortWatchChange(PortFavorite Favorite, DateTimeOffset PreviousAt, DateTimeOffset ObservedAt, string Previous, string Current)
{
    public override string ToString() => $"{PreviousAt:HH:mm:ss}–{ObservedAt:HH:mm:ss} · {Favorite} · Windows 网络表\n{Previous} → {Current}";
}

internal sealed class PortWatch
{
    internal const int FavoriteLimit = 128, HistoryLimit = 200;
    private readonly record struct OwnerObservation(int Count, int Hash, string Display);

    private readonly Queue<PortWatchChange> _history = new();
    private Dictionary<PortFavorite, OwnerObservation> _previous = new();
    private PortFavorite[] _favorites = [];
    private ILookup<(int, string), (PortFavorite Favorite, IPAddress? Address, IPNetwork? Range)>? _index;
    private DateTimeOffset _lastObserved;
    private bool _hasObservation;

    internal IReadOnlyList<PortFavorite> Favorites => _favorites;
    internal IEnumerable<PortWatchChange> History => _history.Reverse();
    internal void MarkGap() => _hasObservation = false;
    internal void Clear() => _history.Clear();

    internal void SetFavorites(IEnumerable<PortFavorite> favorites)
    {
        var next = favorites.ToArray();
        var keep = next.ToHashSet();
        _previous = _previous.Where(e => keep.Contains(e.Key)).ToDictionary();
        _favorites = next;
        _index = next.Length == 0 ? null : next.ToLookup(f => (f.Port, f.Protocol), f =>
        {
            IPAddress.TryParse(f.Address, out var exact);
            IPNetwork? range = IPNetwork.TryParse(f.Address, out var net) ? net : null;
            return (f, exact, range);
        });
    }

    internal Func<PortConnection, bool> CreateFilter()
    {
        var index = _index;
        return row => index != null && index[(row.LocalPort, row.Protocol)].Any(r => MatchesAddress(r.Address, r.Range, row.LocalAddress));
    }

    internal int Observe(ScanResult snapshot, bool force = false)
    {
        if (_index == null) return 0;
        if (_hasObservation && !snapshot.HasChanged && !force) { _lastObserved = snapshot.CapturedAt; return 0; }

        var groups = new Dictionary<PortFavorite, SortedSet<string>>();
        foreach (var row in snapshot.Items)
        {
            if (row.IsTimeWait || (row.Protocol == "TCP" && !row.IsListening)) continue;
            foreach (var rule in _index[(row.LocalPort, row.Protocol)])
            {
                if (!MatchesAddress(rule.Address, rule.Range, row.LocalAddress)) continue;
                if (!groups.TryGetValue(rule.Favorite, out var owners)) groups.Add(rule.Favorite, owners = new(StringComparer.Ordinal));
                owners.Add($"{row.LocalAddress} · {row.ProcessName} · PID {row.Pid}"
                    + (row.ProcessIdentity.IsVerified ? $" · {DateTime.FromFileTimeUtc(row.ProcessCreationTime):O}" : " · 实例未核验"));
            }
        }

        int changes = 0;
        foreach (var fav in _favorites)
        {
            var current = groups.TryGetValue(fav, out var owners) ? DescribeOwners(owners) : new OwnerObservation(0, 0, "未观察到监听");
            if (_previous.TryGetValue(fav, out var prev) && prev != current)
            {
                if (_history.Count == HistoryLimit) _history.Dequeue();
                _history.Enqueue(new(fav, _lastObserved, snapshot.CapturedAt, prev.Display, current.Display));
                changes++;
            }
            _previous[fav] = current;
        }
        _hasObservation = true;
        _lastObserved = snapshot.CapturedAt;
        return changes;
    }

    private static OwnerObservation DescribeOwners(SortedSet<string> owners)
    {
        HashCode fp = new();
        foreach (var owner in owners) fp.Add(owner, StringComparer.Ordinal);
        string visible = string.Join(" / ", owners.Take(8)) + (owners.Count > 8 ? $" / 另有 {owners.Count - 8} 项" : "");
        return new(owners.Count, fp.ToHashCode(), visible);
    }

    private static bool MatchesAddress(IPAddress? exact, IPNetwork? range, string address)
        => (exact == null && range == null) || (IPAddress.TryParse(address, out var cur) && (exact?.Equals(cur) == true || range?.Contains(cur) == true));
}
