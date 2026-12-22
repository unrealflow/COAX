using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace Coax.Desktop.Controls;

/// <summary>
/// nx `@20869` 会话流底部 20px 淡出的等价物：用壁纸自身的像素按纵向 alpha 斜坡反盖内容。
/// <para>
/// 不用 `OpacityMask`：Avalonia 12 下挂在 `ScrollViewer` 上时只有滚动条随蒙版变化，滚动内容不受影响（实测）；
/// 也不用「渐变到页底色」的叠加层：亮壁纸下那一层会把末段压成一条深色横带，
/// 与下方 chrome 玻璃之间形成硬边（用户看到的那条黑线）。
/// </para>
/// <para>
/// 这里画的是「页底色 + 壁纸的同一块」——底边与周围壁纸同色，向上 alpha 归零露出内容，
/// 所以淡出末段与下方容器无缝，内容也确实被盖住。
/// </para>
/// </summary>
public sealed class WallpaperFade : Control
{
    /// <summary>窗口级壁纸层的 Name；在该可视根下按名字查找。</summary>
    public static readonly StyledProperty<string?> LayerNameProperty =
        AvaloniaProperty.Register<WallpaperFade, string?>(nameof(LayerName));

    /// <summary>壁纸位图（主题包背景图）。</summary>
    public static readonly StyledProperty<IImageBrushSource?> ImageProperty =
        AvaloniaProperty.Register<WallpaperFade, IImageBrushSource?>(nameof(Image));

    /// <summary>窗口级壁纸层的画刷：借它 SourceRect 的 cover 摆位裁出本面要盖的那一块。</summary>
    public static readonly StyledProperty<ImageBrush?> MasterBrushProperty =
        AvaloniaProperty.Register<WallpaperFade, ImageBrush?>(nameof(MasterBrush));

    /// <summary>壁纸之下那一层（页底色），无壁纸时它就是淡出目标。</summary>
    public static readonly StyledProperty<IBrush?> BaseBrushProperty =
        AvaloniaProperty.Register<WallpaperFade, IBrush?>(nameof(BaseBrush));

    /// <summary>壁纸不透明度（= VM 的 WallpaperOpacity）。</summary>
    public static readonly StyledProperty<double> ArtOpacityProperty =
        AvaloniaProperty.Register<WallpaperFade, double>(nameof(ArtOpacity));

    private static readonly LinearGradientBrush Ramp = new()
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
        GradientStops =
        {
            new GradientStop(Color.FromArgb(0, 0, 0, 0), 0),
            new GradientStop(Colors.Black, 1),
        },
    };

    private Control? _layer;
    private string? _layerName;
    private Size? _lastArrangeSize;
    private ImageBrush? _cachedArt;
    private ArtKey? _cachedArtKey;
    private LinearGradientBrush? _solidFadeBrush;
    private Color? _solidFadeColor;
    private double _solidFadeOpacity = -1;

    private readonly record struct ArtKey(
        IImageBrushSource Image,
        ImageBrush Master,
        Control Layer,
        Size BoundsSize,
        Size LayerSize,
        Point Offset,
        RelativeRect SourceRect,
        Stretch MasterStretch,
        RelativeRect MasterDestinationRect,
        ITransform? MasterTransform);

    public WallpaperFade()
    {
        IsHitTestVisible = false;
    }

    public string? LayerName
    {
        get => GetValue(LayerNameProperty);
        set => SetValue(LayerNameProperty, value);
    }

    public IImageBrushSource? Image
    {
        get => GetValue(ImageProperty);
        set => SetValue(ImageProperty, value);
    }

    public ImageBrush? MasterBrush
    {
        get => GetValue(MasterBrushProperty);
        set => SetValue(MasterBrushProperty, value);
    }

    public IBrush? BaseBrush
    {
        get => GetValue(BaseBrushProperty);
        set => SetValue(BaseBrushProperty, value);
    }

    public double ArtOpacity
    {
        get => GetValue(ArtOpacityProperty);
        set => SetValue(ArtOpacityProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        var p = change.Property;
        if (p == LayerNameProperty)
        {
            _layer = null;
            _layerName = null;
            _cachedArt = null;
            _cachedArtKey = null;
            InvalidateVisual();
        }
        else if (p == ImageProperty || p == MasterBrushProperty)
        {
            _cachedArt = null;
            _cachedArtKey = null;
            InvalidateVisual();
        }
        else if (p == BaseBrushProperty || p == ArtOpacityProperty)
        {
            InvalidateVisual();
        }
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var size = base.ArrangeOverride(finalSize);
        // 仅尺寸真正变化时重绘；位置 / 壁纸摆位变化由 ArtKey 比较自动刷新。
        if (_lastArrangeSize != finalSize)
        {
            _lastArrangeSize = finalSize;
            InvalidateVisual();
        }
        return size;
    }

    public override void Render(DrawingContext context)
    {
        var size = Bounds.Size;
        if (size.Width <= 0 || size.Height <= 0) return;
        var rect = new Rect(size);
        var baseBrush = BaseBrush;
        var art = BuildArt(size);

        // 无壁纸图时不要 PushOpacityMask（会建离屏 mask 层）：纯色底直接用纵向渐变铺满。
        if (art is null && baseBrush is ISolidColorBrush solid)
        {
            context.FillRectangle(GetSolidFadeBrush(solid), rect);
            return;
        }

        using var mask = context.PushOpacityMask(Ramp, rect);

        // 页底色先铺满（无壁纸时这条就是淡出目标）；壁纸按实际权重叠在上面。
        if (baseBrush is { } fill) context.FillRectangle(fill, rect);
        if (art is not null)
        {
            using var artOpacity = context.PushOpacity(System.Math.Clamp(ArtOpacity, 0, 1));
            context.FillRectangle(art, rect);
        }
    }

    private LinearGradientBrush GetSolidFadeBrush(ISolidColorBrush solid)
    {
        var color = solid.Color;
        var opacity = solid.Opacity;
        if (_solidFadeBrush is not null &&
            _solidFadeColor == color &&
            _solidFadeOpacity.Equals(opacity))
        {
            return _solidFadeBrush;
        }

        _solidFadeColor = color;
        _solidFadeOpacity = opacity;
        _solidFadeBrush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            Opacity = opacity,
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0, color.R, color.G, color.B), 0),
                new GradientStop(color, 1),
            },
        };
        return _solidFadeBrush;
    }

    /// <summary>把壁纸层在当前视口里的 cover 摆位，重采样成本控件这一小块。</summary>
    private ImageBrush? BuildArt(Size size)
    {
        var layer = ResolveLayer();
        var master = MasterBrush;
        var image = Image;
        if (layer is null || master is null || image is null || ArtOpacity <= 0.001) return null;
        var sr = master.SourceRect;
        if (sr.Unit != RelativeUnit.Relative) return null;
        double lw = layer.Bounds.Width, lh = layer.Bounds.Height;
        if (lw <= 0 || lh <= 0) return null;
        var at = this.TranslatePoint(new Point(0, 0), layer);
        if (at is null) return null;

        var key = new ArtKey(image, master, layer, size, layer.Bounds.Size, at.Value, sr,
            master.Stretch, master.DestinationRect, master.Transform);
        if (_cachedArt is not null && _cachedArtKey == key) return _cachedArt;

        double u0 = sr.Rect.X + at.Value.X / lw * sr.Rect.Width;
        double v0 = sr.Rect.Y + at.Value.Y / lh * sr.Rect.Height;
        double rw = size.Width / lw * sr.Rect.Width;
        double rh = size.Height / lh * sr.Rect.Height;
        var brush = new ImageBrush(image)
        {
            Stretch = Stretch.Fill,
            SourceRect = new RelativeRect(u0, v0, rw, rh, RelativeUnit.Relative),
            DestinationRect = new RelativeRect(0, 0, 1, 1, RelativeUnit.Relative),
        };
        _cachedArtKey = key;
        _cachedArt = brush;
        return brush;
    }

    private Control? ResolveLayer()
    {
        var name = LayerName;
        if (string.IsNullOrEmpty(name)) return null;
        if (_layer is not null && _layerName == name && TopLevel.GetTopLevel(_layer) is not null) return _layer;
        _layer = null;
        _layerName = name;
        if (TopLevel.GetTopLevel(this) is not Visual root) return null;
        _layer = Find(root, name);
        return _layer;
    }

    private static Control? Find(Visual node, string name)
    {
        foreach (var child in node.GetVisualChildren())
        {
            if (child is Control c && c.Name == name) return c;
            var hit = Find(child, name);
            if (hit is not null) return hit;
        }
        return null;
    }
}
