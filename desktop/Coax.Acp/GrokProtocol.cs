namespace Coax.Acp;

/// <summary>
/// ACP 方法名与 session/update 类型常量。
/// 实测来源：<c>docs/evidence/2026-10-14-grok-acp-spike/spike-wire.ndjson</c>（grok 1.0.52）。
/// </summary>
public static class GrokProtocol
{
    public const int ProtocolVersion = 1;

    // 客户端 → agent
    public const string Initialize = "initialize";
    /// <summary>ACP 登录 / 鉴权（参数 <c>{methodId}</c>）；登出在 ACP 协议里没有对应方法。</summary>
    public const string Authenticate = "authenticate";
    public const string SessionNew = "session/new";
    public const string SessionLoad = "session/load";
    public const string SessionList = "session/list";
    public const string SessionPrompt = "session/prompt";
    public const string SessionCancel = "session/cancel";
    public const string SessionClose = "session/close";
    public const string SessionSetModel = "session/set_model";
    public const string SessionSetMode = "session/set_mode";
    public const string SessionSetConfigOption = "session/set_config_option";

    /// <summary>线上名带下划线前缀（客户端方法名 <c>x.ai/billing</c>）。</summary>
    public const string Billing = "_x.ai/billing";
    public const int BillingTimeoutMs = 15_000;

    // agent → 客户端（反向请求）
    public const string FsReadTextFile = "fs/read_text_file";
    public const string FsWriteTextFile = "fs/write_text_file";
    public const string SessionRequestPermission = "session/request_permission";
    public const string ElicitationCreate = "elicitation/create";
    public const string TerminalCreate = "terminal/create";
    public const string TerminalOutput = "terminal/output";
    public const string TerminalWaitForExit = "terminal/wait_for_exit";
    public const string TerminalKill = "terminal/kill";
    public const string TerminalRelease = "terminal/release";

    // agent → 客户端（通知）
    public const string SessionUpdate = "session/update";

    /// <summary>
    /// 压缩事件的实测通知方法名（磁盘 <c>updates.jsonl</c> 同形）：载荷仍是
    /// <c>params.update.sessionUpdate</c>，与 <see cref="SessionUpdate"/> 共用归一化。
    /// </summary>
    public const string XaiSessionUpdate = "_x.ai/session/update";

    public const string SessionNotification = "_x.ai/session_notification";

    public static class Vendor
    {
        public const string SessionSetup = "_x.ai/session/setup";
        public const string McpServersUpdated = "_x.ai/mcp/servers_updated";

        /// <summary>
        /// 会话有效上下文窗口（含用户在 grok 里选的 context-window override）：
        /// 响应 <c>{context:{total,used}}</c>。未实现该扩展的 agent 返回 method_not_found。
        /// 线上名带下划线前缀（ACP 扩展方法 <c>_x.ai/…</c>，与 Billing 同形；实测 grok 1.0.116
        /// 对不带下划线的 <c>x.ai/session/info</c> 回 -32601）。
        /// </summary>
        public const string SessionInfo = "_x.ai/session/info";

        /// <summary>重新下发当前会话的 MCP 列表（握手自愈）；线上名同属下划线扩展形式。</summary>
        public const string McpServersUpdateMethod = "_x.ai/session/update_mcp_servers";
        public const string McpInitialized = "_x.ai/mcp_initialized";
        public const string ModelsUpdate = "_x.ai/models/update";
        public const string SettingsUpdate = "_x.ai/settings/update";
        public const string AnnouncementsUpdate = "_x.ai/announcements/update";
        public const string SessionsChanged = "_x.ai/sessions/changed";
        /// <summary>leader 控制连接查询在册会话（live）；返回 <c>{result:{sessions:[...]}}</c>，含 resident/activity 等字段。</summary>
        public const string SessionsList = "_x.ai/sessions/list";
        public const string QueueChanged = "_x.ai/queue/changed";
        public const string PromptComplete = "_x.ai/session/prompt_complete";
        public const string TaskBackgrounded = "x.ai/task_backgrounded";
        public const string TaskCompleted = "x.ai/task_completed";
        public const string AskUserQuestion = "x.ai/ask_user_question";

        /// <summary>
        /// COAX 的压缩协议 seam：把本地有界摘要交给 agent，让它压缩模型侧上下文。
        /// agent 未实现时按普通 JSON-RPC 错误返回，客户端捕获后只保留本地摘要态。
        /// 线上名按 ACP 扩展形式带下划线；grok 1.0.116 是否实现该方法未验证。
        /// </summary>
        public const string SessionCompact = "_x.ai/session/compact";

        /// <summary>grok 退出计划模式的强类型反向请求（响应 <c>{outcome}</c> 三态）。</summary>
        public const string ExitPlanMode = "_x.ai/exit_plan_mode";
    }

    /// <summary>session/update 的 <c>sessionUpdate</c> 取值。</summary>
    public static class UpdateKind
    {
        public const string AgentMessageChunk = "agent_message_chunk";
        public const string AgentThoughtChunk = "agent_thought_chunk";
        public const string UserMessageChunk = "user_message_chunk";
        public const string ToolCall = "tool_call";
        public const string ToolCallUpdate = "tool_call_update";
        public const string Plan = "plan";
        public const string AvailableCommandsUpdate = "available_commands_update";
        public const string UsageUpdate = "usage_update";
        public const string CurrentModeUpdate = "current_mode_update";
        /// <summary>会话配置项（reasoning_effort 等）更新后的完整列表。</summary>
        public const string ConfigOptionUpdate = "config_option_update";
        /// <summary>实测出现：会话元信息刷新（模型、上下文、标题等）。</summary>
        public const string SessionInfoUpdate = "session_info_update";
        /// <summary>上下文压缩完成：tokens_before / tokens_after / elapsed_ms（摘要不在 wire 上）。</summary>
        public const string AutoCompactCompleted = "auto_compact_completed";
        /// <summary>压缩检查点标记：checkpoint_id / checkpoint_file，用于定位磁盘上的摘要。</summary>
        public const string CompactionCheckpoint = "compaction_checkpoint";
    }

    /// <summary><c>_x.ai/session_notification</c> 内的 <c>update.sessionUpdate</c> 取值（实测）。</summary>
    public static class NotificationKind
    {
        public const string TurnCompleted = "turn_completed";
        public const string ResponseCompleted = "response_completed";
        public const string ModelChanged = "model_changed";
        public const string ToolCallDeltaChunk = "tool_call_delta_chunk";
        public const string PendingInteraction = "pending_interaction";
        public const string InteractionResolved = "interaction_resolved";
        public const string SessionSummaryGenerated = "session_summary_generated";
    }

    /// <summary>
    /// 未知 vendor 方法一律软 ack（返回空结果），避免 agent 因未实现扩展方法报错。
    /// 实测 Grok 会发 12 种 <c>_x.ai/*</c> 通知，全部走这条规则。
    /// </summary>
    public static bool IsVendorExtensionMethod(string method) =>
        method.StartsWith("x.ai/", StringComparison.Ordinal)
        || method.StartsWith("_x.ai/", StringComparison.Ordinal);
}
