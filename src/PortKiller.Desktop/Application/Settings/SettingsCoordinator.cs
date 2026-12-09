using PortKiller.Services;

namespace PortKiller.Desktop.Application.Settings;

/// <summary>唯一完整配置协调器：串行合并与写盘，向外部只暴露独立副本。</summary>
internal sealed class SettingsCoordinator
{
    private readonly object _sync = new();
    private readonly IDesktopSettingsStore _store;
    private readonly AutoStartPreference _autoStart;
    private AppSettings? _current;

    internal SettingsCoordinator(IDesktopSettingsStore store, AutoStartPreference autoStart)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(autoStart);
        _store = store; _autoStart = autoStart;
    }

    internal bool IsLoaded { get { lock (_sync) return _current != null; } }
    internal bool IsAutoStartEnabled => _autoStart.Enabled;
    internal AppSettings Snapshot { get { lock (_sync) return Current.Copy(); } }
    private AppSettings Current => _current ?? throw new InvalidOperationException("配置尚未加载，不能用页面默认值覆盖用户设置。");

    internal AppSettings Load()
    {
        lock (_sync)
        {
            if (_current == null) { var loaded = _store.Load().Copy(); _autoStart.Load(loaded.IsAutoStart); _current = loaded; }
            return _current.Copy();
        }
    }

    internal void Stage(Action<AppSettings> change)
    { lock (_sync) { var next = Current.Copy(); change(next); _current = next.Copy(); } }

    internal bool Update(Action<AppSettings> change, bool rollbackOnFailure = false)
    { lock (_sync) { var next = Current.Copy(); change(next); return SaveCore(next, rollbackOnFailure); } }

    internal bool Save() { lock (_sync) return SaveCore(Current, rollbackOnFailure: false); }

    internal bool ChangeAutoStart(bool requested)
    {
        lock (_sync)
        {
            _ = Current;
            return _autoStart.Change(requested, () => { var next = Current.Copy(); next.IsAutoStart = _autoStart.Requested; return SaveCore(next, rollbackOnFailure: true); });
        }
    }

    private bool SaveCore(AppSettings next, bool rollbackOnFailure)
    {
        var written = next.Copy();
        bool saved = _store.Save(written);
        if (saved || !rollbackOnFailure) _current = written.Copy();
        return saved;
    }
}
