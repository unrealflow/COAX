using System.Threading;
using System.Threading.Tasks;
using Coax.Desktop.Services.Ui;

namespace Coax.Desktop.Services.Agent;

/// <summary>跨工作区会话搜索命中（只读磁盘摘要）。</summary>
public sealed record AgentSessionHit(
    string Workspace, string WorkspaceLabel, string SessionId, string Title, string? UpdatedAt);

/// <summary>
/// B1/B2 命令面的宿主入口：每条命令只在这里做参数→现有 ViewModel / Service 的接线，
/// 不复制业务逻辑。实现统一在 UI 线程执行（注册表负责封送）。
/// </summary>
public interface IAgentCommandHost
{
    IUiDispatcher Ui { get; }

    /// <summary>手动 <c>/compact</c>：与自动压缩同一策略。</summary>
    Task<AgentOutcome> CompactContextAsync(CancellationToken ct);

    // ── 会话 ──

    Task<AgentOutcome> SessionActivateAsync(string workspace, string sessionId, bool replay);

    Task<AgentOutcome> SessionCloseAsync(string? workspace, string sessionId);

    Task<AgentOutcome> SessionRenameAsync(string workspace, string sessionId, string title);

    Task<AgentOutcome> SessionSetPinnedAsync(string? workspace, string sessionId, bool? pinned);

    Task<AgentOutcome> SessionDeleteAsync(string workspace, string sessionId);

    Task<AgentOutcome> SessionRestoreAsync(string workspace, string sessionId, bool replay);

    /// <summary>跨工作区按标题 / id 搜索会话（只读磁盘摘要，不启动其它工作区运行时）。</summary>
    Task<AgentOutcome> SessionSearchAsync(string query, string? workspace, int limit);

    // ── Automation ──

    /// <summary>刷新自动化页数据（页面未挂载时只回读作业数）。</summary>
    AgentOutcome AutomationRefresh();

    /// <summary>单条作业的完整字段（含 prompt / task / script / input / precheck 等正文）。</summary>
    AgentOutcome AutomationGet(string id, string? workspace);

    /// <summary>
    /// 编辑作业：省略字段保持原值。<see cref="AgentAutomationEdit.Workspace"/> 只用于定位；
    /// 改目标工作区走 <see cref="AgentAutomationEdit.Target"/>，且目标必须与触发方式匹配。
    /// </summary>
    Task<AgentOutcome> AutomationEditAsync(AgentAutomationEdit edit);

    /// <summary>单条作业最近的跳过 / 失败原因与最近一次执行日志尾部。</summary>
    Task<AgentOutcome> AutomationLogsAsync(string id, string? workspace, int limit);

    /// <summary>读取宿主配置（白名单 <c>~/.chatacp/cron.json</c> / <c>coax-channels.jsonc</c>），返回前脱敏。</summary>
    AgentOutcome ConfigRead(string target);

    Task<AgentOutcome> AutomationDeleteAsync(string id, string? workspace);

    Task<AgentOutcome> AutomationSetEnabledAsync(string id, string? workspace, bool enabled);

    Task<AgentOutcome> AutomationRunAsync(string id, string? workspace);

    Task<AgentOutcome> AutomationValidateAsync(string? id, string? workspace, string? name, string? prompt,
        string? cron, string? scheduleKind);

    // ── 通知渠道 ──

    /// <summary>列出渠道（名称 / 类型 / 端点摘要 / 启用状态），不返回 secret。</summary>
    AgentOutcome NotificationChannelsList();

    /// <summary>按名称新增 / 更新渠道；省略字段保持原值。</summary>
    AgentOutcome NotificationChannelUpsert(string name, string? domain, string? webhook,
        string? signSecret, string? chatId, string? appId, string? appSecret, bool? enabled);

    AgentOutcome NotificationChannelDelete(string name);

    /// <summary>向指定渠道发一张测试卡片；返回 via / 耗时 / 脱敏错误。</summary>
    Task<AgentOutcome> NotificationChannelTestAsync(string name);

    // ── 工作流 ──

    AgentOutcome WorkflowList(string? workspace, string? storage, string? filter);

    Task<AgentOutcome> WorkflowRunAsync(string? workspace, string name, string? input);

    Task<AgentOutcome> WorkflowWaitAsync(string? workspace, string name, int timeoutMs);

    AgentOutcome WorkflowStop(string? workspace, string name);

    AgentOutcome WorkflowCreate(string? workspace, string name, string? storage);

    AgentOutcome WorkflowImport(string? workspace, string path);

    AgentOutcome WorkflowExport(string? workspace, string name);

    AgentOutcome WorkflowRename(string? workspace, string name, string newName);

    AgentOutcome WorkflowDelete(string? workspace, string name);

    /// <summary>校验脚本（Rhair 语法 / 元数据）；deep=true 额外检查动作与工具名。</summary>
    AgentOutcome WorkflowValidate(string? workspace, string name, bool deep);

    // ── TODO ──

    /// <summary>单条 TODO 详情（正文按 TodoPolicy 上限截断，附最近事件）。</summary>
    AgentOutcome TodoGet(string workspace, string id);

    /// <summary>
    /// 把 TODO 标为 Done：只执行条目自带的机器检查项，全部通过才落状态；
    /// 没有检查项返回 TODO_NO_EVIDENCE，任一失败返回 TODO_CHECK_FAILED 且状态不变。
    /// </summary>
    Task<AgentOutcome> TodoCompleteAsync(string workspace, string id, string? summary, CancellationToken ct);

    AgentOutcome TodoEdit(string workspace, string id, string? title, string? body, string? acceptance,
        string? checksJson, int? order);

    AgentOutcome TodoDelete(string workspace, string id);

    AgentOutcome TodoPause(string workspace, string id, string? reason);

    AgentOutcome TodoResume(string workspace, string id);

    AgentOutcome TodoCancel(string workspace, string id);

    AgentOutcome TodoMove(string workspace, string id, string direction, int steps);

    AgentOutcome TodoOpen(string? workspace);

    // ── 聊天 ──

    AgentOutcome ChatEdit(string? text, string? target);

    Task<AgentOutcome> ChatReplayAsync();

    /// <summary>写剪贴板并等待真实结果：占用 / 未挂载时返回失败，不报假成功。</summary>
    Task<AgentOutcome> ChatCopyAsync(string? target);

    Task<AgentOutcome> ChatKeepAsync();

    Task<AgentOutcome> ChatUndoAsync();

    AgentOutcome ChatDiff(string? file);

    /// <summary>把变更的 hunk 标为已接受；省略 index 时处理该文件全部 hunk。</summary>
    AgentOutcome ChatAcceptHunk(string? file, int? index);

    /// <summary>拒绝（撤回）变更的 hunk；省略 index 时处理该文件全部 hunk。</summary>
    Task<AgentOutcome> ChatRejectHunkAsync(string? file, int? index);

    /// <summary>清空会话流文本选区。</summary>
    AgentOutcome ChatClearSelection();

    // ── TODO 设置 ──

    /// <summary>写回 agents.json 的 todoAutopilot.enabled 并启动调度循环。</summary>
    AgentOutcome TodoSetAutopilot(bool enabled);
}
