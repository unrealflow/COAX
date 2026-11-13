using System;
using System.Globalization;
using Avalonia.Data.Converters;

namespace Coax.Desktop.Converters;

/// <summary>
/// 用「可用宽度 − 固定占用」限制标签宽度，把 nx 的 flex <c>0 1 auto</c> 语义搬到 Avalonia：
/// 标签按内容宽度排布，放不下时收缩并显示省略号，紧跟其后的折叠箭头始终留在行内。
/// 参数是固定占用的像素数（箭头 11 + 列间距 7，工具行再加按钮右内边距 6）。
/// </summary>
public sealed class WidthOffsetConverter : IValueConverter
{
    public static WidthOffsetConverter Instance { get; } = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var width = value is double d && !double.IsNaN(d) ? d : 0;
        var offset = parameter is string s
            && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 0;
        return Math.Max(0, width - offset);
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
