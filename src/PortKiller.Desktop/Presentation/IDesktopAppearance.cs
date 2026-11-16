namespace PortKiller.Presentation;

/// <summary>主题和排版的实际呈现动作；配置协调器不依赖 Avalonia。</summary>
internal interface IDesktopAppearance
{
    void ApplyTheme(string theme);
    void ApplyTypography(double uiSize, double monoSize, bool scaleHeadings, string uiFont, string monoFont);
}
