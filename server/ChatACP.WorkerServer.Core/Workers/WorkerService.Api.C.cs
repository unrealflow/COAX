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

    // ───────────────────────────── mode=wait ─────────────────────────────

    /// <summary>
    /// toolWait 移植：阻塞至 idle；busy+notify（MCP primary 显式）→ 注册回调立即
    /// 返回 WorkerWaitNotifyData（幂等 alreadyRegistered）；workflowId → 等待引擎。
    /// </summary>
    public async Task<object> WaitAsync(WorkersToolArgs args, ToolCallerContext caller)
    {
        var wid = (args.WorkflowId ?? "").Trim();
        if (wid.Length > 0)
        {
            var runner = _workflowWaitRunner
                         ?? throw Err(ErrorCodes.WorkflowValidation, "workflow wait runner unavailable (WorkflowService not wired)");
            var data = await runner(wid, ClampTimeoutMs(args.TimeoutMs, _opts)).ConfigureAwait(false)
                       ?? throw Err(ErrorCodes.WorkflowValidation, $"workflow not found: {wid}");
            return data;
        }
        var workspaceId = ResolveCallerWorkspace(args, caller);
        var slot = RequireScopedWorker(args.WorkerId, workspaceId);
        var sess = ResolveSession(slot, args.LocalId, args.SessionId);

        // mode=wait never defaults to notify (explicit flag/mode only).
        var notifyMode = ResolveNotifyMode(args, WorkerNotifyMode.None);
        if (notifyMode != WorkerNotifyMode.None)
        {
            GatesPrimaryNotify(workspaceId, caller);
            if (notifyMode == WorkerNotifyMode.Next && slot.Duty == WorkerDutyId.DesignerReviewer)
                throw Err(ErrorCodes.NotifyNextUnsupported,
                    "Merged duty (designer+reviewer) always notifies Primary; notifyMode next is not supported");
            bool busy;
            PendingPrimaryNotify? pending;
            lock (_stateLock)
            {
                busy = sess.Busy;
                pending = sess.PendingPrimaryNotify;
            }
            if (!busy)
            {
                // Idle: nothing for a completion callback to attach to — return the
                // normal wait snapshot marked notifyRegistered:false.
                var idleResult = BuildWaitResult(slot, sess, args, timedOut: false);
                idleResult.NotifyPrimaryOnComplete = true;
                idleResult.NotifyRegistered = false;
                return idleResult;
            }
            var already = pending is not null;
            // Idempotent ack must report the mode that is ACTUALLY armed.
            var armedMode = pending?.Mode ?? notifyMode;
            if (!already)
            {
                lock (_stateLock) ArmPrimaryNotify(slot, sess, notifyMode);
            }
            return new WorkerWaitNotifyData
            {
                WorkerId = slot.WorkerId,
                LocalId = sess.LocalId,
                Waited = false,
                NotifyPrimaryOnComplete = true,
                NotifyRegistered = true,
                NotifyMode = armedMode,
                AlreadyRegistered = already ? true : null,
                Hint = NotifyAsyncHint,
            };
        }

        var timedOut = await WaitSessionIdleAsync(sess, ClampTimeoutMs(args.TimeoutMs, _opts)).ConfigureAwait(false);
        return BuildWaitResult(slot, sess, args, timedOut);
    }

    private async Task<bool> WaitSessionIdleAsync(WorkerSession sess, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (true)
        {
            bool busy;
            lock (_stateLock) busy = sess.Busy;
            if (!busy) return false;
            if (DateTime.UtcNow >= deadline) return true;
            var remaining = (long)(deadline - DateTime.UtcNow).TotalMilliseconds;
            var delay = (int)Math.Min(50, Math.Max(1, remaining));
            try { await Task.Delay(delay).ConfigureAwait(false); }
            catch (OperationCanceledException) { return true; }
        }
    }
}
