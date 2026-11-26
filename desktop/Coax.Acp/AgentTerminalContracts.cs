namespace Coax.Acp;

/// <summary>agent 终端命令的终态（与桌面层 <c>AgentTerminals</c> 的状态一一对应）。</summary>
public enum AgentTerminalOutcome
{
    Running = 0,
    Exited = 1,
    Failed = 2,
    Killed = 3,
    TimedOut = 4,
}

/// <summary>
/// 一条 agent 终端命令的开始元数据。ACP 只描述进程事件，不携带任何 UI 类型：
/// 桌面层的窗口级注册表收到后自行决定投影（条目、条带、页头计数）。
/// </summary>
public sealed class AgentTerminalStartInfo
{
    /// <summary><c>run_terminal</c> | <c>terminal_create</c>。</summary>
    public required string Origin { get; init; }

    public required string Command { get; init; }

    public required string Cwd { get; init; }

    /// <summary>ACP 桥内的原 id（<c>term-N</c>）；<c>run_terminal</c> 为空。</summary>
    public string? AcpTerminalId { get; init; }

    public string? SessionId { get; init; }

    public string? WorkspaceId { get; init; }

    public string? WorkspaceName { get; init; }

    /// <summary>
    /// agent 对这条命令的「使用描述」（ChatACP 的 <c>description</c>）。条目名优先用它，
    /// 没有时退回程序名，见 <c>TerminalEntryNaming</c>。
    /// </summary>
    public string? Description { get; init; }
}

/// <summary>
/// 注册表发给采集端（<c>run_terminal</c> / ACP 终端桥）的句柄：
/// 追加输出、挂停止回调、上报终态。实现方保证跨线程安全。
/// </summary>
public interface IAgentTerminalHandle
{
    string Id { get; }

    /// <summary>追加输出（原文，不做 ANSI 清洗；清洗只在 UI 显示层发生）。</summary>
    void Append(string text);

    /// <summary>
    /// 挂停止回调：用户点「停止」时由注册表调用；重复挂覆盖旧值。
    /// 返回 <c>false</c> 表示停止请求投递失败（进程已不可控），注册表据此撤回「正在停止」
    /// 并允许再次点停止，避免把「杀不动」显示成「已中止」。
    /// </summary>
    void SetStop(Func<bool> stop);

    /// <summary>上报终态（只生效一次；迟到调用被忽略）。</summary>
    void Complete(int? exitCode, AgentTerminalOutcome outcome);
}

/// <summary>ACP 侧可接收的窄接口；为 null 时保持原有行为（不记录任何终端条目）。</summary>
public interface IAgentTerminalSink
{
    IAgentTerminalHandle? Begin(AgentTerminalStartInfo info);
}
