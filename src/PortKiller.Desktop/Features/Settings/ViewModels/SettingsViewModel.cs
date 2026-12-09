using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PortKiller.Desktop.Application.Capabilities;
using PortKiller.Desktop.Application.Coordination;
using PortKiller.Desktop.Application.Settings;
using PortKiller.Features.Updates;
using PortKiller.Presentation;
using PortKiller.Services;
using PortKiller.Shell;
using PortKiller.ViewModels;

namespace PortKiller.Features.Settings;

public partial class SettingsViewModel : ViewModelBase, IToolPageLifecycle, IDisposable
{
    private readonly DesktopTaskScope _tasks;
    private readonly SettingsCoordinator _settings;
    private readonly IDesktopAppearance _appearance;
    private readonly IDesktopUi _ui;
    private readonly IDesktopSystemActions _system;
    private readonly DesktopNotifications _notifications;
    private readonly IDesktopTypography _fonts;
    private readonly CancellationTokenSource _fontEnumeration = new();
    private CancellationTokenSource? _fontSearchDebounceCts;
    private bool _initialized, _suppressSettingsSave, _shuttingDown, _typographyApplyQueued, _fontListRequested, _active;

    internal SettingsViewModel(SettingsCoordinator settings, IDesktopAppearance appearance, IDesktopUi ui,
        IDesktopSystemActions system, DesktopNotifications notifications, IDesktopTypography fonts, DesktopTaskScope tasks)
    {
        _tasks = tasks; _settings = settings; _appearance = appearance; _ui = ui; _system = system;
        _notifications = notifications; _fonts = fonts;
        _fonts.Applied += OnTypographyApplied;
    }

    public UpdateViewModel Updates { get; internal set; } = null!;
    public ObservableCollection<FontOption> FilteredUiFonts { get; } = new();
    public ObservableCollection<FontOption> FilteredMonoFonts { get; } = new();
    public double? RestoredWindowWidth { get; private set; }
    public double? RestoredWindowHeight { get; private set; }
    public bool RestoredWindowMaximized { get; private set; }

    /// <summary>在主题选择切换前通知视图，以便在旧主题仍可见时捕获过渡帧。</summary>
    internal event Action<string, string>? ThemeChangeRequested;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PrivilegeStatusText))]
    [NotifyPropertyChangedFor(nameof(PrivilegeStatusDetail))]
    [NotifyPropertyChangedFor(nameof(PrivilegeStatusIsAdmin))]
    private bool _isAdmin;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsThemeSystem))]
    [NotifyPropertyChangedFor(nameof(IsThemeDark))]
    [NotifyPropertyChangedFor(nameof(IsThemeLight))]
    private string _selectedTheme = "跟随系统";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsInterval1))]
    [NotifyPropertyChangedFor(nameof(IsInterval2))]
    [NotifyPropertyChangedFor(nameof(IsInterval3))]
    private string _selectedInterval = "2 秒";

    [ObservableProperty] private bool _isAutoRefresh = true;
    [ObservableProperty] private bool _isAutoStart = true;
    [ObservableProperty] private bool _alwaysRunAsAdmin;
    [ObservableProperty] private bool _reduceMotion;
    [ObservableProperty] private double _inspectorWidth = 336.0;
    [ObservableProperty] private string _lastScanSummary = "尚未扫描";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SidebarColumnWidth))]
    [NotifyPropertyChangedFor(nameof(SidebarToggleTooltip))]
    private bool _isSidebarCollapsed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSettingsTabStartup))]
    [NotifyPropertyChangedFor(nameof(IsSettingsTabAppearance))]
    [NotifyPropertyChangedFor(nameof(IsSettingsTabFonts))]
    [NotifyPropertyChangedFor(nameof(IsSettingsTabEngine))]
    private string _settingsTab = "startup";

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

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UiFontDisplay))]
    private string _uiFontFamilyName = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MonoFontDisplay))]
    private string _monoFontFamilyName = string.Empty;

    [ObservableProperty] private string _typographyCostText = "待测量";
    [ObservableProperty] private bool _isFontListLoading = true;
    [ObservableProperty] private string _uiFontSearchText = string.Empty;
    [ObservableProperty] private string _monoFontSearchText = string.Empty;
    [ObservableProperty] private FontOption? _selectedUiFontOption;
    [ObservableProperty] private FontOption? _selectedMonoFontOption;

    public double SidebarColumnWidth => IsSidebarCollapsed ? 52 : 200;
    public string SidebarToggleTooltip => IsSidebarCollapsed ? "展开导航栏" : "收起导航栏";
    public bool IsThemeSystem => SelectedTheme == "跟随系统";
    public bool IsThemeDark => SelectedTheme == "深色模式";
    public bool IsThemeLight => SelectedTheme == "浅色模式";
    public bool IsInterval1 => SelectedInterval == "1 秒";
    public bool IsInterval2 => SelectedInterval == "2 秒";
    public bool IsInterval3 => SelectedInterval == "3 秒";
    public bool IsSettingsTabStartup => SettingsTab == "startup";
    public bool IsSettingsTabAppearance => SettingsTab == "appearance";
    public bool IsSettingsTabFonts => SettingsTab == "fonts";
    public bool IsSettingsTabEngine => SettingsTab == "engine";
    public bool PrivilegeStatusIsAdmin => IsAdmin;
    public string PrivilegeStatusText => IsAdmin ? "管理员 · 可终止特权端口" : "普通用户 · 特权端口受限";
    public string PrivilegeStatusDetail => IsAdmin
        ? "已持有 SeDebugPrivilege，可终止由服务托管（nssm / winsw）或 SYSTEM 运行的进程。"
        : "80 / 443 / 445 等特权端口当前只能诊断；终止会被系统拒绝，需以管理员身份重启。";
    public string HeadingScaleText => ScaleHeadings ? "标题跟随正文" : "标题锁定档位";
    public string UiFontSizeText => $"{UiFontSize:0.#} px";
    public string MonoFontSizeText => $"{MonoFontSize:0.#} px";
    public string UiFontDisplay => string.IsNullOrWhiteSpace(UiFontFamilyName) ? "Noto Sans SC / Inter" : UiFontFamilyName;
    public string MonoFontDisplay => string.IsNullOrWhiteSpace(MonoFontFamilyName) ? "Inter（等宽数字）" : MonoFontFamilyName;
    public bool TypographyWithinBudget => _fonts.LastApplyWithinBudget;
    public bool TypographyCostIsAlert => _fonts.LastApplyMs > TypographyService.BudgetMs;
    public bool IsUiPresetCompact => Math.Abs(UiFontSize - 12) < 0.01;
    public bool IsUiPresetStandard => Math.Abs(UiFontSize - 13) < 0.01;
    public bool IsUiPresetComfort => Math.Abs(UiFontSize - 14) < 0.01;
    public bool IsUiPresetLarge => Math.Abs(UiFontSize - 15) < 0.01;

    private bool CanStageSettings => _initialized && _settings.IsLoaded && !_shuttingDown;
    private bool IsSettingsWriteSuppressed => _suppressSettingsSave || !CanStageSettings;

    private void ShowToast(string title, string description, bool isError = false)
        => _notifications.Show(title, description, isError);

    private void WithSuppressedSave(Action action)
    {
        bool previous = _suppressSettingsSave;
        _suppressSettingsSave = true;
        try { action(); }
        finally { _suppressSettingsSave = previous; }
    }

    private bool UpdateSettings(Action<AppSettings> change, bool rollbackOnFailure = false)
    {
        if (!CanStageSettings) return true;
        if (_suppressSettingsSave) { _settings.Stage(change); return true; }
        bool saved = _settings.Update(change, rollbackOnFailure);
        if (!saved) ShowToast("设置保存失败", "配置文件无法写入，本次设置未持久保存。请检查目录权限并查看 error.log。", true);
        return saved;
    }

    internal static bool ShouldAnimateThemeTransition(string previous, string next, bool reduceMotion)
    {
        if (reduceMotion) return false;
        static int Index(string theme) => theme switch { "跟随系统" => 0, "深色模式" => 1, "浅色模式" => 2, _ => -100 };
        int p = Index(previous), n = Index(next);
        return p >= 0 && n >= 0 && Math.Abs(p - n) == 1;
    }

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
        double w = Math.Round(width), h = Math.Round(height);
        UpdateSettings(s =>
        {
            if (!maximized) { s.WindowWidth = w; s.WindowHeight = h; }
            s.WindowMaximized = maximized;
        });
    }

    internal bool PrepareAdministratorRestart()
    {
        WithSuppressedSave(() => AlwaysRunAsAdmin = true);
        return UpdateSettings(s => s.AlwaysRunAsAdmin = true);
    }

    [RelayCommand] private void OpenUpdates() => _notifications.RequestHost(DesktopHostAction.ShowUpdates);
    [RelayCommand] private void RequestInstallUpdate()
    { _notifications.RequestHost(DesktopHostAction.ShowUpdates); Updates.RequestRestartConfirmation(); }
    [RelayCommand] public void ToggleSidebar() => IsSidebarCollapsed = !IsSidebarCollapsed;
    [RelayCommand] public void IncreaseUiFontSize() => StepUiFontSize(0.5);
    [RelayCommand] public void DecreaseUiFontSize() => StepUiFontSize(-0.5);
    [RelayCommand] public void SetInterval(string interval) => SelectedInterval = interval;
    [RelayCommand] public void SetSettingsTab(string tab) { if (!string.IsNullOrEmpty(tab)) SettingsTab = tab; }

    [RelayCommand]
    public void SetTheme(string theme)
    {
        if (string.Equals(SelectedTheme, theme, StringComparison.Ordinal)) return;
        ThemeChangeRequested?.Invoke(SelectedTheme, theme);
        SelectedTheme = theme;
    }

    [RelayCommand]
    public void SetUiFontSizePreset(string pxText)
    {
        if (double.TryParse(pxText, NumberStyles.Float, CultureInfo.InvariantCulture, out double px))
            UiFontSize = px;
    }

    [RelayCommand]
    public void ExplainAdminModes() => ShowToast(
        "两种启动模式的能力差异",
        "管理员：可终止服务托管 / SYSTEM 进程，能抹杀 80 / 443 / 445 等特权端口；" +
        "普通用户：这些目标只能诊断与查看，终止请求会被系统拒绝。选「否」不影响端口扫描、实时监听与普通进程的终止。");

    [RelayCommand]
    public void ResetTypography()
    {
        WithSuppressedSave(() =>
        {
            UiFontSize = TypographyService.UiDefault;
            MonoFontSize = TypographyService.MonoDefault;
            ScaleHeadings = true;
            UiFontFamilyName = string.Empty;
            MonoFontFamilyName = string.Empty;
            if (_fonts.Fonts.FirstOrDefault(f => f.IsDefault) is { } fallback)
            {
                SelectedUiFontOption = fallback;
                SelectedMonoFontOption = fallback;
            }
        });
        RebuildFontLists();
        ApplyTypography();
    }

    [RelayCommand]
    public void RestoreDefaults()
    {
        SelectedTheme = "跟随系统";
        SelectedInterval = "2 秒";
        IsAutoRefresh = true;
        if (ReduceMotion) ReduceMotion = false;
        ResetTypography();
        ShowToast("已恢复默认设置", "主题跟随系统 · 界面字号 13px · 数据字号 13px · 内置字体栈 · 探测间隔 2 秒");
    }

    private void StepUiFontSize(double delta)
        => UiFontSize = Math.Clamp(Math.Round(UiFontSize + delta, 1), TypographyService.UiMin, TypographyService.UiMax);

    partial void OnIsSidebarCollapsedChanged(bool value) => UpdateSettings(s => s.IsSidebarCollapsed = value);
    partial void OnSelectedThemeChanged(string value) { _appearance.ApplyTheme(value); UpdateSettings(s => s.Theme = value); }
    partial void OnSelectedIntervalChanged(string value) => UpdateSettings(s => s.SelectedInterval = value);
    partial void OnIsAutoRefreshChanged(bool value) => UpdateSettings(s => s.IsAutoRefresh = value);
    partial void OnReduceMotionChanged(bool value) => UpdateSettings(s => s.ReduceMotion = value);
    partial void OnUiFontSizeChanged(double value) { StageTypographySettings(); QueueTypographyApply(); }
    partial void OnMonoFontSizeChanged(double value) { StageTypographySettings(); QueueTypographyApply(); }
    partial void OnScaleHeadingsChanged(bool value) { StageTypographySettings(); QueueTypographyApply(); }
    partial void OnUiFontFamilyNameChanged(string value) => StageTypographySettings();
    partial void OnMonoFontFamilyNameChanged(string value) => StageTypographySettings();
    partial void OnUiFontSearchTextChanged(string value) => QueueFontSearch();
    partial void OnMonoFontSearchTextChanged(string value) => QueueFontSearch();

    partial void OnSettingsTabChanged(string value)
    {
        if (_active && value == "fonts") EnsureFontList();
        UpdateSettings(s => s.SettingsTab = value);
    }

    partial void OnIsAutoStartChanged(bool value)
    {
        if (IsSettingsWriteSuppressed) return;
        bool ok = _settings.ChangeAutoStart(value);
        if (!ok) WithSuppressedSave(() => IsAutoStart = _settings.IsAutoStartEnabled);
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
            value ? "下次启动将自动请求 UAC 提权" : "下次启动将以当前用户权限运行");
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

    private void StageTypographySettings() { if (CanStageSettings) _settings.Stage(CaptureTypographyChange()); }

    private Action<AppSettings> CaptureTypographyChange()
    {
        double uiSize = UiFontSize, monoSize = MonoFontSize;
        bool scale = ScaleHeadings;
        string uiFont = UiFontFamilyName, monoFont = MonoFontFamilyName;
        return s => { s.GlobalFontSize = uiSize; s.MonoFontSize = monoSize; s.ScaleHeadings = scale; s.UiFontFamily = uiFont; s.MonoFontFamily = monoFont; };
    }

    private void QueueTypographyApply()
    {
        if (_typographyApplyQueued || _suppressSettingsSave || _shuttingDown) return;
        _typographyApplyQueued = true;
        _ui.Post(() => { _typographyApplyQueued = false; if (!_shuttingDown) ApplyTypography(); }, UiPriority.Background);
    }

    private void ApplyTypography()
    {
        _appearance.ApplyTypography(UiFontSize, MonoFontSize, ScaleHeadings, UiFontFamilyName, MonoFontFamilyName);
        UpdateSettings(CaptureTypographyChange());
    }

    private void OnTypographyApplied()
    {
        TypographyCostText = _fonts.LastApplyMs > 0 ? $"切换 {_fonts.LastApplyMs:0.0} ms / 50 ms" : "排版无变化";
        OnPropertyChanged(nameof(TypographyWithinBudget));
        OnPropertyChanged(nameof(TypographyCostIsAlert));
    }

    public void Activate() { _active = true; if (IsSettingsTabFonts) EnsureFontList(); }
    public void Deactivate() => _active = false;

    private void EnsureFontList()
    {
        if (_shuttingDown || _fontListRequested) return;
        _fontListRequested = true;
        if (_fonts.IsFontListReady) { FinishFontList(); return; }

        IsFontListLoading = true;
        _fonts.FontListReady += FinishFontList;
        _ = _tasks.Run(async () =>
        {
            try { await _fonts.RequestFontListAsync(_fontEnumeration.Token); }
            finally
            {
                _fonts.FontListReady -= FinishFontList;
                if (!_shuttingDown) { IsFontListLoading = false; _fontListRequested = _fonts.IsFontListReady; }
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

    private static void Fill(ObservableCollection<FontOption> target, IReadOnlyList<FontOption> all, string? query, FontOption? keep)
    {
        target.Clear();
        if (keep is not null && !MatchesQuery(keep, query)) target.Add(keep);
        foreach (var option in all)
            if (MatchesQuery(option, query)) target.Add(option);
    }

    private static bool MatchesQuery(FontOption option, string? query)
        => string.IsNullOrWhiteSpace(query) || option.DisplayName.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase);

    private void SyncFontSelectionFromNames()
    {
        var fonts = _fonts.Fonts;
        if (fonts.Count == 0) return;
        var defaultOption = fonts.FirstOrDefault(f => f.IsDefault);
        FontOption? Resolve(string family)
            => fonts.FirstOrDefault(f => !f.IsDefault && string.Equals(f.FamilyName, family, StringComparison.OrdinalIgnoreCase)) ?? defaultOption;

        var ui = Resolve(UiFontFamilyName);
        var mono = Resolve(MonoFontFamilyName);
        if (!ReferenceEquals(ui, SelectedUiFontOption)) SelectedUiFontOption = ui;
        if (!ReferenceEquals(mono, SelectedMonoFontOption)) SelectedMonoFontOption = mono;
    }

    private void QueueFontSearch()
    {
        _fontSearchDebounceCts?.Cancel();
        _fontSearchDebounceCts?.Dispose();
        var cts = _fontSearchDebounceCts = new CancellationTokenSource();
        _ = _tasks.Run(async () =>
        {
            try { await Task.Delay(110, cts.Token); if (!_shuttingDown) RebuildFontLists(); }
            catch (OperationCanceledException) { }
        });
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

    internal void CompleteRestore() { try { ApplyTypography(); } finally { _suppressSettingsSave = false; } }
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
