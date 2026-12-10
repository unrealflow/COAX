using System;
using System.Globalization;
using Avalonia.Data.Converters;
using Coax.Desktop.Services.Ui;

namespace Coax.Desktop.Converters;

/// <summary>
/// ViewModel 的 UI 无关句柄 → Avalonia 原生对象（<see cref="UiBrush.Native"/> / <see cref="UiImage.Native"/>）。
/// 主题透传的 <c>object?</c> 原样放行，绑定目标自己就是 Avalonia 类型。
/// </summary>
public sealed class UiNativeConverter : IValueConverter
{
    public static UiNativeConverter Instance { get; } = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value switch
        {
            UiBrush brush => brush.Native,
            UiImage image => image.Native,
            _ => value,
        };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>UI 无关的四边距 → Avalonia <c>Thickness</c>（行距等绑定）。</summary>
public sealed class UiThicknessConverter : IValueConverter
{
    public static UiThicknessConverter Instance { get; } = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is UiThickness thickness ? thickness.ToThickness() : value;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
