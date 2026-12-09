using System.Text;
using System.Text.Json;
using PortKiller.Desktop.Application.Ports;
using PortKiller.Native;

namespace PortKiller.Services;

public class AppSettings
{
    public bool AutoCheckForUpdates { get; set; } = true;
    public string Theme { get; set; } = "跟随系统";
    public bool AlwaysRunAsAdmin { get; set; }
    public bool IsAutoStart { get; set; } = true;
    public double GlobalFontSize { get; set; } = 13.0;
    public double MonoFontSize { get; set; } = 13.0;
    public bool ScaleHeadings { get; set; } = true;
    public string UiFontFamily { get; set; } = string.Empty;
    public string MonoFontFamily { get; set; } = string.Empty;
    public bool IsSidebarCollapsed { get; set; }
    public double? WindowWidth { get; set; }
    public double? WindowHeight { get; set; }
    public bool WindowMaximized { get; set; }
    public double InspectorWidth { get; set; } = 336.0;
    public bool ReduceMotion { get; set; }
    public bool IsAutoRefresh { get; set; } = true;
    public string SelectedInterval { get; set; } = "1 秒";
    public string SettingsTab { get; set; } = "startup";
    public string ColWidths { get; set; } = ColumnSettingsMigrator.Widths;
    public string ColOrder { get; set; } = ColumnSettingsMigrator.Order;
    public string ColVisible { get; set; } = ColumnSettingsMigrator.Visible;
    public bool IsHudVisible { get; set; }
    public double? HudX { get; set; }
    public double? HudY { get; set; }
    public PortFavorite[] FavoritePorts { get; set; } = [];
    public bool WatchNotificationsPaused { get; set; }

    internal AppSettings Copy()
    {
        var copy = (AppSettings)MemberwiseClone();
        copy.FavoritePorts = FavoritePorts?.ToArray() ?? [];
        return copy;
    }
}

public static class SettingsService
{
    private static readonly string ConfigFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PortKiller", "config.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(ConfigFilePath) &&
                JsonSerializer.Deserialize(File.ReadAllText(ConfigFilePath), SettingsJsonContext.Default.AppSettings) is { } settings)
            {
                Normalize(settings);
                return settings;
            }
        }
        catch (Exception ex) { App.WriteLog("SettingsLoad", ex); }

        var fallback = new AppSettings { ReduceMotion = !SystemPreferences.AreAnimationsEnabled() };
        Normalize(fallback);
        return fallback;
    }

    private static void Normalize(AppSettings s)
    {
        Sanitize(s);
        s.GlobalFontSize = Math.Clamp(s.GlobalFontSize <= 0 ? TypographyService.UiDefault : s.GlobalFontSize, TypographyService.UiMin, TypographyService.UiMax);
        s.MonoFontSize = Math.Clamp(s.MonoFontSize <= 0 ? TypographyService.MonoDefault : s.MonoFontSize, TypographyService.MonoMin, TypographyService.MonoMax);
        s.InspectorWidth = Math.Clamp(s.InspectorWidth, 280.0, 480.0);
        if (string.IsNullOrWhiteSpace(s.Theme)) s.Theme = "跟随系统";
        if (string.IsNullOrWhiteSpace(s.SelectedInterval)) s.SelectedInterval = "1 秒";
        if (s.SettingsTab is not ("startup" or "appearance" or "fonts" or "engine")) s.SettingsTab = "startup";
        s.UiFontFamily = CleanFontFamily(s.UiFontFamily);
        s.MonoFontFamily = CleanFontFamily(s.MonoFontFamily);
        s.FavoritePorts = (s.FavoritePorts ?? []).Where(r => r != null)
            .Select(r => PortFavorite.Create(r.Port, r.Protocol, r.Address, r.Note))
            .OfType<PortFavorite>().DistinctBy(r => (r.Port, r.Protocol, r.Address))
            .Take(PortWatch.FavoriteLimit).ToArray();
        ColumnSettingsMigrator.Migrate(s);
    }

    private static string CleanFontFamily(string? name)
    {
        string cleaned = (name ?? string.Empty).Trim().Trim('\'', '"');
        return cleaned.Contains("Microsoft YaHei", StringComparison.OrdinalIgnoreCase)
            || cleaned.Contains("微软雅黑", StringComparison.Ordinal)
            || cleaned.Equals("Consolas", StringComparison.OrdinalIgnoreCase)
            || cleaned.Equals("Cascadia Mono", StringComparison.OrdinalIgnoreCase)
            ? string.Empty : cleaned;
    }

    public static bool Save(AppSettings settings) => SaveToPath(settings, ConfigFilePath);

    internal static bool SaveToPath(AppSettings settings, string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            Sanitize(settings);
            WriteAtomically(path, JsonSerializer.Serialize(settings, SettingsJsonContext.Default.AppSettings));
            return true;
        }
        catch (Exception ex) { App.WriteLog("SettingsSave", ex); return false; }
    }

    internal static void WriteAtomically(string path, string json)
    {
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, json, new UTF8Encoding(false));
        if (File.Exists(path)) File.Replace(temporary, path, path + ".bak", true);
        else File.Move(temporary, path);
    }

    // 序列化前拦截 NaN/Infinity，防止 System.Text.Json 抛异常导致配置无法落盘
    private static void Sanitize(AppSettings s)
    {
        if (s.HudX is double hx && !double.IsFinite(hx)) s.HudX = null;
        if (s.HudY is double hy && !double.IsFinite(hy)) s.HudY = null;
        if (s.WindowWidth is double ww && (!double.IsFinite(ww) || ww < 600)) s.WindowWidth = null;
        if (s.WindowHeight is double wh && (!double.IsFinite(wh) || wh < 400)) s.WindowHeight = null;
        if (!double.IsFinite(s.InspectorWidth) || s.InspectorWidth <= 0) s.InspectorWidth = 336.0;
        if (!double.IsFinite(s.GlobalFontSize)) s.GlobalFontSize = TypographyService.UiDefault;
        if (!double.IsFinite(s.MonoFontSize)) s.MonoFontSize = TypographyService.MonoDefault;
    }
}
