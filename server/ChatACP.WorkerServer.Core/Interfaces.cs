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

/// <summary>工作区注册表（Registry/WorkspaceRegistry 实现）。</summary>
public interface IWorkspaceRegistry
{
    WorkspaceInfo? Get(string workspaceId);
    WorkspaceInfo? GetByPath(string workspacePath);
    IReadOnlyList<WorkspaceInfo> All();
    void UpdateOnline(string workspaceId, bool online);
    event Action<IReadOnlyList<WorkspaceInfo>>? OnChanged;
}

/// <summary>/tool 调用方上下文（server 注入，永不信任 body）。</summary>
public sealed class ToolCallerContext
{
    public string CallerRole { get; set; } = "primary";     // primary | worker
    public string? CallerWorkerId { get; set; }
    public string CallerChannel { get; set; } = "http";     // mcp | http | panel
    public string? WorkspaceId { get; set; }                // primary 必填（X-ChatACP-Workspace）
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

/// <summary>agents.json workers.lastUsed 读取接缝（AgentsConfig 实现；集成方若替换实现需同时实现）。</summary>
public interface IAgentsConfigLastUsed
{
    JsonObject? GetLastUsed();
}
