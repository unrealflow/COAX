using Avalonia;
using Avalonia.Controls;

namespace Coax.Desktop.Controls;

/// <summary>
/// 顶层页面（自动化 / TODO / 通知渠道 / 邮箱）的内容列。
/// 对齐 ZCode 的 <c>mx-auto w-full max-w-4xl px-4 lg:px-8</c>：内容最大宽 896、水平居中，
/// 窗口 ≥1024 时左右留 32，窄窗留 16。页面头、工具行与列表都在这一列内，宽屏拉伸只增加两侧留白。
/// </summary>
public sealed class PageColumn : Decorator
{
    /// <summary>ZCode <c>max-w-4xl</c> = 56rem = 896。</summary>
    public const double ColumnMaxWidth = 896;

    private const double WideBreakpoint = 1024;
    private const double WideMargin = 32;
    private const double NarrowMargin = 16;

    private double _margin = WideMargin;

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = ResolveWidth(availableSize.Width);
        Child?.Measure(new Size(width, availableSize.Height));
        var height = Child?.DesiredSize.Height ?? 0;
        // 页面占满整行高度：有限高度直接取可用高度，让列表区拿到真实视口。
        return new Size(width + 2 * _margin, double.IsFinite(availableSize.Height) ? availableSize.Height : height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var width = ResolveWidth(finalSize.Width);
        var x = (finalSize.Width - width) / 2;
        Child?.Arrange(new Rect(x, 0, width, finalSize.Height));
        return finalSize;
    }

    private double ResolveWidth(double availableWidth)
    {
        _margin = availableWidth >= WideBreakpoint ? WideMargin : NarrowMargin;
        if (!double.IsFinite(availableWidth)) return ColumnMaxWidth;
        return System.Math.Max(0, System.Math.Min(ColumnMaxWidth, availableWidth - 2 * _margin));
    }
}
