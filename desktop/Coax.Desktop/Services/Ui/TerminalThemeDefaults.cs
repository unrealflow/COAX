namespace Coax.Desktop.Services.Ui;

/// <summary>
/// 终端默认前景 / 光标 / 匹配高亮：跟随工作台主题包（第二主题），与终端渲染层解耦。
/// 主题侧只写颜色，渲染侧读句柄；两边都不需要对方类型。
/// </summary>
public static class TerminalThemeDefaults
{
    /// <summary>默认前景（主题切换时由 <c>ShellTheme</c> 改写）。</summary>
    public static UiBrush Foreground { get; private set; } = UiPaint.Solid(UiColor.Parse("#d4d4d4"));

    /// <summary>文本选区底色。</summary>
    public static UiBrush Selection { get; } = UiPaint.Solid(UiColor.FromArgb(0x59, 0x3B, 0x82, 0xF6));

    /// <summary>搜索命中底色。</summary>
    public static UiBrush Match { get; } = UiPaint.Solid(UiColor.FromArgb(0x66, 0xE5, 0xC0, 0x7B));

    /// <summary>光标块 / 光标下的字 / 失焦光标。</summary>
    public static UiBrush Cursor { get; private set; } = UiPaint.Solid(UiColor.FromRgb(0xD4, 0xD4, 0xD4));

    public static UiBrush CursorText { get; private set; } = UiPaint.Solid(UiColor.FromRgb(0x1E, 0x1E, 0x1E));

    public static UiBrush UnfocusedCursor { get; private set; } =
        UiPaint.Solid(UiColor.FromArgb(0x50, 0xD4, 0xD4, 0xD4));

    /// <summary>按主题前景重算默认字色与光标配色（亮底用深色块，暗底用浅色块）。</summary>
    public static void SetForeground(UiColor color)
    {
        Foreground = UiPaint.Solid(color);
        var light = color.R * 0.299 + color.G * 0.587 + color.B * 0.114 >= 140;
        var block = light ? UiColor.Parse("#1e1e1e") : UiColor.Parse("#e6e6e6");
        Cursor = UiPaint.Solid(block);
        CursorText = UiPaint.Solid(light ? UiColor.Parse("#f2f2f2") : UiColor.Parse("#1e1e1e"));
        UnfocusedCursor = UiPaint.Solid(UiColor.FromArgb(0x55, block.R, block.G, block.B));
    }
}
