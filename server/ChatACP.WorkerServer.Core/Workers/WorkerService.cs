using System.Text.Json;
using System.Text.Json.Nodes;

namespace ChatACP.WorkerServer.Core.Workers;

// ─────────────────────────────────────────────────────────────────────────────
// WorkerService（C#）— workerService.ts（≈4200 行）的 server 移植核心。
// 设计文档 §6 是规格：池按 workspace 分桶、duty 复用、send/wait、notify 三态 +
// Next 链、写管线、权限 pending、compact 导出（-sv-）、lastUsed / restore、
// /tool 7 mode 分派 + 错误码全集。
// AgentManager 仅经 IAgentManagerFactory.Create(AgentManagerOptions) 使用，
// 不引用 Acp 命名空间具体类型。
// ─────────────────────────────────────────────────────────────────────────────

public sealed class WorkerServiceOptions
{
    /// <summary>server 基址（**不带 /tool**；workers MCP env 注入用）。</summary>
    public string ServerBaseUrl { get; set; } = "";
    /// <summary>server 主 token（worker 进程用 Secret+WorkerId 派生）。</summary>
    public string ServerToken { get; set; } = "";
    public string? ServerSecret { get; set; }
    /// <summary>vendored workers-mcp.mjs 绝对路径。</summary>
    public string? WorkersMcpScript { get; set; }
    /// <summary>MCP 脚本目录（media/mcp）。</summary>
    public string? McpDir { get; set; }
    /// <summary>workers.server.permissionTimeoutMs（0 = 不超时）。</summary>
    public int PermissionTimeoutMs { get; set; }
    public string ServerVersion { get; set; } = "0.1.0";
    /// <summary>send/wait 超时 clamp 下限（默认 5000ms；仅测试加速用，产线恒 5s）。</summary>
    public int WaitMinMs { get; set; } = 5000;
    /// <summary>dirty-file confirm 等待超时（默认 120s；无 SSE 客户端立即视为拒绝）。</summary>
    public int ConfirmTimeoutMs { get; set; } = 120_000;

    // ── v3 独立模式（设计文档 §13 / §6.7 / §10）──
    /// <summary>完成通知队列（null = 关闭异步通知，notify primary/next 时抛 NOTIFY_NO_PRIMARY）。</summary>
    public INotifyInbox? NotifyInbox { get; set; }
    /// <summary>v3 dirtyFilePolicy 覆盖（off|git|block|confirm）；null = 用 agents.json workers.dirtyFilePolicy。</summary>
    public string? DirtyFilePolicy { get; set; }
    /// <summary>workflow 宿主 get_errors 外部命令（如 eslint / dotnet build）；空 = 返回空集。</summary>
    public string? GetErrorsCmd { get; set; }
    /// <summary>v3 通知默认 mode（未显式 notifyMode 时；缺省 primary）。</summary>
    public string DefaultNotifyMode { get; set; } = WorkerNotifyMode.Primary;
}

// ───────────────────────────── 运行时模型 ─────────────────────────────

internal sealed class PendingPrimaryNotify
{
    public string WorkerId { get; set; } = "";
    public string LocalId { get; set; } = "";
    /// <summary>messages.Count before this turn (assistantText slice bound).</summary>
    public int MsgCountBefore { get; set; }
    /// <summary>writtenFiles.Count before this turn (writtenFiles slice bound).</summary>
    public int WritesBefore { get; set; }
    /// <summary>'primary' injects the sidebar; 'next' forwards the chain hop.</summary>
    public string Mode { get; set; } = WorkerNotifyMode.Primary;
    /// <summary>Chain depth (1 = first registration; +1 per hop).</summary>
    public int ChainDepth { get; set; } = 1;
}

internal sealed class QueuedPrompt
{
    public required string Text { get; init; }
    public string Source { get; init; } = "panel";
    public bool AutoContinue { get; init; }
    public TaskCompletionSource<bool> Tcs { get; init; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

internal sealed class WorkerSession
{
    public readonly object Lock = new();
    public string LocalId { get; set; } = "";
    public string? SessionId { get; set; }
    public string? Title { get; set; }
    public IAgentManager Manager { get; set; } = null!;
    public FsSnapshotStore SnapshotStore { get; } = new();
    /// <summary>agent 改动前的原始内容（open_diff / revert_file 基线，A3）。</summary>
    public Dictionary<string, string?> FileOrigins { get; } = new(StringComparer.Ordinal);
    public bool Busy { get; set; }
    public bool PendingPermission { get; set; }
    public int Generation { get; set; }
    /// <summary>the generation the current/replayed stream belongs to.</summary>
    public int TurnGeneration { get; set; } = -1;
    public string Status { get; set; } = WorkerSlotStatus.Starting;
    public string? LastError { get; set; }
    public int AutoContinues { get; set; }
    public string Cwd { get; set; } = "";
    public List<WorkerMessageRecord> Messages { get; } = [];
    public long MessagesRevision { get; set; }
    public string? StreamMessageId { get; set; }
    public string? StreamThoughtId { get; set; }
    public PendingPrimaryNotify? PendingPrimaryNotify { get; set; }
    public string NotifyMode { get; set; } = WorkerNotifyMode.None;
    public (string Path, long ExportedAt)? LastExport { get; set; }
    public TurnUsage? Usage { get; set; }
    /// <summary>agent 斜杠命令（available_commands_update 捕获；composer / 面板用）。</summary>
    public List<AgentCommandInfo>? AvailableCommands { get; set; }
    public CancellationTokenSource? CancelSource { get; set; }
    public bool Replaying { get; set; }
    /// <summary>auto-continue 队列（send 仅 idle，无 poll 队列）。</summary>
    public List<QueuedPrompt> Queue { get; } = [];
}

internal sealed class WorkerSlot
{
    public const string RoleWorker = "worker";
    public const string RoleHub = "hub";

    public string WorkerId { get; set; } = "";
    public string Label { get; set; } = "";
    public string AgentName { get; set; } = "";
    public string Duty { get; set; } = WorkerDutyId.Designer;
    /// <summary>worker = duty 池成员（workflow 派发候选）；hub = 专属 Primary 会话
    /// （不参与 duty 池、不注入 duty 提示词、/tool 调用按 primary 语义）。</summary>
    public string Role { get; set; } = RoleWorker;
    public string? PreferredModelId { get; set; }
    public Dictionary<string, WorkerSession> Sessions { get; } = [];
    public string? ActiveLocalId { get; set; }
    public string? Cwd { get; set; }
    public string Status { get; set; } = WorkerSlotStatus.Starting;
    public long CreatedAt { get; set; }
    public long LastActiveAt { get; set; }
    public string? LastError { get; set; }
    public List<WorkerWriteRecord> WrittenFiles { get; } = [];
    public string WorkspaceId { get; set; } = "";
    public string WorkspacePath { get; set; } = "";
}

internal sealed class PendingPermissionEntry
{
    public required PendingPermissionInfo Info { get; init; }
    public required Func<string?, Task> RespondAsync { get; init; }
    public bool Notified { get; set; }
}

internal sealed class PendingConfirmEntry
{
    public required PendingConfirmInfo Info { get; init; }
    public required TaskCompletionSource<bool> Tcs { get; init; }
}

internal sealed class PendingElicitationEntry
{
    public required PendingElicitationInfo Info { get; init; }
    public required TaskCompletionSource<JsonObject?> Tcs { get; init; }
}

internal sealed class PendingPlanEntry
{
    public required PendingPlanInfo Info { get; init; }
    public required TaskCompletionSource<bool> Tcs { get; init; }
}

public sealed partial class WorkerService : IWorkerService, IWorkflowWorkerDispatch
{
    /// <summary>send/wait 超时上限（15min）。</summary>
    internal const int WaitMaxMs = 900_000;
    internal const int DefaultWaitMs = 300_000;
    private const int MaxWrittenFiles = 40;
    /// <summary>Primary 完成消息 assistantText 预算（WCI-extract 对齐）。</summary>
    internal const int MaxNotifyAssistantChars = 12_000;
    /// <summary>每 duty 保留的 -sv- 导出份数。</summary>
    internal const int MaxDutyExports = 5;
    /// <summary>Next 链深度防护。</summary>
    internal const int MaxWorkerChainDepth = 8;
    private static readonly string[] WorkerChainOrder = [WorkerDutyId.Designer, WorkerDutyId.Developer, WorkerDutyId.Reviewer];
    internal const string NotifyAsyncHint =
        "Worker is running. End this turn now. When the worker finishes, the host will inject a follow-up message into the Primary chat so you can continue.";
    internal const string WaitAfterTimeoutHint =
        "Worker still running. Do not re-send (any send is rejected with WORKER_BUSY while the turn runs); " +
        "call mode=wait once with this workerId (and localId) to await it. " +
        "status/messages/output/create are removed from the tool API.";
    internal const string WaitAfterTimeoutMcpPrimaryHint =
        "Worker still running. Do not re-send (any send is rejected with WORKER_BUSY while the turn runs). " +
        "To stop waiting: call mode=wait with notifyMode:\"primary\" (or notifyPrimaryOnComplete:true — same " +
        "effect) and this workerId/localId — " +
        "it registers an async completion callback and returns immediately; the host will inject a follow-up " +
        "message into the Primary chat when the worker finishes (end your turn now, do not poll). " +
        "Alternatively call mode=wait once (without the flag) to block until idle. " +
        "status/messages/output/create are removed from the tool API.";

    internal static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    private readonly IAgentManagerFactory _agents;
    private readonly IAgentsConfig _config;
    private readonly IHostBridgeClient _bridge;
    private readonly IWorkspaceRegistry _registry;
    private readonly IWorkerEventSink _sink;
    private readonly WorkerServiceOptions _opts;

    private readonly object _stateLock = new();
    /// <summary>workspaceId → pool（workerId → slot）。池操作以 workspaceId 为第一维（§2.3）。</summary>
    private readonly Dictionary<string, Dictionary<string, WorkerSlot>> _pools = new(StringComparer.Ordinal);
    /// <summary>workerId → workspaceId（worker 归属创建时的 workspace，永不跨区迁移）。</summary>
    private readonly Dictionary<string, string> _workerWorkspace = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingPermissionEntry> _pendingPermissions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingConfirmEntry> _pendingConfirms = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingElicitationEntry> _pendingElicitations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingPlanEntry> _pendingPlans = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _selections = new(StringComparer.Ordinal);
    private readonly HashSet<string> _restoredWorkspaces = new(StringComparer.Ordinal);
    /// <summary>首次 BuildState 才 restore lastUsed；之后新注册的工作区只标记、不拉起 worker。</summary>
    private bool _initialRestorePassDone;
    private long _stateSeq;
    private int _idCounter;
    private int _workflowAgentSeq;

    /// <summary>workflow 引擎接线（TS setWorkflowRunner 同构；WorkflowEngine 未就绪时 null）。</summary>
    private Func<WorkflowRunToolRequest, Task<JsonObject?>>? _workflowRunner;
    private Func<string, int, Task<JsonObject?>>? _workflowWaitRunner;
    private Func<string, bool>? _workflowStopRunner;

    public WorkerService(
        IAgentManagerFactory agentManagerFactory,
        IAgentsConfig config,
        IHostBridgeClient bridge,
        IWorkspaceRegistry registry,
        IWorkerEventSink sink,
        WorkerServiceOptions opts)
    {
        _agents = agentManagerFactory ?? throw new ArgumentNullException(nameof(agentManagerFactory));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _sink = sink ?? throw new ArgumentNullException(nameof(sink));
        _opts = opts ?? new WorkerServiceOptions();
    }

    // ───────────────────────────── 基础工具 ─────────────────────────────

    private static string NewId(string prefix)
    {
        var bytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(4);
        return $"{prefix}_{Convert.ToHexString(bytes).ToLowerInvariant()}";
    }

    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static WorkerServerException Err(string code, string message) => new(code, message);

    private static int ClampTimeoutMs(int? raw, WorkerServiceOptions opts)
    {
        var n = raw.HasValue && raw.Value > 0 ? raw.Value : DefaultWaitMs;
        return Math.Min(WaitMaxMs, Math.Max(Math.Max(1, opts.WaitMinMs), n));
    }

    private string DerivedWorkerToken(string workerId)
    {
        if (string.IsNullOrEmpty(_opts.ServerSecret)) return _opts.ServerToken;
        using var hmac = new System.Security.Cryptography.HMACSHA256(System.Text.Encoding.UTF8.GetBytes(_opts.ServerSecret));
        return Convert.ToHexString(hmac.ComputeHash(System.Text.Encoding.UTF8.GetBytes(workerId))).ToLowerInvariant();
    }

    /// <summary>workspace bridge 端点（HostBridgeClient 具体实现可提供；否则不注入 wci 等 MCP）。</summary>
    private (string Url, string Token) WorkspaceEndpoint(string workspaceId)
    {
        if (_bridge is Bridge.HostBridgeClient concrete &&
            concrete.TryGetEndpoint(workspaceId, out var url, out var token))
            return (url, token);
        return ("", "");
    }

    private WorkersConfigView Cfg => _config.Workers;

    /// <summary>v3 完成通知队列（null = 未配置，notify 关闭）。Api/CLI 经此 poll/wait/ack。</summary>
    public INotifyInbox? NotifyInbox => _opts.NotifyInbox;

    /// <summary>
    /// v3：完成通知目标 = NotifyInbox（恒存在，除非配置关闭）。独立模式不再依赖
    /// 插件 bridge 的 worker_notify capability。
    /// </summary>
    private bool HasPrimaryHandler(string workspaceId) => _opts.NotifyInbox is not null;

    private bool HasAnyClient()
    {
        lock (_stateLock) return _selections.Count > 0;
    }

    // ───────────────────────────── 池基础 ─────────────────────────────

    private Dictionary<string, WorkerSlot> Pool(string workspaceId, bool create = false)
    {
        lock (_stateLock)
        {
            if (_pools.TryGetValue(workspaceId, out var pool)) return pool;
            if (!create) return [];
            var p = new Dictionary<string, WorkerSlot>(StringComparer.Ordinal);
            _pools[workspaceId] = p;
            return p;
        }
    }

    private WorkerSlot? FindWorker(string? workerId)
    {
        if (string.IsNullOrWhiteSpace(workerId)) return null;
        lock (_stateLock)
        {
            if (_workerWorkspace.TryGetValue(workerId.Trim(), out var ws) &&
                _pools.TryGetValue(ws, out var pool) &&
                pool.TryGetValue(workerId.Trim(), out var slot))
                return slot;
            return null;
        }
    }

    private int TotalProcessCount()
    {
        lock (_stateLock)
        {
            var n = 0;
            foreach (var pool in _pools.Values)
                foreach (var slot in pool.Values)
                    n += slot.Sessions.Count;
            return n;
        }
    }

    /// <summary>workerId 的角色（"worker" | "hub"）；未知返回 null。Api 层 /tool hub→primary 升级用。</summary>
    public string? RoleOfWork(string workerId)
    {
        if (string.IsNullOrWhiteSpace(workerId)) return null;
        var slot = FindWorker(workerId);
        return slot?.Role;
    }

    /// <summary>workerId 归属 workspaceId；未知返回 null（hub→primary 升级后 header 兜底）。</summary>
    public string? WorkspaceIdOfWork(string workerId)
    {
        if (string.IsNullOrWhiteSpace(workerId)) return null;
        var slot = FindWorker(workerId);
        return slot?.WorkspaceId;
    }

    /// <summary>developer 全局最多 1（跨池计数）。</summary>
    private int DeveloperWorkerCount(string? exceptWorkerId = null)
    {
        lock (_stateLock)
        {
            var n = 0;
            foreach (var pool in _pools.Values)
                foreach (var slot in pool.Values)
                    if (!string.Equals(slot.WorkerId, exceptWorkerId, StringComparison.Ordinal) &&
                        slot.Duty == WorkerDutyId.Developer)
                        n++;
            return n;
        }
    }

    private bool IsSlotBusy(WorkerSlot slot)
    {
        lock (_stateLock) return slot.Sessions.Values.Any(s => s.Busy);
    }

    private List<WorkerSlot> PoolSlots(string? workspaceId)
    {
        lock (_stateLock)
        {
            IEnumerable<WorkerSlot> slots = workspaceId is null
                ? _pools.Values.SelectMany(p => p.Values)
                : _pools.TryGetValue(workspaceId, out var pool) ? pool.Values : [];
            return [.. slots];
        }
    }

    private List<WorkerListItem> ListWorkers(string? workspaceId) =>
        PoolSlots(workspaceId).Select(ToListItem).ToList();

    private WorkspaceInfo RequireWorkspace(string? workspaceId)
    {
        if (string.IsNullOrWhiteSpace(workspaceId))
            throw Err(ErrorCodes.MissingParam, "workspaceId is required");
        var ws = _registry.Get(workspaceId);
        if (ws is null)
            throw Err(ErrorCodes.NoWorkspace, $"workspace not registered: {workspaceId}");
        return ws;
    }

    // ───────────────────────────── 列表项 ─────────────────────────────

    private WorkerListItem ToListItem(WorkerSlot s)
    {
        WorkerSession? active;
        bool busy;
        bool pendingPermission;
        WorkerSessionInfo[] sessions;
        lock (_stateLock)
        {
            active = s.ActiveLocalId != null && s.Sessions.TryGetValue(s.ActiveLocalId, out var a) ? a : null;
            busy = s.Sessions.Values.Any(x => x.Busy);
            pendingPermission = s.Sessions.Values.Any(x => x.PendingPermission);
            // worker/changed 增量帧携带会话 tab（含自动标题），面板无需等下一次全量快照。
            sessions = s.Sessions.Values.Select(ToSessionInfoLocked).ToArray();
        }
        var preset = WorkerDuty.GetPreset(s.Duty);
        var item = new WorkerListItem
        {
            WorkerId = s.WorkerId,
            WorkspaceId = s.WorkspaceId,
            Label = s.Label,
            AgentName = s.AgentName,
            Duty = s.Duty,
            Role = s.Role,
            CanWrite = s.Role == WorkerSlot.RoleHub || preset.CanWrite,
            Status = s.Status,
            Busy = busy,
            PendingPermission = pendingPermission,
            LastActiveAt = s.LastActiveAt,
            SessionCount = s.Sessions.Count,
            ActiveLocalId = s.ActiveLocalId,
            ActiveSessionId = active?.SessionId,
            Cwd = s.Cwd ?? active?.Cwd,
            ModelId = active?.Manager.GetSessionInfo(active.SessionId ?? "")?.CurrentModelId ?? s.PreferredModelId,
            NotifyMode = active?.NotifyMode,
            NotifyEnabled = active != null ? active.NotifyMode != WorkerNotifyMode.None : null,
            NotifyPending = active != null ? active.PendingPrimaryNotify != null : null,
            WrittenFiles = s.WrittenFiles.TakeLast(MaxWrittenFiles).ToList(),
            Sessions = sessions.ToList(),
        };
        if (active != null)
        {
            var info = active.Manager.GetSessionInfo(active.SessionId ?? "");
            item.AvailableModels = info.Models;
            if (!string.IsNullOrEmpty(info.CurrentModelId)) item.ModelId = info.CurrentModelId;
            item.AvailableCommands = active.AvailableCommands;
            item.Pid = active.Manager.Pid;                       // 进程监控行（§12 metrics）
            item.ProcessStartTime = active.Manager.ProcessStartTime;
        }
        return item;
    }

    private WorkerSessionInfo ToSessionInfo(WorkerSession sess)
    {
        lock (_stateLock)
        {
            return new WorkerSessionInfo
            {
                LocalId = sess.LocalId,
                SessionId = sess.SessionId,
                Title = sess.Title,
                Busy = sess.Busy,
                PendingPermission = sess.PendingPermission,
                Status = sess.Status,
                QueueDepth = 0, // 队列仅 auto-continue 使用（send 仅 idle，无 poll 队列）
                NotifyMode = sess.NotifyMode,
                NotifyEnabled = sess.NotifyMode != WorkerNotifyMode.None,
                NotifyPending = sess.PendingPrimaryNotify != null,
                Usage = sess.Usage,
                UsageDisplay = sess.Usage is null ? null : BuildUsageDisplay(sess.Usage),
            };
        }
    }

    private static UsageDisplay BuildUsageDisplay(TurnUsage u) => new()
    {
        ContextTokens = u.TotalTokens,
        TurnInputTokens = u.InputTokens,
        TurnOutputTokens = u.OutputTokens,
        CacheReadRate = u.InputTokens is > 0 && u.CacheReadTokens is >= 0
            ? Math.Min(1.0, (double)u.CacheReadTokens.Value / u.InputTokens.Value)
            : null,
    };

    private List<WorkerSessionInfo> SessionsOf(WorkerSlot slot)
    {
        lock (_stateLock) return slot.Sessions.Values.Select(ToSessionInfoLocked).ToList();
    }

    private WorkerSessionInfo ToSessionInfoLocked(WorkerSession sess) => new()
    {
        LocalId = sess.LocalId,
        SessionId = sess.SessionId,
        Title = sess.Title,
        Busy = sess.Busy,
        PendingPermission = sess.PendingPermission,
        Status = sess.Status,
        QueueDepth = 0,
        NotifyMode = sess.NotifyMode,
        NotifyEnabled = sess.NotifyMode != WorkerNotifyMode.None,
        NotifyPending = sess.PendingPrimaryNotify != null,
        Usage = sess.Usage,
        UsageDisplay = sess.Usage is null ? null : BuildUsageDisplay(sess.Usage),
    };

    // ───────────────────────────── agent entry 解析 ─────────────────────────────

    private async Task<AgentEntry?> ResolveAgentEntryAsync(string agentName, string workspaceId)
    {
        var entry = _config.GetAgent(agentName);
        if (entry is not null) return entry;
        // 虚拟 agent：经 bridge resolve_agent 向插件要完整 entry（bridge 不可用 → UNKNOWN_AGENT）
        var res = await _bridge.CallAsync(workspaceId, "resolve_agent",
            new JsonObject { ["name"] = agentName }).ConfigureAwait(false);
        if (res?["entry"] is JsonObject eo)
        {
            var virtualEntry = MapVirtualEntry(agentName, eo);
            if (!string.IsNullOrEmpty(virtualEntry.Command)) return virtualEntry;
        }
        if (res is not null && res["command"] is JsonValue)
        {
            var virtualEntry = MapVirtualEntry(agentName, res);
            if (!string.IsNullOrEmpty(virtualEntry.Command)) return virtualEntry;
        }
        return null;
    }

    internal static AgentEntry MapVirtualEntry(string name, JsonObject eo)
    {
        var mapped = new AgentEntry { Name = name, Virtual = true };
        if (eo["command"] is JsonValue cv && cv.TryGetValue<string>(out var cmd)) mapped.Command = cmd;
        if (eo["args"] is JsonArray arr)
            foreach (var n in arr)
                if (n is JsonValue v && v.TryGetValue<string>(out var s)) mapped.Args.Add(s);
        if (eo["env"] is JsonObject env)
            foreach (var (k, v) in env)
                if (v is JsonValue jv && jv.TryGetValue<string>(out var s)) mapped.Env[k] = s;
        if (eo["spawnMode"] is JsonValue sm && sm.TryGetValue<string>(out var sp)) mapped.SpawnMode = sp;
        if (eo["approvalMode"] is JsonValue am && am.TryGetValue<string>(out var ap)) mapped.ApprovalMode = ap;
        if (eo["defaultModel"] is JsonValue dm && dm.TryGetValue<string>(out var dmo)) mapped.DefaultModel = dmo;
        if (eo["acpFsBridge"] is JsonValue fb && fb.TryGetValue<string>(out var fbs)) mapped.AcpFsBridge = fbs;
        return mapped;
    }

    private async Task RequireAgentKnownAsync(string agentName, string workspaceId)
    {
        if (string.IsNullOrWhiteSpace(agentName))
            throw Err(ErrorCodes.MissingParam, "agentName is required to create a new worker. Call mode=list for availableAgents.");
        if (_config.GetAgent(agentName) is not null) return;
        if (await ResolveAgentEntryAsync(agentName, workspaceId).ConfigureAwait(false) is not null) return;
        throw Err(ErrorCodes.UnknownAgent, $"unknown agent: {agentName}");
    }

    // ───────────────────────────── 面板创建 ─────────────────────────────

    /// <summary>新建 worker — 仅面板（ensureWorker 已对 primary/worker MCP 关门）。</summary>
    public WorkerListItem Create(string workspaceId, string agentName, string duty, string? label, bool forceNew, string? modelId, string callerChannel,
        string role = WorkerSlot.RoleWorker)
    {
        var ws = RequireWorkspace(workspaceId);
        var pool = Pool(workspaceId, create: true);

        // ── Hub（专属 Primary 会话）：仅面板可建；每 workspace 至多 1 个，重复创建幂等返回。──
        if (role == WorkerSlot.RoleHub)
        {
            if (callerChannel != "panel")
                throw Err(ErrorCodes.ForbiddenMode, "hub role can only be created from the panel");
            lock (_stateLock)
            {
                var existing = pool.Values.FirstOrDefault(s => s.Role == WorkerSlot.RoleHub);
                if (existing is not null)
                {
                    // 已有 hub：busy 也照常返回（面板复选同一会话；send 由 busy gate 拒）。
                    existing.LastActiveAt = Now;
                    return ToListItem(existing);
                }
            }
            var hubSlot = new WorkerSlot
            {
                WorkerId = NewId("hub"),
                Label = (label ?? $"hub:{agentName}").Trim(),
                AgentName = agentName,
                Duty = WorkerDutyId.Default, // 占位语义；hub 不参与 duty 池（Role 过滤）
                Role = WorkerSlot.RoleHub,
                PreferredModelId = modelId?.Trim(),
                ActiveLocalId = NewId("s"),
                Cwd = ws.WorkspacePath,
                Status = WorkerSlotStatus.Starting,
                CreatedAt = Now,
                LastActiveAt = Now,
                WorkspaceId = workspaceId,
                WorkspacePath = ws.WorkspacePath,
            };
            lock (_stateLock)
            {
                pool[hubSlot.WorkerId] = hubSlot;
                _workerWorkspace[hubSlot.WorkerId] = workspaceId;
            }
            _sink.WorkerChanged(workspaceId, ToListItem(hubSlot));
            try
            {
                var hubSess = SpawnSessionAsync(hubSlot, hubSlot.ActiveLocalId!, ws.WorkspacePath, modelId?.Trim()).GetAwaiter().GetResult();
                lock (_stateLock)
                {
                    hubSlot.Sessions[hubSess.LocalId] = hubSess;
                    hubSlot.ActiveLocalId = hubSess.LocalId;
                    hubSlot.Status = WorkerSlotStatus.Idle;
                }
                FireWorkerChanged(hubSlot);
                // 不写 lastUsed：hub 不污染 worker duty 的复用记忆。
                return ToListItem(hubSlot);
            }
            catch (Exception err)
            {
                lock (_stateLock)
                {
                    hubSlot.Status = WorkerSlotStatus.Error;
                    hubSlot.LastError = err.Message;
                    pool.Remove(hubSlot.WorkerId);
                    _workerWorkspace.Remove(hubSlot.WorkerId);
                }
                _sink.WorkerRemoved(workspaceId, hubSlot.WorkerId);
                throw;
            }
        }

        lock (_stateLock)
        {
            var cfg = Cfg;
            // maxWorkers 只数 duty worker（hub 是基础设施，不占容量）。
            var dutyCount = pool.Values.Count(s => s.Role != WorkerSlot.RoleHub);
            if (cfg.MaxWorkers > 0 && dutyCount >= cfg.MaxWorkers)
                throw Err(ErrorCodes.MaxWorkers, $"maxWorkers ({cfg.MaxWorkers}) reached");
            if (cfg.MaxAgentProcesses > 0 && TotalProcessCount() >= cfg.MaxAgentProcesses)
                throw Err(ErrorCodes.MaxProcesses, $"maxAgentProcesses ({cfg.MaxAgentProcesses}) reached");
        }
        var dutyId = WorkerDuty.ResolveDuty(duty);
        if (dutyId == WorkerDutyId.Developer && DeveloperWorkerCount() >= 1)
            throw Err(ErrorCodes.DeveloperLimit,
                "Only one developer worker is allowed at a time. Stop the existing developer worker first.");
        RequireAgentKnownAsync(agentName, workspaceId).GetAwaiter().GetResult();

        var slot = new WorkerSlot
        {
            WorkerId = NewId("w"),
            Label = (label ?? $"{agentName}:{dutyId}").Trim(),
            AgentName = agentName,
            Duty = dutyId,
            PreferredModelId = modelId?.Trim(),
            ActiveLocalId = NewId("s"),
            Cwd = ws.WorkspacePath,
            Status = WorkerSlotStatus.Starting,
            CreatedAt = Now,
            LastActiveAt = Now,
            WorkspaceId = workspaceId,
            WorkspacePath = ws.WorkspacePath,
        };
        lock (_stateLock)
        {
            pool[slot.WorkerId] = slot;
            _workerWorkspace[slot.WorkerId] = workspaceId;
        }
        _sink.WorkerChanged(workspaceId, ToListItem(slot));

        try
        {
            var preferred = modelId?.Trim();
            var sess = SpawnSessionAsync(slot, slot.ActiveLocalId!, ws.WorkspacePath, preferred).GetAwaiter().GetResult();
            lock (_stateLock)
            {
                slot.Sessions[sess.LocalId] = sess;
                slot.ActiveLocalId = sess.LocalId;
                slot.Status = WorkerSlotStatus.Idle;
            }
            FireWorkerChanged(slot);
            if (callerChannel == "panel")
                PatchLastUsedSafe(dutyId, agentName, slot.Label, preferred);
            return ToListItem(slot);
        }
        catch (Exception err)
        {
            lock (_stateLock)
            {
                slot.Status = WorkerSlotStatus.Error;
                slot.LastError = err.Message;
                pool.Remove(slot.WorkerId);
                _workerWorkspace.Remove(slot.WorkerId);
            }
            _sink.WorkerRemoved(workspaceId, slot.WorkerId);
            throw;
        }
    }

    private void PatchLastUsedSafe(string duty, string agentName, string? label, string? modelId)
    {
        try
        {
            _config.PatchLastUsed(duty, agentName, label, modelId);
        }
        catch (Exception err)
        {
            _sink.Log("warn", $"[workers] persistLastUsed failed: {err.Message}");
        }
    }
}
