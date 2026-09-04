using System.Text.Json;
using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core.Config;

namespace ChatACP.WorkerServer.Core.Workers;

// ─────────────────────────────────────────────────────────────────────────────
// IWorkerService 剩余成员：快照/订阅、wait、notify 设置、模型/agent 切换、session
// 生命周期、导出、权限/confirm/elicitation pending 与 respond、restore。
// （workerService.ts 777-812 / 1176-1238 / 1476-1645 / 2412-2560 / 2616-2664 /
// 3668-3923 / 4023-4089 移植）
// ─────────────────────────────────────────────────────────────────────────────

public partial class WorkerService
{
    {
        var slot = RequireScopedWorker(workerId, null);
        List<string> paths;
        lock (_stateLock) paths = slot.WrittenFiles.Select(w => w.Path).ToList();
        var reverted = new JsonArray();
        var errors = new JsonArray();
        foreach (var path in paths)
        {
            try
            {
                RevertFile(workerId, path);
                reverted.Add(path);
            }
            catch (Exception err)
            {
                errors.Add(new JsonObject { ["path"] = path, ["error"] = err.Message });
            }
        }
        return new JsonObject
        {
            ["reverted"] = reverted,
            ["errors"] = errors,
            ["ok"] = errors.Count == 0,
        };
    }

    /// <summary>
    /// workers.load_earlier（B8）：长会话截断后向前翻页。返回 beforeId 之前的
    /// 消息（逆序最新在前，limit 默认 200），并给出是否还有更早。
    /// </summary>
    public JsonObject LoadEarlier(string workerId, string? beforeId, int limit)
    {
        var slot = FindWorker(workerId);
        var sess = slot is not null && slot.Sessions.TryGetValue(slot.ActiveLocalId ?? "", out var s)
            ? s
            : null;
        if (sess is null)
            throw Err(ErrorCodes.WorkerNotFound, $"no active session for worker: {workerId}");
        List<WorkerMessageRecord> all;
        lock (_stateLock) all = sess.Messages.ToList();
        var cap = Math.Clamp(limit, 1, 500);
        var idx = all.Count;
        if (!string.IsNullOrEmpty(beforeId))
        {
            var found = all.FindIndex(m => m.Id == beforeId);
            if (found >= 0) idx = found;
        }
        var earlier = all.Take(idx).TakeLast(cap).ToList();
        var more = idx - earlier.Count > 0;
        return new JsonObject
        {
            ["workerId"] = workerId,
            ["localId"] = sess.LocalId,
            ["messages"] = JsonSerializer.SerializeToNode(earlier, JsonOpts) ?? new JsonArray(),
            ["more"] = more,
            ["revision"] = sess.MessagesRevision,
        };
    }

    // ───────────────────────────── 消息操作（B1/B2） ─────────────────────────────

    /// <summary>B2：rewind —— 截断目标 user 消息及其后全部内容，以编辑文本重放。
    /// 空闲会话限定；skipDutyCompose=true（编辑文本即最终形态，不重复注入 duty）。</summary>
    public async Task<WorkerSendData> RewindAsync(string workerId, string? localId, string messageId, string text)
    {
        var body = (text ?? "").Trim();
        if (body.Length == 0) throw Err(ErrorCodes.MissingParam, "text is required");
        if (string.IsNullOrWhiteSpace(messageId)) throw Err(ErrorCodes.MissingParam, "messageId is required");

        var slot = RequireScopedWorker(workerId, null);
        var sess = ResolveSession(slot, localId, null);
        bool busy;
        lock (_stateLock) busy = sess.Busy;
        if (busy) throw Err(ErrorCodes.WorkerBusy, $"worker {slot.WorkerId} session is busy; rewind only when idle");

        _sink.WorkerFocus(slot.WorkspaceId, slot.WorkerId);
        lock (_stateLock)
        {
            var idx = sess.Messages.FindIndex(m => m.Id == messageId);
            if (idx < 0) throw Err(ErrorCodes.NotFound, $"message not found: {messageId}");
            if (sess.Messages[idx].Role != "user")
                throw Err(ErrorCodes.BadJson, "only user messages can be replayed");
            sess.Messages.RemoveRange(idx, sess.Messages.Count - idx);
            sess.MessagesRevision++;
            sess.LastError = null;
            slot.LastError = null;
        }
        FireWorkerChanged(slot);
        PushSessionMessages(slot, sess);

        var run = EnqueueOrSendAsync(slot, sess, body, "panel", wait: false, skipDutyCompose: true);
        _ = run.ContinueWith(
            t => _sink.Log("warn", $"[workers] rewind send failed: {t.Exception?.GetBaseException().Message}"),
            TaskContinuationOptions.OnlyOnFaulted);
        return new WorkerSendData
        {
            WorkerId = slot.WorkerId,
            LocalId = sess.LocalId,
            SessionId = sess.SessionId,
            Delivered = true,
            Queued = false,
            TimedOut = false,
        };
    }

    /// <summary>B1：从 transcript 删除单条消息（空闲会话限定）。</summary>
    public void DeleteMessage(string workerId, string? localId, string messageId)
    {
        if (string.IsNullOrWhiteSpace(messageId)) throw Err(ErrorCodes.MissingParam, "messageId is required");
        var slot = RequireScopedWorker(workerId, null);
        var sess = ResolveSession(slot, localId, null);
        bool busy;
        lock (_stateLock) busy = sess.Busy;
        if (busy) throw Err(ErrorCodes.WorkerBusy, $"worker {slot.WorkerId} session is busy; delete only when idle");
        lock (_stateLock)
        {
            var idx = sess.Messages.FindIndex(m => m.Id == messageId);
            if (idx < 0) throw Err(ErrorCodes.NotFound, $"message not found: {messageId}");
            sess.Messages.RemoveAt(idx);
            sess.MessagesRevision++;
        }
        FireWorkerChanged(slot);
        PushSessionMessages(slot, sess);
    }

    /// <summary>B1：Fork —— 新建会话并把当前 transcript（到 messageId 为止，含）复制为新会话历史。
    /// agent 侧为全新 ACP session（无法克隆其内部上下文），UI 保留完整历史。notify 重置 none。</summary>
    public void ForkSession(string workerId, string? localId, string? messageId)
}
