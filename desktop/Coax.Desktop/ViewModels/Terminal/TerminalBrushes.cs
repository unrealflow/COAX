using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;

namespace Coax.Desktop.ViewModels;

/// <summary>终端主题画刷缓存与解析（U-06 自 TerminalViewModel 拆出的静态辅助，行为等价）。</summary>
internal static class TerminalBrushes
{
    private static readonly Dictionary<int, UiBrush> BrushCache = new();

    internal static UiBrush? FgOf(VtScreen screen, int v)
    {
        if (v == VtScreen.Default)
            return screen.DefaultForeground is { } fg
                ? RgbBrush(fg.R, fg.G, fg.B)
                : TerminalThemeDefaults.Foreground;
        if (!VtScreen.IsRgb(v, out _, out _, out _) && screen.TryPaletteOverride(v, out var custom))
            return RgbBrush(custom.R, custom.G, custom.B);
        return BrushOf(v);
    }

    internal static UiBrush? BgOf(VtScreen screen, int v)
    {
        if (v == VtScreen.Default)
            return screen.DefaultBackground is { } bg ? RgbBrush(bg.R, bg.G, bg.B) : null; // 否则保持终端底色
        if (!VtScreen.IsRgb(v, out _, out _, out _) && screen.TryPaletteOverride(v, out var custom))
            return RgbBrush(custom.R, custom.G, custom.B);
        return BrushOf(v);
    }

    private static UiBrush RgbBrush(byte r, byte g, byte b)
    {
        var key = (0x1000000) | (r << 16) | (g << 8) | b;
        lock (BrushCache)
        {
            if (BrushCache.TryGetValue(key, out var cached)) return cached;
            var brush = UiPaint.Solid(UiColor.FromRgb(r, g, b));
            BrushCache[key] = brush;
            return brush;
        }
    }

    private static UiBrush BrushOf(int v)
    {
        lock (BrushCache)
        {
            if (BrushCache.TryGetValue(v, out var cached)) return cached;
            UiBrush b;
            if (VtScreen.IsRgb(v, out var r, out var g, out var bb))
                b = UiPaint.Solid(UiColor.FromRgb(r, g, bb));
            else
            {
                var (pr, pg, pb) = VtScreen.Palette(v);
                b = UiPaint.Solid(UiColor.FromRgb(pr, pg, pb));
            }
            BrushCache[v] = b;
            return b;
        }
    }
}
