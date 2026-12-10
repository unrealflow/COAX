using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Media;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Controls;

/// <summary>
/// 终端正文的一行：单控件自绘，替代「Border + Grid + 内层 ItemsControl + 每段一个 TextBlock」。
/// 5000 行回滚 + 持续输出时，后者每帧要为每个可见行走完容器的布局与绘制；
/// 这里一行只有一个 <see cref="Control"/>，分段背景 / 文字 / 选区 / 光标都在一次
/// <see cref="Render"/> 里按字符网格画完（网格宽高由 <see cref="TerminalPanel"/> 用同字体量出）。
/// </summary>
public sealed class TerminalRowView : Control
{
    /// <summary>OSC 133 提示符标记列：2px 竖线 + 4px 间距，正文从 x=6 起排。</summary>
    private const double PromptMarkerWidth = 6;

    private static readonly Dictionary<(string Family, double Size, double LineHeight), (double CellW, double LineH)> Metrics = [];

    /// <summary>字体族解析结果复用：刷屏时每帧要为几十个分段构造 FormattedText，
    /// 每次 <see cref="FontFamily.Parse(string)"/> 都要走一遍族名解析与分配。</summary>
    private static readonly Dictionary<(string Family, FontStyle Style, FontWeight Weight), Typeface> Typefaces = [];

    private static Typeface ResolveTypeface(string family, FontStyle style, FontWeight weight)
    {
        var key = (family, style, weight);
        lock (Typefaces)
        {
            if (Typefaces.TryGetValue(key, out var cached)) return cached;
        }
        var typeface = new Typeface(FontFamily.Parse(family), style, weight);
        lock (Typefaces) Typefaces[key] = typeface;
        return typeface;
    }

    private TerminalRow? _row;
    private double _fontSize = 12.5;
    private double _cellW = 7.5;
    private double _lineH = 18;
    private string _family = TerminalSettings.DefaultFontFamily;
    /// <summary>搜索命中底色（accent 16%）与提示符标记色；挂树时从主题资源取。</summary>
    private IBrush _matchBrush = new SolidColorBrush(Color.FromArgb(38, 0x7A, 0xA2, 0xF7));
    private IBrush _promptBrush = new SolidColorBrush(Color.FromArgb(220, 0x7A, 0xA2, 0xF7));
    /// <summary>最小对比度（R2）：终端底色与逐色缓存；关闭对比度时不改任何前景。</summary>
    private Color _termBg = Color.FromRgb(0x1E, 0x1E, 0x1E);
    private bool _minContrast = TerminalSettings.MinContrast;
    private readonly Dictionary<Color, IBrush> _contrastCache = [];

    public TerminalRowView()
    {
        ClipToBounds = true;
    }

    /// <summary>a11y 逐行节点读到的文本（行内容；延迟物化的行会先物化）。</summary>
    internal string AutomationText => _row?.Text ?? "";

    protected override AutomationPeer OnCreateAutomationPeer() => new TerminalRowAutomationPeer(this);

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        Detach();
        if (DataContext is TerminalRow row) Attach(row);
        _drawDirty = true;
        InvalidateMeasure();
        InvalidateVisual();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        TerminalSettings.Changed -= OnSettingsChanged;
        TerminalSettings.Changed += OnSettingsChanged;
        ResolveMetrics();
        // 资源在挂树后才可解析：字号变了要重新量网格。
        InvalidateMeasure();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        TerminalSettings.Changed -= OnSettingsChanged;
    }

    private void OnSettingsChanged()
    {
        // 字体族 / 字号 / 行高 / 对比度任一变化：重测并重绘（已有 FormattedText 全部失效）。
        _drawDirty = true;
        _contrastCache.Clear();
        Metrics.Clear();
        ResolveMetrics();
        InvalidateMeasure();
        InvalidateVisual();
    }

    private void Attach(TerminalRow row)
    {
        _row = row;
        row.Line.CollectionChanged += OnSegmentsChanged;
        row.PropertyChanged += OnRowPropertyChanged;
    }

    private void Detach()
    {
        if (_row is null) return;
        _row.Line.CollectionChanged -= OnSegmentsChanged;
        _row.PropertyChanged -= OnRowPropertyChanged;
        _row = null;
    }

    private void OnSegmentsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        _drawDirty = true;
        // 不叫 InvalidateMeasure：行高固定、行宽直接取可用宽度（见 MeasureOverride），
        // 内容变化不改期望尺寸。光标闪烁每 600 ms 重建一次分段，带一次布局会让整条
        // 虚拟化列表跟着测量，空闲 CPU 就是这么上去的。
        InvalidateVisual();
    }

    private void OnRowPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TerminalRow.IsMatch) or nameof(TerminalRow.IsPromptStart))
            InvalidateVisual();
    }

    /// <summary>终端正文的字体族（设置页可改；空 = 默认等宽族）。</summary>
    private static string Family => TerminalSettings.FontFamily is { Length: > 0 } f
        ? f
        : TerminalSettings.DefaultFontFamily;

    private void ResolveMetrics()
    {
        var themeSize = this.TryFindResource("CoaxFsMono", out var fs) && fs is double d ? d : 12.5;
        _family = Family;
        var size = TerminalSettings.FontSize > 0 ? TerminalSettings.FontSize : themeSize;
        if (this.TryFindResource("CoaxAccent", out var accent) && accent is ISolidColorBrush accentBrush)
        {
            _promptBrush = accentBrush;
            _matchBrush = new SolidColorBrush(accentBrush.Color, 0.16);
        }
        _termBg = ResolveTermBackground();
        _minContrast = TerminalSettings.MinContrast;
        if (Math.Abs(size - _fontSize) > 0.01) _drawDirty = true;
        _fontSize = size;
        (_cellW, _lineH) = MeasureCell(_family, _fontSize, TerminalSettings.LineHeight);
    }

    /// <summary>终端底色（CoaxTermBg 可能半透明：叠在 CoaxBg 上得到实际可见色）。</summary>
    private Color ResolveTermBackground()
    {
        var bg = this.TryFindResource("CoaxBg", out var b) && b is ISolidColorBrush bgBrush
            ? bgBrush.Color
            : Color.FromRgb(0x1E, 0x1E, 0x1E);
        if (!this.TryFindResource("CoaxTermBg", out var t) || t is not ISolidColorBrush termBrush)
            return bg;
        var fg = termBrush.Color;
        if (fg.A >= 255) return fg;
        var a = fg.A / 255.0;
        return Color.FromRgb(
            (byte)(fg.R * a + bg.R * (1 - a)),
            (byte)(fg.G * a + bg.G * (1 - a)),
            (byte)(fg.B * a + bg.B * (1 - a)));
    }

    /// <summary>量出一格的宽与行高（面板换算网格与行渲染共用，避免两边字体不同导致错位）。</summary>
    public static (double CellW, double LineH) MeasureCell(string family, double fontSize, double lineHeight)
    {
        var key = (family, Math.Round(fontSize, 2), Math.Round(lineHeight, 3));
        lock (Metrics)
        {
            if (Metrics.TryGetValue(key, out var cached)) return cached;
        }
        var typeface = ResolveTypeface(family, FontStyle.Normal, FontWeight.Normal);
        var probe = new FormattedText("M", CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            typeface, fontSize, Brushes.Transparent);
        var cellW = Math.Max(1, probe.WidthIncludingTrailingWhitespace);
        var lineH = Math.Max(1, probe.Height * Math.Max(0.8, lineHeight));
        var result = (cellW, lineH);
        lock (Metrics) Metrics[key] = result;
        return result;
    }

    /// <summary>
    /// 行高向上取整到设备像素：ItemsControl 的行容器会把期望高度按设备像素向上取整，
    /// 面板换算字符行数必须用同一个值，否则 N 行比视口高出几像素，空终端也会冒出滚动条。
    /// </summary>
    public static double RoundRowHeight(double lineH, double scale)
    {
        if (scale <= 0 || !double.IsFinite(scale)) return Math.Ceiling(lineH);
        return Math.Ceiling(lineH * scale - 1e-6) / scale;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (_lineH <= 1) ResolveMetrics();
        // 排版缓存放在测量阶段构建：Render 里再读 Row.Line 会在绘制中触发集合变更通知。
        EnsureDraw();
        var width = double.IsFinite(availableSize.Width) ? availableSize.Width : 0;
        return new Size(width, _lineH);
    }

    /// <summary>
    /// 把当前分段编译成「横坐标 + 底色 + 排好的文本」。只在行内容变化时重建：
    /// 光标闪烁 / 窗口重绘都直接复用，避免每帧为每个可见行重新构造 FormattedText。
    /// </summary>
    private void EnsureDraw()
    {
        if (!_drawDirty) return;
        _drawDirty = false;
        _drawCache.Clear();
        var row = _row;
        if (row is null) return;
        var x = PromptMarkerWidth;
        foreach (var segment in row.Line)
        {
            var w = segment.Cols > 0 ? segment.Cols * _cellW : TextWidth(segment);
            FormattedText? text = null;
            if (!segment.Hidden && segment.Text.Length > 0 && segment.Fg?.Native is IBrush fgBrush)
            {
                text = new FormattedText(segment.Text, CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    ResolveTypeface(_family, StyleOf(segment), WeightOf(segment)),
                    _fontSize, ContrastBrush(fgBrush));
                if (DecorationsOf(segment) is { } decorations) text.SetTextDecorations(decorations);
            }
            // R9 rescaleOverlappingGlyphs：字形比它占的单元格宽时按水平比例压回格内，
            // 避免 emoji / 全角字符与相邻格重叠（VS Code 同名设置的语义）。
            var scale = text is not null && segment.Cols > 0 && TerminalSettings.RescaleOverlappingGlyphs
                ? GlyphScale(text.WidthIncludingTrailingWhitespace, segment.Cols * _cellW)
                : 1.0;
            _drawCache.Add(new SegmentDraw(x, w, text, segment.Bg?.Native as IBrush, scale));
            x += w;
        }
        // 物化回滚行会在遍历中触发一次 CollectionChanged；上面的缓存已经是物化后的内容。
        _drawDirty = false;
    }

    /// <summary>最小对比度 4.5：前景与终端底色的对比度不足时，往亮/暗端推到刚好达标。</summary>
    private IBrush ContrastBrush(IBrush brush)
    {
        if (!_minContrast || brush is not ISolidColorBrush solid) return brush;
        var color = solid.Color;
        if (color.A < 255) return brush;
        lock (_contrastCache)
        {
            if (_contrastCache.TryGetValue(color, out var cached)) return cached;
        }
        var adjusted = ContrastColor(color, _termBg);
        IBrush result = adjusted == color ? brush : new SolidColorBrush(adjusted);
        lock (_contrastCache) _contrastCache[color] = result;
        return result;
    }

    private static Color ContrastColor(Color fg, Color bg)
    {
        if (Ratio(fg, bg) >= TerminalSettings.MinContrastRatio) return fg;
        // 白 / 黑各推一次，取先达标且改动更小的一侧。
        var toWhite = Push(fg, Colors.White, bg);
        var toBlack = Push(fg, Colors.Black, bg);
        if (toWhite is { } w && toBlack is { } b) return Distance(fg, w) <= Distance(fg, b) ? w : b;
        return toWhite ?? toBlack ?? fg;
    }

    private static Color? Push(Color from, Color toward, Color bg)
    {
        for (var step = 1; step <= 20; step++)
        {
            var k = step / 20.0;
            var mix = Color.FromRgb(
                (byte)Math.Round(from.R + (toward.R - from.R) * k),
                (byte)Math.Round(from.G + (toward.G - from.G) * k),
                (byte)Math.Round(from.B + (toward.B - from.B) * k));
            if (Ratio(mix, bg) >= TerminalSettings.MinContrastRatio) return mix;
        }
        return null;
    }

    private static int Distance(Color a, Color b) =>
        Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B);

    private static double Ratio(Color a, Color b)
    {
        var la = Luminance(a);
        var lb = Luminance(b);
        var hi = Math.Max(la, lb);
        var lo = Math.Min(la, lb);
        return (hi + 0.05) / (lo + 0.05);
    }

    private static double Luminance(Color c) =>
        0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);

    private static double Channel(byte value)
    {
        var s = value / 255.0;
        return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
    }

    public override void Render(DrawingContext context)
    {
        var row = _row;
        if (row is null) return;
        if (_lineH <= 1) ResolveMetrics();
        EnsureDraw();

        var width = Bounds.Width;
        var height = Bounds.Height;
        if (row.IsMatch)
            context.FillRectangle(_matchBrush, new Rect(0, 0, width, height));
        if (row.IsPromptStart)
            context.FillRectangle(_promptBrush, new Rect(0, 0, 2, height));

        foreach (var segment in _drawCache)
        {
            if (segment.Bg is { } bg)
                context.FillRectangle(bg, new Rect(segment.X, 0, Math.Max(0, segment.Width), height));
            if (segment.Text is not { } text) continue;
            if (segment.Scale >= 0.999)
            {
                context.DrawText(text, new Point(segment.X, 0));
                continue;
            }
            using (context.PushTransform(
                       Matrix.CreateScale(segment.Scale, 1) * Matrix.CreateTranslation(segment.X, 0)))
                context.DrawText(text, new Point(0, 0));
        }
    }

    /// <summary>
    /// 字形压回格内（R9）：只在自然宽度超出格宽时缩小，返回 (0,1] 的比例。
    /// 单独抽出来是为了让 <c>terminal-vt</c> 矩阵能直接断言（渲染调用点只做一次乘法）。
    /// </summary>
    internal static double GlyphScale(double naturalWidth, double cellWidth)
    {
        if (naturalWidth <= 0 || cellWidth <= 0) return 1.0;
        if (naturalWidth <= cellWidth + 0.5) return 1.0;
        return cellWidth / naturalWidth;
    }

    private double TextWidth(TerminalSegment segment)
    {
        var text = new FormattedText(segment.Text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            ResolveTypeface(_family, StyleOf(segment), WeightOf(segment)),
            _fontSize, Brushes.Transparent);
        return text.WidthIncludingTrailingWhitespace;
    }

    private static FontWeight WeightOf(TerminalSegment segment) => segment.Bold ? FontWeight.Bold : FontWeight.Normal;

    private static FontStyle StyleOf(TerminalSegment segment) => segment.Italic ? FontStyle.Italic : FontStyle.Normal;

    private static readonly Dictionary<int, TextDecorationCollection> Decorations = [];

    /// <summary>下划线 / 删除线 / 上划线（按标志位缓存，逐帧绑定不分配）。</summary>
    private static TextDecorationCollection? DecorationsOf(TerminalSegment segment)
    {
        var mask = (segment.Underline ? 1 : 0) | (segment.Strike ? 2 : 0) | (segment.Overline ? 4 : 0);
        if (mask == 0) return null;
        lock (Decorations)
        {
            if (Decorations.TryGetValue(mask, out var cached)) return cached;
            var list = new TextDecorationCollection();
            if ((mask & 1) != 0) list.Add(new TextDecoration { Location = TextDecorationLocation.Underline });
            if ((mask & 2) != 0) list.Add(new TextDecoration { Location = TextDecorationLocation.Strikethrough });
            if ((mask & 4) != 0) list.Add(new TextDecoration { Location = TextDecorationLocation.Overline });
            Decorations[mask] = list;
            return list;
        }
    }

    private readonly List<SegmentDraw> _drawCache = [];
    private bool _drawDirty = true;

    private sealed record SegmentDraw(double X, double Width, FormattedText? Text, IBrush? Bg, double Scale);
}
