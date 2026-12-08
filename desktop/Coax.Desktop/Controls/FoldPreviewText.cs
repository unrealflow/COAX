using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Coax.Acp;

namespace Coax.Desktop.Controls;

/// <summary>
/// 折叠预览正文：按控件的实际像素宽度把工具全文折成视觉行，再按类型取首尾预算。
/// 固定列数在系统文字缩放或窗口变窄时会超出卡片宽度，行尾会被省略号裁掉。
/// <para>
/// 列数由当前字体的一格宽度量出（<see cref="FormattedText"/>），并在测量阶段重排；
/// 同一个宽度与来源只重排一次，避免测量循环。
/// </para>
/// </summary>
public sealed class FoldPreviewText : TextBlock
{
    public static readonly StyledProperty<string?> FullTextProperty =
        AvaloniaProperty.Register<FoldPreviewText, string?>(nameof(FullText));

    /// <summary>工具类型键（<see cref="FoldPreviewContract.For(string, string, int)"/> 的 kind）。</summary>
    public static readonly StyledProperty<string?> PreviewKindProperty =
        AvaloniaProperty.Register<FoldPreviewText, string?>(nameof(PreviewKind));

    private int _columns = -1;
    private double _laidOutWidth;
    private string? _laidOutText;
    private string? _laidOutKind;

    static FoldPreviewText()
    {
        FullTextProperty.Changed.AddClassHandler<FoldPreviewText>((c, _) => c.RequestRelayout());
        PreviewKindProperty.Changed.AddClassHandler<FoldPreviewText>((c, _) => c.RequestRelayout());
        FontSizeProperty.Changed.AddClassHandler<FoldPreviewText>((c, _) => c.RequestRelayout());
        FontFamilyProperty.Changed.AddClassHandler<FoldPreviewText>((c, _) => c.RequestRelayout());
    }

    public string? FullText
    {
        get => GetValue(FullTextProperty);
        set => SetValue(FullTextProperty, value);
    }

    public string? PreviewKind
    {
        get => GetValue(PreviewKindProperty);
        set => SetValue(PreviewKindProperty, value);
    }

    /// <summary>最近一次排版用的列数（探针读取）。</summary>
    public int PreviewColumns { get; private set; }

    /// <summary>最近一次排版使用的可用宽度（探针核对是否按实际像素量宽）。</summary>
    public double PreviewWidth { get; private set; }

    /// <summary>最近一次排版用的单格宽度（探针核对字体解析）。</summary>
    public double PreviewCell { get; private set; }

    protected override Size MeasureOverride(Size availableSize)
    {
        UpdateText(availableSize.Width);
        return base.MeasureOverride(availableSize);
    }

    private void RequestRelayout()
    {
        _columns = -1;
        _laidOutWidth = 0;
        InvalidateMeasure();
    }

    private void UpdateText(double width)
    {
        if (double.IsNaN(width) || double.IsInfinity(width) || width <= 0) return;
        var full = FullText ?? "";
        var kind = PreviewKind ?? "";
        // 宽度、正文、类型都没变就直接返回：MeasureOverride 每帧可能被多次调用，
        // 先量列宽（两次 FormattedText）再判断缓存等于每次测量都付一次排版前成本。
        if (_columns > 0 && width == _laidOutWidth
            && string.Equals(full, _laidOutText, StringComparison.Ordinal)
            && string.Equals(kind, _laidOutKind, StringComparison.Ordinal))
        {
            return;
        }

        var columns = MeasureColumns(width);
        _laidOutWidth = width;
        if (columns == _columns
            && string.Equals(full, _laidOutText, StringComparison.Ordinal)
            && string.Equals(kind, _laidOutKind, StringComparison.Ordinal))
        {
            return;
        }

        _columns = columns;
        _laidOutText = full;
        _laidOutKind = kind;
        PreviewColumns = columns;
        PreviewWidth = width;
        Text = full.Length == 0 ? "" : FoldPreviewContract.For(kind, full, columns);
    }

    private int MeasureColumns(double width)
    {
        var typeface = new Typeface(FontFamily, FontStyle, FontWeight, FontStretch);
        // 单格宽取 "M" 与 "中/2" 的较小值：等宽族两者相等；正文用比例字体时 "M" 偏宽，
        // 会让中文行只填满一半可用宽度（一个汉字按 2 列计）。
        var latin = Measure("M", typeface);
        var wide = Measure("中", typeface) / 2;
        var cell = Math.Max(1, Math.Min(latin, wide));
        PreviewCell = cell;
        // 留半像素余量：折到整列边界的行不因设备像素取整被裁掉最后一个字符。
        return Math.Clamp((int)Math.Floor(Math.Max(0, width - 0.5) / cell), 8, 512);
    }

    private double Measure(string sample, Typeface typeface)
    {
        var probe = new FormattedText(sample, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            typeface, FontSize, Brushes.Transparent);
        return probe.WidthIncludingTrailingWhitespace;
    }
}
