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
    /// On a matched recoverable ACP error, enqueue a continue prompt so the
    /// post-turn FlushQueue drains it as the next turn. Returns true when armed.
    /// Config: ~/.chatacp/auto-continue.json（fail-closed）。
    /// </summary>
    private bool ArmWorkerAutoContinue(WorkerSlot slot, WorkerSession sess, string errorMessage, int gen)
    {
        if (sess.Generation != gen) return false;
        var cfg = AutoContinueConfig.Load();
        if (cfg is null) return false;
        var hit = AutoContinueConfig.Match(errorMessage, cfg.Patterns);
        if (hit is null) return false;
        lock (_stateLock)
        {
            var done = sess.AutoContinues;
            if (done >= cfg.MaxConsecutive) return false;
            sess.AutoContinues = done + 1;
            sess.Queue.Add(new QueuedPrompt
            {
                Text = cfg.Prompt,
                Source = "panel",
                AutoContinue = true,
            });
        }
        return true;
    }

    // ───────────────────────────── cancel / stop ─────────────────────────────

    /// <summary>
    /// Cancel the in-flight ACP turn and leave the worker idle（视为暂停）。
    /// Does **not** fire primary/next completion notify（pendingPrimaryNotify 保留，
    /// 下一回合补 fire）。Rejects queued waiters immediately.
    /// </summary>
    public void Cancel(string workerId, string? localId)
    {
        var slot = FindWorker(workerId) ?? throw Err(ErrorCodes.WorkerNotFound, $"worker not found: {workerId}");
        var sess = ResolveSession(slot, localId, null);
        List<QueuedPrompt> pending;
        lock (_stateLock)
        {
            sess.Generation += 1;
            sess.CancelSource?.Cancel();
            pending = new List<QueuedPrompt>(sess.Queue);
            sess.Queue.Clear();
            sess.Busy = false;
            sess.Status = WorkerSlotStatus.Idle;
            sess.LastError = null;
            slot.LastError = null;
            var anyBusy = slot.Sessions.Values.Any(s => s.Busy);
            slot.Status = anyBusy ? WorkerSlotStatus.Running : WorkerSlotStatus.Idle;
            sess.Messages.Add(new WorkerMessageRecord
            {
                Id = NewId("sys"),
                Role = "system",
                Text = "[paused] 已取消当前回合，可继续输入以修正工作路径",
                Source = "system",
            });
            sess.MessagesRevision++;
        }
        foreach (var q in pending)
            q.Tcs.TrySetException(Err(ErrorCodes.Cancelled, "cancelled by user"));
        FireWorkerChanged(slot);
        PushSessionMessages(slot, sess);
        // Pause, do not notify: pendingPrimaryNotify stays armed so a panel
        // follow-up can correct the path and then fire as originally registered.
    }

    /// <summary>Stop every session and remove the worker slot from the pool（面板路径：清 lastUsed）。</summary>
    public void Stop(string workerId, bool force)
    {
        var slot = FindWorker(workerId);
        if (slot is null) return;
        _ = StopCoreAsync(slot, force, forgetLastUsed: true);
    }

    private async Task StopCoreAsync(WorkerSlot slot, bool force, bool forgetLastUsed)
    {
        Dictionary<string, WorkerSession> sessions;
        lock (_stateLock)
        {
            var pool = Pool(slot.WorkspaceId);
            pool.Remove(slot.WorkerId);
            _workerWorkspace.Remove(slot.WorkerId);
            sessions = new Dictionary<string, WorkerSession>(slot.Sessions);
            slot.Sessions.Clear();
        }
        _sink.WorkerRemoved(slot.WorkspaceId, slot.WorkerId);
        if (forgetLastUsed && PoolSlots(slot.WorkspaceId).Count(w => w.Duty == slot.Duty) == 0)
        {
            try { _config.RemoveLastUsed(slot.Duty); }
            catch (Exception err) { _sink.Log("warn", $"[workers] forgetLastUsedDuty failed: {err.Message}"); }
        }
        foreach (var sess in sessions.Values)
        {
            try { await DisposeSessionRuntimeAsync(sess, slot).ConfigureAwait(false); }
            catch (Exception err) { _sink.Log("warn", $"[workers] disposeSessionRuntime: {err.Message}"); }
        }
        if (force)
        {
            foreach (var sess in sessions.Values)
            {
                try { sess.Manager.KillTree(); } catch { /* ignore */ }
            }
        }
    }

    /// <summary>Tear down one session runtime (cancel + dispose process). Never throws.</summary>
    private async Task DisposeSessionRuntimeAsync(WorkerSession sess, WorkerSlot slot)
    {
        // Worker torn down mid-turn: fire the registered completion notify (ok:false).
        FireCompletionNotifyBackground(slot, sess, ok: false, lastError: sess.LastError, exportPath: null);
        lock (_stateLock)
        {
            sess.Generation += 1;
            sess.Busy = false;
        }
        try { sess.CancelSource?.Cancel(); } catch { /* ignore */ }
        List<QueuedPrompt> pending;
        lock (_stateLock)
        {
            pending = new List<QueuedPrompt>(sess.Queue);
            sess.Queue.Clear();
        }
        foreach (var q in pending)
            q.Tcs.TrySetException(Err(ErrorCodes.Cancelled, "session stopped"));
        try
        {
            await sess.Manager.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception err)
        {
            _sink.Log("warn", $"[workers] session dispose failed: {err.Message}");
        }
    }

    private void HandleAgentExited(WorkerSlot slot, WorkerSession sess, int? exitCode, bool intentional)
    {
        lock (_stateLock)
        {
            sess.Generation += 1;
            sess.Busy = false;
            sess.Status = WorkerSlotStatus.Error;
            sess.LastError = $"agent exited (code={exitCode?.ToString() ?? "unknown"})";
            slot.Status = WorkerSlotStatus.Error;
            slot.LastError = sess.LastError;
        }
        FireWorkerChanged(slot);
        _sink.Log("warn", $"[workers] agent exited worker={slot.WorkerId} code={exitCode}");
    }

    // ───────────────────────────── writtenFiles 记账 ─────────────────────────────

    private void ResetWrittenFilesBanner(WorkerSlot slot)
    {
        lock (_stateLock)
        {
            if (slot.WrittenFiles.Count == 0) return;
            slot.WrittenFiles.Clear();
        }
        FireWorkerChanged(slot);
    }
}
