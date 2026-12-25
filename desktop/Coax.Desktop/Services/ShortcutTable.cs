using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Input;

namespace Coax.Desktop.Services;

/// <summary>快捷键作用域：决定快捷键浮层的分组，也用来区分同名键位的分区（如 Ctrl+Shift+F 的文件树 / 终端）。</summary>
public enum ShortcutScope
{
    Global,
    Session,
    Composer,
    Files,
    Viewer,
    Terminal,
}

/// <summary>命令面板可显示键位的命令（与 <c>CommandItem</c> 绑定，键位取自单一快捷键表）。</summary>
public enum ShortcutCommand
{
    NewSession,
    RestartAgent,
    SessionHistory,
    Settings,
    Inspector,
    ToggleThinking,
}

/// <summary>快捷键由谁处理：窗口隧道 <c>OnKeyDown</c> 或文件查看器 <c>OnPanelKeyDown</c>。</summary>
public enum ShortcutHandler
{
    Window,
    Viewer,
}

/// <summary>快捷键标识：处理分支用 <see cref="ShortcutTable.Is(KeyEventArgs, ShortcutId)"/> 引用同一份键位定义。</summary>
public enum ShortcutId
{
    // 全局
    QuickOpen,
    Palette,
    SessionHistory,
    NewSession,
    RestartAgent,
    ToggleSidebar,
    ToggleDetails,
    ToggleWorkbench,
    Inspector,
    TerminalPane,
    Settings,
    ShortcutsHelp,
    PrevWorkspace,
    NextWorkspace,
    Dismiss,
    // 会话与折叠
    SwitchSession,
    FoldCycle,
    FoldAll,
    ExpandTarget,
    CollapseTarget,
    ToggleAllThinking,
    ToggleThinkingVisibility,
    ToggleRaw,
    ToggleUnread,
    // 输入框
    Send,
    SendNow,
    Orchestrate,
    // 文件与查看器
    OpenFilesPane,
    SearchFileTree,
    ViewerFind,
    ViewerCopyAll,
    // 终端
    TerminalSearch,
    TerminalSearchNext,
    TerminalSearchPrevious,
    TerminalPrevCommand,
    TerminalNextCommand,
}

public sealed record ShortcutChord(Key Key, KeyModifiers Modifiers);

public sealed record ShortcutEntry(
    ShortcutId Id,
    ShortcutScope Scope,
    string Keys,
    string Action,
    ShortcutHandler Handler,
    IReadOnlyList<ShortcutChord> Chords,
    ShortcutCommand? Command = null)
{
    /// <summary>Ctrl+1..9 这类区间键：由 <see cref="ShortcutTable.TrySessionDigit"/> 统一判定。</summary>
    public bool DigitRange { get; init; }
}

/// <summary>
/// X-04：单一快捷键数据源。快捷键一览（<c>ShortcutCatalog</c> 投影）、命令面板键位列与
/// <c>MainWindow.OnKeyDown</c> / <c>FileViewerPanel.OnPanelKeyDown</c> 的键位判定都引用这里；
/// 修改键位只改这一处，<c>ShortcutTableTests</c> 校验表与处理分支双向一致。
/// </summary>
public static class ShortcutTable
{
    private static ShortcutChord Chord(Key key, KeyModifiers modifiers = KeyModifiers.None) => new(key, modifiers);

    private static ShortcutChord[] Ctrl(Key key) => [Chord(key, KeyModifiers.Control)];

    private static ShortcutChord[] CtrlShift(Key key) => [Chord(key, KeyModifiers.Control | KeyModifiers.Shift)];

    private static ShortcutChord[] EnterPair(KeyModifiers modifiers) =>
        [Chord(Key.Enter, modifiers), Chord(Key.Return, modifiers)];

    public static IReadOnlyList<ShortcutEntry> Entries { get; } =
    [
        // ── 全局 ──
        new(ShortcutId.QuickOpen, ShortcutScope.Global, "Ctrl+P",
            "Quick open file (recent / agent-touched first)", ShortcutHandler.Window, Ctrl(Key.P)),
        new(ShortcutId.Palette, ShortcutScope.Global, "Ctrl+K",
            "Command palette", ShortcutHandler.Window, Ctrl(Key.K)),
        new(ShortcutId.SessionHistory, ShortcutScope.Global, "Ctrl+H",
            "Session history", ShortcutHandler.Window, Ctrl(Key.H), ShortcutCommand.SessionHistory),
        new(ShortcutId.NewSession, ShortcutScope.Global, "Ctrl+N",
            "New session", ShortcutHandler.Window, Ctrl(Key.N), ShortcutCommand.NewSession),
        new(ShortcutId.RestartAgent, ShortcutScope.Global, "Ctrl+R",
            "Restart agent (passes to terminal when the terminal is focused)", ShortcutHandler.Window, Ctrl(Key.R), ShortcutCommand.RestartAgent),
        new(ShortcutId.ToggleSidebar, ShortcutScope.Global, "Ctrl+B",
            "Toggle left sidebar", ShortcutHandler.Window, Ctrl(Key.B)),
        new(ShortcutId.ToggleDetails, ShortcutScope.Global, "Ctrl+Alt+B",
            "Toggle Details pane", ShortcutHandler.Window,
            [Chord(Key.B, KeyModifiers.Control | KeyModifiers.Alt)]),
        new(ShortcutId.ToggleWorkbench, ShortcutScope.Global, "Ctrl+W",
            "Workbench panel (passes to terminal when the terminal is focused)", ShortcutHandler.Window, Ctrl(Key.W)),
        new(ShortcutId.Inspector, ShortcutScope.Global, "Ctrl+I",
            "Message inspector", ShortcutHandler.Window, Ctrl(Key.I), ShortcutCommand.Inspector),
        new(ShortcutId.TerminalPane, ShortcutScope.Global, "Ctrl+`",
            "Terminal panel", ShortcutHandler.Window, Ctrl(Key.Oem3)),
        new(ShortcutId.Settings, ShortcutScope.Global, "Ctrl+,",
            "Settings", ShortcutHandler.Window, Ctrl(Key.OemComma), ShortcutCommand.Settings),
        new(ShortcutId.ShortcutsHelp, ShortcutScope.Global, "Ctrl+/",
            "Keyboard shortcuts", ShortcutHandler.Window, [Chord(Key.Oem2, KeyModifiers.Control), Chord(Key.Divide, KeyModifiers.Control)]),
        new(ShortcutId.PrevWorkspace, ShortcutScope.Global, "Ctrl+Shift+[",
            "Previous workspace", ShortcutHandler.Window, CtrlShift(Key.Oem4)),
        new(ShortcutId.NextWorkspace, ShortcutScope.Global, "Ctrl+Shift+]",
            "Next workspace", ShortcutHandler.Window, CtrlShift(Key.Oem6)),
        new(ShortcutId.Dismiss, ShortcutScope.Global, "Esc",
            "Close overlay / current Details pane tab", ShortcutHandler.Window, [Chord(Key.Escape)]),

        // ── 会话与折叠 ──
        new(ShortcutId.SwitchSession, ShortcutScope.Session, "Ctrl+1..9",
            "Switch open session", ShortcutHandler.Window, []) { DigitRange = true },
        new(ShortcutId.FoldCycle, ShortcutScope.Session, "E",
            "Fold current row (last clicked)", ShortcutHandler.Window, [Chord(Key.E)]),
        new(ShortcutId.FoldAll, ShortcutScope.Session, "Shift+E",
            "Fold / unfold all", ShortcutHandler.Window, [Chord(Key.E, KeyModifiers.Shift)]),
        new(ShortcutId.ExpandTarget, ShortcutScope.Session, "l / →",
            "Expand current row", ShortcutHandler.Window, [Chord(Key.L), Chord(Key.Right)]),
        new(ShortcutId.CollapseTarget, ShortcutScope.Session, "h / ←",
            "Collapse current row", ShortcutHandler.Window, [Chord(Key.H), Chord(Key.Left)]),
        new(ShortcutId.ToggleAllThinking, ShortcutScope.Session, "Ctrl+E",
            "Expand / collapse all thinking (sticky per session)", ShortcutHandler.Window, Ctrl(Key.E)),
        new(ShortcutId.ToggleThinkingVisibility, ShortcutScope.Session, "Ctrl+Shift+H",
            "Show / hide thinking", ShortcutHandler.Window, CtrlShift(Key.H), ShortcutCommand.ToggleThinking),
        new(ShortcutId.ToggleRaw, ShortcutScope.Session, "r",
            "Toggle raw Markdown of the assistant message (click the row first)", ShortcutHandler.Window, [Chord(Key.R)]),
        new(ShortcutId.ToggleUnread, ShortcutScope.Session, "Ctrl+Shift+U",
            "Mark current session read / unread", ShortcutHandler.Window, CtrlShift(Key.U)),

        // ── 输入框 ──
        new(ShortcutId.Send, ShortcutScope.Composer, "Enter",
            "Send message (Shift+Enter for a newline)", ShortcutHandler.Window, EnterPair(KeyModifiers.None)),
        new(ShortcutId.SendNow, ShortcutScope.Composer, "Ctrl+Enter",
            "Send current input now", ShortcutHandler.Window, EnterPair(KeyModifiers.Control)),
        new(ShortcutId.Orchestrate, ShortcutScope.Composer, "Ctrl+Shift+Enter",
            "Orchestrate (primary task direct + secondary tasks in parallel + review gate)", ShortcutHandler.Window,
            EnterPair(KeyModifiers.Control | KeyModifiers.Shift)),

        // ── 文件与查看器 ──
        new(ShortcutId.OpenFilesPane, ShortcutScope.Files, "Ctrl+Shift+E",
            "Files pane (explorer + viewer)", ShortcutHandler.Window, CtrlShift(Key.E)),
        new(ShortcutId.SearchFileTree, ShortcutScope.Files, "Ctrl+Shift+F",
            "Search file tree (searches the current terminal when the terminal is focused)", ShortcutHandler.Window, CtrlShift(Key.F)),
        new(ShortcutId.ViewerFind, ShortcutScope.Viewer, "Ctrl+F",
            "Find in file (when the file viewer has focus)", ShortcutHandler.Viewer, Ctrl(Key.F)),
        new(ShortcutId.ViewerCopyAll, ShortcutScope.Viewer, "Ctrl+Shift+C",
            "Copy entire file viewer contents", ShortcutHandler.Viewer, CtrlShift(Key.C)),

        // ── 终端 ──
        new(ShortcutId.TerminalSearch, ShortcutScope.Terminal, "Ctrl+Shift+F",
            "Search current terminal tab (terminal focused)", ShortcutHandler.Window, CtrlShift(Key.F)),
        new(ShortcutId.TerminalSearchNext, ShortcutScope.Terminal, "F3",
            "Find next in terminal", ShortcutHandler.Window, [Chord(Key.F3)]),
        new(ShortcutId.TerminalSearchPrevious, ShortcutScope.Terminal, "Shift+F3",
            "Find previous in terminal", ShortcutHandler.Window, [Chord(Key.F3, KeyModifiers.Shift)]),
        new(ShortcutId.TerminalPrevCommand, ShortcutScope.Terminal, "Ctrl+Shift+↑",
            "Jump to previous command block (terminal)", ShortcutHandler.Window,
            [Chord(Key.Up, KeyModifiers.Control | KeyModifiers.Shift)]),
        new(ShortcutId.TerminalNextCommand, ShortcutScope.Terminal, "Ctrl+Shift+↓",
            "Jump to next command block (terminal)", ShortcutHandler.Window,
            [Chord(Key.Down, KeyModifiers.Control | KeyModifiers.Shift)]),
    ];

    private static readonly Dictionary<ShortcutId, ShortcutEntry> ById =
        Entries.ToDictionary(entry => entry.Id);

    private static readonly Dictionary<ShortcutCommand, string> CommandKeys =
        Entries.Where(entry => entry.Command is not null)
            .ToDictionary(entry => entry.Command!.Value, entry => entry.Keys);

    /// <summary>该命令在命令面板行里显示的键位；没有对应快捷键时返回空串。</summary>
    public static string KeysFor(ShortcutCommand command) =>
        CommandKeys.TryGetValue(command, out var keys) ? keys : "";

    /// <summary>按键事件是否命中表中该条目的键位（忽略 Meta / Windows 修饰键）。</summary>
    public static bool Is(KeyEventArgs e, ShortcutId id) => Is(e.Key, e.KeyModifiers, id);

    public static bool Is(Key key, KeyModifiers modifiers, ShortcutId id)
    {
        if (!ById.TryGetValue(id, out var entry)) return false;
        var effective = modifiers & (KeyModifiers.Control | KeyModifiers.Shift | KeyModifiers.Alt);
        foreach (var chord in entry.Chords)
        {
            if (chord.Key == key && chord.Modifiers == effective) return true;
        }
        return false;
    }

    /// <summary>Ctrl+1..9：命中时返回 0..8 的页签序号。</summary>
    public static bool TrySessionDigit(KeyEventArgs e, out int index)
    {
        index = -1;
        if ((e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Shift | KeyModifiers.Alt)) != KeyModifiers.Control)
            return false;
        if (e.Key < Key.D1 || e.Key > Key.D9) return false;
        index = e.Key - Key.D1;
        return true;
    }
}
