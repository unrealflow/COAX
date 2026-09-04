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

    private WorkerSession RequireSession(WorkerSlot slot, string? localId, string? sessionId) =>
        ResolveSession(slot, localId, sessionId);

    // ───────────────────────────── send ─────────────────────────────

    /// <summary>
    /// toolSend 移植：仅 idle（worker+session 双检查 WORKER_BUSY）；MCP 通道 wait 默认
    /// true、面板通道（callerChannel=panel）默认 false；notify≠none 强制异步；
    /// 超时 → WAIT_TIMEOUT 部分快照（timedOut:true + hint，非 throw）。
    /// </summary>
    public async Task<WorkerSendData> SendAsync(WorkersToolArgs args, ToolCallerContext caller)
    {
        var text = (args.Text ?? "").Trim();
        if (text.Length == 0) throw Err(ErrorCodes.MissingParam, "text is required");

        var workspaceId = ResolveCallerWorkspace(args, caller);
        var isMcpPrimary = caller.CallerChannel == "mcp" && caller.CallerRole == "primary";
        var notifyMode = ResolveNotifyMode(args,
            isMcpPrimary && HasPrimaryHandler(workspaceId) ? WorkerNotifyMode.Primary : WorkerNotifyMode.None);
        if (notifyMode != WorkerNotifyMode.None)
            GatesPrimaryNotify(workspaceId, caller);

        // 消息来源语义（workerTypes.ts）：panel = 面板 UI；primary = MCP/Primary 编排。
        var source = caller.CallerChannel switch
        {
            "panel" => "panel",
            "mcp" => caller.CallerRole == "primary" ? "primary" : "panel",
            _ => "primary",
        };
        // MCP 通道 wait 默认 true；面板通道（callerChannel=panel）默认 false（§6.3）。
        var wait = notifyMode != WorkerNotifyMode.None
            ? false
            : args.Wait.HasValue ? args.Wait.Value : caller.CallerChannel != "panel";
        var timeoutMs = ClampTimeoutMs(args.TimeoutMs, _opts);

        WorkerSlot slot;
        bool? reused = null;
        if (!string.IsNullOrWhiteSpace(args.WorkerId))
        {
            slot = RequireScopedWorker(args.WorkerId, workspaceId);
            if (IsSlotBusy(slot))
                throw Err(ErrorCodes.WorkerBusy,
                    $"worker {slot.WorkerId} is busy; send only to idle workers (no queue)");
        }
        else
        {
            var ensured = await EnsureWorkerAsync(new EnsureOpts
            {
                WorkspaceId = workspaceId,
                AgentName = args.AgentName?.Trim(),
                Duty = args.Duty,
                ModelId = args.ModelId?.Trim(),
                Label = args.Label?.Trim(),
                CallerRole = caller.CallerRole == "worker" ? "worker" : "primary",
                ExcludeWorkerId = caller.CallerWorkerId?.Trim(),
            }).ConfigureAwait(false);
            slot = ensured.Slot;
            reused = ensured.Reused;
            if (IsSlotBusy(slot))
                throw Err(ErrorCodes.WorkerBusy,
                    $"worker {slot.WorkerId} is busy; send only to idle workers (no queue)");
        }
        var sess = ResolveSession(slot, args.LocalId, args.SessionId);
        if (notifyMode == WorkerNotifyMode.Next && slot.Duty == WorkerDutyId.DesignerReviewer)
            throw Err(ErrorCodes.NotifyNextUnsupported,
                "Merged duty (designer+reviewer) always notifies Primary; notifyMode next is not supported");
        bool sessionBusy;
        lock (_stateLock) sessionBusy = sess.Busy;
        if (sessionBusy)
            throw Err(ErrorCodes.WorkerBusy,
                $"session {sess.LocalId} is busy; send only to idle workers (no queue)");

        _sink.WorkerFocus(slot.WorkspaceId, slot.WorkerId);

        // New user input resets the banner before the turn baseline is captured.
        ResetWrittenFilesBanner(slot);
        int writesBefore;
        int msgCountBefore;
        lock (_stateLock)
        {
            writesBefore = slot.WrittenFiles.Count;
            msgCountBefore = sess.Messages.Count;
        }

        // Panel sticky notify + cancel-pause retarget（sendFromUi 语义）。
        if (notifyMode == WorkerNotifyMode.None && caller.CallerChannel == "panel")
        {
            lock (_stateLock)
            {
                if (sess.NotifyMode != WorkerNotifyMode.None && HasPrimaryHandler(workspaceId))
                {
                    if (sess.PendingPrimaryNotify is { } pending)
                    {
                        if (!sess.Busy)
                        {
                            // Idle-after-cancel only: retarget deferred notify to this follow-up.
                            pending.MsgCountBefore = sess.Messages.Count;
                            pending.WritesBefore = slot.WrittenFiles.Count;
                        }
                    }
                    else
                    {
                        ArmPrimaryNotify(slot, sess, sess.NotifyMode);
                    }
                }
            }
        }

        if (notifyMode != WorkerNotifyMode.None)
        {
            lock (_stateLock)
            {
                sess.NotifyMode = notifyMode;
                ArmPrimaryNotify(slot, sess, notifyMode);
            }
        }

        if (!wait)
        {
            try
            {
                var run = EnqueueOrSendAsync(slot, sess, text, source, wait: false, images: args.Images);
                _ = run.ContinueWith(
                    t => _sink.Log("warn", $"[workers] background send failed: {t.Exception?.GetBaseException().Message}"),
                    TaskContinuationOptions.OnlyOnFaulted);
                var data = new WorkerSendData
                {
                    WorkerId = slot.WorkerId,
                    LocalId = sess.LocalId,
                    SessionId = sess.SessionId,
                    Reused = reused == true,
                    Delivered = true,
                    Queued = false,
                    TimedOut = false,
                };
                if (notifyMode != WorkerNotifyMode.None)
                {
                    data.Hint = NotifyAsyncHint;
                }
                return data;
            }
            catch
            {
                // Never leave a dangling registration when delivery failed.
                lock (_stateLock) sess.PendingPrimaryNotify = null;
                throw;
            }
        }

        var runTask = EnqueueOrSendAsync(slot, sess, text, source, wait: true, images: args.Images);
        var done = await Task.WhenAny(runTask, Task.Delay(timeoutMs)).ConfigureAwait(false);
        if (done != runTask)
        {
            _ = runTask.ContinueWith(
                t => _sink.Log("warn", $"[workers] send wait abandoned: {t.Exception?.GetBaseException().Message}"),
                TaskContinuationOptions.OnlyOnFaulted);
            // WAIT_TIMEOUT 部分快照：token-lean — 只回最新一条完整 assistant 消息
            // （本回合窗口内，绝不带旧回合的回复）。
            List<WorkerMessageRecord> turnMessages;
            lock (_stateLock)
                turnMessages = NewestAssistantMessage(ForToolTranscript(sess.Messages.Skip(msgCountBefore).ToList(), args.IncludeThoughts));
            var dataTimeout = new WorkerSendData
            {
                WorkerId = slot.WorkerId,
                LocalId = sess.LocalId,
                SessionId = sess.SessionId,
                Reused = reused == true,
                Delivered = false,
                Queued = sess.Busy,
                TimedOut = true,
                AssistantText = JoinAssistantText(turnMessages),
                Messages = turnMessages,
                WrittenFiles = slot.WrittenFiles.Skip(writesBefore).ToList(),
                Hint = TimeoutHintFor(caller),
            };
            dataTimeout.ResultText = BuildWorkerResultText(slot, sess, "send-wait");
            return dataTimeout;
        }
        await runTask.ConfigureAwait(false);
        var exportPath = sess.LastExport?.Path;
        var exportAvailable = exportPath is not null;
        var includeMessages = exportAvailable ? args.IncludeMessages == true : args.IncludeMessages != false;
        List<WorkerMessageRecord> turn;
        lock (_stateLock)
        {
            turn = includeMessages
                ? ForToolTranscript(sess.Messages.Skip(msgCountBefore).ToList(), args.IncludeThoughts)
                : [];
        }
        var result = new WorkerSendData
        {
            WorkerId = slot.WorkerId,
            LocalId = sess.LocalId,
            SessionId = sess.SessionId,
            Reused = reused == true,
            Delivered = true,
            Queued = false,
            TimedOut = false,
            ExportPath = exportPath,
            ResultText = BuildWorkerResultText(slot, sess, "send-wait"),
            WrittenFiles = slot.WrittenFiles.Skip(writesBefore).ToList(),
        };
        if (includeMessages)
        {
            result.Messages = turn;
            result.AssistantText = JoinAssistantText(turn);
        }
        return result;
    }
}
