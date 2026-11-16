using System.Text.Json;
using PortKiller.Desktop.Application.Settings;
using PortKiller.Services;

namespace PortKiller.Regression;

internal static class SettingsCoordinatorChecks
{
    internal static void LoadingAndPartialUpdates()
    {
        var seed = new AppSettings
        {
            Theme = "浅色模式", AlwaysRunAsAdmin = true, IsAutoStart = false,
            GlobalFontSize = 13, MonoFontSize = 11, ScaleHeadings = false,
            UiFontFamily = "custom-ui", MonoFontFamily = "custom-mono", ReduceMotion = true,
            IsAutoRefresh = false, SelectedInterval = "3 秒", SettingsTab = "fonts",
            ColWidths = "120,132,132,230,78,180,132,154", ColOrder = "7,0,1,2,3,4,5,6",
            ColVisible = "True,True,False,True,True,True,True,True", IsHudVisible = true, HudX = 120, HudY = 240
        };
        var store = new MemoryStore(seed);
        var settings = Create(store);
        Program.Assert(!settings.IsLoaded && store.Loads == 0 && store.Saves == 0, "构造期间读取或保存了配置。");
        bool rejected = false;
        try { settings.Update(s => s.Theme = "深色模式"); }
        catch (InvalidOperationException) { rejected = true; }
        Program.Assert(rejected && store.Saves == 0, "未加载时用默认值覆盖了配置。");

        var loaded = settings.Load();
        var expectedStored = loaded.Copy();
        Program.Assert(Json(loaded) == Json(seed) && store.Loads == 1 && store.Saves == 0,
            "加载丢失配置字段或恢复期间发生回写。");
        loaded.Theme = "修改读取副本";
        seed.HudX = -999;
        Program.Assert(settings.Load().Theme == "浅色模式" && settings.Snapshot.HudX == 120 && store.Loads == 1,
            "页面/存储的外部引用改变了协调器，或重复加载覆盖当前状态。");

        // 两个页面各持有旧读取副本，只提交自己的字段；不能把另一页面的新值覆盖回去。
        var pageA = settings.Snapshot;
        var pageB = settings.Snapshot;
        pageA.Theme = "深色模式";
        pageB.ColWidths = "140,132,132,230,78,180,132,154";
        Program.Assert(settings.Update(s => s.Theme = pageA.Theme)
            && settings.Update(s => s.ColWidths = pageB.ColWidths), "局部配置保存失败。");
        expectedStored.Theme = pageA.Theme;
        expectedStored.ColWidths = pageB.ColWidths;
        Program.Assert(Json(store.Persisted) == Json(expectedStored), "局部写入未完整保留原 JSON 字段。");
        var expected = settings.Load();
        Program.Assert(expected.Theme == "深色模式" && expected.ColWidths == pageB.ColWidths
            && expected.GlobalFontSize == 13 && expected.UiFontFamily == "custom-ui" && expected.AlwaysRunAsAdmin
            && !expected.IsAutoStart && expected.IsHudVisible && expected.HudY == 240,
            "局部修改覆盖其他页面或未修改的兼容字段。");
        var snapshot = settings.Snapshot;
        snapshot.SettingsTab = "outside";
        store.LastInput!.Theme = "存储保留的引用";
        Program.Assert(settings.Snapshot.SettingsTab == "fonts" && settings.Snapshot.Theme == "深色模式",
            "读取副本或存储传入对象泄漏了配置所有权。");
    }

    internal static void StagingFailureAndSerialization()
    {
        var store = new MemoryStore(new AppSettings { HudX = 0 });
        var settings = Create(store);
        settings.Load();
        settings.Stage(s => { s.GlobalFontSize = 14; s.ColWidths = "140,132,132,220,78,180,132,144"; });
        Program.Assert(store.Saves == 0 && settings.Snapshot.GlobalFontSize == 14,
            "拖动/排版暂存丢失最新值或提前写盘。");

        store.SaveSucceeds = false;
        Program.Assert(!settings.Update(s => s.Theme = "深色模式") && settings.Snapshot.Theme == "深色模式",
            "普通设置写入失败后丢失本次会话编辑。");
        Program.Assert(!settings.Update(s => s.AutoCheckForUpdates = false, rollbackOnFailure: true)
            && settings.Snapshot.AutoCheckForUpdates && settings.Snapshot.GlobalFontSize == 14,
            "失败的更新偏好未回滚，或回滚覆盖了其他暂存字段。");

        store.SaveSucceeds = true;
        Program.Assert(settings.Update(s => s.HudY = 360) && store.Persisted.Theme == "深色模式"
            && store.Persisted.GlobalFontSize == 14 && store.Persisted.ColWidths.StartsWith("140,")
            && store.Persisted.AutoCheckForUpdates && store.Persisted.HudY == 360,
            "后续局部保存没有重试会话值，或覆盖了拖动/排版暂存。");

        Parallel.For(0, 64, _ => Program.Assert(settings.Update(s => s.HudX = (s.HudX ?? 0) + 1), "并发局部保存失败。"));
        Program.Assert(settings.Snapshot.HudX == 64 && store.Persisted.HudX == 64 && store.MaximumActive == 1
            && store.Persisted.Theme == "深色模式" && store.Persisted.GlobalFontSize == 14,
            "并发局部更新丢失字段或存储出现交错写入。");
        settings.Stage(s => s.SettingsTab = "engine");
        Program.Assert(settings.Save() && store.Persisted.SettingsTab == "engine", "最终保存没有使用协调器的最新状态。");
    }

    internal static void AutoStartRollback()
    {
        bool enabled = true, denySystemWrite = false;
        var store = new MemoryStore(new AppSettings());
        var settings = new SettingsCoordinator(store, new AutoStartPreference(() => enabled, value =>
        {
            if (denySystemWrite) return false;
            enabled = value;
            return true;
        }));
        settings.Load();
        settings.Stage(s => s.MonoFontSize = 13);
        denySystemWrite = true;
        Program.Assert(!settings.ChangeAutoStart(false) && enabled && settings.Snapshot.IsAutoStart && store.Saves == 0,
            "系统拒绝自启动修改时仍保存了虚假的偏好。");

        denySystemWrite = false;
        store.SaveSucceeds = false;
        Program.Assert(!settings.ChangeAutoStart(false) && enabled && settings.Snapshot.IsAutoStart
            && settings.Snapshot.MonoFontSize == 13, "保存失败未恢复自启动状态，或回滚了其他页面值。");
        // 系统启动项缺失时不能把用户希望开启的偏好改写为关闭。
        enabled = false;
        Program.Assert(!settings.ChangeAutoStart(true) && !enabled && settings.Snapshot.IsAutoStart,
            "保存失败后没有恢复先前系统状态，或丢失了用户意愿。");
        store.SaveSucceeds = true;
        Program.Assert(settings.Update(s => s.Theme = "浅色模式") && store.Persisted.IsAutoStart && !enabled,
            "其他设置把暂时失效的启动项写成永久关闭。");
        Program.Assert(settings.ChangeAutoStart(false) && !enabled && !store.Persisted.IsAutoStart
            && store.Persisted.MonoFontSize == 13, "关闭自启动未同时保存偏好和其他待保存字段。");
        Program.Assert(settings.ChangeAutoStart(true) && enabled && store.Persisted.IsAutoStart,
            "关闭后无法重新开启自启动。");
    }

    private static SettingsCoordinator Create(MemoryStore store)
        => new(store, new AutoStartPreference(() => true, _ => true));

    private static string Json(AppSettings settings) => JsonSerializer.Serialize(settings, SettingsJsonContext.Default.AppSettings);

    private sealed class MemoryStore(AppSettings source) : IDesktopSettingsStore
    {
        private AppSettings? _persisted;
        private int _active, _maximumActive;
        internal int Loads, Saves;
        internal bool SaveSucceeds = true;
        internal AppSettings? LastInput;
        internal int MaximumActive => Volatile.Read(ref _maximumActive);
        internal AppSettings Persisted => Volatile.Read(ref _persisted)!.Copy();
        public AppSettings Load() { Loads++; return source; }
        public bool Save(AppSettings settings)
        {
            int active = Interlocked.Increment(ref _active);
            int previous;
            do { previous = _maximumActive; }
            while (active > previous && Interlocked.CompareExchange(ref _maximumActive, active, previous) != previous);
            try
            {
                Interlocked.Increment(ref Saves);
                LastInput = settings;
                Thread.Yield();
                if (!SaveSucceeds) return false;
                Volatile.Write(ref _persisted, settings.Copy());
                return true;
            }
            finally { Interlocked.Decrement(ref _active); }
        }
    }
}
