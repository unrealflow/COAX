using System.Text.Json;
using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core.Acp;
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

    /// <summary>把会话状态回滚到 LoadSessionAsync 预置 Starting/Busy/清空之前的快照。</summary>
    private static void RestoreSessionSnapshot(
        WorkerSession sess,
        List<WorkerMessageRecord> savedMessages, long savedRevision, List<QueuedPrompt> savedQueue,
        string? savedLastError, bool savedPendingPermission)
    {
        sess.Replaying = false;
        sess.Busy = false;
        sess.Status = WorkerSlotStatus.Idle;
        sess.Messages.Clear();
        sess.Messages.AddRange(savedMessages);
        sess.MessagesRevision = savedRevision;
        sess.Queue.Clear();
        sess.Queue.AddRange(savedQueue);
        sess.LastError = savedLastError;
        sess.PendingPermission = savedPendingPermission;
    }

    /// <summary>Open a fresh ACP session on the worker（同进程新会话；notify 重置 none）。</summary>
    public void NewSession(string workerId)
    {
        var slot = RequireScopedWorker(workerId, null);
        var sess = ResolveSession(slot, null, null);
        bool busy;
        lock (_stateLock) busy = sess.Busy;
        if (busy) throw Err(ErrorCodes.Busy, "Worker is busy — stop the turn first");
        _ = Task.Run(async () =>
        {
            try
            {
                var newSessionId = await sess.Manager.NewSessionAsync(sess.Cwd, CancellationToken.None).ConfigureAwait(false);
                lock (_stateLock)
                {
                    sess.Generation += 1;
                    sess.Messages.Clear();
                    sess.MessagesRevision = 0;
                    sess.Queue.Clear();
                    sess.LastError = null;
                    sess.NotifyMode = WorkerNotifyMode.None; // fresh conversation resets sticky
                    sess.SessionId = newSessionId;
                    sess.Status = WorkerSlotStatus.Idle;
                    slot.Status = WorkerSlotStatus.Idle;
                    slot.LastActiveAt = Now;
                    slot.WrittenFiles.Clear();
                }
                FireWorkerChanged(slot);
                PushSessionMessages(slot, sess);
            }
            catch (Exception err)
            {
                lock (_stateLock)
                {
                    sess.LastError = err.Message;
                    sess.Status = WorkerSlotStatus.Error;
                    slot.Status = WorkerSlotStatus.Error;
                }
                FireWorkerChanged(slot);
            }
        });
    }

    /// <summary>Add a session tab（新进程）。</summary>
    public void AddSession(string workerId)
    {
        var slot = RequireScopedWorker(workerId, null);
        var cfg = Cfg;
        if (cfg.MaxAgentProcesses > 0 && TotalProcessCount() >= cfg.MaxAgentProcesses)
            throw Err(ErrorCodes.MaxProcesses, $"maxAgentProcesses ({cfg.MaxAgentProcesses}) reached");
        var localId = NewId("s");
        var cwd = slot.Cwd ?? slot.WorkspacePath;
        _ = Task.Run(async () =>
        {
            try
            {
                var sess = await SpawnSessionAsync(slot, localId, cwd, slot.PreferredModelId).ConfigureAwait(false);
                lock (_stateLock)
                {
                    slot.Sessions[sess.LocalId] = sess;
                    slot.ActiveLocalId = sess.LocalId;
                    slot.Status = WorkerSlotStatus.Idle;
                    slot.LastActiveAt = Now;
                }
                FireWorkerChanged(slot);
            }
            catch (Exception err)
            {
                _sink.Log("warn", $("[workers] addSession failed: {err.Message}");
                lock (_stateLock)
                {
                    slot.Status = WorkerSlotStatus.Error;
                    slot.LastError = err.Message;
                }
                FireWorkerChanged(slot);
            }
        });
    }

    public void FocusSession(string workerId, string localId)
    {
        var slot = RequireScopedWorker(workerId, null);
        lock (_stateLock)
        {
            if (!slot.Sessions.ContainsKey(localId)) return;
            slot.ActiveLocalId = localId;
        }
        FireWorkerChanged(slot);
    }

    /// <summary>
    /// workers.sessions.close：关闭一个会话 Tab 并释放其 agent 进程。
    /// 最后一个 Tab 拒绝关闭（至少保留一个会话；前端 toast 提示）。
    /// 关闭当前 Tab 时，选中右邻（否则左邻）作为新活动会话。
    /// </summary>
    public void CloseSession(string workerId, string localId)
    {
        var slot = RequireScopedWorker(workerId, null);
        WorkerSession? sess = null;
        lock (_stateLock)
        {
            if (!slot.Sessions.TryGetValue(localId, out sess)) return;
            if (slot.Sessions.Count <= 1)
                throw Err(ErrorCodes.InvalidParam, "至少保留一个会话，无法关闭最后一个 Tab");
            var keys = slot.Sessions.Keys.ToList();
            var idx = keys.IndexOf(localId);
            slot.Sessions.Remove(localId);
            if (slot.ActiveLocalId == localId)
            {
                string? next = null;
                if (idx >= 0 && idx + 1 < keys.Count) next = keys[idx + 1];
                else if (idx > 0) next = keys[idx - 1];
                else next = slot.Sessions.Keys.FirstOrDefault();
                // keys still holds removed id — prefer remaining
                if (next == localId || next is null || !slot.Sessions.ContainsKey(next))
                    next = slot.Sessions.Keys.FirstOrDefault();
                slot.ActiveLocalId = next;
            }
            slot.LastActiveAt = Now;
        }
        if (sess is not null)
        {
            try { DisposeSessionRuntimeAsync(sess, slot).GetAwaiter().GetResult(); }
            catch (Exception err) { _sink.Log("warn", $("[workers] closeSession dispose: {err.Message}"); }
        }
        FireWorkerChanged(slot);
    }

    /// <summary>
    /// workers.sessions.rename：设置本地会话 Tab 标题（WorkerSession.Title），FireWorkerChanged。
    /// </summary>
    public void RenameSession(string workerId, string localId, string title)
    {
        var slot = RequireScopedWorker(workerId, null);
        lock (_stateLock)
        {
            if (!slot.Sessions.TryGetValue(localId, out var sess))
                throw Err(ErrorCodes.SessionNotFound, $"session not found: {localId}");
            var t = (title ?? "").Trim();
            sess.Title = t.Length > 48 ? t[..48] + "…" : (t.Length > 0 ? t : sess.LocalId);
            slot.LastActiveAt = Now;
        }
        FireWorkerChanged(slot);
    }

    /// <summary>
    /// workers.sessions.history.rename：Grok/DSH 磁盘历史标题重命名。
    /// 不支持的 agent → HISTORY_UNSUPPORTED；找不到 → SESSION_NOT_FOUND。
    /// </summary>
    public void RenameHistorySession(string workerId, string sessionId, string title)
    {
        var slot = RequireScopedWorker(workerId, null);
        var sess = ResolveSession(slot, null, null);
        var sid = (sessionId ?? "").Trim();
        if (sid.Length == 0) throw Err(ErrorCodes.MissingParam, "sessionId is required");
        var t = (title ?? "").Trim();
        if (t.Length == 0) throw Err(ErrorCodes.MissingParam, "title is required");
        var cwd = sess.Cwd ?? slot.WorkspacePath;
        var agentType = AgentType.DetectAgentType(sess.Manager.Entry.Command);
        bool ok;
        if (agentType == AgentTypes.Grok)
            ok = GrokSessionDisk.RenameSession(sid, t, cwd);
        else if (sess.Manager.AgentName.Equals("dsh", StringComparison.OrdinalIgnoreCase))
            ok = DshHistoryMutations.RenameSession(sid, t, cwd);
        else
            throw Err(ErrorCodes.HistoryUnsupported, "当前 Agent 不支持磁盘历史重命名（仅 Grok / DSH）");
        if (!ok) throw Err(ErrorCodes.SessionNotFound, $"history session not found: {sid}");
    }

    /// <summary>
    /// workers.sessions.history.delete：Grok/DSH 磁盘历史删除。
    /// 不支持的 agent → HISTORY_UNSUPPORTED；找不到 → SESSION_NOT_FOUND。
    /// </summary>
    public void DeleteHistorySession(string workerId, string sessionId)
    {
        var slot = RequireScopedWorker(workerId, null);
        var sess = ResolveSession(slot, null, null);
        var sid = (sessionId ?? "").Trim();
        if (sid.Length == 0) throw Err(ErrorCodes.MissingParam, "sessionId is required");
        var cwd = sess.Cwd ?? slot.WorkspacePath;
        var agentType = AgentType.DetectAgentType(sess.Manager.Entry.Command);
        bool ok;
        if (agentType == AgentTypes.Grok)
            ok = GrokSessionDisk.DeleteSession(sid, cwd);
        else if (sess.Manager.AgentName.Equals("dsh", StringComparison.OrdinalIgnoreCase))
            ok = DshHistoryMutations.DeleteSession(sid, cwd);
        else
            throw Err(ErrorCodes.HistoryUnsupported, "当前 Agent 不支持磁盘历史删除（仅 Grok / DSH）");
        if (!ok) throw Err(ErrorCodes.SessionNotFound, $"history session not found: {sid}");
    }
}
