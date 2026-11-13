using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace Coax.Desktop.Controls;

/// <summary>
/// 全窗图片灯箱：把图片放到窗口 OverlayLayer 顶层，点背景、按 Esc 或「关闭」收起。
/// Markdown 图片与 composer 待发送缩略图共用同一条路径。
/// </summary>
public static class ImageLightbox
{
    public static bool Show(TopLevel? top, IImage? source)
    {
        if (top is null || source is null) return false;
        var layer = OverlayLayer.GetOverlayLayer(top);
        if (layer is null) return false;

        var picture = new Image
        {
            Source = source,
            Stretch = Stretch.Uniform,
            Margin = new Thickness(48, 56, 48, 40),
        };
        var close = new Button
        {
            Content = "关闭 (Esc)",
            Classes = { "miniBtn" },
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(16),
        };
        var panel = new Panel();
        panel.Children.Add(picture);
        panel.Children.Add(close);

        var overlay = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#D9000000")),
            Child = panel,
            Focusable = true,
            ZIndex = 200,
        };
        void Hide() => layer.Children.Remove(overlay);
        close.Click += (_, _) => Hide();
        overlay.PointerPressed += (_, e) =>
        {
            if (ReferenceEquals(e.Source, overlay)) Hide();
        };
        overlay.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Hide();
        };
        layer.Children.Add(overlay);
        overlay.Focus();
        return true;
    }
}
