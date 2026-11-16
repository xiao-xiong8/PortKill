using System;
using PortKiller.Services;

namespace PortKiller.Desktop.Application.Settings;

/// <summary>
/// 唯一完整配置的所有者。调用方只提交所属字段的变化，读取的是独立副本。
/// 合并与写盘串行执行，不向存储层或页面暴露内部可写对象。
/// </summary>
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
        _store = store;
        _autoStart = autoStart;
    }

    internal bool IsLoaded { get { lock (_sync) return _current != null; } }
    internal bool IsAutoStartEnabled => _autoStart.Enabled;
    internal AppSettings Snapshot { get { lock (_sync) return Current.Copy(); } }

    /// <summary>只在显式初始化中读取，重复调用不覆盖当前编辑、不回写默认值。</summary>
    internal AppSettings Load()
    {
        lock (_sync)
        {
            if (_current == null)
            {
                var loaded = _store.Load().Copy();
                _autoStart.Load(loaded.IsAutoStart);
                _current = loaded;
            }
            return _current.Copy();
        }
    }

    /// <summary>记录拖动/延迟应用中的值，不写盘；其他保存入口可以一并持久化最新编辑。</summary>
    internal void Stage(Action<AppSettings> change)
    {
        lock (_sync)
        {
            var next = Current.Copy();
            change(next);
            _current = next.Copy();
        }
    }

    /// <summary>
    /// 普通编辑写盘失败仍保留本次会话值，后续保存重试；明确回滚的偏好失败则保留旧状态。
    /// 回调只能合并字段，不执行 UI 通知、系统动作或递归保存。
    /// </summary>
    internal bool Update(Action<AppSettings> change, bool rollbackOnFailure = false)
    {
        lock (_sync)
        {
            var next = Current.Copy();
            change(next);
            return SaveCore(next, rollbackOnFailure);
        }
    }

    /// <summary>保存协调器的最新配置，不从某个页面重建全量对象。</summary>
    internal bool Save()
    {
        lock (_sync) return SaveCore(Current, rollbackOnFailure: false);
    }

    internal bool ChangeAutoStart(bool requested)
    {
        lock (_sync)
        {
            // 保留 Requested 与真实 Enabled 的区别；系统写入失败不改变用户意愿，
            // 配置失败按原策略恢复先前启动项，并回滚本次配置字段。
            _ = Current;
            return _autoStart.Change(requested, () =>
            {
                var next = Current.Copy();
                next.IsAutoStart = _autoStart.Requested;
                return SaveCore(next, rollbackOnFailure: true);
            });
        }
    }

    private AppSettings Current => _current
        ?? throw new InvalidOperationException("配置尚未加载，不能用页面默认值覆盖用户设置。");

    private bool SaveCore(AppSettings next, bool rollbackOnFailure)
    {
        // SettingsService 保存时会清洗非有限值；保存其清洗后的副本，维持内存与落盘一致。
        var written = next.Copy();
        bool saved = _store.Save(written);
        if (saved || !rollbackOnFailure) _current = written.Copy();
        return saved;
    }
}
