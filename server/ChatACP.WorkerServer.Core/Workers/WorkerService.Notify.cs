using System.Text.Json.Nodes;

namespace ChatACP.WorkerServer.Core.Workers;

// ─────────────────────────────────────────────────────────────────────────────
// notify 三态 + Next 链（workerService.ts 1434-1456 / 2589-2664 / 3207-3551 移植）。
// v3 独立模式（设计文档 §6.5/§6.6/§10）：完成通知目标 = NotifyInbox（per-workspace
// 队列），由调用方 Agent 经 CLI（chatacp-worker-cli notify wait/poll）或 HTTP
// （notifications.wait|poll|ack）拉取并注入自身上下文。不再依赖插件 bridge。
// 文本模板与 TS 版逐字对齐。
// ─────────────────────────────────────────────────────────────────────────────

public sealed partial class WorkerService
{
    /// <summary>
    /// Resolve the effective notify mode for a send/wait call, applying the
    /// legacy boolean alias and the fail-fast conflict/invalid checks
    /// （workerService.ts resolveNotifyMode 4160-4188 逐字移植）。
    /// </summary>
    internal static string ResolveNotifyMode(WorkersToolArgs args, string defaultMode)
    {
        var explicitMode = args.NotifyMode;
        var explicitBool = args.NotifyPrimaryOnComplete;
        if (explicitBool.HasValue && explicitMode is not null)
        {
            var consistent =
                (explicitBool == true && explicitMode == WorkerNotifyMode.Primary) ||
                (explicitBool == false && explicitMode == WorkerNotifyMode.None);
            if (!consistent)
                throw Err(ErrorCodes.NotifyModeConflict,
                    $"notifyPrimaryOnComplete ({explicitBool}) conflicts with notifyMode ({explicitMode}); pass only one.");
            return explicitMode;
        }
        if (explicitMode is not null)
        {
            if (!WorkerNotifyMode.IsValid(explicitMode))
                throw Err(ErrorCodes.InvalidNotifyMode, $"invalid notifyMode: {explicitMode}");
            return explicitMode;
        }
        if (explicitBool.HasValue) return explicitBool == true ? WorkerNotifyMode.Primary : WorkerNotifyMode.None;
        return defaultMode;
    }

    /// <summary>
    /// Shared gates for async completion notify (send and wait) — MCP primary
    /// only; callerChannel is bridge-injected and cannot be forged. Throws on
    /// any failed gate（workerService.ts gatesPrimaryNotify 1434-1456 移植）。
    /// </summary>
    private void GatesPrimaryNotify(string workspaceId, ToolCallerContext caller)
    {
        if (caller.CallerChannel != "mcp")
            throw Err(ErrorCodes.NotifyMcpOnly,
                "Async completion notify (notifyMode/notifyPrimaryOnComplete) requires the workers MCP tool; HTTP /call is not supported");
        if (caller.CallerRole != "primary")
            throw Err(ErrorCodes.NotifyPrimaryOnly,
                "Async completion notify is only allowed for Primary MCP callers");
        if (!HasPrimaryHandler(workspaceId))
            throw Err(ErrorCodes.NotifyNoPrimary,
                "no completion-notify inbox configured — the completion notification would be lost (v3: enable NotifyInbox)");
    }

    /// <summary>
    /// Write the one-shot Primary completion registration for a turn about to
    /// start. The baseline is captured at call time — callers must run
    /// ResetWrittenFilesBanner first（workerService.ts armPrimaryNotify 移植）。
    /// </summary>
    private void ArmPrimaryNotify(WorkerSlot slot, WorkerSession sess, string mode, int chainDepth = 1)
    {
        sess.PendingPrimaryNotify = new PendingPrimaryNotify
        {
            WorkerId = slot.WorkerId,
            LocalId = sess.LocalId,
            MsgCountBefore = sess.Messages.Count,
            WritesBefore = slot.WrittenFiles.Count,
            Mode = mode,
            ChainDepth = chainDepth,
        };
    }

    /// <summary>Fire-and-forget variant（dispose/stop 路径使用；异常只记日志）。</summary>
    private void FireCompletionNotifyBackground(WorkerSlot slot, WorkerSession sess, bool ok, string? lastError, string? exportPath)
    {
        _ = FireCompletionNotifyAsync(slot, sess, ok, lastError, exportPath).ContinueWith(
            t => _sink.Log("warn", $"[workers] completion notify failed: {t.Exception?.GetBaseException().Message}"),
            TaskContinuationOptions.OnlyOnFaulted);
    }

    /// <summary>
    /// Fire the pending completion notification for a send that was registered
    /// with a non-'none' notify mode. One-shot: clears the registration so a
    /// later stop/teardown cannot double-fire（workerService.ts 3207-3251 移植）。
    /// Mode dispatch: 'next' forwards to the next chain duty (never rejects);
    /// 'primary' injects Primary via bridge worker_notify.
    /// </summary>
    private async Task FireCompletionNotifyAsync(WorkerSlot slot, WorkerSession sess, bool ok, string? lastError, string? exportPath)
    {
        // 读取+清空必须单次锁内原子完成：拆成两段时 stop/dispose 路径与正常回合
        // 结束并发都读到非空 → 同一 completion 注入两次。
        PendingPrimaryNotify? pending;
        lock (_stateLock)
        {
            pending = sess.PendingPrimaryNotify;
            sess.PendingPrimaryNotify = null;
        }
        if (pending is null) return;
        if (pending.Mode == WorkerNotifyMode.Next)
        {
            // Async chain hop. DispatchNextHopAsync never throws — every failure
            // converges to a fallback Primary injection.
            try
            {
                await DispatchNextHopAsync(slot, sess, pending, ok, lastError, exportPath).ConfigureAwait(false);
            }
            catch (Exception err)
            {
                _sink.Log("warn", $"[workers] dispatchNextHop rejected: {err.Message}");
                try
                {
                    await InjectPrimaryCompletionAsync(slot, sess, pending, ok, lastError, exportPath, new ChainContext
                    {
                        Chain = ChainPathFor(slot.Duty, pending.ChainDepth),
                        ChainAborted = true,
                        NextHopError = err.Message,
                    }).ConfigureAwait(false);
                }
                catch (Exception e2)
                {
                    _sink.Log("warn", $"[workers] chain fallback injection failed: {e2.Message}");
                }
            }
            return;
        }
        try
        {
            await InjectPrimaryAsync(slot.WorkspaceId,
                BuildCompletionNotice(slot, sess, pending, ok, lastError, exportPath)).ConfigureAwait(false);
        }
        catch (Exception err)
        {
            _sink.Log("warn", $"[workers] primary notify injection failed: {err.Message}");
        }
    }

    private sealed class ChainContext
    {
        public string? Chain { get; init; }
        public string? NextHop { get; init; }
        public string? NextHopError { get; init; }
        public bool? ChainAborted { get; init; }
    }

    /// <summary>
    /// Next-mode completion: forward a successful worker turn to the next chain
    /// duty (designer → developer → reviewer → primary) as a fresh worker turn.
    /// Errors/stopped abort the chain and inject Primary with chainAborted.
    /// Next-hop acquisition reuses EnsureWorker (idle-only, no spawn);
    /// WORKER_BUSY / PRIMARY_CREATE_LOCKED fall back to a Primary injection
    /// annotated with nextHop + nextHopError（workerService.ts 3264-3352 移植）。
    /// </summary>
    private async Task DispatchNextHopAsync(WorkerSlot slot, WorkerSession sess, PendingPrimaryNotify pending, bool ok, string? lastError, string? exportPath)
    {
        var nextDuty = WorkerDuty.NextWorkerDutyHop(slot.Duty);
        var chain = ChainPathFor(slot.Duty, pending.ChainDepth);
        // Built BEFORE the ensureWorker await: reads the source slot/sess snapshot
        // while the source turn is still the latest state.
        var chainText = BuildChainDispatchText(slot, sess, pending, exportPath);
        WorkerSession? targetSess = null;
        try
        {
            if (!ok)
            {
                // Only successful upstream results advance the chain.
                await InjectPrimaryCompletionAsync(slot, sess, pending, ok, lastError, exportPath, new ChainContext
                {
                    Chain = chain,
                    ChainAborted = true,
                }).ConfigureAwait(false);
                return;
            }
            if (nextDuty == "primary")
            {
                // Chain tail (reviewer done) → inject Primary with the full chain path.
                await InjectPrimaryCompletionAsync(slot, sess, pending, ok, lastError, exportPath, new ChainContext
                {
                    Chain = $"{chain}→primary",
                }).ConfigureAwait(false);
                return;
            }
            if (pending.ChainDepth >= MaxWorkerChainDepth)
            {
                await InjectPrimaryCompletionAsync(slot, sess, pending, ok, lastError, exportPath, new ChainContext
                {
                    Chain = chain,
                    NextHop = nextDuty,
                    NextHopError = $"CHAIN_DEPTH_LIMIT (chain depth {pending.ChainDepth}; loop guard)",
                }).ConfigureAwait(false);
                return;
            }
            WorkerSlot targetSlot;
            try
            {
                var ensured = await EnsureWorkerAsync(new EnsureOpts
                {
                    WorkspaceId = slot.WorkspaceId,
                    Duty = nextDuty,
                    CallerRole = "primary",
                }).ConfigureAwait(false);
                targetSlot = ensured.Slot;
            }
            catch (WorkerServerException err)
            {
                await InjectPrimaryCompletionAsync(slot, sess, pending, ok, lastError, exportPath, new ChainContext
                {
                    Chain = chain,
                    NextHop = nextDuty,
                    NextHopError = $"{err.Code} ({err.Message})",
                }).ConfigureAwait(false);
                return;
            }
            targetSess = ResolveSession(targetSlot, null, null);
            // Chain-level transfer: arm the downstream registration with mode='next'
            // BEFORE the send so the downstream completion forwards the chain on.
            lock (_stateLock) ArmPrimaryNotify(targetSlot, targetSess, WorkerNotifyMode.Next, pending.ChainDepth + 1);
            await EnqueueOrSendAsync(targetSlot, targetSess, chainText, "primary", wait: false).ConfigureAwait(false);
        }
        catch (Exception err)
        {
            _sink.Log("warn", $"[workers] dispatchNextHop failed — falling back to Primary injection: {err.Message}");
            // If arming succeeded but the send failed, clear the downstream
            // registration so a later unrelated turn cannot fire a forged chain.
            if (targetSess is not null)
                lock (_stateLock) targetSess.PendingPrimaryNotify = null;
            try
            {
                await InjectPrimaryCompletionAsync(slot, sess, pending, ok, lastError, exportPath, new ChainContext
                {
                    Chain = chain,
                    NextHop = nextDuty == "primary" ? null : nextDuty,
                    ChainAborted = true,
                    NextHopError = err.Message,
                }).ConfigureAwait(false);
            }
            catch (Exception e2)
            {
                _sink.Log("warn", $"[workers] chain fallback injection failed: {e2.Message}");
            }
        }
    }

    /// <summary>Helper: 完成通知入队 NotifyInbox（v3 §10；无 inbox 只记日志，通知丢失）。</summary>
    private void EnqueueCompletionNotice(string workspaceId, WorkerCompletionNotice notice)
    {
        var inbox = _opts.NotifyInbox;
        if (inbox is null)
        {
            _sink.Log("warn", "[workers] completion notify dropped: no NotifyInbox configured (design v3 §10)");
            return;
        }
        inbox.Enqueue(workspaceId, notice);
    }

    /// <summary>Helper: 经 NotifyInbox 注入（v3；桥接语义替换为入队）。</summary>
    private Task InjectPrimaryAsync(string workspaceId, WorkerCompletionNotice notice)
    {
        EnqueueCompletionNotice(workspaceId, notice);
        return Task.CompletedTask;
    }

    private Task InjectPrimaryCompletionAsync(
        WorkerSlot slot, WorkerSession sess, PendingPrimaryNotify pending, bool ok, string? lastError,
        string? exportPath, ChainContext extra) =>
        InjectPrimaryAsync(slot.WorkspaceId,
            BuildCompletionNotice(slot, sess, pending, ok, lastError, exportPath,
                extra.Chain, extra.NextHop, extra.NextHopError, extra.ChainAborted));

    /// <summary>把完成状态组装为 WorkerCompletionNotice（v3 §10.1）。</summary>
    private WorkerCompletionNotice BuildCompletionNotice(
        WorkerSlot slot, WorkerSession sess, PendingPrimaryNotify pending, bool ok, string? lastError,
        string? exportPath, string? chain = null, string? nextHop = null, string? nextHopError = null, bool? chainAborted = null)
    {
        List<WorkerWriteRecord> writtenFiles;
        lock (_stateLock) writtenFiles = slot.WrittenFiles.Skip(pending.WritesBefore).ToList();
        return new WorkerCompletionNotice
        {
            WorkspaceId = slot.WorkspaceId,
            WorkerId = slot.WorkerId,
            Duty = slot.Duty,
            Label = slot.Label,
            Status = ok ? WorkerSlotStatus.Idle : lastError is not null ? WorkerSlotStatus.Error : WorkerSlotStatus.Stopped,
            Ok = ok,
            LastError = lastError,
            ExportPath = exportPath,
            AssistantText = ComputeTurnAssistantText(slot, sess, pending),
            WrittenFiles = writtenFiles.Select(w => w.Path).ToList(),
            Chain = chain,
            NextHop = nextHop,
            NextHopError = nextHopError,
            ChainAborted = chainAborted,
            FinishedAt = Now,
            Text = BuildPrimaryNotifyText(slot, sess, pending, ok, lastError, exportPath,
                chain, nextHop, nextHopError, chainAborted),
        };
    }

    /// <summary>
    /// Deterministic chain path taken so far, derived from the current duty and
    /// the pending chain depth（workerService.ts chainPathFor 移植）。例：reviewer
    /// @ depth 3 → 'designer→developer→reviewer'。
    /// </summary>
    internal static string ChainPathFor(string duty, int chainDepth)
    {
        var idx = Array.IndexOf(WorkerChainOrder, duty);
        if (idx < 0) return duty; // merged duty — never part of a chain
        var start = Math.Max(0, idx - Math.Max(1, chainDepth) + 1);
        return string.Join("→", WorkerChainOrder[start..(idx + 1)]);
    }

    /// <summary>
    /// Token-lean handoff text delivered to the next chain duty. Only called on
    /// the ok:true path（workerService.ts buildChainDispatchText 3411-3440 逐字对齐）。
    /// </summary>
    private string BuildChainDispatchText(WorkerSlot slot, WorkerSession sess, PendingPrimaryNotify pending, string? exportPath)
    {
        var lines = new List<string>
        {
            "[worker_chain]",
            $"chainFrom: {slot.Duty} ({slot.WorkerId})",
            "status: idle",
        };
        if (exportPath is not null)
        {
            lines.Add($"exportPath: {exportPath}");
        }
        else
        {
            // Degrade: no export available — inline this turn's assistant text so
            // the upstream result is never lost to the next duty.
            var shown = ComputeTurnAssistantText(slot, sess, pending);
            if (shown.Length > 0) { lines.Add("assistantText:"); lines.Add(shown); }
        }
        List<WorkerWriteRecord> writtenFiles;
        lock (_stateLock) writtenFiles = slot.WrittenFiles.Skip(pending.WritesBefore).ToList();
        if (writtenFiles.Count > 0)
        {
            lines.Add("writtenFiles:");
            lines.AddRange(writtenFiles.Select(w => $"- {w.Path}"));
        }
        lines.Add("");
        lines.Add("Read the export file for the upstream result, then continue with YOUR duty.");
        return string.Join("\n", lines);
    }

    /// <summary>Stable text template for the injected Primary message（buildPrimaryNotifyText 3443-3503 逐字对齐）。</summary>
    private string BuildPrimaryNotifyText(
        WorkerSlot slot, WorkerSession sess, PendingPrimaryNotify pending, bool ok, string? lastError,
        string? exportPath, string? chain = null, string? nextHop = null, string? nextHopError = null, bool? chainAborted = null)
    {
        var status = ok ? "idle" : lastError is not null ? "error" : "stopped";
        List<WorkerWriteRecord> writtenFiles;
        lock (_stateLock) writtenFiles = slot.WrittenFiles.Skip(pending.WritesBefore).ToList();
        var lines = new List<string>
        {
            "[worker_complete]",
            $"workerId: {slot.WorkerId}",
            $"duty: {slot.Duty}",
            $"agentName: {slot.AgentName}",
            $"status: {status}",
            $"ok: {(ok ? "true" : "false")}",
        };
        if (lastError is not null) lines.Add($"lastError: {lastError}");
        if (chain is not null) lines.Add($"chain: {chain}");
        if (chainAborted == true) lines.Add("chainAborted: true");
        if (nextHop is not null) lines.Add($"nextHop: {nextHop}");
        if (nextHopError is not null) lines.Add($"nextHopError: {nextHopError}");
        if (exportPath is not null)
        {
            // Primary channel: path + metadata only — the export file holds the
            // full transcript and Primary reads it on demand (token-lean).
            lines.Add($"exportPath: {exportPath}");
            lines.Add("Read the export file for the full transcript (user prompt + final reply); only metadata is injected to save tokens.");
        }
        else
        {
            // Degrade: no export available — inject the assistant text as before.
            var shown = ComputeTurnAssistantText(slot, sess, pending);
            if (shown.Length > 0) { lines.Add("assistantText:"); lines.Add(shown); }
        }
        if (writtenFiles.Count > 0)
        {
            lines.Add("writtenFiles:");
            lines.AddRange(writtenFiles.Select(w => $"- {w.Path}"));
        }
        lines.Add("");
        lines.Add("Continue the next step based on this worker result (read the export file if you need details).");
        return string.Join("\n", lines);
    }

    /// <summary>
    /// This turn's assistant text for the completion injection (degrade path).
    /// Newest-complete messages that fit MaxNotifyAssistantChars, never split
    /// mid-string; window bounded by the nearest user message（3512-3551 移植）。
    /// </summary>
    private string ComputeTurnAssistantText(WorkerSlot slot, WorkerSession sess, PendingPrimaryNotify pending)
    {
        List<WorkerMessageRecord> turnMessages;
        lock (_stateLock) turnMessages = sess.Messages.Skip(pending.MsgCountBefore).ToList();
        var window = new List<WorkerMessageRecord>();
        for (var i = turnMessages.Count - 1; i >= 0; i--)
        {
            var m = turnMessages[i];
            if (m.Role == "user") break;
            if (m.Role != "assistant" || m.Kind == "thought") continue;
            window.Insert(0, m);
        }
        var windowTotal = window.Sum(m => m.Text.Length);
        var capped = windowTotal > MaxNotifyAssistantChars;
        var selected = window;
        if (capped)
        {
            // Newest-first greedy: keep the latest N complete assistant messages
            // whose combined length fits the cap; if even the single newest
            // message exceeds the cap, send that one whole.
            var picked = new List<WorkerMessageRecord>();
            long acc = 0;
            for (var i = window.Count - 1; i >= 0; i--)
            {
                var m = window[i];
                if (acc + m.Text.Length > MaxNotifyAssistantChars)
                {
                    if (picked.Count == 0) picked.Add(m);
                    break;
                }
                picked.Add(m);
                acc += m.Text.Length;
            }
            picked.Reverse();
            selected = picked;
        }
        var shown = string.Join("", selected.Select(m => m.Text));
        if (shown.Length == 0) return "";
        return capped
            ? $"(latest {selected.Count} complete assistant message(s) — transcript exceeds {MaxNotifyAssistantChars} chars; never truncated)\n{shown}"
            : shown;
    }

    /// <summary>Compact one-line metadata of the turn result (no transcript).</summary>
    private string BuildWorkerResultText(WorkerSlot slot, WorkerSession sess, string source)
    {
        string? lastError;
        string status;
        lock (_stateLock)
        {
            lastError = sess.LastError;
            status = sess.Status;
        }
        var parts = new List<string>
        {
            $"worker result ({source})",
            $"workerId {slot.WorkerId}",
            $"duty {slot.Duty}",
            $"status {status}",
            $"ok {(lastError is null ? "true" : "false")}",
        };
        if (lastError is not null) parts.Add($"lastError {lastError}");
        return string.Join(" | ", parts);
    }
}
