using PortKiller.Models;

namespace PortKiller.Features.Ports.Models;

/// <summary>仅保留当前网络快照中暂被过滤的显示行；单行直存免 List 碎片分配，连接消失即回收。</summary>
internal sealed class ConnectionRowCache
{
    private readonly Dictionary<PortConnection.ConnectionIdentity, object> _hidden = new();
    private readonly Dictionary<PortConnection.ConnectionIdentity, int> _live = new();
    private readonly List<PortConnection.ConnectionIdentity> _prune = new();
    private IReadOnlyList<PortConnection> _snapshot = [];
    private bool _liveValid;

    internal void UpdateSnapshot(IReadOnlyList<PortConnection> items)
    {
        _snapshot = items;
        _liveValid = false;
        if (_hidden.Count == 0) return;

        var live = GetLiveCounts();
        _prune.Clear();
        foreach (var pair in _hidden)
        {
            if (!live.TryGetValue(pair.Key, out int max)) _prune.Add(pair.Key);
            else if (pair.Value is List<PortConnectionItem> list && list.Count > max) list.RemoveRange(max, list.Count - max);
        }
        for (int i = 0; i < _prune.Count; i++) _hidden.Remove(_prune[i]);
        _prune.Clear();
    }

    private Dictionary<PortConnection.ConnectionIdentity, int> GetLiveCounts()
    {
        if (_liveValid) return _live;
        _live.Clear();
        _live.EnsureCapacity(_snapshot.Count);
        for (int i = 0; i < _snapshot.Count; i++)
        {
            var id = _snapshot[i].Identity;
            _live[id] = _live.TryGetValue(id, out int c) ? c + 1 : 1;
        }
        _liveValid = true;
        return _live;
    }

    internal PortConnectionItem? Take(PortConnection snapshot)
    {
        var key = snapshot.Identity;
        if (!_hidden.TryGetValue(key, out var entry)) return null;
        PortConnectionItem row;
        if (entry is PortConnectionItem single) { row = single; _hidden.Remove(key); }
        else
        {
            var list = (List<PortConnectionItem>)entry;
            row = list[^1];
            list.RemoveAt(list.Count - 1);
            if (list.Count == 0) _hidden.Remove(key);
        }
        row.ApplySnapshot(snapshot);
        return row;
    }

    internal void Store(PortConnectionItem row)
    {
        var key = row.Identity;
        if (!GetLiveCounts().TryGetValue(key, out int max)) return;
        row.IsChecked = row.IsFocused = false;
        if (!_hidden.TryGetValue(key, out var entry)) { _hidden[key] = row; return; }
        if (entry is PortConnectionItem existing) { if (max > 1) _hidden[key] = new List<PortConnectionItem>(2) { existing, row }; }
        else if ((List<PortConnectionItem>)entry is var list && list.Count < max) list.Add(row);
    }

    internal void Clear() { _hidden.Clear(); _live.Clear(); _liveValid = false; _snapshot = []; }
}
