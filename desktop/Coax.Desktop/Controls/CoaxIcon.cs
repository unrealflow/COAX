using Avalonia;
using Avalonia.Controls.Primitives;
using Avalonia.Media;

namespace Coax.Desktop.Controls;

/// <summary>
/// lucide 线性图标（与 ChatACP 的 <c>&lt;Icon size={13} strokeWidth={1.9} /&gt;</c> 同源、同参）。
///
/// 几何数据放在 <c>Themes/CoaxIcons.axaml</c> 的 <c>Icon*</c> 资源里，坐标保持 lucide 的
/// 24×24 视框；模板用 <see cref="Viewbox"/> 把 24 视框缩放到控件尺寸，描边随之等比缩放，
/// 所以同一组图标在任何尺寸下的光学粗细都一致（若直接交给 <c>Shape.Stretch</c>，每个图标
/// 会按各自的紧包围盒缩放，出现粗细不齐）。
/// </summary>
public class CoaxIcon : TemplatedControl
{
    /// <summary>图标几何，取值形如 <c>{StaticResource IconTerminal}</c>。</summary>
    public static readonly StyledProperty<Geometry?> DataProperty =
        AvaloniaProperty.Register<CoaxIcon, Geometry?>(nameof(Data));

    /// <summary>24 视框下的描边宽度；lucide 默认 2，ChatACP 用 1.9。</summary>
    public static readonly StyledProperty<double> StrokeThicknessProperty =
        AvaloniaProperty.Register<CoaxIcon, double>(nameof(StrokeThickness), 1.9);

    public Geometry? Data
    {
        get => GetValue(DataProperty);
        set => SetValue(DataProperty, value);
    }

    public double StrokeThickness
    {
        get => GetValue(StrokeThicknessProperty);
        set => SetValue(StrokeThicknessProperty, value);
    }

    /// <summary>填充画笔；品牌标记这类实心路径用它上色，纯线性图标留空即可。</summary>
    public static readonly StyledProperty<IBrush?> FillProperty =
        AvaloniaProperty.Register<CoaxIcon, IBrush?>(nameof(Fill));

    public IBrush? Fill
    {
        get => GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }
}
