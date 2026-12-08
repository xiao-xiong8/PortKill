using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace PortKiller.Presentation;

/// <summary>
/// 用主题响应式资源绑定替代 28 条高频类选择器样式（Border.pill.* / Border.tag.* / TextBlock.port.*），
/// 消除数据行大量 StyleClassActivator / StyleInstance 驻留对象，且自动跟随深浅主题切换。
/// </summary>
public static class SemanticTone
{
    public static readonly AttachedProperty<string?> PortCategoryProperty =
        AvaloniaProperty.RegisterAttached<TextBlock, string?>("PortCategory", typeof(SemanticTone));

    public static readonly AttachedProperty<string?> TagCategoryProperty =
        AvaloniaProperty.RegisterAttached<Border, string?>("TagCategory", typeof(SemanticTone));

    public static readonly AttachedProperty<string?> PillToneProperty =
        AvaloniaProperty.RegisterAttached<Border, string?>("PillTone", typeof(SemanticTone));

    private static readonly AttachedProperty<IDisposable?> Sub1Property =
        AvaloniaProperty.RegisterAttached<AvaloniaObject, IDisposable?>("Sub1", typeof(SemanticTone));
    private static readonly AttachedProperty<IDisposable?> Sub2Property =
        AvaloniaProperty.RegisterAttached<AvaloniaObject, IDisposable?>("Sub2", typeof(SemanticTone));
    private static readonly AttachedProperty<IDisposable?> Sub3Property =
        AvaloniaProperty.RegisterAttached<AvaloniaObject, IDisposable?>("Sub3", typeof(SemanticTone));

    static SemanticTone()
    {
        PortCategoryProperty.Changed.AddClassHandler<TextBlock>((tb, e) =>
        {
            var (_, fg) = CategoryKeys(e.NewValue as string);
            Replace(tb, Sub1Property, tb.Bind(TextBlock.ForegroundProperty, tb.GetResourceObservable(fg)));
        });

        TagCategoryProperty.Changed.AddClassHandler<Border>((border, e) =>
        {
            var (bg, fg) = CategoryKeys(e.NewValue as string);
            Replace(border, Sub1Property, border.Bind(Border.BackgroundProperty, border.GetResourceObservable(bg)));
            if (border.Child is TextBlock tb)
                Replace(border, Sub2Property, tb.Bind(TextBlock.ForegroundProperty, tb.GetResourceObservable(fg)));
        });

        PillToneProperty.Changed.AddClassHandler<Border>((border, e) =>
        {
            var (bg, bd, fg) = PillKeys(e.NewValue as string);
            Replace(border, Sub1Property, border.Bind(Border.BackgroundProperty, border.GetResourceObservable(bg)));
            Replace(border, Sub2Property, border.Bind(Border.BorderBrushProperty, border.GetResourceObservable(bd)));
            if (border.Child is TextBlock tb)
                Replace(border, Sub3Property, tb.Bind(TextBlock.ForegroundProperty, tb.GetResourceObservable(fg)));
        });
    }

    public static string? GetPortCategory(TextBlock element) => element.GetValue(PortCategoryProperty);
    public static void SetPortCategory(TextBlock element, string? value) => element.SetValue(PortCategoryProperty, value);

    public static string? GetTagCategory(Border element) => element.GetValue(TagCategoryProperty);
    public static void SetTagCategory(Border element, string? value) => element.SetValue(TagCategoryProperty, value);

    public static string? GetPillTone(Border element) => element.GetValue(PillToneProperty);
    public static void SetPillTone(Border element, string? value) => element.SetValue(PillToneProperty, value);

    private static void Replace(AvaloniaObject target, AttachedProperty<IDisposable?> slot, IDisposable next)
    {
        target.GetValue(slot)?.Dispose();
        target.SetValue(slot, next);
    }

    private static (string Bg, string Fg) CategoryKeys(string? category) => category switch
    {
        "Web / API" => ("SvcWebBg", "SvcWebFg"),
        "数据库" => ("SvcDbBg", "SvcDbFg"),
        "开发工具" => ("SvcDevBg", "SvcDevFg"),
        "代理工具" => ("SvcNetBg", "SvcNetFg"),
        "内核服务" => ("SvcSysBg", "SvcSysFg"),
        _ => ("SvcAppBg", "SvcAppFg")
    };

    private static (string Bg, string Bd, string Fg) PillKeys(string? tone) => tone switch
    {
        "listen" => ("PillListenBg", "PillListenBd", "PillListenFg"),
        "est" => ("PillEstBg", "PillEstBd", "PillEstFg"),
        "wait" => ("PillWaitBg", "PillWaitBd", "PillWaitFg"),
        "kernel" => ("PillKernelBg", "PillKernelBd", "PillKernelFg"),
        _ => ("PillIdleBg", "PillIdleBd", "PillIdleFg")
    };
}
