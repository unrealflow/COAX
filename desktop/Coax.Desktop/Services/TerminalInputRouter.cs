using Avalonia.Input;

namespace Coax.Desktop.Services;

/// <summary>路由后的输入动作：面板按它执行本地 UI 操作或把文本写回 PTY。</summary>
public enum TerminalInputAction
{
    /// <summary>不归终端处理，交回输入法 / 其它控件。</summary>
    PassThrough,

    /// <summary>把 <see cref="TerminalInputRoute.Payload"/> 原样写回 PTY。</summary>
    SendText,

    /// <summary>有选中就复制，否则发中断（Ctrl+C，VS Code / WT 语义）。</summary>
    CopyOrInterrupt,

    Paste,
    ToggleSearch,
    ClearScreen,
    Kill,
    JumpPreviousPrompt,
    JumpNextPrompt,
    ScrollHome,
    ScrollEnd,
    PageUp,
    PageDown,

    /// <summary>已消费但不产生副作用（修饰键自按下等）。</summary>
    Consumed,
}

/// <summary>一次按键路由结果。</summary>
public readonly record struct TerminalInputRoute(TerminalInputAction Action, string? Payload = null)
{
    public bool Handled => Action is not TerminalInputAction.PassThrough;
}

/// <summary>
/// 终端按键路由（R0）：把「哪些键归终端、对应发什么」从面板事件处理里抽出来。
/// 面板只执行 <see cref="TerminalInputAction"/>；VT 序列映射仍在 <see cref="TerminalKeys"/>。
/// </summary>
public static class TerminalInputRouter
{
    /// <summary>Ctrl+字母对应的控制字符（0x01–0x1A）。</summary>
    public static string ControlChar(Key key) => ((char)((int)key - (int)Key.A + 1)).ToString();

    /// <summary>
    /// 路由一次按键。<paramref name="hasSelection"/> 只影响 Ctrl+C（复制还是中断）；
    /// 其余分支与 VS Code 终端一致：滚动/搜索/粘贴/结束进程走本地动作。
    /// </summary>
    public static TerminalInputRoute Route(Key key, KeyModifiers modifiers, bool hasSelection,
        IReadOnlyDictionary<string, string>? sendSequences = null)
    {
        var ctrl = (modifiers & KeyModifiers.Control) != 0;
        var shift = (modifiers & KeyModifiers.Shift) != 0;
        var alt = (modifiers & KeyModifiers.Alt) != 0;

        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift
            or Key.LeftAlt or Key.RightAlt or Key.None)
            return new TerminalInputRoute(TerminalInputAction.Consumed);

        // 用户 sendSequence 优先于内置键位：显式绑定 ctrl+c 时应按用户序列发送。
        if (sendSequences is { Count: > 0 } &&
            sendSequences.TryGetValue(Chord(key, modifiers), out var custom) && custom.Length > 0)
            return new TerminalInputRoute(TerminalInputAction.SendText, custom);

        // Ctrl+C：有选中先复制，无选中才发中断。
        if (ctrl && !shift && key == Key.C)
            return new TerminalInputRoute(TerminalInputAction.CopyOrInterrupt, "\x03");

        if (ctrl && shift && key == Key.F) return new TerminalInputRoute(TerminalInputAction.ToggleSearch);
        if (ctrl && shift && key == Key.C) return new TerminalInputRoute(TerminalInputAction.CopyOrInterrupt);
        if (ctrl && key == Key.V) return new TerminalInputRoute(TerminalInputAction.Paste);
        if (ctrl && !shift && key == Key.L) return new TerminalInputRoute(TerminalInputAction.ClearScreen, "\x0c");
        if (ctrl && shift && key == Key.K) return new TerminalInputRoute(TerminalInputAction.Kill);
        if (ctrl && shift && key == Key.Up) return new TerminalInputRoute(TerminalInputAction.JumpPreviousPrompt);
        if (ctrl && shift && key == Key.Down) return new TerminalInputRoute(TerminalInputAction.JumpNextPrompt);
        if (ctrl && key == Key.Home) return new TerminalInputRoute(TerminalInputAction.ScrollHome);
        if (ctrl && key == Key.End) return new TerminalInputRoute(TerminalInputAction.ScrollEnd);
        if (shift && key == Key.PageUp) return new TerminalInputRoute(TerminalInputAction.PageUp);
        if (shift && key == Key.PageDown) return new TerminalInputRoute(TerminalInputAction.PageDown);

        if (ctrl && !shift && !alt && key >= Key.A && key <= Key.Z)
            return new TerminalInputRoute(TerminalInputAction.SendText, ControlChar(key));

        var sequence = TerminalKeys.Map(key, modifiers);
        return sequence is null
            ? new TerminalInputRoute(TerminalInputAction.PassThrough)
            : new TerminalInputRoute(TerminalInputAction.SendText, sequence);
    }

    /// <summary>
    /// 粘贴文本的终端化：换行统一成 CR；括号粘贴开启时用 <c>ESC[200~ … ESC[201~</c> 包裹。
    /// </summary>
    public static string Paste(string text, bool bracketed)
    {
        var normalized = text.Replace("\r\n", "\r").Replace('\n', '\r');
        return bracketed ? "\x1b[200~" + normalized + "\x1b[201~" : normalized;
    }

    /// <summary>键位规范名（<c>ctrl+shift+k</c>），用于 <c>sendSequence</c> 配置匹配。</summary>
    public static string Chord(Key key, KeyModifiers modifiers)
    {
        var parts = new List<string>(4);
        if ((modifiers & KeyModifiers.Control) != 0) parts.Add("ctrl");
        if ((modifiers & KeyModifiers.Alt) != 0) parts.Add("alt");
        if ((modifiers & KeyModifiers.Shift) != 0) parts.Add("shift");
        if ((modifiers & KeyModifiers.Meta) != 0) parts.Add("meta");
        parts.Add(key.ToString().ToLowerInvariant());
        return string.Join('+', parts);
    }
}
