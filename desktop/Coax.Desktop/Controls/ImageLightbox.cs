using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Coax.Desktop.Services;

namespace Coax.Desktop.Controls;

/// <summary>
/// 全窗图片灯箱：把图片放到窗口 OverlayLayer 顶层，点背景、按 Esc 或「关闭」收起。
/// Markdown 图片与 composer 待发送缩略图共用同一条路径。
/// </summary>
public static class ImageLightbox
{
    public static bool Show(TopLevel? top, IImage? source, string? path = null)
    {
        if (top is null || source is null) return false;
        var layer = OverlayLayer.GetOverlayLayer(top);
        if (layer is null) return false;
        // 按图持有：灯箱打开期间，对应的缓存位图不淘汰、不释放。
        var state = new LightboxState { Lease = path is null ? null : ImageDecoder.AcquireByPath(path) };

        var picture = new Image
        {
            Source = source,
            Stretch = Stretch.Uniform,
            Margin = new Thickness(48, 56, 48, 40),
        };
        var close = new Button
        {
            Content = "Close (Esc)",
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
            Tag = state,
        };
        void Hide()
        {
            // 先隐藏再摘除，让 FocusTrap 收到 IsVisible 变化并把焦点还给打开前的元素。
            if (overlay.Parent is null) return;
            overlay.IsVisible = false;
            layer.Children.Remove(overlay);
            if (state.Lease is not null) ImageDecoder.NoteLightboxClose();
            state.Lease?.Dispose();
            state.Lease = null;
        }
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
        if (state.Lease is not null) ImageDecoder.NoteLightboxOpen();
        FocusTrap.Attach(overlay);
        overlay.Focus();
        return true;
    }

    /// <summary>灯箱持有状态：关闭时归还对应图片的缓存租约。</summary>
    private sealed class LightboxState
    {
        public ImageDecoder.ImageLease? Lease;
    }

    private static Border? TopOverlay(TopLevel? top) =>
        top is null
            ? null
            : OverlayLayer.GetOverlayLayer(top)?.Children.OfType<Border>()
                .LastOrDefault(b => b.Tag is LightboxState);

    /// <summary>顶层是否有打开的灯箱。</summary>
    public static bool IsOpen(TopLevel? top) => TopOverlay(top) is not null;

    /// <summary>
    /// 关掉最上面的灯箱。窗口的 Esc 在隧道段先跑，这里给窗口一个入口，避免灯箱收不到 Esc。
    /// </summary>
    public static bool CloseTop(TopLevel? top)
    {
        if (TopOverlay(top) is not { } overlay) return false;
        if (overlay.Parent is null) return false;
        overlay.IsVisible = false;
        OverlayLayer.GetOverlayLayer(top!)?.Children.Remove(overlay);
        if (overlay.Tag is LightboxState state)
        {
            if (state.Lease is not null) ImageDecoder.NoteLightboxClose();
            state.Lease?.Dispose();
            state.Lease = null;
        }
        return true;
    }
}
