using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core.Config;

namespace ChatACP.WorkerServer.Core.Workers;

// ─────────────────────────────────────────────────────────────────────────────
// WorkerService — 会话 spawn / ensureWorker 复用策略 / send / wait / runPrompt /
// cancel / stop / auto-continue（workerService.ts 857-993, 1732-1950, 1974-2345,
// 2676-3100, 3553-3666, 3975-4021 移植）。
// ─────────────────────────────────────────────────────────────────────────────

public sealed partial class WorkerService
{
    {
        var ws = RequireWorkspace(workspaceId);
        var pool = Pool(workspaceId, create: true);
        lock (_stateLock)
        {
            var cfg = Cfg;
            if (cfg.MaxWorkers > 0 && pool.Count >= cfg.MaxWorkers)
                throw Err(ErrorCodes.MaxWorkers, $"maxWorkers ({cfg.MaxWorkers}) reached");
            if (cfg.MaxAgentProcesses > 0 && TotalProcessCount() >= cfg.MaxAgentProcesses)
                throw Err(ErrorCodes.MaxProcesses, $"maxAgentProcesses ({cfg.MaxAgentProcesses}) reached");
        }
        if (duty == WorkerDutyId.Developer && DeveloperWorkerCount() >= 1)
            throw Err(ErrorCodes.DeveloperLimit,
                "Only one developer worker is allowed at a time. Stop the existing developer worker first.");
        await RequireAgentKnownAsync(agentName, workspaceId).ConfigureAwait(false);

        var slot = new WorkerSlot
        {
            WorkerId = NewId("w"),
            Label = (label ?? $"{agentName}:{duty}").Trim(),
            AgentName = agentName,
            Duty = duty,
            PreferredModelId = modelId?.Trim(),
            Cwd = ws.WorkspacePath,
            Status = WorkerSlotStatus.Starting,
            CreatedAt = Now,
            LastActiveAt = Now,
            WorkspaceId = workspaceId,
            WorkspacePath = ws.WorkspacePath,
        };
        var localId = NewId("s");
        slot.ActiveLocalId = localId;
        lock (_stateLock)
        {
            pool[slot.WorkerId] = slot;
            _workerWorkspace[slot.WorkerId] = workspaceId;
        }
        FireWorkerChanged(slot);
        try
        {
            var sess = await SpawnSessionAsync(slot, localId, ws.WorkspacePath, slot.PreferredModelId).ConfigureAwait(false);
            lock (_stateLock)
            {
                slot.Sessions[sess.LocalId] = sess;
                slot.ActiveLocalId = sess.LocalId;
                slot.Status = WorkerSlotStatus.Idle;
            }
            FireWorkerChanged(slot);
            if (callerRole == "panel")
                PatchLastUsedSafe(duty, agentName, slot.Label, slot.PreferredModelId);
            return (slot, sess);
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

    // ───────────────────────────── session 解析 ─────────────────────────────

    private WorkerSession ResolveSession(WorkerSlot slot, string? localId, string? sessionId)
    {
        lock (_stateLock)
        {
            if (!string.IsNullOrWhiteSpace(localId) && slot.Sessions.TryGetValue(localId.Trim(), out var byLocal))
                return byLocal;
            if (!string.IsNullOrWhiteSpace(sessionId))
            {
                foreach (var sess in slot.Sessions.Values)
                    if (sess.SessionId == sessionId) return sess;
            }
            if (!string.IsNullOrEmpty(slot.ActiveLocalId) && slot.Sessions.TryGetValue(slot.ActiveLocalId, out var active))
                return active;
            var first = slot.Sessions.Values.FirstOrDefault();
            if (first is not null) return first;
        }
        throw Err(ErrorCodes.SessionNotFound, "no session on worker");
    }

    private WorkerSession RequireSession(WorkerSlot slot, string? localId, string? sessionId) =>
        ResolveSession(slot, localId, sessionId);

    // ───────────────────────────── send ─────────────────────────────

    /// <summary>
    /// toolSend 移植：仅 idle（worker+session 双检查 WORKER_BUSY）；MCP 通道 wait 默认
    /// true、面板通道（callerChannel=panel）默认 false；notify≠none 强制异步；
    /// 超时 → WAIT_TIMEOUT 部分快照（timedOut:true + hint，非 throw）。
    /// </summary>
    public async Task<WorkerSendData> SendAsync(WorkersToolArgs args, ToolCallerContext caller)
}
