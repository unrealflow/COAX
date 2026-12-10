using Avalonia;
using Avalonia.Media;

namespace Coax.Desktop.Services.Ui;

/// <summary>M6：UI 无关的四边距（对应 Avalonia <c>Thickness</c> 的值语义）。</summary>
public readonly record struct UiThickness(double Left, double Top, double Right, double Bottom)
{
    public UiThickness(double uniform) : this(uniform, uniform, uniform, uniform) { }

    public static UiThickness Zero => new(0);

    public Thickness ToThickness() => new(Left, Top, Right, Bottom);
}

/// <summary>M6：路径几何工厂。ViewModel 只传口径数值，Avalonia 类型留在这一层。</summary>
public static class UiShapes
{
    /// <summary>上下文圆环的进度弧（12px 圆环，中心 8、半径 6）。</summary>
    public static Geometry? DonutArc(double pct)
    {
        if (pct <= 0) return null;
        var sweep = Math.Min(pct, 100) * 3.6;
        if (sweep >= 359.99) sweep = 359.99;
        const double r = 6, c = 8;
        var a0 = -Math.PI / 2;
        var a1 = a0 + sweep * Math.PI / 180.0;
        var x0 = c + r * Math.Cos(a0);
        var y0 = c + r * Math.Sin(a0);
        var x1 = c + r * Math.Cos(a1);
        var y1 = c + r * Math.Sin(a1);
        var large = sweep > 180 ? 1 : 0;
        var data = FormattableString.Invariant(
            $"M {x0:0.###},{y0:0.###} A {r},{r} 0 {large} 1 {x1:0.###},{y1:0.###}");
        return Geometry.Parse(data);
    }
}
