using System.Text.Json.Nodes;

namespace ChatACP.WorkerServer.Core;

// ─────────────────────────────────────────────────────────────────────────────
// 模块间冻结契约（并行实现的接缝）。实现类：Acp/AgentManager、Workers/WorkerService、
// Workflow/WorkflowEngine、Bridge/HostBridgeClient、Config/AgentsConfig。
// 契约修改须经集成方（设计文档 §4/§8）。
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>agent entry — agents.json agents.<name> 同构（agentConfig.ts AgentConfigEntry）。</summary>
public sealed class AgentEntry
{
    public string Name { get; set; } = "";
    public string Command { get; set; } = "";
    public List<string> Args { get; set; } = [];
    public Dictionary<string, string> Env { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string? SpawnMode { get; set; }              // raw | bypass
    public string? ApprovalMode { get; set; }           // auto | yolo | dontAsk | ask | ...
    public string? DefaultModel { get; set; }
    public string? PreStartScript { get; set; }
    public List<string>? PreStartScriptArgs { get; set; }
    public bool? McpViewImage { get; set; }
    public bool? McpHostContext { get; set; }
    public bool? Wci { get; set; }
    public bool? McpWorkers { get; set; }
    public string? AcpFsBridge { get; set; }
    public bool? UseVpn { get; set; }
    public bool Virtual { get; set; }                   // 来自插件 registry（bridge resolve_agent）
}

/// <summary>initialize 返回的 agent 能力（agentCapabilities 同构）。</summary>
public sealed class AgentCapabilities
{
    public bool LoadSession { get; set; }
    public bool? SessionList { get; set; }
    public bool? SessionResume { get; set; }
    public bool? SessionLogout { get; set; }
    public bool PromptImage { get; set; }
    public bool PromptAudio { get; set; }
    public bool PromptEmbeddedContext { get; set; }
}

public sealed class SessionModelInfo
{
    public List<WorkerModelInfo> Models { get; set; } = [];
    public List<JsonObject> Modes { get; set; } = [];
    public List<JsonObject> ConfigOptions { get; set; } = [];
    public string? CurrentModelId { get; set; }
}

public sealed class SessionListEntry
{
    public string SessionId { get; set; } = "";
    public string? Title { get; set; }
    public long? UpdatedAt { get; set; }
    public JsonObject? Raw { get; set; }
}

public sealed class SessionListResult
{
    public List<SessionListEntry> Entries { get; set; } = [];
    public string? ActiveId { get; set; }
    public bool HasMore { get; set; }
    public string? NextCursor { get; set; }
    /// <summary>false = agent 无 SessionList 能力（非 grok/dsh 且能力位关闭）；true = 支持列表（可为空）。</summary>
    public bool Supported { get; set; } = true;
}

/// <summary>session/update 原始事件（AgentManager → WorkerService，TS 版同构消费）。</summary>
public sealed class AgentUpdateEvent
{
    public string SessionId { get; set; } = "";
    public string Method { get; set; } = "";            // 恒 "session/update"（或 grok _x.ai/session_notification）
    public JsonObject Params { get; set; } = new();
}

/// <summary>AgentManager 反向请求的处理委托袋（由 WorkerService 注入）。</summary>
public sealed class AgentReverseHandlers
{
    /// <summary>fs/read_text_file → 全文（fsCaps 门在 AgentManager 内）。返回 null = 文件不存在。</summary>
    public required Func<string, Task<string?>> ReadTextFile { get; init; }
    /// <summary>fs/write_text_file → 走写管线；拒绝抛 WorkerServerException（STALE_WRITE/WRITE_FORBIDDEN/...）。</summary>
    public required Func<string, string, Task> WriteTextFile { get; init; }
    /// <summary>request_permission → 批准的 optionId；null = 拒绝。allowAll 策略由实现方内部处理。</summary>
    public required Func<string, string, List<PermissionOptionInfo>, Task<string?>> RequestPermission { get; init; }
    /// <summary>elicitation/create → 响应值；null = decline。</summary>
    public required Func<ElicitationRequest, Task<JsonObject?>> Elicitation { get; init; }
}

public sealed class ElicitationRequest
{
    public string Mode { get; set; } = "form";          // form | url
    public string? Message { get; set; }
    public JsonObject? Schema { get; set; }
    public string? Url { get; set; }
}

/// <summary>ACP agent 进程管理器（1 session : 1 进程）。</summary>
public interface IAgentManager : IAsyncDisposable
{
    string AgentName { get; }
    AgentEntry Entry { get; }

    /// <summary>spawn + initialize（幂等）。失败抛 WorkerServerException。</summary>
    Task EnsureReadyAsync(CancellationToken ct);

    /// <summary>session/new（mcpServers 由 AgentManager 按注入规则构造，见设计文档 §5.3）。</summary>
    Task<string> NewSessionAsync(string cwd, CancellationToken ct);

    /// <summary>session/prompt（无墙钟超时）。update 经 OnUpdate 事件。取消/退出抛 WorkerServerException(Cancelled/Internal)。
    /// images 非空时以 ACP image content block 附带（agent 不支持 image 时抛明确错误）。</summary>
    Task<JsonObject> PromptAsync(string sessionId, string text, CancellationToken ct, JsonArray? images = null);

    /// <summary>session/cancel 通知 + 本地立即 reject pending prompt（设计文档 §5.2）。</summary>
    void Cancel(string sessionId);

    Task<bool> SelectModelAsync(string sessionId, string modelId);
    Task<bool> SetConfigOptionAsync(string sessionId, string configId, JsonNode value, string? category);
    SessionModelInfo GetSessionInfo(string sessionId);
    AgentCapabilities Capabilities { get; }

    /// <summary>session/list（按 agent 类型分派：grok/dsh 读磁盘历史，其他 agent 走 ACP RPC）。</summary>
    Task<SessionListResult?> ListSessionsAsync(string sessionId, string? cursor);
    /// <summary>session/load（能力位门控）；重放的历史以 OnUpdate 事件形式回流。</summary>
    Task<bool> LoadSessionAsync(string sessionId, string historySessionId, CancellationToken ct);

    /// <summary>session/update 原始事件流（WorkerService 消费建记录）。</summary>
    event Action<AgentUpdateEvent>? OnUpdate;
    /// <summary>进程退出（intentionalStop 为 false 时才触发；WorkerService 据此置 error）。</summary>
    event Action<int?/*exitCode*/, bool/*intentional*/>? OnExited;

    int? Pid { get; }
    long ProcessStartTime { get; }
    /// <summary>强杀（Job + taskkill /T /F + start-time 校验）。幂等。</summary>
    void KillTree();
}

/// <summary>core 事件 → SSE hub（设计文档 §8.3 帧表）。全部实现为 fire-and-forget 广播。</summary>
public interface IWorkerEventSink
{
    void WorkspaceChanged(IReadOnlyList<WorkspaceInfo> workspaces);
    void WorkerChanged(string workspaceId, WorkerListItem worker);
    void WorkerRemoved(string workspaceId, string workerId);
    void WorkerFocus(string workspaceId, string workerId);
    void WorkerChunk(string workspaceId, string workerId, string localId, WorkerMessageRecord record, long revision);
    void WorkerMessages(string workspaceId, string workerId, string localId, List<WorkerMessageRecord> messages, bool truncated, long revision);
    void WorkerStatus(string workspaceId, string workerId, string? localId, string status, bool? busy);
    void WorkerMetrics(string workspaceId, string workerId, int pid, double cpuPercent, long memBytes, double uptimeSec);
    void PermissionRequested(string workspaceId, PendingPermissionInfo info);
    void PermissionResolved(string workspaceId, string requestId);
    void ConfirmRequested(string workspaceId, PendingConfirmInfo info);
    void ConfirmResolved(string workspaceId, string requestId);
    void ElicitationRequested(string workspaceId, PendingElicitationInfo info);
    void ElicitationResolved(string workspaceId, string requestId);
    void PlanRequested(string workspaceId, PendingPlanInfo info);
    void PlanResolved(string workspaceId, string requestId);
    void WorkflowChanged(string workspaceId, IReadOnlyList<WorkflowListItem> workflows);
    void WorkflowScript(string workflowId, string script, WorkflowDiagnostics? diagnostics, string? metaName, string? metaDescription, string? filePath, string? storage);
    void WorkflowState(string workspaceId, string workflowId, WorkflowRun run, string? lastError, string? reportPath);
    void WorkflowFocus(string workspaceId, string workflowId);
    void WorkflowDiagnostics(string workspaceId, string workflowId, WorkflowDiagnostics diag);
    void WorkflowExported(string workspaceId, string workflowId, string path);
    void SpectatorsChanged(IReadOnlyList<SubagentSpectatorUi> spectators);
    void AgentsChanged(string? workspaceId, IReadOnlyList<AgentNameEntry> names);
    void Log(string level, string message);
}

/// <summary>AgentManager 构造参数（冻结：WorkerService 按此构造，AgentManager 必须实现此 ctor）。</summary>
public sealed class AgentManagerOptions
{
    public required AgentEntry Entry { get; init; }
    public required string WorkerId { get; init; }
    public required string WorkspaceId { get; init; }
    public required string WorkspacePath { get; init; }
    public required IWorkerEventSink Sink { get; init; }
    public required AgentReverseHandlers Handlers { get; init; }
    public required IAgentsConfig Config { get; init; }
    /// <summary>插件 bridge 客户端（可为 null：bridge 未注册）。</summary>
    public IHostBridgeClient? Bridge { get; init; }
    /// <summary>该工作区 bridge 基址（wci/host_context/view_image MCP env 注入用；空 = 不注入这些 server）。</summary>
    public string WorkspaceBridgeUrl { get; init; } = "";
    public string WorkspaceBridgeToken { get; init; } = "";
    /// <summary>MCP 脚本目录（media/mcp，找不到时用 server vendored thirdparty/mcp）。</summary>
    public string? McpDir { get; init; }
    /// <summary>workers MCP 注入用 server 基址（**不带 /tool**）。</summary>
    public string ServerBaseUrl { get; init; } = "";
    /// <summary>server 主 token（worker 用派生 token，由 Secret+WorkerId 计算）。</summary>
    public string ServerToken { get; init; } = "";
    public string? ServerSecret { get; init; }
    /// <summary>vendored workers-mcp.mjs 绝对路径。</summary>
    public string? WorkersMcpScript { get; init; }
}

/// <summary>AgentManager 工厂（DI 注入 WorkerService）。</summary>
public interface IAgentManagerFactory
{
    IAgentManager Create(AgentManagerOptions options);
}

/// <summary>工作区注册表（Registry/WorkspaceRegistry 实现）。</summary>
public interface IWorkspaceRegistry
{
    WorkspaceInfo? Get(string workspaceId);
    WorkspaceInfo? GetByPath(string workspacePath);
    IReadOnlyList<WorkspaceInfo> All();
    void UpdateOnline(string workspaceId, bool online);
    event Action<IReadOnlyList<WorkspaceInfo>>? OnChanged;
}

/// <summary>插件 bridge 反向调用（设计文档 §10）。</summary>
public interface IHostBridgeClient
{
    /// <summary>POST {bridgeUrl}/call（Bearer bridgeToken）。失败/离线返回 null（调用方按 §10 表降级）。</summary>
    Task<JsonObject?> CallAsync(string workspaceId, string toolName, JsonObject arguments, TimeSpan? timeout = null);
    bool IsOnline(string workspaceId);
    bool HasCapability(string workspaceId, string capability);
}

/// <summary>/tool 调用方上下文（server 注入，永不信任 body）。</summary>
public sealed class ToolCallerContext
{
    public string CallerRole { get; set; } = "primary";     // primary | worker
    public string? CallerWorkerId { get; set; }
    public string CallerChannel { get; set; } = "http";     // mcp | http | panel
    public string? WorkspaceId { get; set; }                // primary 必填（X-ChatACP-Workspace）
}

/// <summary>workers 工具 7 mode 入口（panel + MCP 共用；设计文档 §6/§8.4）。</summary>
public interface IWorkerService
{
    // snapshot / 订阅
    WorkerUiSnapshot BuildState(string? selectedWorkerId);
    void SetSelection(string connectionId, string? workerId);
    string? GetSelection(string connectionId);

    // 面板操作
    WorkerListItem Create(string workspaceId, string agentName, string duty, string? label, bool forceNew, string? modelId, string callerChannel,
        string role = "worker");
    Task<WorkerSendData> SendAsync(WorkersToolArgs args, ToolCallerContext caller);
    Task<object> WaitAsync(WorkersToolArgs args, ToolCallerContext caller);   // WorkerWaitData | WorkerWaitNotifyData
    void Stop(string workerId, bool force);
    void Cancel(string workerId, string? localId);
    WorkerSessionInfo[] SetNotify(string workerId, string? localId, string mode);
    void SetModel(string workerId, string modelId);
    void SetLabel(string workerId, string label);
    void SetConfigOption(string workerId, string configId, JsonNode value, string? category);
    void SwitchAgent(string workerId, string agentName);
    WorkerSessionInfo[] Sessions(string workerId);
    SessionListResult ListSessions(string workerId, string? cursor);
    Task LoadSessionAsync(string workerId, string sessionId);
    void NewSession(string workerId);
    void AddSession(string workerId);
    void CloseSession(string workerId, string localId);
    void RenameSession(string workerId, string localId, string title);
    void FocusSession(string workerId, string localId);
    string ExportSession(string workerId, string filename, string markdown);

    // MCP 工具入口（7 mode 分派 + 错误码，设计文档 §8.4）
    Task<WorkersToolResult> HandleWorkersToolAsync(WorkersToolArgs args, ToolCallerContext caller);

    // 目录（面板 catalog / create 弹窗数据源）
    List<AgentNameEntry> GetAgentNames(string? workspaceId);
}

/// <summary>workflow 引擎的 worker 派发接缝（engine → WorkerService，零 spawn 语义见设计文档 §7）。</summary>
public interface IWorkflowWorkerDispatch
{
    Task<JsonObject> AgentAsync(string workflowName, string prompt, string duty, string? label, string? phase,
        JsonObject? outputSchema, string? capabilityMode, string runLogPath, CancellationToken ct);
    /// <summary>host 工具（primary 身份；write_file 走 developer 门闩写管线，设计文档 §7）。</summary>
    Task<JsonObject> HostToolAsync(string toolName, JsonObject args, CancellationToken ct);
    IReadOnlyList<WorkerListItem> ListIdleWorkers(string workspaceId, string duty);
}

public interface IWorkflowEngine
{
    WorkflowListItem? Active(string workspaceId);
    List<WorkflowListItem> List(string workspaceId);
    List<WorkflowScriptCatalogEntry> Catalog(string workspaceId);
    WorkflowScriptResult Select(string workspaceId, string? workflowId);
    WorkflowScriptResult UpdateScript(string workflowId, string script);
    WorkflowDiagnostics Validate(string workflowId, bool deep);
    Task<WorkflowRun> RunAsync(string workspaceId, string workflowId, string? input, bool notifyPrimary, CancellationToken ct);
    Task<WorkflowRun> RunByPresetOrIdAsync(string workspaceId, WorkersToolArgs args, ToolCallerContext caller, CancellationToken ct);
    void Stop(string workflowId);
    Task<WorkflowRun> ResumeAsync(string workflowId, CancellationToken ct);
    Task<WorkflowRun> WaitAsync(string workflowId, int timeoutMs, CancellationToken ct);
    void Delete(string workspaceId, string workflowId);
    WorkflowScriptResult Create(string workspaceId, string label, string storage);
    WorkflowScriptResult OpenFromLibrary(string workspaceId, string? scriptFile);
    WorkflowScriptResult SaveAs(string workflowId, string name);
    WorkflowScriptResult Rename(string workflowId, string currentStem, string newStem);
    WorkflowScriptResult MoveTo(string workflowId, string storage);
    WorkflowScriptResult Import(string workspaceId, string path);
    string Reveal(string workflowId);
    string Export(string workspaceId, string workflowId);
}

public sealed class WorkflowScriptResult
{
    public string WorkflowId { get; set; } = "";
    public string Script { get; set; } = "";
    public WorkflowDiagnostics? Diagnostics { get; set; }
    public string? MetaName { get; set; }
    public string? MetaDescription { get; set; }
    public string? FilePath { get; set; }
    public string? Storage { get; set; }
}

/// <summary>agents.json 读取（JsonNode 原文 patch + CAS，设计文档 §6.9）。</summary>
public interface IAgentsConfig
{
    /// <summary>agents.json entry；查不到返回 null（上层回退 bridge resolve_agent）。</summary>
    AgentEntry? GetAgent(string name);
    List<AgentNameEntry> GetAgentNames();

    /// <summary>workers 块 normalize 视图（resolveWorkersConfig 移植）。</summary>
    WorkersConfigView Workers { get; }

    /// <summary>patch workers.lastUsed[duty]（JsonNode 原文 + CAS + 重试 3 次）。</summary>
    void PatchLastUsed(string duty, string agentName, string? label, string? modelId);
    void RemoveLastUsed(string duty);
    /// <summary>patch workers.workflow.last 指针（scriptFile / presetId / cleared / lastInput / updatedAt）。</summary>
    void PatchWorkflowLast(JsonObject patch);
    JsonObject? GetWorkflowLast();

    /// <summary>theme 块原文（~/.chatacp/agents.json theme；与原 ChatACP 仓库共用同一份配置）。
    /// 未配置返回 null。uiTheme 由面板 localStorage 包选择覆盖，其余键（imageWeight /
    /// chromeOpacity / chromeBlur / workersUiTheme …）透传，供前端与 ChatACP 一致应用。</summary>
    JsonObject? GetTheme();

    event Action? OnChanged;
}

/// <summary>workers 块 normalize 视图（agentConfig.ts resolveWorkersConfig 同构；0 = 不限）。</summary>
public sealed class WorkersConfigView
{
    public bool Enabled { get; set; } = true;
    public int MaxWorkers { get; set; }
    public int MaxAgentProcesses { get; set; }
    public string DefaultApprovalMode { get; set; } = "ask";
    public bool InjectMcpToPrimary { get; set; } = true;
    public string InjectMcpToWorkers { get; set; } = "readonly";  // false | readonly | full
    public string McpToolName { get; set; } = "workers";
    public bool RetainOnPanelDispose { get; set; } = true;
    public int OutputBufferMaxLines { get; set; } = 500;
    public int OutputBufferMaxChars { get; set; } = 262144;
    public bool AllowWorkerSpawn { get; set; }
    public bool WorkerMutations { get; set; }
    public string DirtyFilePolicy { get; set; } = "confirm";      // confirm | block | off
    public bool RestoreLastUsedOnOpen { get; set; } = false;
    public string WorkflowStorage { get; set; } = "auto";
    public string WorkflowWorkspacePath { get; set; } = ".vscode/.wci/workflows";
    public bool WorkflowRestoreLastOnOpen { get; set; } = true;
    public int? WorkflowRunTimeoutMs { get; set; }
    public int WorkflowAgentBudget { get; set; } = 128;
    /// <summary>workers.server 子块原样透传。</summary>
    public JsonObject Server { get; set; } = new();
}
