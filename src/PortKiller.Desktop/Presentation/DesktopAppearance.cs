using System;
using Avalonia;
using Avalonia.Styling;
using PortKiller.Services;

namespace PortKiller.Presentation;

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
