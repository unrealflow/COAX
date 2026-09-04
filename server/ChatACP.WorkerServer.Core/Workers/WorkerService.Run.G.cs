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
        // Workflow steps / hub 会话已含（或不需要）duty inject；hub 恒透传原始文本。
        var composed = (skipDutyCompose || slot.Role == WorkerSlot.RoleHub)
            ? text
            : WorkerDuty.ComposeWorkerSendText(slot.Duty, text);
        int gen;
        lock (_stateLock)
        {
            if (!autoContinue) sess.AutoContinues = 0;
            sess.Busy = true;
            sess.Generation += 1;
            sess.TurnGeneration = sess.Generation;
            gen = sess.Generation;
            sess.StreamMessageId = null;
            sess.StreamThoughtId = null;
            sess.Status = WorkerSlotStatus.Running;
            slot.Status = WorkerSlotStatus.Running;
            slot.LastActiveAt = Now;
            sess.Messages.Add(new WorkerMessageRecord
            {
                Id = NewId("m"),
                Role = "user",
                Text = composed,
                Source = source,
                Images = ToMessageImages(images),
            });
            sess.MessagesRevision++;
            sess.LastError = null;
            slot.LastError = null;
            // P0-2：标题取首条用户消息（截断 ≤48 字符），作为本地会话历史展示。
            if (string.IsNullOrWhiteSpace(sess.Title))
            {
                var t = composed.ReplaceLineEndings(" ").Trim();
                sess.Title = t.Length > 48 ? t[..48] + "…" : t;
            }
        }
        FireWorkerChanged(slot);
        PushSessionMessages(slot, sess);
        _sink.WorkerStatus(slot.WorkspaceId, slot.WorkerId, sess.LocalId, WorkerSlotStatus.Running, true);

        sess.CancelSource?.Dispose();
        sess.CancelSource = new CancellationTokenSource();
        var token = sess.CancelSource.Token;
        var autoContinueArmed = false;

        try
        {
            var res = await sess.Manager.PromptAsync(sess.SessionId ?? "", composed, token, images).ConfigureAwait(false);
            if (sess.Generation == gen)
            {
                var usage = MetaParse.ParsePromptMeta(ExtractMeta(res));
                if (usage is not null)
                    lock (_stateLock) sess.Usage = usage;
            }
        }
        catch (Exception err)
        {
            if (sess.Generation == gen)
            {
                var msg = err.Message;
                var cancelled = (err as WorkerServerException)?.Code == ErrorCodes.Cancelled ||
                                System.Text.RegularExpressions.Regex.IsMatch(msg, "cancel", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (!cancelled)
                {
                    lock (_stateLock)
                    {
                        sess.LastError = msg;
                        slot.LastError = msg;
                        sess.Messages.Add(new WorkerMessageRecord
                        {
                            Id = NewId("e"),
                            Role = "system",
                            Text = msg,
                            Kind = "error",
                            Source = "system",
                        });
                        sess.MessagesRevision++;
                    }
                    PushSessionMessages(slot, sess);
                    autoContinueArmed = ArmWorkerAutoContinue(slot, sess, msg, gen);
                }
            }
        }
        finally
        {
            if (sess.Generation == gen)
            {
                string? lastError;
                lock (_stateLock)
                {
                    sess.Busy = false;
                    sess.Status = sess.LastError is not null ? WorkerSlotStatus.Error : WorkerSlotStatus.Idle;
                    var anyBusy = slot.Sessions.Values.Any(s => s.Busy);
                    slot.Status = anyBusy ? WorkerSlotStatus.Running
                        : sess.LastError is not null ? WorkerSlotStatus.Error
                        : WorkerSlotStatus.Idle;
                    lastError = sess.LastError;
                }
                FireWorkerChanged(slot);
                // Every completed turn writes a compact session export (best-effort,
                // BEFORE the completion notify so the injected message can reference it).
                ExportCompactSession(slot, sess);
                // Auto-continued turn skips its notify: the continued turn reports once.
                if (!autoContinueArmed)
                {
                    await FireCompletionNotifyAsync(slot, sess, lastError is null, lastError, sess.LastExport?.Path).ConfigureAwait(false);
                }
                // Success clears the streak — MUST run before FlushQueue.
                lock (_stateLock)
                {
                    if (sess.LastError is null) sess.AutoContinues = 0;
                }
                await FlushQueueAsync(slot, sess).ConfigureAwait(false);
            }
            // If cancelled (generation bumped), Cancel owns queue/busy cleanup.
        }
    }

    private static JsonObject? ExtractMeta(JsonObject promptResult)
    {
        if (promptResult.TryGetPropertyValue("_meta", out var meta) && meta is JsonObject mo) return mo;
        if (promptResult.TryGetPropertyValue("meta", out var meta2) && meta2 is JsonObject mo2) return mo2;
        return promptResult;
    }

    private async Task FlushQueueAsync(WorkerSlot slot, WorkerSession sess)
    {
        QueuedPrompt? next;
        bool busy;
        lock (_stateLock)
        {
            busy = sess.Busy;
            next = !busy && sess.Queue.Count > 0 ? DequeueLocked(sess) : null;
        }
        if (next is null) return;
        try
        {
            await RunPromptAsync(slot, sess, next.Text, next.Source, false, next.AutoContinue).ConfigureAwait(false);
            next.Tcs.TrySetResult(true);
        }
        catch (Exception err)
        {
            next.Tcs.TrySetException(err);
        }
    }

    private static QueuedPrompt? DequeueLocked(WorkerSession sess)
    {
        if (sess.Queue.Count == 0) return null;
        var next = sess.Queue[0];
        sess.Queue.RemoveAt(0);
        return next;
    }

    /// <summary>
    /// On a matched recoverable ACP error, enqueue a continue prompt so the
    /// post-turn FlushQueue drains it as the next turn. Returns true when armed.
    /// Config: ~/.chatacp/auto-continue.json（fail-closed）。
    /// </summary>
    private bool ArmWorkerAutoContinue(WorkerSlot slot, WorkerSession sess, string errorMessage, int gen)
}
