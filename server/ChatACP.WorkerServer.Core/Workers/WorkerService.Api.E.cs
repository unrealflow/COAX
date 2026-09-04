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
        var sess = ResolveSession(slot, null, null);
        if (!sess.Manager.SetConfigOptionAsync(sess.SessionId ?? "", configId, value, category).GetAwaiter().GetResult())
            throw Err(ErrorCodes.SetModelFailed, $"set_config_option failed: {configId}");
        lock (_stateLock) slot.LastActiveAt = Now;
        FireWorkerChanged(slot);
    }

    public void SwitchAgent(string workerId, string agentName)
    {
        var slot = RequireScopedWorker(workerId, null);
        var newName = (agentName ?? "").Trim();
        if (newName.Length == 0) throw Err(ErrorCodes.MissingParam, "agentName is required");
        if (newName == slot.AgentName) return;
        RequireAgentKnownAsync(newName, slot.WorkspaceId).GetAwaiter().GetResult();
        if (IsSlotBusy(slot))
            throw Err(ErrorCodes.SwitchWhileBusy, "Cannot switch agent while worker is busy");

        var oldAgent = slot.AgentName;
        var oldLabel = slot.Label;
        Dictionary<string, WorkerSession> sessions;
        lock (_stateLock)
        {
            sessions = new Dictionary<string, WorkerSession>(slot.Sessions);
            slot.Sessions.Clear();
            slot.ActiveLocalId = null;
        }
        foreach (var sess in sessions.Values)
        {
            try { DisposeSessionRuntimeAsync(sess, slot).GetAwaiter().GetResult(); }
            catch (Exception err) { _sink.Log("warn", $"[workers] switchAgent disposeSession: {err.Message}"); }
        }
        lock (_stateLock)
        {
            slot.AgentName = newName;
            if (oldLabel == $"{oldAgent}:{slot.Duty}")
                slot.Label = $"{newName}:{slot.Duty}";
            slot.PreferredModelId = null;
            slot.Status = WorkerSlotStatus.Starting;
            slot.LastError = null;
        }
        FireWorkerChanged(slot);
        var localId = NewId("s");
        try
        {
            var sess = SpawnSessionAsync(slot, localId, slot.Cwd ?? "", null).GetAwaiter().GetResult();
            lock (_stateLock)
            {
                slot.Sessions[sess.LocalId] = sess;
                slot.ActiveLocalId = sess.LocalId;
                slot.Status = WorkerSlotStatus.Idle;
            }
            // Q4a: keep the duty's last-used record in sync (agentName only).
            PatchLastUsedSafe(slot.Duty, newName, null, null);
            FireWorkerChanged(slot);
        }
        catch (Exception err)
        {
            lock (_stateLock)
            {
                slot.Status = WorkerSlotStatus.Error;
                slot.LastError = err.Message;
            }
            FireWorkerChanged(slot);
            throw;
        }
    }

    // ───────────────────────────── sessions 生命周期 ─────────────────────────────

    public WorkerSessionInfo[] Sessions(string workerId)
    {
        var slot = RequireScopedWorker(workerId, null);
        return SessionsOf(slot).ToArray();
    }

    public SessionListResult ListSessions(string workerId, string? cursor)
    {
        var slot = RequireScopedWorker(workerId, null);
        var sess = ResolveSession(slot, null, null);
        // AgentManager 返回 null = 无 SessionList 能力（非 grok/dsh）；勿折叠成空列表。
        var listed = sess.Manager.ListSessionsAsync(sess.SessionId ?? "", cursor).GetAwaiter().GetResult();
        if (listed is null)
            return new SessionListResult { Supported = false };
        listed.Supported = true;
        return listed;
    }

    public async Task LoadSessionAsync(string workerId, string sessionId)
    {
        var slot = RequireScopedWorker(workerId, null);
        var sess = ResolveSession(slot, null, null);
        bool busy;
        lock (_stateLock) busy = sess.Busy;
        if (busy) throw Err(ErrorCodes.Busy, "Worker is busy — stop the turn first");
        var sid = (sessionId ?? "").Trim();
        if (sid.Length == 0) throw Err(ErrorCodes.MissingParam, "sessionId is required");

        // 快照当前 tab 状态：若 agent 无法恢复该会话且本地兜底聚焦其他 tab，
        // 原 tab 的消息/队列/错误需原样回滚（避免切回时看到空会话）。
        List<WorkerMessageRecord> savedMessages;
        long savedRevision;
        List<QueuedPrompt> savedQueue;
        string? savedLastError;
        bool savedPendingPermission;
        lock (_stateLock)
        {
            savedMessages = [.. sess.Messages];
            savedRevision = sess.MessagesRevision;
            savedQueue = [.. sess.Queue];
            savedLastError = sess.LastError;
            savedPendingPermission = sess.PendingPermission;
        }

        lock (_stateLock)
        {
            sess.Generation += 1;
            sess.TurnGeneration = sess.Generation;
            sess.Replaying = true;
            sess.Messages.Clear();
            sess.MessagesRevision = 0;
            sess.Queue.Clear();
            sess.LastError = null;
            sess.PendingPermission = false;
            sess.Busy = true;
            sess.Status = WorkerSlotStatus.Starting;
            slot.Status = WorkerSlotStatus.Starting;
        }
        FireWorkerChanged(slot);
        try
        {
            var okLoad = await sess.Manager.LoadSessionAsync(sess.SessionId ?? "", sid, CancellationToken.None).ConfigureAwait(false);
            if (!okLoad) throw Err(ErrorCodes.SessionNotFound, $"session not found: {sid}");
            lock (_stateLock)
            {
                sess.Replaying = false;
                sess.Busy = false;
                sess.Status = WorkerSlotStatus.Idle;
                slot.Status = WorkerSlotStatus.Idle;
                slot.LastActiveAt = Now;
            }
        }
        catch (Exception err)
        {
            lock (_stateLock)
            {
                // P1-1 闭环：加载失败也恢复快照，避免点开不可加载的历史条目
                // 把当前活动 tab 的消息/队列/错误清空成"空会话"。
                RestoreSessionSnapshot(sess, savedMessages, savedRevision, savedQueue, savedLastError, savedPendingPermission);
                sess.Status = WorkerSlotStatus.Error;
                sess.LastError = err.Message;
                slot.Status = WorkerSlotStatus.Error;
                slot.LastError = err.Message;
            }
            FireWorkerChanged(slot);
            throw;
        }
        FireWorkerChanged(slot);
        PushSessionMessages(slot, sess);
    }

    /// <summary>把会话状态回滚到 LoadSessionAsync 预置 Starting/Busy/清空之前的快照。</summary>
    private static void RestoreSessionSnapshot(
        WorkerSession sess,
        List<WorkerMessageRecord> savedMessages, long savedRevision, List<QueuedPrompt> savedQueue,
        string? savedLastError, bool savedPendingPermission)
}
