using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace Coax.Desktop.Services.MasterWorker;

/// <summary>一条 Worker 回合结束通知（Worker → Master / worker_wait）。</summary>
public sealed class WorkerNotice
{
    public long Seq { get; set; }
    public string Workspace { get; set; } = "";
    public string Worker { get; set; } = "";
    public string SessionLocalId { get; set; } = "";
    public string SessionAgentId { get; set; } = "";
    public string Status { get; set; } = "completed";
    public bool Ok { get; set; } = true;
    public string Summary { get; set; } = "";
    public string Error { get; set; } = "";
    public long FinishedAt { get; set; }
    /// <summary>可核实的变更证据；旧版通知没有该字段，反序列化为 null（向后兼容）。</summary>
    public WorkerEvidence? Evidence { get; set; }

    /// <summary>给 Master 的验收提示：先核对证据 / 测试，再决定是否合并。</summary>
    public static string AcceptanceHintFor(string status) =>
        string.Equals(status, "completed", StringComparison.Ordinal)
            ? "请先核对以上变更证据（分支 / HEAD / 变更文件与 diffstat）并运行必要测试，确认后再合并到主工作区。"
            : "请先核对失败原因与变更证据，确认影响后再决定重试、修复或合并到主工作区。";

    public JsonObject ToJson()
    {
        var o = new JsonObject
        {
            ["ok"] = true,
            ["seq"] = Seq,
            ["worker"] = Worker,
            ["sessionLocalId"] = SessionLocalId,
            ["sessionAgentId"] = SessionAgentId,
            ["status"] = Status,
            ["success"] = Ok,
            ["summary"] = Summary,
            ["finishedAt"] = FinishedAt,
            ["acceptanceHint"] = AcceptanceHintFor(Status),
        };
        if (!string.IsNullOrWhiteSpace(Error)) o["error"] = Error;
        if (Evidence is not null) o["evidence"] = Evidence.ToJson();
        return o;
    }

    public static WorkerNotice? FromJson(JsonObject o)
    {
        var worker = (string?)o["worker"];
        if (string.IsNullOrEmpty(worker)) return null;
        return new WorkerNotice
        {
            Seq = o["seq"] is JsonValue sv && sv.TryGetValue<long>(out var seq) ? seq : 0,
            Worker = worker!,
            SessionLocalId = (string?)o["sessionLocalId"] ?? "",
            SessionAgentId = (string?)o["sessionAgentId"] ?? "",
            Status = (string?)o["status"] ?? "completed",
            Ok = o["success"] is not JsonValue okv || !okv.TryGetValue<bool>(out var ok) || ok,
            Summary = (string?)o["summary"] ?? "",
            Error = (string?)o["error"] ?? "",
            FinishedAt = o["finishedAt"] is JsonValue fv && fv.TryGetValue<long>(out var at) ? at : 0,
            Evidence = o["evidence"] is JsonObject ev ? WorkerEvidence.FromJson(ev) : null,
        };
    }
}

/// <summary>
/// 主从工作区的完成通知收件箱（每工作区一份）：
/// 通知落 <c>&lt;workspace&gt;/.vscode/.wci/master-worker/notifications.jsonl</c>，消费后记 <c>notifications.ack</c>；
/// <c>worker_wait</c> 在这里等待，Master 注入通过 <see cref="PeekPending"/> / <see cref="AckUpTo"/> 逐条确认。
/// </summary>
public sealed class MasterWorkerCoordinator
{
    private static readonly ConcurrentDictionary<string, MasterWorkerCoordinator> Instances =
        new(StringComparer.OrdinalIgnoreCase);

    public static MasterWorkerCoordinator For(string workspace) =>
        Instances.GetOrAdd(MasterWorkerStore.NormalizeRoot(workspace),
            root => new MasterWorkerCoordinator(root));
#if COAX_PROBE
    /// <summary>探针：丢弃内存态，模拟应用重启后从 notifications.jsonl / ack 重新加载。</summary>
    internal static void ResetForProbe(string workspace) =>
        Instances.TryRemove(MasterWorkerStore.NormalizeRoot(workspace), out _);
#endif

    private readonly object _gate = new();
    private readonly List<WorkerNotice> _pending = [];
    private readonly List<WorkerNotice> _history = [];
    private readonly SemaphoreSlim _signal = new(0, int.MaxValue);
    private readonly string _workspace;
    private string NoticePath => Path.Combine(_workspace, ".vscode", ".wci", "master-worker", "notifications.jsonl");
    private string AckPath => Path.Combine(_workspace, ".vscode", ".wci", "master-worker", "notifications.ack");
    private string WaitCursorPath => Path.Combine(_workspace, ".vscode", ".wci", "master-worker", "wait.cursor");
    private bool _loaded;
    private long _nextSeq = 1;
    private long _lastAck;
    private long _waitCursor;

    private MasterWorkerCoordinator(string workspace) => _workspace = workspace;

    private void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            var ackText = WorkspaceStore.ReadAllText(AckPath);
            if (!string.IsNullOrWhiteSpace(ackText) && long.TryParse(ackText.Trim(), out var ack)) _lastAck = ack;
            var cursorText = WorkspaceStore.ReadAllText(WaitCursorPath);
            if (!string.IsNullOrWhiteSpace(cursorText) && long.TryParse(cursorText.Trim(), out var cursor))
                _waitCursor = cursor;
            var text = WorkspaceStore.ReadAllText(NoticePath);
            if (string.IsNullOrWhiteSpace(text)) return;
            foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                if (JsonNode.Parse(line) is not JsonObject o) continue;
                var notice = WorkerNotice.FromJson(o);
                if (notice is null) continue;
                if (notice.Seq >= _nextSeq) _nextSeq = notice.Seq + 1;
                _history.Add(notice);
                if (notice.Seq <= _lastAck) continue;
                _pending.Add(notice);
            }
        }
        catch (Exception)
        {
            // 通知文件损坏不阻断会话；内存队列照常工作。
        }
    }

    private void PersistNotice(WorkerNotice notice)
    {
        if (MasterWorkerStore.IsProbeProtected(_workspace)) return;
        try { WorkspaceStore.AppendText(NoticePath, notice.ToJson().ToJsonString() + "\n"); }
        catch (Exception) { /* 落盘失败只丢重启补投能力，不阻断当前通知 */ }
    }

    private void WriteAck(long seq)
    {
        if (MasterWorkerStore.IsProbeProtected(_workspace)) return;
        try { WorkspaceStore.WriteAllText(AckPath, seq.ToString()); }
        catch (Exception) { /* 同上 */ }
    }

    private void WriteWaitCursor(long seq)
    {
        if (MasterWorkerStore.IsProbeProtected(_workspace)) return;
        try { WorkspaceStore.WriteAllText(WaitCursorPath, seq.ToString()); }
        catch (Exception) { /* 同上 */ }
    }

    /// <summary>入队一条完成通知：持久化并唤醒等待者（不直接消费，由 Master / worker_wait 各自取）。</summary>
    public WorkerNotice Enqueue(WorkerNotice notice)
    {
        lock (_gate)
        {
            EnsureLoaded();
            notice.Seq = _nextSeq++;
            notice.Workspace = _workspace;
            _pending.Add(notice);
            _history.Add(notice);
            PersistNotice(notice);
        }
        try { _signal.Release(); }
        catch (Exception) { /* 计数上限溢出不可能出现 */ }
        return notice;
    }

    /// <summary>指定 Worker 最新已落盘通知序号（worker_send 等新完成通知时作基线）。</summary>
    public long LatestSeqFor(string worker)
    {
        lock (_gate)
        {
            EnsureLoaded();
            var max = 0L;
            foreach (var notice in _history)
            {
                if (string.Equals(notice.Worker, worker, StringComparison.Ordinal) && notice.Seq > max)
                    max = notice.Seq;
            }
            return max;
        }
    }

    /// <summary>查看全部待投递给 Master 的通知（按 Seq 升序；不推进 ack）。</summary>
    public IReadOnlyList<WorkerNotice> PeekPending()
    {
        lock (_gate)
        {
            EnsureLoaded();
            return _pending.OrderBy(n => n.Seq).ToArray();
        }
    }

    /// <summary>确认某条通知已交给 Master（发送成功或已入 Master 队列），推进并持久化 ack。</summary>
    public void AckUpTo(long seq)
    {
        lock (_gate)
        {
            EnsureLoaded();
            _pending.RemoveAll(n => n.Seq <= seq);
            if (seq > _lastAck)
            {
                _lastAck = seq;
                WriteAck(seq);
            }
        }
    }

    /// <summary>
    /// 长轮询等待一条匹配的完成通知；超时返回 null。worker_wait 走独立游标（wait.cursor），
    /// 不与推送 Master 的 pending/ack 争用，通知推送后仍可被 worker_wait 取到一次。
    /// </summary>
    public async Task<WorkerNotice?> WaitAsync(Func<WorkerNotice, bool>? match, int timeoutMs, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + Math.Clamp(timeoutMs, 0, 600_000);
        while (true)
        {
            lock (_gate)
            {
                EnsureLoaded();
                var hit = _history
                    .Where(n => n.Seq > _waitCursor && (match is null || match(n)))
                    .OrderBy(n => n.Seq)
                    .FirstOrDefault();
                if (hit is not null)
                {
                    _waitCursor = hit.Seq;
                    WriteWaitCursor(hit.Seq);
                    return hit;
                }
            }
            var remaining = deadline - Environment.TickCount64;
            if (remaining <= 0 || ct.IsCancellationRequested) return null;
            try
            {
                if (!await _signal.WaitAsync(TimeSpan.FromMilliseconds(Math.Min(remaining, 500)), ct)
                        .ConfigureAwait(false))
                    continue;
            }
            catch (OperationCanceledException)
            {
                return null;
            }
        }
    }
}
