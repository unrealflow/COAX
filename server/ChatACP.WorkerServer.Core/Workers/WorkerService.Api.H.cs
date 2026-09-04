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

    /// <summary>allowAll 策略（auto/yolo/dontAsk）→ 直接返回首个 allow 选项。</summary>
    private static bool IsAllowAllPolicy(string? approvalMode) =>
        (approvalMode ?? "").Trim().ToLowerInvariant() is "auto" or "yolo" or "dontask";

    /// <summary>
    /// AgentReverseHandlers.RequestPermission 实现：allowAll → 首个选项；否则
    /// pending 队列 + sink.PermissionRequested + 等 permissions.respond（
    /// permissionTimeoutMs 0 = 不超时）。
    /// </summary>
    private async Task<string?> HandleRequestPermissionAsync(
        WorkerSlot slot, WorkerSession sess, AgentEntry entry, string toolName, string description,
        List<PermissionOptionInfo> options)
    {
        var cfg = Cfg;
        var approvalMode = entry.ApprovalMode ?? cfg.DefaultApprovalMode;
        if (IsAllowAllPolicy(approvalMode) ||
            (string.IsNullOrWhiteSpace(entry.ApprovalMode) && cfg.DefaultApprovalMode is "auto" or "yolo"))
        {
            return options.FirstOrDefault()?.Id;
        }
        var requestId = NewId("perm");
        var info = new PendingPermissionInfo
        {
            WorkspaceId = slot.WorkspaceId,
            WorkerId = slot.WorkerId,
            LocalId = sess.LocalId,
            RequestId = requestId,
            ToolName = toolName,
            Description = description,
            Options = options,
        };
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new PendingPermissionEntry
        {
            Info = info,
            RespondAsync = selected =>
            {
                tcs.TrySetResult(selected);
                return Task.CompletedTask;
            },
        };
        lock (_stateLock)
        {
            sess.PendingPermission = true;
            _pendingPermissions[requestId] = pending;
        }
        FireWorkerChanged(slot);
        try
        {
            if (HasAnyClient())
            {
                pending.Notified = true;
                _sink.PermissionRequested(slot.WorkspaceId, info);
            }
            // else: hang in pending queue — flushed on first panel connection.
            Task timeoutTask = _opts.PermissionTimeoutMs > 0
                ? Task.Delay(_opts.PermissionTimeoutMs)
                : Task.Delay(Timeout.InfiniteTimeSpan);
            var finished = await Task.WhenAny(tcs.Task, timeoutTask).ConfigureAwait(false);
            var selected = finished == tcs.Task ? await tcs.Task.ConfigureAwait(false) : null;
            return selected;
        }
        finally
        {
            lock (_stateLock)
            {
                _pendingPermissions.Remove(requestId);
                sess.PendingPermission = false;
            }
            FireWorkerChanged(slot);
            _sink.PermissionResolved(slot.WorkspaceId, requestId);
        }
    }

    /// <summary>permissions.respond（HTTP API 层调用）。</summary>
    public bool PermissionRespond(string requestId, string? optionId)
    {
        PendingPermissionEntry? pending;
        lock (_stateLock) _pendingPermissions.TryGetValue(requestId, out pending);
        if (pending is null) return false;
        _ = pending.RespondAsync(optionId);
        return true;
    }

    /// <summary>
    /// dirty-file confirm（写管线 §6.7）：pending 队列 + sink.ConfirmRequested +
    /// 等 confirms.respond。返回 Task&lt;bool&gt; 由 WritePipeline await。
    /// </summary>
    private async Task<bool> ConfirmDirtyWriteAsync(WorkerSlot slot, WorkerSession sess, string absPath)
    {
        var requestId = NewId("cfm");
        var info = new PendingConfirmInfo
        {
            WorkspaceId = slot.WorkspaceId,
            WorkerId = slot.WorkerId,
            RequestId = requestId,
            Kind = "dirty-file",
            Path = absPath,
        };
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_stateLock) _pendingConfirms[requestId] = new PendingConfirmEntry { Info = info, Tcs = tcs };
        try
        {
            if (HasAnyClient())
                _sink.ConfirmRequested(slot.WorkspaceId, info);
            var finished = await Task.WhenAny(tcs.Task, Task.Delay(_opts.ConfirmTimeoutMs)).ConfigureAwait(false);
            return finished == tcs.Task && tcs.Task.Result;
        }
        finally
        {
            lock (_stateLock) _pendingConfirms.Remove(requestId);
            _sink.ConfirmResolved(slot.WorkspaceId, requestId);
        }
    }

    /// <summary>confirms.respond（HTTP API 层调用）。</summary>
    public bool ConfirmRespond(string requestId, bool approved)
    {
        PendingConfirmEntry? pending;
        lock (_stateLock) _pendingConfirms.TryGetValue(requestId, out pending);
        if (pending is null) return false;
        pending.Tcs.TrySetResult(approved);
        return true;
    }

    /// <summary>
    /// plan.respond（§A2 审批闭环）：approve / reject / edit。只更新 plan 消息状态
    /// 并 resolve pending；edit 的反馈文本由前端经 workers.send 发给 agent 继续，
    /// 避免在消息流里重复记录。无 pending（已处理 / 无面板 deny）→ false。
    /// </summary>
    public bool PlanRespond(string requestId, string action, string? text)
    {
        PendingPlanEntry? pending;
        lock (_stateLock) _pendingPlans.TryGetValue(requestId, out pending);
        if (pending is null) return false;
        var info = pending.Info;
        WorkerSession? sess = null;
        lock (_stateLock)
        {
            var slot = FindWorker(info.WorkerId);
            if (slot is not null && slot.Sessions.TryGetValue(info.LocalId, out var s)) sess = s;
        }
        var norm = (action ?? "").Trim().ToLowerInvariant() switch
        {
            "approve" => "approved",
            "reject" => "rejected",
            "edit" => "edited",
            _ => "approved",
        };
        WorkerMessageRecord? planMsg = null;
        if (sess is not null)
        {
            lock (_stateLock)
            {
                planMsg = sess.Messages.FirstOrDefault(m => m.Kind == "plan" && m.Id == "plan");
                if (planMsg is not null) planMsg.Status = norm;
                if (planMsg is not null) BumpMessagesRevision(sess);
            }
            if (planMsg is not null)
            {
                _sink.WorkerChunk(info.WorkspaceId, info.WorkerId, info.LocalId, planMsg, sess.MessagesRevision);
            }
        }
        lock (_stateLock) _pendingPlans.Remove(requestId);
        _sink.PlanResolved(info.WorkspaceId, requestId);
        return true;
    }
}
