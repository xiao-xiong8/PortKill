using System.Globalization;
using Avalonia;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using PortKiller.Desktop.Application.Capabilities;
using PortKiller.Services;

namespace PortKiller.Presentation;

public sealed class IconGeometryConverter : IValueConverter
{
    public static IconGeometryConverter Instance { get; } = new();
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is string path && !string.IsNullOrWhiteSpace(path) ? Geometry.Parse(path) : null;
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

internal interface IDesktopAppearance
{
    void ApplyTheme(string theme);
    void ApplyTypography(double uiSize, double monoSize, bool scaleHeadings, string uiFont, string monoFont);
}

internal sealed class DesktopAppearance : IDesktopAppearance
{
    public void ApplyTheme(string theme)
    {
        if (Application.Current is not { } app) return;
        app.RequestedThemeVariant = theme.Equals("浅色模式", StringComparison.OrdinalIgnoreCase)
            ? ThemeVariant.Light
            : theme.Equals("深色模式", StringComparison.OrdinalIgnoreCase) ? ThemeVariant.Dark : ThemeVariant.Default;
    }

    public void ApplyTypography(double uiSize, double monoSize, bool scaleHeadings, string uiFont, string monoFont)
        => TypographyService.Apply(uiSize, monoSize, scaleHeadings, uiFont, monoFont);
}

internal sealed class DesktopUi : IDesktopUi
{
    private static DispatcherPriority Priority(UiPriority p) => p == UiPriority.Background ? DispatcherPriority.Background : DispatcherPriority.Normal;
    public void Post(Action action, UiPriority priority = UiPriority.Normal) => Dispatcher.UIThread.Post(action, Priority(priority));
    public async Task InvokeAsync(Action action, UiPriority priority = UiPriority.Normal) => await Dispatcher.UIThread.InvokeAsync(action, Priority(priority));
}

internal interface IDesktopTypography
{
    IReadOnlyList<FontOption> Fonts { get; }
    bool IsFontListReady { get; }
    double LastApplyMs { get; }
    bool LastApplyWithinBudget { get; }
    event Action? Applied;
    event Action? FontListReady;
    Task RequestFontListAsync(CancellationToken token);
}

internal sealed class DesktopTypography : IDesktopTypography
{
    public IReadOnlyList<FontOption> Fonts => TypographyService.Fonts;
    public bool IsFontListReady => TypographyService.IsFontListReady;
    public double LastApplyMs => TypographyService.LastApplyMs;
    public bool LastApplyWithinBudget => TypographyService.LastApplyWithinBudget;
    public event Action? Applied { add => TypographyService.Applied += value; remove => TypographyService.Applied -= value; }
    public event Action? FontListReady { add => TypographyService.FontListReady += value; remove => TypographyService.FontListReady -= value; }
    public Task RequestFontListAsync(CancellationToken token) { TypographyService.RequestFontList(token); return TypographyService.FontListCompletion; }
}
