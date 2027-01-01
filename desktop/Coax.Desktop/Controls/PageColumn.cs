using System;
using Avalonia;
using Avalonia.Controls;
using Coax.Desktop.Services;

namespace Coax.Desktop.Controls;

/// <summary>
/// 顶层页面（自动化 / TODO / 通知渠道 / 邮箱）的内容列。
/// 宽度直接复用 Chat 面板内容列口径（<see cref="ChatColumnMetrics"/>）：上限 920、两侧留白合计 32，
/// 随系统文字缩放同比放大；可用宽度不足时与 Chat 一样收窄并水平居中。
/// 页面头、工具行与列表都在这一列内，宽屏拉伸只增加两侧留白。
/// </summary>
public sealed class PageColumn : Decorator
{
    protected override Size MeasureOverride(Size availableSize)
    {
        var width = ChatColumnMetrics.WidthFor(availableSize.Width);
        Child?.Measure(new Size(width, availableSize.Height));
        var height = Child?.DesiredSize.Height ?? 0;
        // 页面占满整行高度：有限高度直接取可用高度，让列表区拿到真实视口。
        var outer = width + ChatColumnMetrics.SideInset;
        return new Size(outer, double.IsFinite(availableSize.Height) ? availableSize.Height : height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var width = ChatColumnMetrics.WidthFor(finalSize.Width);
        var x = (finalSize.Width - width) / 2;
        Child?.Arrange(new Rect(x, 0, width, finalSize.Height));
        return finalSize;
    }
}
