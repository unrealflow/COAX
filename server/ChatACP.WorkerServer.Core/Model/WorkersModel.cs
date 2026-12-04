using System.Text.Json.Nodes;

namespace ChatACP.WorkerServer.Core;

// ─────────────────────────────────────────────────────────────────────────────
// 领域 DTO — 与 src/acp-module/workers/workerTypes.ts 逐字段对齐（设计文档 §4）。
// JSON 走全局 camelCase 序列化策略，字段名与 TS 版完全一致。
// 灵活结构（workflow 结果 map / agent 结果 map 等）用 JsonObject/JsonNode 透传。
// ─────────────────────────────────────────────────────────────────────────────

public static class WorkerSlotStatus
{
    public const string Starting = "starting";
    public const string Idle = "idle";
    public const string Running = "running";
    public const string Error = "error";
    public const string Stopped = "stopped";
}

public static class WorkerNotifyMode
{
    public const string Primary = "primary";
    public const string Next = "next";
    public const string None = "none";

    public static bool IsValid(string? v) => v is Primary or Next or None;
}

public static class WorkersToolMode
{
    public const string List = "list";
    public const string Wait = "wait";
    public const string Sessions = "sessions";
    public const string Send = "send";
    public const string Stop = "stop";
    public const string SetModel = "set_model";
    public const string RunWorkflow = "run_workflow";

    public static readonly string[] ReadOnly = [List, Wait, Sessions];
    public static readonly string[] Mutation = [Send, Stop, SetModel, RunWorkflow];

    public static bool IsKnown(string? m) =>
        m is List or Wait or Sessions or Send or Stop or SetModel or RunWorkflow;
}

public static class WorkerDutyId
{
    public const string Designer = "designer";
    public const string Developer = "developer";
    public const string Reviewer = "reviewer";
    public const string DesignerReviewer = "designer+reviewer";

    public static readonly string[] All = [Designer, Developer, Reviewer, DesignerReviewer];
    public const string Default = Designer;

    public static bool IsValid(string? v) => v is Designer or Developer or Reviewer or DesignerReviewer;
}

/// <summary>workers MCP 工具入参 — WorkersToolArgs 同构（workerTypes.ts:47）。</summary>
public sealed class WorkersToolArgs
{
    public string? Mode { get; set; }
    public string? WorkerId { get; set; }
    public string? SessionId { get; set; }
    public string? LocalId { get; set; }
    public string? AgentName { get; set; }
    public string? Duty { get; set; }
    public string? ModelId { get; set; }
    public bool? ForceNew { get; set; }
    public string? Label { get; set; }
    public string? Cwd { get; set; }
    public string? Text { get; set; }
    /// <summary>B3：附件图片（[{data|dataUrl, mimeType}]，data 为 base64）。</summary>
    public JsonArray? Images { get; set; }
    public bool? Force { get; set; }
    public int? Limit { get; set; }
    public string? WorkflowId { get; set; }
    public string? ScriptFile { get; set; }
    public string? Script { get; set; }
    public string? Name { get; set; }
    public string? PresetId { get; set; }
    public string? Input { get; set; }
    public bool? IncludeCatalog { get; set; }
    public bool? IncludeMessages { get; set; }
    public bool? IncludeThoughts { get; set; }
    public bool? Wait { get; set; }
    public int? TimeoutMs { get; set; }
    public string? CallerRole { get; set; }          // 永不信任（bridge/server 注入）
    public string? CallerWorkerId { get; set; }      // 永不信任
    public string? NotifyMode { get; set; }
    public bool? NotifyPrimaryOnComplete { get; set; }
    public string? CallerChannel { get; set; }        // mcp | http | panel（注入）
}

public sealed class WorkersToolError
{
    public string Code { get; set; } = "";
    public string Message { get; set; } = "";
}

public sealed class WorkersToolResult
{
    public bool Ok { get; set; }
    public string Mode { get; set; } = "";
    public object? Data { get; set; }
    public WorkersToolError? Error { get; set; }
}

/// <summary>回合 usage（usageStats.ts TurnUsage 同构）。</summary>
public sealed class TurnUsage
{
    public long? InputTokens { get; set; }
    public long? OutputTokens { get; set; }
    public long? TotalTokens { get; set; }
    public long? CacheReadTokens { get; set; }
    public long? CacheWriteTokens { get; set; }
}

public sealed class UsageDisplay
{
    public long? ContextTokens { get; set; }
    public long? ContextWindow { get; set; }
    public double? CacheReadRate { get; set; }
    public long? TurnInputTokens { get; set; }
    public long? TurnOutputTokens { get; set; }
}

/// <summary>回合 transcript 记录 — WorkerMessageRecord 同构（workerTypes.ts:168）。</summary>
public sealed class WorkerMessageRecord
{
    public string Id { get; set; } = "";
    public string Role { get; set; } = "";
    public string Text { get; set; } = "";
    /// <summary>语义渲染类型，绝不从呈现文本反推：message | thought | tool | plan | error。</summary>
    public string? Kind { get; set; }
    public string? Label { get; set; }
    public string? ToolKind { get; set; }
    public string? Status { get; set; }
    public string? Detail { get; set; }
    public List<WorkerMessageDetailSection>? DetailSections { get; set; }
    public string? Path { get; set; }
    public string? Variant { get; set; }
    /// <summary>primary = MCP/编排注入；panel = 面板输入；system = 宿主备注。</summary>
    public string? Source { get; set; }
    /// <summary>用户消息附带图片（面板 send images；SSE/snapshot 持久缩略图）。</summary>
    public List<WorkerMessageImage>? Images { get; set; }
    /// <summary>plan 记录的结构化清单（对齐 ACP plan entries；Text 另存原文）。</summary>
    public List<WorkerPlanEntry>? PlanEntries { get; set; }
}

/// <summary>计划清单里的一条（ACP plan entry 的 content/status/priority 三元组）。</summary>
public sealed class WorkerPlanEntry
{
    public string Content { get; set; } = "";
    public string Status { get; set; } = "pending";
    public string Priority { get; set; } = "medium";
}

/// <summary>用户消息图片载荷（ACP image block 子集；dataUrl 或 base64 data）。</summary>
public sealed class WorkerMessageImage
{
    public string? MimeType { get; set; }
    public string? DataUrl { get; set; }
    public string? Data { get; set; }
}

public sealed class WorkerMessageDetailSection
{
    public string? Kind { get; set; }
    public string? Label { get; set; }
    public string? Body { get; set; }
    /// <summary>结构化 key-value 字段行（ChatACP ToolDetailField 对齐：Input/Terminal
    /// 参数、路径、exitCode 等；展开面板渲染为网格行而非原始 JSON）。</summary>
    public List<ToolDetailFieldInfo>? Fields { get; set; }
}

public sealed class ToolDetailFieldInfo
{
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
    public bool Mono { get; set; }
}

public sealed class WorkerSessionInfo
{
    public string LocalId { get; set; } = "";
    public string? SessionId { get; set; }
    public string? Title { get; set; }
    public bool Busy { get; set; }
    public bool PendingPermission { get; set; }
    public string Status { get; set; } = WorkerSlotStatus.Starting;
    public int QueueDepth { get; set; }
    public string? NotifyMode { get; set; }
    public bool? NotifyEnabled { get; set; }
    public bool? NotifyPending { get; set; }
    public TurnUsage? Usage { get; set; }
    public UsageDisplay? UsageDisplay { get; set; }
}

public sealed class WorkerWriteRecord
{
    public string Path { get; set; } = "";
    public long At { get; set; }
    public string? LocalId { get; set; }
}

public sealed class WorkerModelInfo
{
    public string ModelId { get; set; } = "";
    public string? Name { get; set; }
}

/// <summary>agent 会话斜杠命令（session/update available_commands_update 捕获）。</summary>
public sealed class AgentCommandInfo
{
    public string Name { get; set; } = "";
    public string? Description { get; set; }
}

public class WorkerListItem
{
    public string WorkerId { get; set; } = "";
    public string WorkspaceId { get; set; } = "";
    public string Label { get; set; } = "";
    public string AgentName { get; set; } = "";
    public string Duty { get; set; } = WorkerDutyId.Designer;
    /// <summary>worker（duty 池）| hub（专属 Primary 会话）。</summary>
    public string Role { get; set; } = "worker";
    public bool CanWrite { get; set; }
    public string Status { get; set; } = WorkerSlotStatus.Starting;
    public bool Busy { get; set; }
    public bool PendingPermission { get; set; }
    public long? LastActiveAt { get; set; }
    public int SessionCount { get; set; }
    public string? ActiveLocalId { get; set; }
    public string? ActiveSessionId { get; set; }
    public string? Cwd { get; set; }
    public string? ModelId { get; set; }
    public List<WorkerModelInfo>? AvailableModels { get; set; }
    public List<AgentCommandInfo>? AvailableCommands { get; set; }
    public List<WorkerWriteRecord>? WrittenFiles { get; set; }
    /// <summary>会话 tab（worker/changed 增量帧携带，避免面板等到下一次全量快照）。</summary>
    public List<WorkerSessionInfo>? Sessions { get; set; }
    public string? NotifyMode { get; set; }
    public bool? NotifyEnabled { get; set; }
    public bool? NotifyPending { get; set; }
    public int? Pid { get; set; }
    public long? ProcessStartTime { get; set; }
}

/// <summary>快照里带 messages 的 worker 条目（WorkerUiSnapshot.workers[] 同构）。</summary>
public sealed class WorkerUiEntry : WorkerListItem
{
    // 会话列表用基类的 Sessions（快照构造时总会赋值）：不再用 new 隐藏，
    // 以 WorkerListItem / WorkerUiEntry 两种静态类型读到的是同一个成员。
    public List<WorkerMessageRecord>? Messages { get; set; }
    public long? MessagesRevision { get; set; }
    public bool? MessagesOmitted { get; set; }
    public bool? MessagesUnchanged { get; set; }
    public bool? MessagesTruncated { get; set; }
    public string? LastError { get; set; }
}

public sealed class WorkerDutyInfo
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    public string LabelZh { get; set; } = "";
    public bool CanWrite { get; set; }
    public string Summary { get; set; } = "";
    public bool IsDefault { get; set; }
}

public sealed class SubagentSpectatorUi
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    public string Status { get; set; } = "";
    public long StartedAt { get; set; }
    public string ToolLineId { get; set; } = "";
    public string? ToolCallId { get; set; }
    public List<WorkerMessageRecord> Messages { get; set; } = [];
    public bool? MessagesTruncated { get; set; }
}

public sealed class WorkflowListItem
{
    public string WorkflowId { get; set; } = "";
    public string WorkspaceId { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public bool Builtin { get; set; }
    public string? ScriptFile { get; set; }
    public string? Storage { get; set; }      // workspace | global | builtin(内存槽)
    public bool Dirty { get; set; }
    public string? RunStatus { get; set; }    // WorkflowRun.Status
    public string? LastError { get; set; }    // 终态失败信息（面板/CLI 排查 workflow 失败）
    public long UpdatedAt { get; set; }
}

public sealed class WorkflowScriptCatalogEntry
{
    public string ScriptFile { get; set; } = "";
    public string Stem { get; set; } = "";
    public string Storage { get; set; } = "";
    public long UpdatedAt { get; set; }
}

/// <summary>workflow 运行快照 — WorkflowRun 同构（workflowTypes.ts）。</summary>
public sealed class WorkflowRun
{
    public string RunId { get; set; } = "";
    public string WorkflowId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Status { get; set; } = "running";   // running|paused|done|error|stopped
    public List<WorkflowStepRun> Steps { get; set; } = [];
    public List<WorkflowEventRecord> Events { get; set; } = [];
    public string? CurrentPhase { get; set; }
    public string? ReportPath { get; set; }
    public string? LastError { get; set; }
    public object? Result { get; set; }
    public WorkflowPauseInfo? Pause { get; set; }
}

public sealed class WorkflowStepRun
{
    public string Id { get; set; } = "";
    /// <summary>脚本里 <c>agent(prompt, #{label: …})</c> 的 label（编排用它映射计划步骤 id）。</summary>
    public string Label { get; set; } = "";
    public string Duty { get; set; } = "";
    public string Status { get; set; } = "";          // pending|running|done|error|skipped
    public string? SkippedReason { get; set; }
    public string? ExportPath { get; set; }
    public string? LastError { get; set; }
}

public sealed class WorkflowEventRecord
{
    public long At { get; set; }
    public string Kind { get; set; } = "";            // phase|log|agent|complete|error|pause|resume|input...
    public string Message { get; set; } = "";
}

public sealed class WorkflowPauseInfo
{
    public string Kind { get; set; } = "";
    public string? Message { get; set; }
}

public sealed class WorkflowDiagnostics
{
    public bool Ok { get; set; }
    public string? Error { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }
}

/// <summary>UI 全量快照 — WorkerUiSnapshot 同构 + server 附加字段（设计文档 §8.2）。</summary>
public sealed class WorkerUiSnapshot
{
    public string ServerVersion { get; set; } = "";
    public long StateSeq { get; set; }
    public List<WorkspaceInfo> Workspaces { get; set; } = [];
    public List<WorkerUiEntry> Workers { get; set; } = [];
    public List<SubagentSpectatorUi> Spectators { get; set; } = [];
    public bool UiPumpEnabled { get; set; } = true;
    public bool PrimaryCreateLocked { get; set; } = true;
    public WorkerUiConfig Config { get; set; } = new();
    public List<AgentNameEntry> AgentNames { get; set; } = [];
    public long? ContextWindow { get; set; }
    public List<WorkerDutyInfo> Duties { get; set; } = [];
    public string DefaultDuty { get; set; } = WorkerDutyId.Default;
    public int PendingPermissionCount { get; set; }
    public List<WorkflowListItem> Workflows { get; set; } = [];
    public List<WorkflowScriptCatalogEntry> WorkflowScripts { get; set; } = [];
    public PendingInteractions Pending { get; set; } = new();
}

public sealed class WorkerUiConfig
{
    public int MaxWorkers { get; set; }
    public int MaxAgentProcesses { get; set; }
    public bool Enabled { get; set; }
}

public sealed class AgentNameEntry
{
    public string Name { get; set; } = "";
    public string? DisplayName { get; set; }
    public bool Virtual { get; set; }
}

public sealed class PendingInteractions
{
    public List<PendingPermissionInfo> Permissions { get; set; } = [];
    public List<PendingConfirmInfo> Confirms { get; set; } = [];
    public List<PendingElicitationInfo> Elicitations { get; set; } = [];
    public List<PendingPlanInfo> Plans { get; set; } = [];
}

public sealed class PendingPermissionInfo
{
    public string WorkspaceId { get; set; } = "";
    public string WorkerId { get; set; } = "";
    public string LocalId { get; set; } = "";
    public string RequestId { get; set; } = "";
    public string ToolName { get; set; } = "";
    public string Description { get; set; } = "";
    public List<PermissionOptionInfo> Options { get; set; } = [];
}

public sealed class PermissionOptionInfo
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
}

public sealed class PendingConfirmInfo
{
    public string WorkspaceId { get; set; } = "";
    public string WorkerId { get; set; } = "";
    public string RequestId { get; set; } = "";
    public string Kind { get; set; } = "dirty-file";
    public string Path { get; set; } = "";
}

public sealed class PendingElicitationInfo
{
    public string WorkspaceId { get; set; } = "";
    public string RequestId { get; set; } = "";
    public string Mode { get; set; } = "form";        // form | url
    public string? Message { get; set; }
    public JsonObject? Schema { get; set; }
    public string? Url { get; set; }
}

/// <summary>plan pending（仅 plan.respond 手动闭环；plan 更新不再自动挂审批）。</summary>
public sealed class PendingPlanInfo
{
    public string WorkspaceId { get; set; } = "";
    public string WorkerId { get; set; } = "";
    public string LocalId { get; set; } = "";
    public string RequestId { get; set; } = "";
    public string PlanText { get; set; } = "";
}

/// <summary>mode=wait 阻塞结果 — WorkerWaitData 同构（workerTypes.ts:285）。</summary>
public sealed class WorkerWaitData
{
    public string WorkerId { get; set; } = "";
    public string LocalId { get; set; } = "";
    public string? SessionId { get; set; }
    public string? Label { get; set; }
    public string AgentName { get; set; } = "";
    public string Duty { get; set; } = "";
    public bool? CanWrite { get; set; }
    public string? ModelId { get; set; }
    public List<WorkerModelInfo>? AvailableModels { get; set; }
    public string Status { get; set; } = "";
    public bool Busy { get; set; }
    public bool Waited { get; set; } = true;
    public bool? TimedOut { get; set; }
    public string? LastError { get; set; }
    public string? ExportPath { get; set; }
    public string? ResultText { get; set; }
    public string? AssistantText { get; set; }
    public List<WorkerMessageRecord>? Messages { get; set; }
    public int? MessageCount { get; set; }
    public List<WorkerWriteRecord>? WrittenFiles { get; set; }
    public List<WorkerSessionInfo>? Sessions { get; set; }
    public bool? PendingPermission { get; set; }
    public int? QueueDepth { get; set; }
    public string? Cwd { get; set; }
    public string? Hint { get; set; }
    public bool? NotifyPrimaryOnComplete { get; set; }
    public bool? NotifyRegistered { get; set; }
}

/// <summary>mode=wait + notify 注册结果 — WorkerWaitNotifyData 同构。</summary>
public sealed class WorkerWaitNotifyData
{
    public string WorkerId { get; set; } = "";
    public string LocalId { get; set; } = "";
    public bool Waited { get; set; } = false;
    public bool NotifyPrimaryOnComplete { get; set; } = true;
    public bool NotifyRegistered { get; set; } = true;
    public string? NotifyMode { get; set; }
    public bool? AlreadyRegistered { get; set; }
    public string Hint { get; set; } = "";
}

/// <summary>send 的普通回执（panel 异步通道 / MCP send）。</summary>
public sealed class WorkerSendData
{
    public string WorkerId { get; set; } = "";
    public string LocalId { get; set; } = "";
    public string? SessionId { get; set; }
    public bool Reused { get; set; }
    public bool Delivered { get; set; }
    public bool? Queued { get; set; }
    public bool TimedOut { get; set; }
    public string? ExportPath { get; set; }
    public string? ResultText { get; set; }
    public string? AssistantText { get; set; }
    public List<WorkerMessageRecord>? Messages { get; set; }
    public List<WorkerWriteRecord>? WrittenFiles { get; set; }
    public string? Hint { get; set; }
}

// ───────────────────────────── workspace ─────────────────────────────

public sealed class WorkspaceRegistration
{
    public string WorkspacePath { get; set; } = "";
    public string? Name { get; set; }
    public string BridgeUrl { get; set; } = "";
    public string BridgeToken { get; set; } = "";
    public int? PluginPid { get; set; }
    public long? ContextWindow { get; set; }
    public List<string>? Capabilities { get; set; }
    public List<AgentNameEntry>? VirtualAgents { get; set; }
}

public sealed class WorkspaceInfo
{
    public string WorkspaceId { get; set; } = "";
    public string WorkspacePath { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Online { get; set; }
    public long RegisteredAt { get; set; }
    public long LastHeartbeat { get; set; }
    public List<string> Capabilities { get; set; } = [];
    public long? ContextWindow { get; set; }
    public int? PluginPid { get; set; }
    public List<AgentNameEntry> VirtualAgents { get; set; } = [];
}
