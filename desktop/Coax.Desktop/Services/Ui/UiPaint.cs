using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace Coax.Desktop.Services.Ui;

/// <summary>
/// M6：UI 无关的 RGBA 颜色值。ViewModel 只认这一层，Avalonia 的 <c>Color</c> 留在 Services.Ui / View。
/// </summary>
public readonly record struct UiColor(byte R, byte G, byte B, byte A = 255)
{
    public static UiColor FromArgb(byte a, byte r, byte g, byte b) => new(r, g, b, a);
    public static UiColor FromRgb(byte r, byte g, byte b) => new(r, g, b);
    public static UiColor Parse(string hex) => FromColor(Color.Parse(hex));
    public static UiColor FromColor(Color color) => new(color.R, color.G, color.B, color.A);
    public Color ToColor() => Color.FromArgb(A, R, G, B);
}

/// <summary>
/// M6：UI 无关的画刷句柄。ViewModel 持颜色与句柄，View 在绘制处把 <see cref="Native"/> 转回 IBrush。
/// </summary>
public sealed class UiBrush
{
    public UiBrush(UiColor color, double opacity = 1)
    {
        Color = color;
        Opacity = opacity;
        Native = new SolidColorBrush(color.ToColor(), opacity);
    }

    public UiColor Color { get; }

    public double Opacity { get; }

    /// <summary>Avalonia <c>IBrush</c>；跨层时不暴露类型，避免 ViewModel 引用 UI 框架。</summary>
    public object Native { get; }
}

/// <summary>
/// M6：已解码图片的句柄。生命周期归持有者（缩略图 / 预览图），<see cref="Dispose"/> 释放位图。
/// </summary>
public sealed class UiImage : IDisposable
{
    private readonly Bitmap _bitmap;
    private bool _disposed;

    private UiImage(Bitmap bitmap) => _bitmap = bitmap;

    /// <summary>Avalonia <c>Bitmap</c>；绑定侧写 <c>.Native</c>。</summary>
    public object Native => _bitmap;

    public static UiImage? Wrap(Bitmap? bitmap) => bitmap is null ? null : new UiImage(bitmap);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _bitmap.Dispose();
    }
}

/// <summary>画刷工厂（Services.Ui 内部可用 Avalonia 类型）。</summary>
public static class UiPaint
{
    public static UiBrush Solid(UiColor color) => new(color);

    public static UiBrush WithOpacity(UiColor color, double opacity) => new(color, opacity);

    /// <summary>从已有的 Avalonia 画刷取纯色（取不到时返回 null）。</summary>
    public static UiColor? ColorOf(object? brush) =>
        brush is ISolidColorBrush solid ? UiColor.FromColor(solid.Color) : null;
}

/// <summary>一次性 UI 延迟执行（对标 <c>DispatcherTimer.RunOnce</c>），供无注入点的模型使用。</summary>
public static class UiRun
{
    public static void Once(TimeSpan delay, Action action)
    {
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = delay };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            action();
        };
        timer.Start();
    }
}
