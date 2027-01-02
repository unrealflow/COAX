using System.Collections.Concurrent;

namespace ChatACP.WorkerServer.Core.Workers;

/// <summary>
/// Worker/workflow 完成通知（设计文档 §4）：注入回调用方 Agent 的载体。
/// seq 为 per-workspace 单调递增；CLI（chatacp-worker-cli notify wait/poll）与
/// HTTP（notifications.wait|poll|ack）消费后 ack。
/// </summary>
public sealed class WorkerCompletionNotice
{
    public long Seq { get; set; }
    public string WorkspaceId { get; set; } = "";
    public string WorkerId { get; set; } = "";
    public string? LocalId { get; set; }
    public string Duty { get; set; } = "";
    public string? Label { get; set; }
    public string Status { get; set; } = WorkerSlotStatus.Idle;
    public bool Ok { get; set; } = true;
    public string? LastError { get; set; }
    public string? ExportPath { get; set; }
    public string? AssistantText { get; set; }
    public List<string> WrittenFiles { get; set; } = [];
    public string? Chain { get; set; }
    public string? NextHop { get; set; }
    public string? NextHopError { get; set; }
    public bool? ChainAborted { get; set; }
    public long FinishedAt { get; set; }
    /// <summary>完整注入文本（CLI --format text 输出用；HTTP 调用方可自行拼装）。</summary>
    public string Text { get; set; } = "";
}

/// <summary>
/// 完成通知队列（per-workspace，设计文档 §10.1 NotifyInbox）：
/// worker/workflow 完成 → Enqueue；调用方经 poll（非阻塞拉取即 ack）/ wait
/// （长轮询）/ ack（幂等确认）消费。可选持久化到 &lt;ws&gt;/.vscode/.wci/host/worker-notifications.jsonl，
/// server 重启后恢复未消费通知。
/// </summary>
public interface INotifyInbox
{
    /// <summary>入队一条完成通知（自动分配 seq，广播 OnAvailable）。</summary>
    void Enqueue(string workspaceId, WorkerCompletionNotice notice);

    /// <summary>非阻塞拉取未消费通知（拉取即 ack；workspaceId 为空 = 全部工作区）。</summary>
    List<WorkerCompletionNotice> Poll(string? workspaceId);

    /// <summary>长轮询：有新通知立即返回；超时返回 null。</summary>
    Task<WorkerCompletionNotice?> WaitAsync(string? workspaceId, int timeoutMs, CancellationToken ct);

    /// <summary>显式确认（幂等；poll/wait 已默认 ack，供 CLI 幂等重试用）。</summary>
    bool Ack(string workspaceId, long seq);

    /// <summary>入队广播（Host 层订阅转发 SSE notification/available）。</summary>
    event Action<string, long>? OnAvailable;

    /// <summary>消费广播（poll/wait/ack 触发；Host 层订阅转发 SSE notification/consumed）。</summary>
    event Action<string, long>? OnConsumed;

    /// <summary>未消费总数（面板角标/调试）。</summary>
    int PendingCount(string? workspaceId);
}

/// <summary>NotifyInbox 默认实现：内存队列 + 可选 JSONL 持久化。</summary>
public sealed class NotifyInbox : INotifyInbox, IDisposable
{
    private readonly object _lock = new();
    private readonly ConcurrentDictionary<string, Queue<WorkerCompletionNotice>> _queues = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _seqByWorkspace = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, HashSet<long>> _consumed = new(StringComparer.Ordinal);
    private readonly int _queueLimit;
    private readonly bool _persist;
    private readonly Func<string, string>? _persistDirForWorkspace;
    private bool _disposed;

    /// <summary>
    /// 构造。
    /// </summary>
    /// <param name="queueLimit">每工作区队列上限（满则丢弃最旧并记日志）；0=不限。</param>
    /// <param name="persist">是否持久化到 &lt;ws&gt;/.vscode/.wci/host/worker-notifications.jsonl。</param>
    /// <param name="persistDirForWorkspace">workspaceId → 持久化根目录；null = 不启用持久化。</param>
    public NotifyInbox(int queueLimit = 100, bool persist = false, Func<string, string>? persistDirForWorkspace = null)
    {
        _queueLimit = Math.Max(0, queueLimit);
        _persist = persist && persistDirForWorkspace is not null;
        _persistDirForWorkspace = persistDirForWorkspace;
    }

    public event Action<string, long>? OnAvailable;
    public event Action<string, long>? OnConsumed;

    public void Enqueue(string workspaceId, WorkerCompletionNotice notice)
    {
        if (_disposed) return;
        lock (_lock)
        {
            var seq = _seqByWorkspace.AddOrUpdate(workspaceId, 1, (_, v) => v + 1);
            notice.Seq = seq;
            notice.WorkspaceId = workspaceId;
            var q = _queues.GetOrAdd(workspaceId, _ => new Queue<WorkerCompletionNotice>());
            if (_queueLimit > 0 && q.Count >= _queueLimit) q.Dequeue(); // 满则丢最旧
            q.Enqueue(notice);
            PersistAppend(workspaceId, notice);
        }
        try { OnAvailable?.Invoke(workspaceId, notice.Seq); } catch { /* 广播必须不抛 */ }
    }

    public List<WorkerCompletionNotice> Poll(string? workspaceId)
    {
        var result = new List<WorkerCompletionNotice>();
        if (_disposed) return result;
        lock (_lock)
        {
            var wsIds = workspaceId is null ? _queues.Keys.ToArray() : [workspaceId];
            foreach (var ws in wsIds)
            {
                if (!_queues.TryGetValue(ws, out var q)) continue;
                while (q.Count > 0)
                {
                    var n = q.Dequeue();
                    MarkConsumed(ws, n.Seq);
                    result.Add(n);
                }
            }
        }
        foreach (var n in result) EmitConsumed(n.WorkspaceId, n.Seq);
        return result;
    }

    /// <summary>
    /// 原子取出一条未消费通知（只取一条，不清空队列其余项）；workspaceId 为空 = 全部
    /// 工作区，取 seq 最小的一条。取出即 MarkConsumed（与 poll/wait 默认 ack 语义一致）。
    /// </summary>
    private WorkerCompletionNotice? TryTakeFirst(string? workspaceId)
    {
        if (_disposed) return null;
        lock (_lock)
        {
            if (workspaceId is not null)
            {
                if (!_queues.TryGetValue(workspaceId, out var q) || q.Count == 0) return null;
                var n = q.Dequeue();
                MarkConsumed(workspaceId, n.Seq);
                return n;
            }
            string? bestWs = null;
            Queue<WorkerCompletionNotice>? bestQ = null;
            foreach (var (ws, q) in _queues)
            {
                if (q.Count == 0) continue;
                if (bestQ is null || q.Peek().Seq < bestQ.Peek().Seq) (bestWs, bestQ) = (ws, q);
            }
            if (bestQ is null) return null;
            var notice = bestQ.Dequeue();
            MarkConsumed(bestWs!, notice.Seq);
            return notice;
        }
    }

    public async Task<WorkerCompletionNotice?> WaitAsync(string? workspaceId, int timeoutMs, CancellationToken ct)
    {
        if (_disposed) return null;
        // 快速路径：已有未消费通知直接取一条（其余排队项保留给后续 wait/poll）。
        var existing = TryTakeFirst(workspaceId);
        if (existing is not null) return existing;

        var tcs = new TaskCompletionSource<WorkerCompletionNotice?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Action<string, long>((ws, _) =>
        {
            if (workspaceId is null || ws == workspaceId)
            {
                // 只取一条：Poll 会清空整个队列，并发到达的多个完成通知会被吞掉。
                var n = TryTakeFirst(workspaceId ?? ws);
                if (n is not null) tcs.TrySetResult(n);
            }
        });
        OnAvailable += handler;
        try
        {
            // 注册后再次快速检查（避免注册间隙漏掉）。
            var again = TryTakeFirst(workspaceId);
            if (again is not null) return again;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var delay = Task.Delay(Math.Clamp(timeoutMs, 1, 900_000), cts.Token);
            var done = await Task.WhenAny(tcs.Task, delay).ConfigureAwait(false);
            if (done == tcs.Task) return await tcs.Task.ConfigureAwait(false);
            return null; // 超时
        }
        finally
        {
            OnAvailable -= handler;
        }
    }

    public bool Ack(string workspaceId, long seq)
    {
        if (_disposed) return false;
        lock (_lock)
        {
            var q = _queues.GetOrAdd(workspaceId, _ => new Queue<WorkerCompletionNotice>());
            var found = q.Any(n => n.Seq == seq);
            if (found)
            {
                var remaining = new Queue<WorkerCompletionNotice>(q.Where(n => n.Seq != seq));
                _queues[workspaceId] = remaining;
                MarkConsumed(workspaceId, seq);
            }
            else
            {
                // 可能已消费（poll/wait 默认 ack）→ 幂等成功。
                MarkConsumed(workspaceId, seq);
                found = true;
            }
            return found;
        }
    }

    public int PendingCount(string? workspaceId)
    {
        lock (_lock)
        {
            if (workspaceId is not null)
                return _queues.TryGetValue(workspaceId, out var q) ? q.Count : 0;
            return _queues.Values.Sum(q => q.Count);
        }
    }

    private void MarkConsumed(string workspaceId, long seq)
    {
        var set = _consumed.GetOrAdd(workspaceId, _ => new HashSet<long>());
        if (set.Add(seq)) EmitConsumed(workspaceId, seq);
    }

    private void EmitConsumed(string workspaceId, long seq)
    {
        try { OnConsumed?.Invoke(workspaceId, seq); } catch { /* 广播必须不抛 */ }
    }

    private void PersistAppend(string workspaceId, WorkerCompletionNotice notice)
    {
        if (!_persist || _persistDirForWorkspace is null) return;
        try
        {
            var dir = Path.Combine(_persistDirForWorkspace(workspaceId), ".vscode", ".wci", "host");
            HostIo.CreateDirectory(dir);
            var line = System.Text.Json.JsonSerializer.Serialize(notice, CoreJsonContext.Default.WorkerCompletionNotice);
            HostIo.AppendBytes(Path.Combine(dir, "worker-notifications.jsonl"),
                System.Text.Encoding.UTF8.GetBytes(line + "\n"));
        }
        catch
        {
            // 持久化失败不阻塞主流程
        }
    }

    public void Dispose()
    {
        _disposed = true;
        lock (_lock)
        {
            _queues.Clear();
            _consumed.Clear();
        }
    }
}
