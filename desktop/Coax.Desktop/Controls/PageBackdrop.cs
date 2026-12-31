using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Coax.Desktop.Services.Ui;

namespace Coax.Desktop.Controls;

/// <summary>
/// 顶层页的页面底：按主区主题（workersUiTheme）铺「纯色底 + 壁纸 + 洗色」三层，
/// 与右栏 DetailsFrame 的第二主题同配方（WorkersBgBrush / WorkersWallpaperBrush / WorkersWashBrush）。
/// 壁纸层固定命名 <see cref="LayerName"/>，供页内 BackdropGlass 取同一块子矩形做玻璃与模糊。
/// </summary>
public sealed class PageBackdrop : Panel
{
    public const string LayerName = "PageWallpaperLayer";

    private readonly Border _base = new();
    private readonly Border _layer = new() { Name = LayerName };
    private readonly Border _wash = new();
    private readonly ShellTheme _theme = ShellTheme.Shared;

    public PageBackdrop()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
        Children.Add(_base);
        Children.Add(_layer);
        Children.Add(_wash);
        Sync();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _theme.PropertyChanged += OnThemeChanged;
        SizeChanged += OnSized;
        Sync();
        UpdateGeometry(Bounds.Size);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _theme.PropertyChanged -= OnThemeChanged;
        SizeChanged -= OnSized;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnThemeChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ShellTheme.WorkersBgBrush)
            or nameof(ShellTheme.WorkersWallpaperBrush)
            or nameof(ShellTheme.WorkersWallpaperOpacity)
            or nameof(ShellTheme.WorkersWashBrush)
            or nameof(ShellTheme.WorkersWallpaperWashOpacity))
            Sync();
    }

    private void OnSized(object? sender, SizeChangedEventArgs e) => UpdateGeometry(e.NewSize);

    // 四页打开时右栏列宽归零（右栏壁纸层不可见），由这里接管主区壁纸的 cover 摆位。
    private void UpdateGeometry(Size size)
    {
        if (size.Width > 0 && size.Height > 0)
            _theme.UpdateMainWallpaperGeometry(size.Width, size.Height);
    }

    private void Sync()
    {
        _base.Background = _theme.WorkersBgBrush;
        _layer.Background = _theme.WorkersWallpaperBrush;
        _layer.Opacity = _theme.WorkersWallpaperOpacity;
        _wash.Background = _theme.WorkersWashBrush;
        _wash.Opacity = _theme.WorkersWallpaperWashOpacity;
    }
}
