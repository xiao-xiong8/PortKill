using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using SkiaSharp;

namespace PortKiller.Services;

public sealed class FontOption(string familyName, string displayName, FontFamily preview, bool isDefault)
{
    public string FamilyName { get; } = familyName;
    public string DisplayName { get; } = displayName;
    public FontFamily Preview { get; } = preview;
    public bool IsDefault { get; } = isDefault;
    public override string ToString() => DisplayName;
}

/// <summary>排版令牌中心：按界面字号与数据等宽字号两条独立轴下发 DynamicResource。</summary>
public static class TypographyService
{
    public const double UiMin = 11, UiMax = 17, UiDefault = 13;
    public const double MonoMin = 11, MonoMax = 15, MonoDefault = 13;
    public const double BudgetMs = 50.0;
    public const string DefaultUiFontStack = AppFontCollection.LatinFamily;
    public const string DefaultMonoFontStack = AppFontCollection.LatinFamily;

    public const string KeyFontUi = "AppFontUi", KeyFontMono = "AppFontMono";
    public const string KeyTitle = "TypeTitle", KeyStat = "TypeStat", KeySection = "TypeSection", KeyCard = "TypeCard";
    public const string KeyBody = "TypeBody", KeyCaption = "TypeCaption", KeyMicro = "TypeMicro", KeyTiny = "TypeTiny";
    public const string KeyMono = "TypeMono", KeyMonoCaption = "TypeMonoCaption", KeyMonoPort = "TypeMonoPort";
    public const string KeyDialogTitle = "TypeDialogTitle", KeyDialogBody = "TypeDialogBody", KeyDialogCaption = "TypeDialogCaption", KeyDialogActionWidth = "DialogActionWidth";

    private static int _generation;
    private static Stopwatch? _clock;
    private static List<FontOption>? _fontCache;
    private static bool _fontCacheBuilding;
    private static FontFamily? _builtinUiFont, _builtinMonoFont;
    private static Task _fontListTask = Task.CompletedTask;

    public static double LastApplyMs { get; private set; }
    public static bool LastApplyWithinBudget => LastApplyMs > 0 && LastApplyMs <= BudgetMs;
    public static event Action? Applied;
    public static event Action? FontListReady;
    public static bool IsFontListReady => _fontCache != null;
    public static bool IsFontListBuilding => _fontCacheBuilding;
    internal static Task FontListCompletion => _fontListTask;
    public static IReadOnlyList<FontOption> Fonts => _fontCache ?? (IReadOnlyList<FontOption>)Array.Empty<FontOption>();

    public static Dictionary<string, double> Compute(double uiSize, double monoSize, bool scaleHeadings)
    {
        double s = Clamp(uiSize, UiMin, UiMax), m = Clamp(monoSize, MonoMin, MonoMax);
        return new Dictionary<string, double>(StringComparer.Ordinal)
        {
            [KeyTitle] = scaleHeadings ? s + 8 : 21,
            [KeyStat] = scaleHeadings ? s + 5 : 18,
            [KeySection] = scaleHeadings ? s + 2 : 15,
            [KeyCard] = scaleHeadings ? s + 1 : 14,
            [KeyBody] = s,
            [KeyCaption] = Math.Max(11.5, s - 1),
            [KeyMicro] = Math.Max(11, s - 2),
            [KeyTiny] = Math.Max(10.5, s - 2.5),
            [KeyDialogTitle] = scaleHeadings ? Math.Max(18, s + 5) : 18,
            [KeyDialogBody] = Math.Max(14, s + 1),
            [KeyDialogCaption] = Math.Max(13, s),
            [KeyDialogActionWidth] = Math.Max(128, 128 + (s - UiDefault) * 8),
            [KeyMono] = m,
            [KeyMonoCaption] = Math.Max(11, m - 1),
            [KeyMonoPort] = m + 2,
        };
    }

    public static void Apply(double uiSize, double monoSize, bool scaleHeadings, string? uiFontFamily, string? monoFontFamily)
    {
        if (Application.Current is not { } app) return;
        var res = app.Resources;
        bool dirty = false;

        foreach (var pair in Compute(uiSize, monoSize, scaleHeadings))
        {
            if (res.TryGetResource(pair.Key, null, out var existing) && existing is double d && Math.Abs(d - pair.Value) < 0.01)
                continue;
            res[pair.Key] = pair.Value;
            dirty = true;
        }

        _builtinUiFont ??= CaptureBuiltin(res, KeyFontUi, DefaultUiFontStack);
        _builtinMonoFont ??= CaptureBuiltin(res, KeyFontMono, DefaultMonoFontStack);
        dirty |= SetFontResource(res, KeyFontUi, ResolveFont(uiFontFamily, _builtinUiFont));
        dirty |= SetFontResource(res, KeyFontMono, ResolveFont(monoFontFamily, _builtinMonoFont));

        if (!dirty)
        {
            if (LastApplyMs != 0) { LastApplyMs = 0; Applied?.Invoke(); }
            return;
        }

        int gen = ++_generation;
        _clock = Stopwatch.StartNew();
        Dispatcher.UIThread.Post(() =>
        {
            if (gen != _generation) return;
            LastApplyMs = _clock?.Elapsed.TotalMilliseconds ?? 0;
            Applied?.Invoke();
        }, DispatcherPriority.Loaded);
    }

    private static FontFamily ResolveFont(string? family, FontFamily builtin)
        => string.IsNullOrWhiteSpace(family) ? builtin : new FontFamily(family.Trim());

    private static bool SetFontResource(IResourceDictionary res, string key, FontFamily font)
    {
        if (res.TryGetResource(key, null, out var existing) && existing is FontFamily current
            && string.Equals(current.ToString(), font.ToString(), StringComparison.Ordinal))
            return false;
        res[key] = font;
        return true;
    }

    private static FontFamily CaptureBuiltin(IResourceDictionary res, string key, string fallbackStack)
        => res.TryGetResource(key, null, out var value) && value is FontFamily family ? family : new FontFamily(fallbackStack);

    private static double Clamp(double v, double min, double max) => double.IsNaN(v) ? min : Math.Clamp(v, min, max);

    public static void RequestFontList(CancellationToken cancellationToken = default)
    {
        if (_fontCache != null || _fontCacheBuilding) return;
        _fontCacheBuilding = true;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _fontListTask = completion.Task;
        try { Dispatcher.UIThread.Post(() => _ = CompleteFontListAsync(completion, cancellationToken), DispatcherPriority.Background); }
        catch (Exception error) { _fontCacheBuilding = false; completion.TrySetException(error); _ = completion.Task.Exception; }
    }

    private static async Task CompleteFontListAsync(TaskCompletionSource completion, CancellationToken token)
    {
        try
        {
            var fonts = await BuildFontListAsync(cancellationToken: token);
            token.ThrowIfCancellationRequested();
            _fontCache = fonts;
            _fontCacheBuilding = false;
            FontListReady?.Invoke();
            completion.TrySetResult();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { completion.TrySetCanceled(token); }
        catch (Exception error) { App.WriteLog("FontList", error); completion.TrySetException(error); _ = completion.Task.Exception; }
        finally { _fontCacheBuilding = false; }
    }

    private static bool IsUsable(string familyName)
    {
        try
        {
            using var styles = SKFontManager.Default.GetFontStyles(familyName);
            if (styles is null || styles.Count == 0) return false;
            using var typeface = styles.CreateTypeface(0);
            return typeface is not null && typeface.GlyphCount > 0;
        }
        catch { return false; }
    }

    internal static async Task<List<FontOption>> BuildFontListAsync(
        IEnumerable<FontFamily>? families = null, Func<string, bool>? validate = null, CancellationToken cancellationToken = default)
    {
        var list = new List<FontOption> { new(string.Empty, "默认（Noto Sans SC / Inter）", new FontFamily(DefaultUiFontStack), true) };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Inter" };
        try
        {
            validate ??= IsUsable;
            var slice = Stopwatch.StartNew();
            foreach (var family in families ?? FontManager.Current.SystemFonts)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string name = family.Name;
                if (!string.IsNullOrWhiteSpace(name) && seen.Add(name) && validate(name))
                    list.Add(new FontOption(name, name, new FontFamily(name), false));
                if (slice.Elapsed.TotalMilliseconds >= 4)
                { await Dispatcher.Yield(DispatcherPriority.Background); slice.Restart(); }
            }
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested) { }

        var sorted = list.Skip(1).OrderBy(x => x.DisplayName, StringComparer.CurrentCulture).ToList();
        list.RemoveRange(1, list.Count - 1);
        list.AddRange(sorted);
        return list;
    }
}
