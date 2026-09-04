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

    /// <summary>mode=wait snapshot（buildWaitResult 1546-1618 移植）。</summary>
    private WorkerWaitData BuildWaitResult(WorkerSlot slot, WorkerSession sess, WorkersToolArgs args, bool timedOut)
    {
        var modelId = CurrentModelId(sess) ?? slot.PreferredModelId;
        var info = sess.Manager.GetSessionInfo(sess.SessionId ?? "");
        // Completed turn → export exists → exportPath is the primary channel.
        string? exportPath;
        string? lastError;
        List<WorkerWriteRecord> writtenFiles;
        lock (_stateLock)
        {
            exportPath = timedOut ? null : sess.LastExport?.Path;
            lastError = sess.LastError ?? slot.LastError;
            writtenFiles = slot.WrittenFiles.TakeLast(MaxWrittenFiles).ToList();
        }
        var exportAvailable = exportPath is not null;
        var includeMessages = exportAvailable ? args.IncludeMessages == true : args.IncludeMessages != false;
        var limit = args.Limit is > 0 ? args.Limit.Value : 0;
        List<WorkerMessageRecord> transcript;
        lock (_stateLock)
        {
            var all = sess.Messages.ToList();
            transcript = ForToolTranscript(limit > 0 ? UiMessages.Limit(all, limit).Messages : all, args.IncludeThoughts);
        }
        // Timeout: return only the newest complete assistant message of THIS turn.
        var newestOnTimeout = timedOut ? NewestAssistantMessage(LatestTurnMessages(transcript)) : null;
        var messages = includeMessages
            ? newestOnTimeout is { Count: > 0 } ? newestOnTimeout : transcript
            : null;
        var assistantText = includeMessages
            ? newestOnTimeout is { Count: > 0 } ? JoinAssistantText(newestOnTimeout) : LatestTurnAssistantText(transcript)
            : null;
        var sessions = SessionsOf(slot);
        return new WorkerWaitData
        {
            WorkerId = slot.WorkerId,
            LocalId = sess.LocalId,
            SessionId = sess.SessionId,
            Label = slot.Label,
            AgentName = slot.AgentName,
            Duty = slot.Duty,
            CanWrite = WorkerDuty.GetPreset(slot.Duty).CanWrite,
            ModelId = modelId,
            AvailableModels = info.Models,
            Status = sess.Status,
            Busy = sess.Busy,
            Waited = true,
            TimedOut = timedOut ? true : null,
            LastError = lastError,
            ExportPath = exportPath,
            ResultText = BuildWorkerResultText(slot, sess, "wait"),
            AssistantText = assistantText,
            Messages = messages,
            MessageCount = sess.Messages.Count,
            WrittenFiles = writtenFiles,
            Sessions = sessions,
            PendingPermission = sessions.Any(s => s.PendingPermission),
            QueueDepth = 0,
            Cwd = slot.Cwd,
            Hint = timedOut ? TimeoutHintFor(new ToolCallerContext { CallerChannel = args.CallerChannel ?? "http", CallerRole = args.CallerRole ?? "primary" }) : null,
        };
    }

    // ───────────────────────────── notify 设置（sticky）─────────────────────────────

    /// <summary>
    /// Panel notify toggle — mode-based（setSessionNotifyMode 2616-2664 移植）。
    /// 'none' clears sticky and **drops** a registered completion callback without
    /// firing; 'primary'/'next' set sticky + re-arm onto a busy turn. Runtime-only.
    /// </summary>
    public WorkerSessionInfo[] SetNotify(string workerId, string? localId, string mode)
    {
        if (!WorkerNotifyMode.IsValid(mode))
            throw Err(ErrorCodes.InvalidNotifyMode, $"invalid notifyMode: {mode}");
        var slot = RequireScopedWorker(workerId, null);
        // WF2: workflow 节点 worker 的 notify 由引擎自己 await（强制 none）。
        if (mode != WorkerNotifyMode.None && (slot.Label ?? "").StartsWith("wf:", StringComparison.Ordinal))
            throw Err(ErrorCodes.NotifyWorkflowNode,
                "workflow 节点 worker 的完成通知由引擎管理（强制 none）；不允许 primary/next");
        var sess = ResolveSession(slot, localId, null);
        if (mode == WorkerNotifyMode.Next && slot.Duty == WorkerDutyId.DesignerReviewer)
            throw Err(ErrorCodes.NotifyNextUnsupported,
                "Merged duty (designer+reviewer) always notifies Primary; notifyMode next is not supported");
        lock (_stateLock)
        {
            if (mode != WorkerNotifyMode.None)
            {
                sess.NotifyMode = mode;
                if (sess.Busy && sess.PendingPrimaryNotify is null && HasPrimaryHandler(slot.WorkspaceId))
                    ArmPrimaryNotify(slot, sess, mode);
            }
            else
            {
                sess.NotifyMode = WorkerNotifyMode.None;
                if (sess.PendingPrimaryNotify is not null)
                    sess.PendingPrimaryNotify = null; // dropped (not fired)
            }
        }
        FireWorkerChanged(slot);
        return SessionsOf(slot).ToArray();
    }

    // ───────────────────────────── model / config / agent ─────────────────────────────

    public void SetModel(string workerId, string modelId)
    {
        var id = (modelId ?? "").Trim();
        if (id.Length == 0) throw Err(ErrorCodes.MissingParam, "modelId is required for set_model");
        var slot = RequireScopedWorker(workerId, null);
        var sess = ResolveSession(slot, null, null);
        if (!TrySelectModelAsync(sess, id).GetAwaiter().GetResult())
            throw Err(ErrorCodes.SetModelFailed, $"set_model failed: {id}");
        slot.PreferredModelId = id;
        lock (_stateLock) slot.LastActiveAt = Now;
        // Q4a: keep the duty's last-used model in sync（agentName/label 不动）。
        PatchLastUsedSafe(slot.Duty, "", null, id);
        FireWorkerChanged(slot);
    }

    public void SetLabel(string workerId, string label)
    {
        var newLabel = (label ?? "").Trim();
        if (newLabel.Length == 0) throw Err(ErrorCodes.MissingParam, "label is required for set_label");
        if (newLabel.Length > 60) throw Err(ErrorCodes.InvalidParam, $"label too long ({newLabel.Length} > 60)");
        var slot = RequireScopedWorker(workerId, null);
        lock (_stateLock)
        {
            slot.Label = newLabel;
            slot.LastActiveAt = Now;
        }
        // Q4a: keep the duty's last-used label in sync（agentName/modelId 不动）。
        PatchLastUsedSafe(slot.Duty, "", newLabel, null);
        FireWorkerChanged(slot);
    }
}
