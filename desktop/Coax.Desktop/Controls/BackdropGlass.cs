using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;

namespace Coax.Desktop.Controls;

/// <summary>
/// nx `backdrop-filter` 的等价物：在 chrome 面上把「底 + 模糊壁纸 + 洗色」重画一遍。
/// nx 的 chrome 底色是 `color-mix(panel var(--chatacp-chrome-opacity-pct),transparent)`，
/// 用户把 chromeOpacity 设成 0 时它整块透明，此时页头 / 导航 / 输入壳与四周唯一的区别就是这层模糊。
/// Avalonia 不能模糊「本控件之下的兄弟节点」，所以这里按窗口级壁纸层（<see cref="LayerName"/>）
/// 里对应的一块子矩形自绘：不透明底色先盖掉未模糊的原图，再叠模糊后的壁纸与洗色。
/// 底与洗色都是平滑场，模糊它们与不模糊在视觉上没有差别，因此结果与 nx 的 `blur(backdrop)` 等价。
/// </summary>
public sealed class BackdropGlass : Border
{
    /// <summary>窗口级壁纸层的 Name；在该可视根下按名字查找，找不到就不画模糊层。</summary>
    public static readonly StyledProperty<string?> LayerNameProperty =
        AvaloniaProperty.Register<BackdropGlass, string?>(nameof(LayerName));

    /// <summary>壁纸位图（主题包背景图）。</summary>
    public static readonly StyledProperty<IImageBrushSource?> ImageProperty =
        AvaloniaProperty.Register<BackdropGlass, IImageBrushSource?>(nameof(Image));

    /// <summary>窗口级壁纸层的画刷：借它 SourceRect 的 cover 摆位裁出本面要显示的那一块。</summary>
    public static readonly StyledProperty<ImageBrush?> MasterBrushProperty =
        AvaloniaProperty.Register<BackdropGlass, ImageBrush?>(nameof(MasterBrush));

    /// <summary>本面底下的平底色（壁纸之下那一层），同时决定洗色渐变的三段 alpha。</summary>
    public static readonly StyledProperty<IBrush?> BaseBrushProperty =
        AvaloniaProperty.Register<BackdropGlass, IBrush?>(nameof(BaseBrush));

    /// <summary>壁纸不透明度（= VM 的 WallpaperOpacity / WorkersWallpaperOpacity）。</summary>
    public static readonly StyledProperty<double> ArtOpacityProperty =
        AvaloniaProperty.Register<BackdropGlass, double>(nameof(ArtOpacity));

    /// <summary>模糊半径（px，= agents.json 的 theme.chromeBlur）。</summary>
    public static readonly StyledProperty<double> BlurRadiusProperty =
        AvaloniaProperty.Register<BackdropGlass, double>(nameof(BlurRadius));

    private readonly Border _base = new();
    private readonly Border _art = new();
    private readonly Border _wash = new();
    private readonly Panel _frosting;
    /// <summary>取证用：本面这一拍实际画了什么（`off:<原因>` 或 `art u0,v0 rw,rh blur=r`）。</summary>
    public string FrostProbe { get; private set; } = "off:init";

    private Control? _layer;
    private string? _layerName;
    private double _appliedBlur = -1;
    private bool _hasKey;
    private object? _key;

    /// <summary>nx `apply.ts::backgroundLayerCss` 的 `body::before`：底色 45% → 45% 处 12% → 右侧全透明。</summary>
    private const double WashKnee = 0.45;

    public BackdropGlass()
    {
        _frosting = new Panel { Children = { _art, _wash } };
        Child = new Panel { Children = { _base, _frosting } };
        IsHitTestVisible = false;
        ClipToBounds = true;
    }

    private static readonly List<BackdropGlass> Live = new();

    /// <summary>运行时 A/B：到点关掉艺术层 / 模糊，不重启进程。</summary>
    public static bool AbNoArt { get; private set; }
    public static bool AbNoBlur { get; private set; }

    public static void SetRuntimeAb(bool noArt, bool noBlur)
    {
        AbNoArt |= noArt;
        AbNoBlur |= noBlur;
        foreach (var view in Live.ToArray())
        {
            view.InvalidateArrange();
            view.Sync();
        }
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

    public double BlurRadius
    {
        get => GetValue(BlurRadiusProperty);
        set => SetValue(BlurRadiusProperty, value);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var size = base.ArrangeOverride(finalSize);
        Sync();
        return size;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Live.Add(this);
        LayoutUpdated += OnLayoutUpdated;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Live.Remove(this);
        LayoutUpdated -= OnLayoutUpdated;
        _layer = null;
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        var p = change.Property;
        if (p == LayerNameProperty)
        {
            _layer = null;
            _layerName = null;
            Sync();
        }
        else if (p == ImageProperty || p == MasterBrushProperty || p == BaseBrushProperty ||
                 p == ArtOpacityProperty || p == BlurRadiusProperty || p == CornerRadiusProperty)
        {
            Sync();
        }
    }

    private void OnLayoutUpdated(object? sender, EventArgs e) => Sync();

    private void Clear(string why)
    {
        _base.Background = BaseBrush;
        _art.Background = null;
        _wash.Background = null;
        _frosting.Effect = null;
        _appliedBlur = -1;
        _hasKey = false;
        FrostProbe = "off:" + why;
    }

    private void Sync()
    {
        var cr = CornerRadius;
        _base.CornerRadius = cr;
        _art.CornerRadius = cr;
        _wash.CornerRadius = cr;
        _base.Background = BaseBrush;

        // AB（临时）：定位回放收尾的原生 / LOH 峰值来源，落地后删除。
        // 取证：启动开关与运行时开关都走这里，运行时切换后由 SetRuntimeAb 主动 Sync 一次。
        var abNoArt = AbNoArt || Environment.GetEnvironmentVariable("COAX_AB_NO_ART") == "1";
        var abNoBlur = AbNoBlur || Environment.GetEnvironmentVariable("COAX_AB_NO_BLUR") == "1";
        var alpha = abNoArt ? 0 : Math.Clamp(ArtOpacity, 0, 1);
        _art.Opacity = alpha;
        _wash.Opacity = alpha * 0.55;

        // 不可见时不挂 BlurEffect（等同 radius=0）；恢复可见后由 LayoutUpdated / 属性变更重新 Sync 挂回。
        var radius = abNoBlur || !IsEffectivelyVisible ? 0 : Math.Clamp(BlurRadius, 0, 64);

        var layer = ResolveLayer();
        var master = MasterBrush;
        var image = Image;
        var box = Bounds;
        if (layer is null || master is null || image is null || alpha <= 0 ||
            box.Width <= 0 || box.Height <= 0)
        {
            Clear(layer is null ? "no-layer"
                : master is null ? "no-master"
                : image is null ? "no-image"
                : alpha <= 0 ? "no-alpha"
                : "no-size");
            return;
        }

        var sr = master.SourceRect;
        if (sr.Unit != RelativeUnit.Relative)
        {
            Clear("abs-sourcerect");
            return;
        }

        double sx = sr.Rect.X, sy = sr.Rect.Y, sw = sr.Rect.Width, sh = sr.Rect.Height;
        double lw = layer.Bounds.Width, lh = layer.Bounds.Height;
        if (sw <= 0 || sh <= 0 || lw <= 0 || lh <= 0)
        {
            Clear("empty-sourcerect-or-layer");
            return;
        }

        var at = this.TranslatePoint(new Point(0, 0), layer);
        if (at is null)
        {
            Clear("no-origin");
            return;
        }

        // 无 art / 无壁纸 / layer 找不到时不要保留 BlurEffect，避免产生无意义的离屏层。
        var effectRadius = radius > 0.01 ? radius : 0;
        if (Math.Abs(effectRadius - _appliedBlur) > 0.01)
        {
            _appliedBlur = effectRadius;
            _frosting.Effect = effectRadius > 0.01 ? new BlurEffect { Radius = effectRadius } : null;
        }

        // 壁纸层用 cover 铺满视口，所以「窗口坐标 → 源图相对坐标」是线性的。
        double u0 = sx + at.Value.X / lw * sw;
        double v0 = sy + at.Value.Y / lh * sh;
        double rw = box.Width / lw * sw;
        double rh = box.Height / lh * sh;

        var key = (u0, v0, rw, rh, alpha, radius, (object?)image, (object?)master, (object?)BaseBrush, cr);
        if (_hasKey && Equals(_key, key)) return;
        _key = key;
        _hasKey = true;

        _art.Background = new ImageBrush(image)
        {
            Stretch = Stretch.Fill,
            SourceRect = new RelativeRect(u0, v0, rw, rh, RelativeUnit.Relative),
            DestinationRect = new RelativeRect(0, 0, 1, 1, RelativeUnit.Relative),
        };

        _wash.Background = BuildWash(BaseBrush, u0, u0 + rw);
        var wash = _wash.Background is null ? "none" : "yes";
        FrostProbe = string.Format(System.Globalization.CultureInfo.InvariantCulture,
            "art u0={0:0.###},v0={1:0.###} r={2:0.###}x{3:0.###} blur={4:0.##} wash={5} alpha={6:0.###}",
            u0, v0, rw, rh, radius, wash, alpha);
    }

    /// <summary>把整窗宽度的洗色渐变按本面所在的横向区间重采样成一段等价的渐变。</summary>
    private static IBrush? BuildWash(IBrush? baseBrush, double u0, double u1)
    {
        if (baseBrush is not ISolidColorBrush solid) return null;
        double span = u1 - u0;
        if (span <= 1e-6) return null;

        var color = solid.Color;
        var stops = new GradientStops { new GradientStop(WithAlpha(color, WashAlpha(u0)), 0) };
        if (u0 < WashKnee && WashKnee < u1)
        {
            stops.Add(new GradientStop(WithAlpha(color, 0.12), (WashKnee - u0) / span));
        }
        stops.Add(new GradientStop(WithAlpha(color, WashAlpha(u1)), 1));

        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
            GradientStops = stops,
        };
    }

    private static double WashAlpha(double u)
    {
        if (u <= 0) return WashKnee;
        if (u < WashKnee) return WashKnee + (0.12 - WashKnee) * (u / WashKnee);
        if (u >= 1) return 0;
        return 0.12 * (1 - (u - WashKnee) / (1 - WashKnee));
    }

    private static Color WithAlpha(Color c, double a)
        => Color.FromArgb((byte)Math.Round(Math.Clamp(a, 0, 1) * 255), c.R, c.G, c.B);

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
