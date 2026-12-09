using System.Collections.Concurrent;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace PortKiller.Presentation.Controls;

/// <summary>
/// 零子节点的轻量矢量图标直绘控件：用静态 Geometry 缓存与缩放矩阵替代 Viewbox+Canvas+Path 4 层包装，
/// 渲染像素与 24×24 Viewbox/Canvas/Path 数学等价，显著减少可视树节点与布局开销。
/// </summary>
public sealed class IconGlyph : Control
{
    private static readonly ConcurrentDictionary<string, Geometry> GeometryCache = new(StringComparer.Ordinal);

    public static readonly StyledProperty<string?> DataProperty = AvaloniaProperty.Register<IconGlyph, string?>(nameof(Data));
    public static readonly StyledProperty<string?> FillDataProperty = AvaloniaProperty.Register<IconGlyph, string?>(nameof(FillData));
    public static readonly StyledProperty<IBrush?> StrokeProperty = AvaloniaProperty.Register<IconGlyph, IBrush?>(nameof(Stroke));
    public static readonly StyledProperty<IBrush?> FillProperty = AvaloniaProperty.Register<IconGlyph, IBrush?>(nameof(Fill));
    public static readonly StyledProperty<double> ThicknessProperty = AvaloniaProperty.Register<IconGlyph, double>(nameof(Thickness), 1.7);
    public static readonly StyledProperty<double> SizeProperty = AvaloniaProperty.Register<IconGlyph, double>(nameof(Size), double.NaN);
    public static readonly StyledProperty<double> ViewBoxSizeProperty = AvaloniaProperty.Register<IconGlyph, double>(nameof(ViewBoxSize), 24.0);

    static IconGlyph()
    {
        AffectsRender<IconGlyph>(DataProperty, FillDataProperty, StrokeProperty, FillProperty, ThicknessProperty, ViewBoxSizeProperty);
        SizeProperty.Changed.AddClassHandler<IconGlyph>((glyph, args) =>
        {
            if (args.NewValue is double s && double.IsFinite(s) && s >= 0)
            {
                glyph.Width = s;
                glyph.Height = s;
            }
        });
    }

    public string? Data { get => GetValue(DataProperty); set => SetValue(DataProperty, value); }
    public string? FillData { get => GetValue(FillDataProperty); set => SetValue(FillDataProperty, value); }
    public IBrush? Stroke { get => GetValue(StrokeProperty); set => SetValue(StrokeProperty, value); }
    public IBrush? Fill { get => GetValue(FillProperty); set => SetValue(FillProperty, value); }
    public double Thickness { get => GetValue(ThicknessProperty); set => SetValue(ThicknessProperty, value); }
    public double Size { get => GetValue(SizeProperty); set => SetValue(SizeProperty, value); }
    public double ViewBoxSize { get => GetValue(ViewBoxSizeProperty); set => SetValue(ViewBoxSizeProperty, value); }

    public override void Render(DrawingContext context)
    {
        double w = Bounds.Width, h = Bounds.Height, vb = ViewBoxSize;
        if (w <= 0 || h <= 0 || vb <= 0) return;

        using var _ = context.PushTransform(Matrix.CreateScale(w / vb, h / vb));
        if (FillData is { Length: > 0 } fillData && Fill is { } fillBrush)
            context.DrawGeometry(fillBrush, null, ParseCached(fillData));

        if (Data is { Length: > 0 } data)
        {
            IBrush? brush = FillData is null ? Fill : null;
            if (data.Contains('|'))
            {
                foreach (var segment in data.Split('|'))
                {
                    if (segment.Length == 0) continue;
                    double t = Thickness;
                    string path = segment;
                    int colon = segment.IndexOf(':');
                    if (colon > 0 && double.TryParse(segment.AsSpan(0, colon), System.Globalization.CultureInfo.InvariantCulture, out double custom))
                    {
                        t = custom;
                        path = segment[(colon + 1)..];
                    }
                    var pen = Stroke is { } stroke && t > 0
                        ? new Pen(stroke, t, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round)
                        : null;
                    if (brush != null || pen != null)
                        context.DrawGeometry(brush, pen, ParseCached(path));
                }
            }
            else
            {
                var geom = ParseCached(data);
                var pen = Stroke is { } stroke && Thickness > 0
                    ? new Pen(stroke, Thickness, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round)
                    : null;
                if (brush != null || pen != null)
                    context.DrawGeometry(brush, pen, geom);
            }
        }
    }

    private static Geometry ParseCached(string path) => GeometryCache.GetOrAdd(path, static p => Geometry.Parse(p));
}
