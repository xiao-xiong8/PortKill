using PortKiller.Desktop.Application.Coordination;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PortKiller.Models;
using PortKiller.Services;
using PortKiller.Desktop.Application.Capabilities;
using PortKiller.Presentation;

namespace PortKiller.Features.Settings;

public partial class SettingsViewModel : PortKiller.ViewModels.ViewModelBase, PortKiller.Shell.IToolPageLifecycle, IDisposable
{
    private readonly DesktopTaskScope _tasks;
    private readonly CancellationTokenSource _fontEnumeration = new();
    private readonly IDesktopUi _ui;
    private readonly IDesktopSystemActions _system;
    private readonly DesktopNotifications _notifications;
    private readonly IDesktopTypography _fonts;
    private bool _initialized, _suppressSettingsSave, _shuttingDown;
    internal SettingsViewModel(PortKiller.Desktop.Application.Settings.SettingsCoordinator settings,
        IDesktopAppearance appearance, IDesktopUi ui, IDesktopSystemActions system,
        DesktopNotifications notifications, IDesktopTypography fonts, DesktopTaskScope tasks)
    {
        _tasks = tasks; _settings = settings; _appearance = appearance; _ui = ui; _system = system;
        _notifications = notifications; _fonts = fonts;
        _fonts.Applied += OnTypographyApplied;
    }
    public PortKiller.Features.Updates.UpdateViewModel Updates { get; internal set; } = null!;
    private void ShowToast(string title, string description, bool isError = false)
        => _notifications.Show(title, description, isError);
    [RelayCommand] private void OpenUpdates() => _notifications.RequestHost(DesktopHostAction.ShowUpdates);
    [RelayCommand] private void RequestInstallUpdate()
    { _notifications.RequestHost(DesktopHostAction.ShowUpdates); Updates.RequestRestartConfirmation(); }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PrivilegeStatusText))]
    [NotifyPropertyChangedFor(nameof(PrivilegeStatusDetail))]
    [NotifyPropertyChangedFor(nameof(PrivilegeStatusIsAdmin))]
    private bool _isAdmin;
    // ── 设置：主题 / 监控 ───────────────────────────────────────────────
    [ObservableProperty] private string _selectedTheme = "跟随系统";
    [ObservableProperty] private bool _isAutoRefresh = true;
    [ObservableProperty] private string _selectedInterval = "2 秒";
    [ObservableProperty] private bool _isAutoStart = true;
    [ObservableProperty] private bool _alwaysRunAsAdmin;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SidebarColumnWidth))]
    [NotifyPropertyChangedFor(nameof(SidebarToggleTooltip))]
    private bool _isSidebarCollapsed;

    public double SidebarColumnWidth => IsSidebarCollapsed ? 52 : 200;

    /// <summary>折叠开关提示随状态切换，避免静态文案与实际动作相反。</summary>
    public string SidebarToggleTooltip => IsSidebarCollapsed ? "展开导航栏" : "收起导航栏";

    [RelayCommand]
    public void ToggleSidebar() => IsSidebarCollapsed = !IsSidebarCollapsed;

    partial void OnIsSidebarCollapsedChanged(bool value) => UpdateSettings(s => s.IsSidebarCollapsed = value);

    [ObservableProperty] private double _inspectorWidth = 336.0;

    public double? RestoredWindowWidth { get; private set; }
    public double? RestoredWindowHeight { get; private set; }
    public bool RestoredWindowMaximized { get; private set; }

    internal void SaveInspectorWidth(double width)
    {
        if (!double.IsFinite(width) || width < 280 || width > 480) return;
        double rounded = Math.Round(width);
        InspectorWidth = rounded;
        UpdateSettings(s => s.InspectorWidth = rounded);
    }

    internal void SaveWindowLayout(double width, double height, bool maximized)
    {
        if (!double.IsFinite(width) || !double.IsFinite(height) || width < 600 || height < 400) return;
        double w = Math.Round(width);
        double h = Math.Round(height);
        UpdateSettings(s =>
        {
            if (!maximized)
            {
                s.WindowWidth = w;
                s.WindowHeight = h;
            }
            s.WindowMaximized = maximized;
        });
    }

    public bool IsThemeSystem => SelectedTheme == "跟随系统";
    public bool IsThemeDark => SelectedTheme == "深色模式";
    public bool IsThemeLight => SelectedTheme == "浅色模式";

    // ══════════════════════════════════════════════════════════════════
    //  排版设置 · 三条互相独立的轴
    //   ① 界面字号：标题 / 正文 / 辅助说明的基准
    //   ② 数据字号：仅等宽数据列（端口 / PID / 本地地址）
    //   ③ 字体族：枚举本机全部字体，选中即刻全局生效
    //  三者都通过 TypographyService 写排版令牌，不逐控件改属性
    // ══════════════════════════════════════════════════════════════════

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UiFontSizeText))]
    [NotifyPropertyChangedFor(nameof(IsUiPresetCompact))]
    [NotifyPropertyChangedFor(nameof(IsUiPresetStandard))]
    [NotifyPropertyChangedFor(nameof(IsUiPresetComfort))]
    [NotifyPropertyChangedFor(nameof(IsUiPresetLarge))]
    private double _uiFontSize = TypographyService.UiDefault;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MonoFontSizeText))]
    private double _monoFontSize = TypographyService.MonoDefault;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HeadingScaleText))]
    private bool _scaleHeadings = true;

    /// <summary>预览卡「当前生效值」用：标题缩放的人话描述（bool 不适合直接拼串）。</summary>
    public string HeadingScaleText => ScaleHeadings ? "标题跟随正文" : "标题锁定档位";

    public string UiFontSizeText => $"{UiFontSize:0.#} px";
    public string MonoFontSizeText => $"{MonoFontSize:0.#} px";

    [RelayCommand]
    public void IncreaseUiFontSize()
    {
        if (UiFontSize < TypographyService.UiMax)
            UiFontSize = Math.Min(TypographyService.UiMax, Math.Round(UiFontSize + 0.5, 1));
    }

    [RelayCommand]
    public void DecreaseUiFontSize()
    {
        if (UiFontSize > TypographyService.UiMin)
            UiFontSize = Math.Max(TypographyService.UiMin, Math.Round(UiFontSize - 0.5, 1));
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UiFontDisplay))]
    private string _uiFontFamilyName = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MonoFontDisplay))]
    private string _monoFontFamilyName = string.Empty;

    public string UiFontDisplay => string.IsNullOrWhiteSpace(UiFontFamilyName) ? "Noto Sans SC / Inter" : UiFontFamilyName;
    public string MonoFontDisplay => string.IsNullOrWhiteSpace(MonoFontFamilyName) ? "Inter（等宽数字）" : MonoFontFamilyName;

    /// <summary>最近一次排版切换的实测耗时读数（预算 50 ms）。</summary>
    [ObservableProperty] private string _typographyCostText = "待测量";

    public bool TypographyWithinBudget => _fonts.LastApplyWithinBudget;
    public bool TypographyCostIsAlert => _fonts.LastApplyMs > TypographyService.BudgetMs;

    // 字体枚举结果与选择
    public ObservableCollection<FontOption> FilteredUiFonts { get; } = new();
    public ObservableCollection<FontOption> FilteredMonoFonts { get; } = new();

    [ObservableProperty] private bool _isFontListLoading = true;
    [ObservableProperty] private string _uiFontSearchText = string.Empty;
    [ObservableProperty] private string _monoFontSearchText = string.Empty;
    [ObservableProperty] private FontOption? _selectedUiFontOption;
    [ObservableProperty] private FontOption? _selectedMonoFontOption;

    private bool _typographyApplyQueued;
    private bool _fontListRequested;
    private CancellationTokenSource? _fontSearchDebounceCts;

    public bool IsInterval1 => SelectedInterval == "1 秒";
    public bool IsInterval2 => SelectedInterval == "2 秒";
    public bool IsInterval3 => SelectedInterval == "3 秒";

    private readonly PortKiller.Desktop.Application.Settings.SettingsCoordinator _settings;
    private readonly PortKiller.Presentation.IDesktopAppearance _appearance;

    /// <summary>在主题选择切换前通知视图，以便在旧主题仍可见时捕获过渡帧。</summary>
    internal event Action<string, string>? ThemeChangeRequested;

    internal static bool ShouldAnimateThemeTransition(string previous, string next, bool reduceMotion)
    {
        if (reduceMotion) return false;
        static int Index(string theme) => theme switch
        {
            "跟随系统" => 0,
            "深色模式" => 1,
            "浅色模式" => 2,
            _ => -100
        };

        int previousIndex = Index(previous);
        int nextIndex = Index(next);
        return previousIndex >= 0 && nextIndex >= 0 && Math.Abs(previousIndex - nextIndex) == 1;
    }

    private bool CanStageSettings => _initialized && _settings.IsLoaded && !_shuttingDown;
    private bool IsSettingsWriteSuppressed => _suppressSettingsSave || !CanStageSettings;

    private bool SaveSettings()
    {
        if (IsSettingsWriteSuppressed) return true;
        return ReportSettingsSave(_settings.Save());
    }

    private bool UpdateSettings(Action<AppSettings> change, bool rollbackOnFailure = false)
    {
        if (!CanStageSettings) return true;
        if (_suppressSettingsSave)
        {
            // 恢复/批量编辑期间只合并、不写盘，保留这段时间到达的最新界面值。
            _settings.Stage(change);
            return true;
        }
        return ReportSettingsSave(_settings.Update(change, rollbackOnFailure));
    }

    private void StageSettings(Action<AppSettings> change)
    {
        if (CanStageSettings) _settings.Stage(change);
    }

    private bool ReportSettingsSave(bool saved)
    {
        if (!saved) ShowToast("设置保存失败", "配置文件无法写入，本次设置未持久保存。请检查目录权限并查看 error.log。", true);
        return saved;
    }

    private void ApplyThemeVariant(string themeName) => _appearance.ApplyTheme(themeName);

    // ── 设置项命令 ──────────────────────────────────────────────────────
    [RelayCommand]
    public void SetTheme(string theme)
    {
        if (string.Equals(SelectedTheme, theme, StringComparison.Ordinal)) return;
        // 也通知跨档位切换，视图需要同步取消当前尚未结束的过渡帧。
        ThemeChangeRequested?.Invoke(SelectedTheme, theme);
        SelectedTheme = theme;
    }

    /// <summary>把排版设置恢复到设计稿默认档位。</summary>
    [RelayCommand]
    public void ResetTypography()
    {
        bool previousSuppression = _suppressSettingsSave;
        _suppressSettingsSave = true;
        try
        {
        UiFontSize = TypographyService.UiDefault;
        MonoFontSize = TypographyService.MonoDefault;
        ScaleHeadings = true;
        UiFontFamilyName = string.Empty;
        MonoFontFamilyName = string.Empty;

        var fallback = _fonts.Fonts.FirstOrDefault(f => f.IsDefault);
        if (fallback != null)
        {
            SelectedUiFontOption = fallback;
            SelectedMonoFontOption = fallback;
        }

        }
        finally { _suppressSettingsSave = previousSuppression; }

        RebuildFontLists();
        // 应用后只保存排版字段，不从主 VM 重建全量配置。
        ApplyTypography();
    }

    [RelayCommand]
    public void SetInterval(string interval)
    {
        SelectedInterval = interval;
    }

    partial void OnSelectedThemeChanged(string value)
    {
        ApplyThemeVariant(value);
        OnPropertyChanged(nameof(IsThemeSystem));
        OnPropertyChanged(nameof(IsThemeDark));
        OnPropertyChanged(nameof(IsThemeLight));
        UpdateSettings(s => s.Theme = value);
    }

    partial void OnSelectedIntervalChanged(string value)
    {
        OnPropertyChanged(nameof(IsInterval1));
        OnPropertyChanged(nameof(IsInterval2));
        OnPropertyChanged(nameof(IsInterval3));
        UpdateSettings(s => s.SelectedInterval = value);
    }

    partial void OnIsAutoRefreshChanged(bool value)
    {
        UpdateSettings(s => s.IsAutoRefresh = value);
    }

    partial void OnIsAutoStartChanged(bool value)
    {
        if (IsSettingsWriteSuppressed) return;
        bool ok = _settings.ChangeAutoStart(value);
        if (!ok)
        {
            _suppressSettingsSave = true;
            try { IsAutoStart = _settings.IsAutoStartEnabled; }
            finally { _suppressSettingsSave = false; }
        }
        ShowToast(
            ok ? (value ? "已开启开机自动启动" : "已关闭开机自动启动") : "开机自启动配置失败",
            ok ? (value ? "下次登录 Windows 时自动运行 PortKiller。" : "下次登录 Windows 时不会自动运行。")
                : "未能保存开机启动设置，请检查目录权限或系统限制后重试。",
            isError: !ok);
    }

    partial void OnAlwaysRunAsAdminChanged(bool value)
    {
        bool saved = UpdateSettings(s => s.AlwaysRunAsAdmin = value);
        if (_suppressSettingsSave || !saved) return;
        ShowToast(
            value ? "已开启「始终以管理员权限启动」" : "已关闭「始终以管理员权限启动」",
            value ? "下次启动将自动请求 UAC 提权" : "下次启动将以当前用户权限运行",
            isError: false);
    }

    internal bool PrepareAdministratorRestart()
    {
        bool previousSuppression = _suppressSettingsSave;
        _suppressSettingsSave = true;
        try { AlwaysRunAsAdmin = true; }
        finally { _suppressSettingsSave = previousSuppression; }
        return UpdateSettings(s => s.AlwaysRunAsAdmin = true);
    }

    // ══════════════════════════════════════════════════════════════════
    //  系统设置 · 顶部分组标签页（设计稿「设置中心 · 优化版」）
    //  四组一屏一景：启动与特权 / 外观与排版 / 字体 / 监控引擎。
    //  标签态与开关态全部由 VM 驱动 —— 原生 MVVM，零 code-behind 事件。
    // ══════════════════════════════════════════════════════════════════

    /// <summary>当前打开的设置分组：startup / appearance / fonts / engine（启动时从 config.json 恢复）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSettingsTabStartup))]
    [NotifyPropertyChangedFor(nameof(IsSettingsTabAppearance))]
    [NotifyPropertyChangedFor(nameof(IsSettingsTabFonts))]
    [NotifyPropertyChangedFor(nameof(IsSettingsTabEngine))]
    private string _settingsTab = "startup";

    public bool IsSettingsTabStartup => SettingsTab == "startup";
    public bool IsSettingsTabAppearance => SettingsTab == "appearance";
    public bool IsSettingsTabFonts => SettingsTab == "fonts";
    public bool IsSettingsTabEngine => SettingsTab == "engine";

    [RelayCommand]
    public void SetSettingsTab(string tab)
    {
        if (!string.IsNullOrEmpty(tab)) SettingsTab = tab;
    }

    partial void OnSettingsTabChanged(string value)
    {
        // 切到「字体」组时才惰性枚举本机字体（首次进设置页不阻塞渲染）
        if (_active && value == "fonts") EnsureFontList();
        UpdateSettings(s => s.SettingsTab = value);
    }

    // ── 分组 1 · 启动与特权 ─────────────────────────────────────────────

    public bool PrivilegeStatusIsAdmin => IsAdmin;

    public string PrivilegeStatusText => IsAdmin ? "管理员 · 可终止特权端口" : "普通用户 · 特权端口受限";

    public string PrivilegeStatusDetail => IsAdmin
        ? "已持有 SeDebugPrivilege，可终止由服务托管（nssm / winsw）或 SYSTEM 运行的进程。"
        : "80 / 443 / 445 等特权端口当前只能诊断；终止会被系统拒绝，需以管理员身份重启。";

    /// <summary>「了解两种模式差异」：不弹窗打断，用 Toast 一次把能力边界讲清。</summary>
    [RelayCommand]
    public void ExplainAdminModes()
    {
        ShowToast(
            "两种启动模式的能力差异",
            "管理员：可终止服务托管 / SYSTEM 进程，能抹杀 80 / 443 / 445 等特权端口；" +
            "普通用户：这些目标只能诊断与查看，终止请求会被系统拒绝。" +
            "选「否」不影响端口扫描、实时监听与普通进程的终止。");
    }

    // ── 分组 2 · 外观与排版 ─────────────────────────────────────────────

    /// <summary>
    /// 减少界面动效：开启后主窗口挂 .nomotion 类，全局摘掉过渡动画
    /// （悬浮渐变、开关滑块位移、Toast 淡入）。首次运行由 SettingsService
    /// 按系统「显示动画」偏好播种，之后以本页选择为准。
    /// 刻意不弹 Toast —— 一个「关掉动效」的开关再弹一个带动效的提示，逻辑上自相矛盾。
    /// </summary>
    [ObservableProperty]
    private bool _reduceMotion;

    partial void OnReduceMotionChanged(bool value) => UpdateSettings(s => s.ReduceMotion = value);

    private const double UiPresetCompactPx = 12;
    private const double UiPresetStandardPx = 13;
    private const double UiPresetComfortPx = 14;
    private const double UiPresetLargePx = 15;

    /// <summary>界面字号的四个预设锚点（连续滑块之外可一键吸附的档位）。</summary>
    public bool IsUiPresetCompact => Math.Abs(UiFontSize - UiPresetCompactPx) < 0.01;
    public bool IsUiPresetStandard => Math.Abs(UiFontSize - UiPresetStandardPx) < 0.01;
    public bool IsUiPresetComfort => Math.Abs(UiFontSize - UiPresetComfortPx) < 0.01;
    public bool IsUiPresetLarge => Math.Abs(UiFontSize - UiPresetLargePx) < 0.01;

    [RelayCommand]
    public void SetUiFontSizePreset(string pxText)
    {
        if (double.TryParse(pxText, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double px))
        {
            UiFontSize = px;
        }
    }

    /// <summary>
    /// 恢复设计稿默认：主题跟随系统 · 探测间隔 2 秒 · 界面 13 / 数据 13 · 内置字体栈。
    /// （原实现在 code-behind，现下沉到 VM，与其余设置项同源。）
    /// </summary>
    [RelayCommand]
    public void RestoreDefaults()
    {
        SelectedTheme = "跟随系统";
        SelectedInterval = "2 秒";
        IsAutoRefresh = true;
        if (ReduceMotion) ReduceMotion = false;
        ResetTypography();

        ShowToast(
            "已恢复默认设置",
            "主题跟随系统 · 界面字号 13px · 数据字号 13px · 内置字体栈 · 探测间隔 2 秒");
    }

    // ── 分组 4 · 监控引擎 ───────────────────────────────────────────────

    /// <summary>最近一次扫描的完成时刻，与端口数、耗时合成「最近一次扫描」读数。</summary>
    [ObservableProperty] private string _lastScanSummary = "尚未扫描";

    // ══════════════════════════════════════════════════════════════════
    //  排版：应用 / 节流 / 实测耗时
    // ══════════════════════════════════════════════════════════════════

    partial void OnUiFontSizeChanged(double value) { StageTypographySettings(); QueueTypographyApply(); }
    partial void OnMonoFontSizeChanged(double value) { StageTypographySettings(); QueueTypographyApply(); }
    partial void OnScaleHeadingsChanged(bool value) { StageTypographySettings(); QueueTypographyApply(); }
    partial void OnUiFontFamilyNameChanged(string value) => StageTypographySettings();
    partial void OnMonoFontFamilyNameChanged(string value) => StageTypographySettings();

    private void StageTypographySettings() => StageSettings(CaptureTypographyChange());

    private Action<AppSettings> CaptureTypographyChange()
    {
        double uiSize = UiFontSize, monoSize = MonoFontSize;
        bool scale = ScaleHeadings;
        string uiFont = UiFontFamilyName, monoFont = MonoFontFamilyName;
        return s =>
        {
            s.GlobalFontSize = uiSize;
            s.MonoFontSize = monoSize;
            s.ScaleHeadings = scale;
            s.UiFontFamily = uiFont;
            s.MonoFontFamily = monoFont;
        };
    }

    partial void OnSelectedUiFontOptionChanged(FontOption? value)
    {
        if (value is null) return;
        UiFontFamilyName = value.FamilyName;
        QueueTypographyApply();
    }

    partial void OnSelectedMonoFontOptionChanged(FontOption? value)
    {
        if (value is null) return;
        MonoFontFamilyName = value.FamilyName;
        QueueTypographyApply();
    }

    /// <summary>
    /// 合并同一调度批次的设置变化，在 Background 优先级写入最新排版令牌。
    /// 不丢最后一次变化；不同调度批次仍可能重复布局，不能据此保证零掉帧。
    /// </summary>
    private void QueueTypographyApply()
    {
        if (_typographyApplyQueued || _suppressSettingsSave || _shuttingDown) return;
        _typographyApplyQueued = true;

        _ui.Post(() =>
        {
            _typographyApplyQueued = false;
            if (!_shuttingDown) ApplyTypography();
        }, PortKiller.Desktop.Application.Capabilities.UiPriority.Background);
    }

    private void ApplyTypography()
    {
        _appearance.ApplyTypography(UiFontSize, MonoFontSize, ScaleHeadings, UiFontFamilyName, MonoFontFamilyName);
        UpdateSettings(CaptureTypographyChange());
    }

    private void OnTypographyApplied()
    {
        TypographyCostText = _fonts.LastApplyMs > 0
            ? $"切换 {_fonts.LastApplyMs:0.0} ms / 50 ms"
            : "排版无变化";

        OnPropertyChanged(nameof(TypographyWithinBudget));
        OnPropertyChanged(nameof(TypographyCostIsAlert));
    }

    // ══════════════════════════════════════════════════════════════════
    //  排版：本机字体枚举与筛选
    // ══════════════════════════════════════════════════════════════════

    private bool _active;
    public void Activate()
    {
        _active = true;
        if (IsSettingsTabFonts) EnsureFontList();
    }
    public void Deactivate() => _active = false;

    private void EnsureFontList()
    {
        if (_shuttingDown || _fontListRequested) return;
        _fontListRequested = true;

        if (_fonts.IsFontListReady)
        {
            FinishFontList();
            return;
        }

        IsFontListLoading = true;
        _fonts.FontListReady += FinishFontList;
        _ = _tasks.Run(async () =>
        {
            try { await _fonts.RequestFontListAsync(_fontEnumeration.Token); }
            finally
            {
                _fonts.FontListReady -= FinishFontList;
                if (!_shuttingDown)
                {
                    IsFontListLoading = false;
                    _fontListRequested = _fonts.IsFontListReady;
                }
            }
        });
    }

    private void FinishFontList()
    {
        if (_shuttingDown) return;
        _fonts.FontListReady -= FinishFontList;
        IsFontListLoading = false;
        RebuildFontLists();
        SyncFontSelectionFromNames();
    }

    private void RebuildFontLists()
    {
        var all = _fonts.Fonts;
        Fill(FilteredUiFonts, all, UiFontSearchText, SelectedUiFontOption);
        Fill(FilteredMonoFonts, all, MonoFontSearchText, SelectedMonoFontOption);
    }

    private static void Fill(ObservableCollection<FontOption> target, IReadOnlyList<FontOption> all,
        string? query, FontOption? keep)
    {
        target.Clear();

        // 当前选中项即使不匹配关键词也保留在列表顶部，避免筛选时选区丢失
        if (keep is not null && !MatchesQuery(keep, query)) target.Add(keep);

        foreach (var option in all)
        {
            if (MatchesQuery(option, query)) target.Add(option);
        }
    }

    private static bool MatchesQuery(FontOption option, string? query)
        => string.IsNullOrWhiteSpace(query)
           || option.DisplayName.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>把持久化下来的字体名还原成列表里的选中项；字体已被卸载时回落到内置默认。</summary>
    private void SyncFontSelectionFromNames()
    {
        var fonts = _fonts.Fonts;
        if (fonts.Count == 0) return;

        var defaultOption = fonts.FirstOrDefault(f => f.IsDefault);

        var ui = fonts.FirstOrDefault(f => !f.IsDefault
                                           && string.Equals(f.FamilyName, UiFontFamilyName, StringComparison.OrdinalIgnoreCase))
                 ?? defaultOption;
        var mono = fonts.FirstOrDefault(f => !f.IsDefault
                                             && string.Equals(f.FamilyName, MonoFontFamilyName, StringComparison.OrdinalIgnoreCase))
                   ?? defaultOption;

        if (!ReferenceEquals(ui, SelectedUiFontOption)) SelectedUiFontOption = ui;
        if (!ReferenceEquals(mono, SelectedMonoFontOption)) SelectedMonoFontOption = mono;
    }

    partial void OnUiFontSearchTextChanged(string value) => QueueFontSearch(value);
    partial void OnMonoFontSearchTextChanged(string value) => QueueFontSearch(value);

    private void QueueFontSearch(string value)
    {
        _fontSearchDebounceCts?.Cancel();
        _fontSearchDebounceCts?.Dispose();
        _fontSearchDebounceCts = new CancellationTokenSource();
        _ = DebounceFontSearchAsync(_fontSearchDebounceCts.Token);
    }

    /// <summary>110ms 防抖。async/await 替代 ContinueWith：异常可观察、回到 UI 线程无需 Post。</summary>
    private Task DebounceFontSearchAsync(CancellationToken token)
     => _tasks.Run(() => DebounceFontSearchAsyncCore(token));
    private async Task DebounceFontSearchAsyncCore(CancellationToken token)
    {
        try
        {
            await Task.Delay(110, token);
            if (!_shuttingDown) RebuildFontLists();
        }
        catch (OperationCanceledException) { }
    }

    internal void Restore(AppSettings settings)
    {
        _initialized = true;
        _suppressSettingsSave = true;
        SelectedTheme = settings.Theme;
        AlwaysRunAsAdmin = settings.AlwaysRunAsAdmin;
        IsAutoRefresh = settings.IsAutoRefresh;
        SelectedInterval = settings.SelectedInterval;
        UiFontSize = settings.GlobalFontSize;
        MonoFontSize = settings.MonoFontSize;
        ScaleHeadings = settings.ScaleHeadings;
        UiFontFamilyName = settings.UiFontFamily;
        MonoFontFamilyName = settings.MonoFontFamily;
        ReduceMotion = settings.ReduceMotion;
        SettingsTab = settings.SettingsTab;
        IsSidebarCollapsed = settings.IsSidebarCollapsed;
        InspectorWidth = settings.InspectorWidth is >= 280 and <= 480 ? settings.InspectorWidth : 336.0;
        RestoredWindowWidth = settings.WindowWidth;
        RestoredWindowHeight = settings.WindowHeight;
        RestoredWindowMaximized = settings.WindowMaximized;
    }
    internal void CompleteRestore()
    {
        try { ApplyTypography(); }
        finally { _suppressSettingsSave = false; }
    }
    internal void EndRestore() => _suppressSettingsSave = false;
    public void Dispose()
    {
        if (_shuttingDown) return;
        _shuttingDown = true;
        _fontEnumeration.Cancel();
        _fontEnumeration.Dispose();
        _fontSearchDebounceCts?.Cancel();
        _fontSearchDebounceCts?.Dispose();
        _fonts.Applied -= OnTypographyApplied;
        _fonts.FontListReady -= FinishFontList;
    }
}
