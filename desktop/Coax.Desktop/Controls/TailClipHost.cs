using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Coax.Desktop.Controls;

/// <summary>
/// 尾部预览窗口：内容按真实排版测量后，只露出最后 <see cref="TailLines"/> 行正文，
/// 上方补一行 `…`（Grok thinking.rs 的 <c>render_truncated</c>：渲染宽度下换行再取尾行）。
/// <para>
/// 内容仍是 Markdown 控件，比例字体、粗体、行内代码都走实际文本布局；
/// 不再用单格宽度估算列数，也不会在行尾用省略号裁字。窗口高度是正文行高的整数倍，
/// 顶部最多压到上一行的亚像素边沿。
/// </para>
/// </summary>
public sealed class TailClipHost : Panel
{
    /// <summary>折叠态保留的正文行数（Grok 的 <c>truncated_lines</c>）。</summary>
    public static readonly StyledProperty<int> TailLinesProperty =
        AvaloniaProperty.Register<TailClipHost, int>(nameof(TailLines), 3);

    /// <summary><see cref="TailLines"/> 行正文的总高度（正文行高 × 行数）。</summary>
    public static readonly StyledProperty<double> TailHeightProperty =
        AvaloniaProperty.Register<TailClipHost, double>(nameof(TailHeight), 62.4);

    /// <summary>true 时收成尾部窗口并显示 `…`；false 时完整展开。</summary>
    public static readonly StyledProperty<bool> ClipTailProperty =
        AvaloniaProperty.Register<TailClipHost, bool>(nameof(ClipTail));

    private readonly TextBlock _ellipsis = new()
    {
        Text = "…",
        IsHitTestVisible = false,
        Classes = { "thoughtTailEllipsis" },
    };

    static TailClipHost()
    {
        AffectsMeasure<TailClipHost>(TailLinesProperty, TailHeightProperty, ClipTailProperty);
    }

    public TailClipHost()
    {
        ClipToBounds = true;
        Children.Add(_ellipsis);
    }

    public int TailLines
    {
        get => GetValue(TailLinesProperty);
        set => SetValue(TailLinesProperty, value);
    }

    public double TailHeight
    {
        get => GetValue(TailHeightProperty);
        set => SetValue(TailHeightProperty, value);
    }

    public bool ClipTail
    {
        get => GetValue(ClipTailProperty);
        set => SetValue(ClipTailProperty, value);
    }

    /// <summary>上一次测量是否真的裁剪（探针读取）。</summary>
    public bool IsClipped { get; private set; }

    /// <summary>上一次测量得到的正文总高度（探针读取）。</summary>
    public double ContentHeight { get; private set; }

    private Control? Content => Children.Count > 1 ? Children[^1] : null;

    private double EllipsisLine => TailLines > 0 ? TailHeight / TailLines : TailHeight;

    protected override Size MeasureOverride(Size availableSize)
    {
        var content = Content;
        if (content is null) return default;
        var width = double.IsInfinity(availableSize.Width) ? double.PositiveInfinity : Math.Max(0, availableSize.Width);
        content.Measure(new Size(width, double.PositiveInfinity));
        ContentHeight = content.DesiredSize.Height;
        IsClipped = ClipTail && ContentHeight > TailHeight + 0.5;

        if (IsClipped)
        {
            var line = EllipsisLine;
            _ellipsis.Measure(new Size(width, line));
            return new Size(
                double.IsInfinity(width) ? content.DesiredSize.Width : Math.Min(content.DesiredSize.Width, width),
                TailHeight + line);
        }

        _ellipsis.Measure(new Size(0, 0));
        return new Size(
            double.IsInfinity(width) ? content.DesiredSize.Width : Math.Min(content.DesiredSize.Width, width),
            ContentHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var content = Content;
        if (content is null) return finalSize;

        if (IsClipped)
        {
            var line = EllipsisLine;
            _ellipsis.IsVisible = true;
            _ellipsis.Arrange(new Rect(0, 0, finalSize.Width, line));
            // 正文整块底边贴住窗口底边，窗口只取最后 TailHeight 像素（正文行高 × 3）：
            // 行尾不裁字，顶部最多压到上一行的亚像素边沿。
            content.Clip = new RectangleGeometry(new Rect(0, ContentHeight - TailHeight, finalSize.Width, TailHeight));
            content.Arrange(new Rect(0, finalSize.Height - ContentHeight, finalSize.Width, ContentHeight));
        }
        else
        {
            _ellipsis.IsVisible = false;
            _ellipsis.Arrange(default);
            content.Clip = null;
            content.Arrange(new Rect(0, 0, finalSize.Width, ContentHeight));
        }
        return finalSize;
    }
}
