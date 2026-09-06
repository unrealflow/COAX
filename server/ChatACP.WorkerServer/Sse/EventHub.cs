using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using ChatACP.WorkerServer.Core;

namespace ChatACP.WorkerServer;

/// <summary>单条 SSE 连接：出站帧通道 + 该连接的 worker 订阅（null = 跟随全局选中）。</summary>
public sealed class SseConnection
{
    public required string Id { get; init; }
    public required Channel<string> Outbound { get; init; }
    public string? Selection { get; set; }
}

/// <summary>
/// SSE 下行 hub（IWorkerEventSink 实现，设计文档 §8.3/§8.5）：
/// 帧格式 `id: &lt;seq&gt;\nevent: &lt;type&gt;\ndata: &lt;json&gt;\n\n`；
/// worker 作用域帧（chunk/messages/metrics/status）只发给订阅匹配的连接，其余广播；
/// 重放不做（客户端重连后无条件 refetch state，按 stateSeq 丢弃缓冲）。
/// </summary>
public sealed class EventHub : IWorkerEventSink
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly ConcurrentDictionary<string, SseConnection> _connections = new();
    private long _seq;
    private readonly object _seqLock = new();

    public string ServerVersion { get; set; } = "0.1.0";
    /// <summary>全局选中 worker（前端无连接标识头，按 §12 的 server 全局共享先例）。</summary>
    public volatile string? GlobalSelection;
    public int ConnectionCount => _connections.Count;
    public long CurrentSeq => Interlocked.Read(ref _seq);

    public SseConnection Connect()
    {
        var conn = new SseConnection
        {
            Id = "c" + Guid.NewGuid().ToString("N")[..12],
            Outbound = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true }),
        };
        _connections[conn.Id] = conn;
        var hello = System.Text.Json.JsonSerializer.Serialize(new { serverVersion = ServerVersion, stateSeq = CurrentSeq }, Json);
        conn.Outbound.Writer.TryWrite($"event: hello\ndata: {hello}\n\n");
        return conn;
    }

    public void Disconnect(string connectionId)
    {
        if (_connections.TryRemove(connectionId, out var conn)) conn.Outbound.Writer.TryComplete();
    }

    public void SetGlobalSelection(string? workerId) => GlobalSelection = workerId;

    private void Emit(string? targetWorkerId, string type, object payload)
    {
        long seq;
        string data;
        lock (_seqLock)
        {
            seq = Interlocked.Increment(ref _seq);
            data = System.Text.Json.JsonSerializer.Serialize(payload, Json);
        }
        var frame = $"id: {seq}\nevent: {type}\ndata: {data}\n\n";
        foreach (var conn in _connections.Values)
        {
            var sel = conn.Selection ?? GlobalSelection;
            if (targetWorkerId is null || sel is null || sel == targetWorkerId)
                conn.Outbound.Writer.TryWrite(frame);
        }
    }

    // ───────── IWorkerEventSink ─────────

    public void WorkspaceChanged(IReadOnlyList<WorkspaceInfo> workspaces) =>
        Emit(null, "workspace/changed", new { workspaces });

    public void WorkerChanged(string workspaceId, WorkerListItem worker) =>
        Emit(worker.WorkerId, "worker/changed", new { workspaceId, worker });

    public void WorkerRemoved(string workspaceId, string workerId) =>
        Emit(workerId, "worker/removed", new { workspaceId, workerId });

    public void WorkerFocus(string workspaceId, string workerId) =>
        Emit(null, "worker/focus", new { workspaceId, workerId });

    public void WorkerChunk(string workspaceId, string workerId, string localId, WorkerMessageRecord record, long revision) =>
        Emit(workerId, "worker/chunk", new { workspaceId, workerId, localId, record, revision });

    public void WorkerMessages(string workspaceId, string workerId, string localId, List<WorkerMessageRecord> messages, bool truncated, long revision) =>
        Emit(workerId, "worker/messages", new { workspaceId, workerId, localId, messages, truncated, revision });

    public void WorkerStatus(string workspaceId, string workerId, string? localId, string status, bool? busy) =>
        Emit(workerId, "worker/status", new { workspaceId, workerId, localId, status, busy });

    public void WorkerMetrics(string workspaceId, string workerId, int pid, double cpuPercent, long memBytes, double uptimeSec) =>
        Emit(workerId, "worker/metrics", new { workspaceId, workerId, pid, cpuPercent, memBytes, uptimeSec });

    public void PermissionRequested(string workspaceId, PendingPermissionInfo info) => Emit(null, "permission/requested", info);
    public void PermissionResolved(string workspaceId, string requestId) => Emit(null, "permission/resolved", new { workspaceId, requestId });
    public void ConfirmRequested(string workspaceId, PendingConfirmInfo info) => Emit(null, "confirm/requested", info);
    public void ConfirmResolved(string workspaceId, string requestId) => Emit(null, "confirm/resolved", new { workspaceId, requestId });
    public void ElicitationRequested(string workspaceId, PendingElicitationInfo info) => Emit(null, "elicitation/requested", info);
    public void ElicitationResolved(string workspaceId, string requestId) => Emit(null, "elicitation/resolved", new { workspaceId, requestId });
    public void PlanRequested(string workspaceId, PendingPlanInfo info) => Emit(null, "plan/requested", info);
    public void PlanResolved(string workspaceId, string requestId) => Emit(null, "plan/resolved", new { workspaceId, requestId });

    public void WorkflowChanged(string workspaceId, IReadOnlyList<WorkflowListItem> workflows) =>
        Emit(null, "workflow/changed", new { workspaceId, workflows });

    public void WorkflowScript(string workflowId, string script, WorkflowDiagnostics? diagnostics, string? metaName, string? metaDescription, string? filePath, string? storage) =>
        Emit(null, "workflow/script", new { workflowId, script, diagnostics, metaName, metaDescription, filePath, storage });

    public void WorkflowState(string workspaceId, string workflowId, WorkflowRun run, string? lastError, string? reportPath) =>
        Emit(null, "workflow/state", new { workspaceId, workflowId, run, lastError, reportPath });

    public void WorkflowFocus(string workspaceId, string workflowId) =>
        Emit(null, "workflow/focus", new { workspaceId, workflowId });

    public void WorkflowDiagnostics(string workspaceId, string workflowId, WorkflowDiagnostics diag) =>
        Emit(null, "workflow/diagnostics", new { workspaceId, workflowId, ok = diag.Ok, error = diag.Error, name = diag.Name, description = diag.Description });

    public void WorkflowExported(string workspaceId, string workflowId, string path) =>
        Emit(null, "workflow/exported", new { workspaceId, workflowId, path });

    public void SpectatorsChanged(IReadOnlyList<SubagentSpectatorUi> spectators) =>
        Emit(null, "spectator/changed", new { spectators });

    public void AgentsChanged(string? workspaceId, IReadOnlyList<AgentNameEntry> names) =>
        Emit(null, "agents/changed", new { workspaceId, names });

    public void Log(string level, string message) => Emit(null, "log", new { level, message });

    // ───────── v3：完成通知帧（NotifyInbox OnAvailable/OnConsumed → Program 订阅转发）─────────

    public void NotificationAvailable(string workspaceId, long seq) =>
        Emit(null, "notification/available", new { workspaceId, seq });

    public void NotificationConsumed(string workspaceId, long seq) =>
        Emit(null, "notification/consumed", new { workspaceId, seq });

    /// <summary>agents.json 变更（含 ChatACP 侧外部修改）→ 面板重拉 themes.prefs / 配置视图。</summary>
    public void ConfigChanged() => Emit(null, "config/changed", new { });
}
