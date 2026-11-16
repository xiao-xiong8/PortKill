using System;
using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;
namespace PortKiller.Presentation;
public sealed class IconGeometryConverter : IValueConverter
{
    public static IconGeometryConverter Instance { get; } = new();
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is string path ? StreamGeometry.Parse(path) : null;
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
