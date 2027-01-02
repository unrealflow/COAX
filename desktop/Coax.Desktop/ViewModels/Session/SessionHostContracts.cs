using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Coax.Acp;
using Coax.Desktop.Services;

namespace Coax.Desktop.ViewModels;

// B4-2：ISessionControllerHost 按职责收窄为五个内聚接口（名称沿用复核方案）；
// 复合接口保持原签名与继承关系，SessionHostAdapter / Spike stub / DispatchProxy 替身无需改动。

/// <summary>B4-2 窄接口：更新区：把更新 / 回放收尾 / 排队投递应用到会话。</summary>
public interface ISessionUpdateSink
{
    /// <summary>把一条更新应用到该会话（渲染成行 / 更新状态）。</summary>
    void ApplyUpdate(SessionRuntime runtime, GrokUpdate update);

    /// <summary>回放收尾：把尚未关闭的思考按会话粘性态收尾。</summary>
    void FinishReplayThought(SessionRuntime runtime);

    /// <summary>按当前窗口重建会话流（回放收尾时一次完成）。</summary>
    void RebuildDisplayWindow(SessionRuntime runtime);

    /// <summary>载入历史时尾页不足 3 个用户回合：从更早的 Grok 页补齐（最多 4 页）。</summary>
    void BackfillLoadedHistory(SessionRuntime runtime, int desiredUserTurns);

    /// <summary>回放收尾后的界面补做（轨迹重算 / 滚动到底 / 空态刷新），仅活动会话需要。</summary>
    void AfterReplay(SessionRuntime runtime);

    /// <summary>活动会话的排队消息列表有变化。</summary>
    void RefreshQueued();

    /// <summary>
    /// 把一条排队消息发到它自己的会话；返回值表示消息已被消费 / 处理（可出队），不保证开启回合：
    /// 空消息 / 图片超预算结算返回 true，忙碌 / 重连竞态返回 false（消息保留队首）。
    /// </summary>
    Task<bool> SendQueuedAsync(SessionRuntime runtime, QueuedMessage message);
}

/// <summary>B4-2 窄接口：诊断区：排空异常、积压告警、日志与报文归档。</summary>
public interface ISessionDiagnostics
{
    /// <summary>排空异常入口（日志 / 会话失败态）。</summary>
    void LogUpdateFlushError(SessionRuntime runtime, Exception ex);

    /// <summary>积压过深告警（每次积压只记一次）。</summary>
    void LogBacklog(SessionRuntime runtime);

    /// <summary>按需建立报文归档器。</summary>
    void EnsureWireLog();

    /// <summary>取证钩子：把 <c>--attach</c> 指定的路径插进输入框。</summary>
    void InsertAttachedPathIfRequested();

    /// <summary>后台线程写日志的线程安全入口。</summary>
    void PostAgentLog(string message);

    /// <summary>进程隔离降级（宿主缺失 / 启动失败）：界面 toast 与日志都必须可见。</summary>
    void OnHostTransportFallback(string reason);
}

/// <summary>B4-2 窄接口：leader 归属区：前台活动标记与共享后端属主登记 / 释放。</summary>
public interface ISessionLeaderHost
{
    /// <summary>该会话是否正在前台显示。</summary>
    bool IsActive(SessionRuntime runtime);

    /// <summary>leader 共享后端：登记本窗口为该会话的属主（冲突时后台接管仲裁）；取得属主返回 true。</summary>
    bool ClaimLeaderSession(SessionRuntime runtime);

    /// <summary>leader 共享后端：释放本窗口的属主标记。</summary>
    void ReleaseLeaderSession(SessionRuntime runtime);
}

/// <summary>B4-2 窄接口：发送区：排队、图片、回合开始 / 收尾 / 续跑与额度反馈。</summary>
public interface ISessionUiBridge
{
    /// <summary>进程额度满时的界面反馈。</summary>
    void OnSessionCapReached(bool showToast);

    // ── 发送 ──
    /// <summary>忙碌时消息进本会话队列的界面反馈。排队要保留「是否计入用户回合 / 是否驱动复核」。</summary>
    void OnMessageQueued(SessionRuntime runtime, string text, IReadOnlyList<ImageAttachment> images,
        bool revisionEligible, bool reviewChain);

    /// <summary>排队消息已占用回合槽并开始执行：从该会话队列移除该条（未开始 / 被拒时不得调用）。</summary>
    void OnQueuedMessageStarted(SessionRuntime runtime, QueuedMessage message);

    /// <summary>附图合计超预算：整条发送被拒，宿主给出可读提示。</summary>
    void OnImagesRejected(SessionRuntime runtime, string text, IReadOnlyList<ImageAttachment> images,
        long totalBytes, long limitBytes);

    /// <summary>回合开始：清输入框、定状态、落用户行。</summary>
    /// <param name="userTurnSeq">本次用户回合序号（0 = 宿主注入 / 续跑，不占用户回合号）。</param>
    /// <param name="revisionEligible">是否计入「真实用户回合」（编排细调只采纳这类回合）。</param>
    /// <param name="recordInput">写 ↑ 历史 / 清草稿；宿主注入传 false，长提示词不污染输入历史。</param>
    /// <param name="pinBottom">发送即钉底；宿主注入传 false，不打断正在浏览历史的用户。</param>
    void OnSendBegin(SessionRuntime runtime, string text, IReadOnlyList<ImageAttachment> images,
        int userTurnSeq, bool revisionEligible, bool recordInput = true, bool pinBottom = true);

    /// <summary>可见分段边界：收尾当前段的正文与思考（宿主回合开始等控制层触发的切段）。</summary>
    void CloseSegment(SessionRuntime runtime);

    /// <summary>
    /// 真正开回合时拍工作区基线（必须早于 agent 写盘）。排队消息在出队后调用；
    /// 失败只写日志，回合照常开始，收尾时回退到上一轮快照。
    /// </summary>
    /// <param name="userTurn">是否真实用户回合（false = 宿主注入 / 续跑）。</param>
    Task CaptureTurnBaselineAsync(SessionRuntime runtime, string text, bool userTurn);

    /// <summary>回合正常结束的界面更新。</summary>
    void OnTurnCompleted(SessionRuntime runtime, GrokPromptResult result);

    /// <summary>auto-continue 开关是否开启。</summary>
    bool AutoContinueEnabled { get; }

    /// <summary>
    /// 按本会话的续跑计数与回合正文给出续跑决定。
    /// <paramref name="turnText"/> 由控制层在 UI 线程取回合缓冲的权威快照（可能超过 64 000 字符），
    /// 不再读 <see cref="SessionRuntime.TurnAssistantText"/> 那个按分片落盘的近似值。
    /// </summary>
    AutoContinueDecision DecideAutoContinue(SessionRuntime runtime, string? stopReason, string turnText);

    /// <summary>记录续跑判定原因。</summary>
    void LogAutoContinue(AutoContinueDecision decision);

    /// <summary>回合失败的界面更新。</summary>
    void OnTurnFailed(SessionRuntime runtime, Exception ex);

    /// <summary>回合收尾（封口正文 / 活动会话忙碌态）。</summary>
    /// <param name="reviewChain">这一回合结束是否驱动复核捕获（用户回合或回路注入的返工回合）。</param>
    /// <param name="userTurnSeq">本次用户回合序号（0 = 宿主注入 / 返工 / 续跑）。</param>
    void OnTurnEnded(SessionRuntime runtime, bool reviewChain, int userTurnSeq, TurnEndedInfo info);

    /// <summary>没有续跑时的收尾：触发复核捕获并排空本会话队列。</summary>
    void OnTurnIdle(SessionRuntime runtime);

    /// <summary>
    /// 回合槽释放后按运行时 <see cref="SessionRuntime.Busy"/> 刷新页头忙碌态：
    /// 链异常提前退出（不触发 <see cref="OnTurnIdle"/>）时也要把忙碌态收口，避免界面停留在忙碌。
    /// </summary>
    void OnTurnBusyChanged(SessionRuntime runtime);

    /// <summary>成功用户回合结束：把主输出交给自动化 turn 作业。</summary>
    void OnPrimaryTurnCompleted(SessionRuntime runtime, string agentText, int userTurnSeq);

    /// <summary>记录第 N 次续跑。</summary>
    void LogAutoContinueAttempt(int count, string prompt);
}

/// <summary>B4-2 窄接口：创建 / 载入区：工作区、预设、列表、启动、就绪与失败收尾。</summary>
public interface ISessionLifecycleHost
{
    // ── 创建 ──
    /// <summary>窗口当前挂接的工作区（只有发起方没带工作区时兜底）。</summary>
    WorkspaceState Workspace { get; }

    /// <summary>页头当前选中的 agent 预设（新建会话按它起进程）。</summary>
    AgentPreset? CurrentAgentPreset { get; }

    /// <summary>页头 agent 文案（没有预设时的显示名）。</summary>
    string AgentText { get; }

    /// <summary>客户端级会话上限：先回收空闲会话，仍无位置返回 false。</summary>
    Task<bool> EnforceSessionCapAsync(bool needSlot);

    /// <summary>按发起方工作区的界面选择生成启动配置。</summary>
    GrokSessionOptions BuildLaunchProfile(WorkspaceState workspace, AgentPreset? preset);

    /// <summary>该工作区内的下一个会话标签 id。</summary>
    string NextSessionLocalId(WorkspaceState workspace);

    /// <summary>记下本次建会话用的预设（恢复路径沿用它）。</summary>
    void RememberAgentPreset(WorkspaceState workspace, AgentPreset? preset);

    /// <summary>恢复路径：旧项先离开列表，返回它原来的下标（失败时按原位放回）。</summary>
    int DetachReplacingRuntime(WorkspaceState workspace, SessionRuntime replacing);

    /// <summary>把新运行时接进工作区列表（当前工作区才切视图）。</summary>
    void RegisterRuntime(WorkspaceState workspace, SessionRuntime runtime);

    /// <summary>建会话刚开始时的界面更新（状态栏 / 提示行 / 激活态）。</summary>
    void OnSessionStarting(WorkspaceState workspace, SessionRuntime runtime, SystemRow? replayNotice);

    /// <summary>开始走回放进度浮条。</summary>
    void BeginReplayBanner(WorkspaceState workspace, SessionRuntime runtime);

    /// <summary>挂接一个会话的 ACP 事件。</summary>
    void HookSession(SessionRuntime runtime);

    /// <summary>解绑一个会话的 ACP 事件（失败清理 / 会话关闭）。</summary>
    void UnhookSession(SessionRuntime runtime);

    /// <summary>排队重算「载入入口是否可用」。</summary>
    void QueueAgentAvailabilityRefresh();

    /// <summary>确保该工作区的 MCP 宿主等服务已启动。</summary>
    Task EnsureServicesAsync(WorkspaceState workspace);

    /// <summary>按角色与预设生成 mcpServers（用发起方工作区的宿主）。</summary>
    IReadOnlyList<JsonObject> BuildSessionMcpServers(WorkspaceState workspace, string role, AgentPreset? preset);

    /// <summary>记录本次会话使用的 MCP 摘要。</summary>
    void SetMcpSessionSummary(WorkspaceState workspace, IReadOnlyList<JsonObject> servers);

    /// <summary>会话就绪后的界面更新（模型 / 状态 / 回放收尾 / 页头）。</summary>
    Task ApplySessionReadyAsync(WorkspaceState workspace, SessionRuntime runtime, string? loadSessionId,
        string? loadFallback, string version, SystemRow? replayNotice);

    /// <summary>启动失败：把部分启动的运行时从列表摘掉。</summary>
    Task DetachFailedRuntimeAsync(WorkspaceState workspace, SessionRuntime runtime);

    /// <summary>恢复失败：旧项按原位放回并保留排队消息。</summary>
    Task RestoreReclaimedRuntimeAsync(WorkspaceState workspace, SessionRuntime old, int index, Exception error);

    /// <summary>新建会话失败的错误展示。</summary>
    void OnSessionStartFailed(WorkspaceState workspace, SessionRuntime runtime, Exception ex, SystemRow? replayNotice);

    /// <summary>恢复成功：旧进程收尾、排队消息与续跑计数迁入新会话。</summary>
    Task RetireReplacedRuntimeAsync(WorkspaceState workspace, SessionRuntime old, SessionRuntime fresh);

    /// <summary>原地新对话替换成功：旧会话是另一条会话，完整关闭进程 / 句柄，不迁移旧队列与续跑计数。</summary>
    Task RetireReplacedForNewSessionAsync(WorkspaceState workspace, SessionRuntime old, SessionRuntime fresh);

    /// <summary>原地新对话替换失败：原会话按原位恢复且保持可用状态，不标记为恢复失败。</summary>
    Task RestoreReplacedForNewSessionFailedAsync(WorkspaceState workspace, SessionRuntime old, int index,
        Exception error);

    /// <summary>刷新计费信息。</summary>
    Task RefreshBillingAsync(GrokSession session);

    /// <summary>历史面板开着时重扫该工作区的磁盘历史。</summary>
    Task RefreshHistoryIfOpenAsync(WorkspaceState workspace);

    // ── 载入 ──
    /// <summary>忙碌时拒绝载入的提示。</summary>
    void OnLoadRejectedBusy();

    /// <summary>换会话前清空会话流与回合状态。</summary>
    void PrepareLoadState(SessionRuntime runtime);

    /// <summary>免重放续会期间丢弃该会话的回放行；标记挂在该会话上，不随视图切换。</summary>
    void SetReplaySuppression(SessionRuntime runtime, bool suppress);

    /// <summary>重算回放进度浮条。</summary>
    void UpdateReplayBanner();

    /// <summary>把该会话的运行态写进页头（仅活动会话）。</summary>
    void ApplyRuntimeStatus(SessionRuntime runtime);

    /// <summary>载入成功后的界面收尾（排空队列、解除抑制、状态与标题）。</summary>
    Task ApplyLoadCompletedAsync(SessionRuntime runtime, string sessionId, string title, bool replay, SystemRow notice);

    /// <summary>载入失败后的界面收尾。</summary>
    Task ApplyLoadFailedAsync(SessionRuntime runtime, Exception ex, SystemRow notice);
}

