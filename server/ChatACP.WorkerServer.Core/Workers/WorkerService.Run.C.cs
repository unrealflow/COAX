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

    /// <summary>
    /// Reuse policy (workerService.ts ensureWorker 857-993 移植，workspace 池内匹配):
    /// 1) Prefer idle worker with same duty (same agentName preferred)
    /// 2) Same duty exists but all busy → WORKER_BUSY (never queue onto busy)
    /// 3) Primary / worker MCP: no match → PRIMARY_CREATE_LOCKED (panel only may create)
    /// 4) Panel: create if under maxWorkers (0 = unlimited)
    /// 5) At max: recycle LRU idle non-matching duty, then create
    /// </summary>
    internal async Task<EnsureResult> EnsureWorkerAsync(EnsureOpts opts)
    {
        var duty = WorkerDuty.ResolveDuty(opts.Duty);
        var agentName = (opts.AgentName ?? "").Trim();
        var modelId = opts.ModelId?.Trim();
        var excludeId = (opts.ExcludeWorkerId ?? "").Trim();
        var primaryLocked = opts.CallerRole is "primary" or "worker";
        var pool = Pool(opts.WorkspaceId, create: true);

        if (!opts.ForceNew)
        {
            List<WorkerSlot> matches;
            lock (_stateLock)
            {
                matches = pool.Values
                    .Where(s => s.Duty == duty && s.WorkerId != excludeId && s.Role != WorkerSlot.RoleHub)
                    .ToList();
            }
            var idleMatches = matches.Where(s => !IsSlotBusy(s)).ToList();
            if (idleMatches.Count > 0)
            {
                double Score(WorkerSlot s) =>
                    (agentName.Length > 0 && s.AgentName == agentName ? 10 : 0) + s.LastActiveAt / 1e15;
                idleMatches.Sort((a, b) => Score(b).CompareTo(Score(a)));
                var pick = idleMatches[0];
                var sess = ResolveSession(pick, null, null);
                if (modelId is { Length: > 0 })
                {
                    var current = CurrentModelId(sess) ?? pick.PreferredModelId;
                    if (modelId != current)
                    {
                        try
                        {
                            await TrySelectModelAsync(sess, modelId).ConfigureAwait(false);
                            pick.PreferredModelId = modelId;
                        }
                        catch (Exception err)
                        {
                            _sink.Log("warn", $"[workers] ensureWorker selectModel failed: {err.Message}");
                        }
                    }
                }
                lock (_stateLock) pick.LastActiveAt = Now;
                FireWorkerChanged(pick);
                return new EnsureResult { Slot = pick, Session = sess, Reused = true };
            }
            if (matches.Count > 0)
            {
                // Same duty exists but every candidate is busy — do not queue / do not spawn duplicate.
                throw Err(ErrorCodes.WorkerBusy,
                    $"All workers for duty={duty} are busy. Wait until idle or pick another workerId.");
            }
        }

        // Need a new slot — Primary/worker MCP cannot create.
        if (primaryLocked)
        {
            throw Err(ErrorCodes.PrimaryCreateLocked,
                opts.ForceNew
                    ? $"Primary cannot create or forceNew workers. Reuse an existing worker (duty={duty}) via workerId, or create one from the Workers panel."
                    : $"Primary cannot create workers: no existing worker for duty={duty}" +
                      (excludeId.Length > 0 ? $" (self {excludeId} excluded)" : "") +
                      ". Create a worker from the Workers panel first, then call with workerId or matching duty to reuse.");
        }

        // Panel path: create under optional cap (LRU recycle)
        var cfg = Cfg;
        var recycled = false;
        List<WorkerSlot> poolSnapshot;
        lock (_stateLock) poolSnapshot = [.. pool.Values];
        if (cfg.MaxWorkers > 0 && poolSnapshot.Count >= cfg.MaxWorkers)
        {
            var idleOthers = poolSnapshot
                .Where(s => s.Duty != duty && !IsSlotBusy(s))
                .OrderBy(s => s.LastActiveAt)
                .ToList();
            if (idleOthers.Count == 0)
                throw Err(ErrorCodes.AllBusy,
                    $"maxWorkers ({cfg.MaxWorkers}) reached and no idle worker to recycle for duty={duty}. " +
                    "Wait for a free slot or stop a worker.");
            await StopCoreAsync(idleOthers[0], force: true, forgetLastUsed: false).ConfigureAwait(false);
            recycled = true;
        }

        if (agentName.Length == 0)
            throw Err(ErrorCodes.MissingParam,
                "agentName is required to create a new worker. Call mode=list for availableAgents.");

        var created = await CreateSlotAsync(opts.WorkspaceId, agentName, duty, opts.Label, modelId, opts.CallerRole).ConfigureAwait(false);
        return new EnsureResult { Slot = created.Slot, Session = created.Session, Reused = false, Recycled = recycled };
    }

    private string? CurrentModelId(WorkerSession sess)
    {
        try { return sess.Manager.GetSessionInfo(sess.SessionId ?? "")?.CurrentModelId; }
        catch { return null; }
    }

    private async Task<bool> TrySelectModelAsync(WorkerSession sess, string modelId)
    {
        try
        {
            return await sess.Manager.SelectModelAsync(sess.SessionId ?? "", modelId).ConfigureAwait(false);
        }
        catch
        {
            return false;
        }
    }
}
