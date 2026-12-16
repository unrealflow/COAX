using System.Threading;
using System.Threading.Tasks;
using Coax.Desktop.Services.Ui;

namespace Coax.Desktop.Services.Superagent;

/// <summary>
/// B1/B2 命令面的宿主入口：每条命令只在这里做参数→现有 ViewModel / Service 的接线，
/// 不复制业务逻辑。实现统一在 UI 线程执行（注册表负责封送）。
/// </summary>
public interface ISuperagentCommandHost
{
    IUiDispatcher Ui { get; }

    /// <summary>手动 <c>/compact</c>：与自动压缩同一策略。</summary>
    Task<SuperagentOutcome> CompactContextAsync(CancellationToken ct);

    // ── 会话 ──

    Task<SuperagentOutcome> SessionActivateAsync(string workspace, string sessionId, bool replay);

    Task<SuperagentOutcome> SessionCloseAsync(string? workspace, string sessionId);

    Task<SuperagentOutcome> SessionRenameAsync(string workspace, string sessionId, string title);

    Task<SuperagentOutcome> SessionSetPinnedAsync(string? workspace, string sessionId, bool? pinned);

    Task<SuperagentOutcome> SessionDeleteAsync(string workspace, string sessionId);

    Task<SuperagentOutcome> SessionRestoreAsync(string workspace, string sessionId, bool replay);

    // ── Automation ──

    Task<SuperagentOutcome> AutomationEditAsync(string id, string? workspace, string? name, string? prompt,
        string? cron, string? scheduleKind, bool? enabled);

    Task<SuperagentOutcome> AutomationDeleteAsync(string id, string? workspace);

    Task<SuperagentOutcome> AutomationSetEnabledAsync(string id, string? workspace, bool enabled);

    Task<SuperagentOutcome> AutomationRunAsync(string id, string? workspace);

    Task<SuperagentOutcome> AutomationValidateAsync(string? id, string? workspace, string? name, string? prompt,
        string? cron, string? scheduleKind);

    // ── 工作流 ──

    SuperagentOutcome WorkflowList(string? workspace, string? storage, string? filter);

    Task<SuperagentOutcome> WorkflowRunAsync(string? workspace, string name, string? input);

    Task<SuperagentOutcome> WorkflowWaitAsync(string? workspace, string name, int timeoutMs);

    SuperagentOutcome WorkflowStop(string? workspace, string name);

    SuperagentOutcome WorkflowCreate(string? workspace, string name, string? storage);

    SuperagentOutcome WorkflowImport(string? workspace, string path);

    SuperagentOutcome WorkflowExport(string? workspace, string name);

    SuperagentOutcome WorkflowRename(string? workspace, string name, string newName);

    SuperagentOutcome WorkflowDelete(string? workspace, string name);

    // ── TODO ──

    SuperagentOutcome TodoEdit(string workspace, string id, string? title, string? body, string? acceptance,
        string? checksJson, int? order);

    SuperagentOutcome TodoDelete(string workspace, string id);

    SuperagentOutcome TodoPause(string workspace, string id, string? reason);

    SuperagentOutcome TodoResume(string workspace, string id);

    SuperagentOutcome TodoCancel(string workspace, string id);

    SuperagentOutcome TodoMove(string workspace, string id, string direction, int steps);

    SuperagentOutcome TodoOpen(string? workspace);

    // ── 聊天 ──

    SuperagentOutcome ChatEdit(string? text, string? target);

    Task<SuperagentOutcome> ChatReplayAsync();

    /// <summary>写剪贴板并等待真实结果：占用 / 未挂载时返回失败，不报假成功。</summary>
    Task<SuperagentOutcome> ChatCopyAsync(string? target);

    Task<SuperagentOutcome> ChatKeepAsync();

    Task<SuperagentOutcome> ChatUndoAsync();

    SuperagentOutcome ChatDiff(string? file);
}
