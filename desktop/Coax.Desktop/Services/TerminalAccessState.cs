namespace Coax.Desktop.Services;

/// <summary>
/// agent 终端读取开关的共享可变状态（B1-2 / S-04）：<see cref="WorkspaceRuntime"/> 持有一份，
/// <see cref="HostToolBridge"/> 与 <see cref="McpBridge"/> / <see cref="McpToolSurface"/> 读同一份实时值，
/// 设置页切换后 <c>tools/list</c> 与 <c>tools/call</c>（含 <see cref="HostToolBridge.EffectiveToolNames"/> 与
/// <see cref="McpToolSurface.ToolEnabled"/>）立即同口径生效；<c>/health</c> 与 <c>/</c> 只回 <c>{"ok":true}</c>，不随开关变化。
/// </summary>
public sealed class TerminalAccessState
{
    private volatile bool _snapshot = true;
    private volatile bool _history;

    /// <summary>agents.json 的「agent 可读取当前终端」开关（P3，默认开）。</summary>
    public bool Snapshot
    {
        get => _snapshot;
        set => _snapshot = value;
    }

    /// <summary>OSC 133 命令历史开关（P4，默认关）。</summary>
    public bool History
    {
        get => _history;
        set => _history = value;
    }
}
