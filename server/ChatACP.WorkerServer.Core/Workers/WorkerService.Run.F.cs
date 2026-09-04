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
    private string TimeoutHintFor(ToolCallerContext caller) =>
        caller.CallerChannel == "mcp" && caller.CallerRole == "primary"
            ? WaitAfterTimeoutMcpPrimaryHint
            : WaitAfterTimeoutHint;

    /// <summary>
    /// Deliver a prompt only when the session is idle. Busy → WORKER_BUSY.
    /// wait=false → fire-and-forget（runPrompt 自吞错误入 lastError 并在 finally
    /// fire pending notify）。
    /// </summary>

    /// <summary>R4-P0-5：JsonArray images → WorkerMessageImage 列表（持久到 transcript / SSE）。</summary>
    private static List<WorkerMessageImage>? ToMessageImages(JsonArray? images)
    {
        if (images is null || images.Count == 0) return null;
        var list = new List<WorkerMessageImage>();
        foreach (var node in images)
        {
            if (node is not JsonObject img) continue;
            var mime = img["mimeType"]?.GetValue<string>();
            var dataUrl = img["dataUrl"]?.GetValue<string>();
            var data = img["data"]?.GetValue<string>();
            if (string.IsNullOrEmpty(dataUrl) && string.IsNullOrEmpty(data)) continue;
            list.Add(new WorkerMessageImage
            {
                MimeType = mime,
                DataUrl = dataUrl,
                Data = string.IsNullOrEmpty(dataUrl) ? data : null,
            });
        }
        return list.Count > 0 ? list : null;
    }

    private async Task EnqueueOrSendAsync(WorkerSlot slot, WorkerSession sess, string text, string source, bool wait, bool skipDutyCompose = false, JsonArray? images = null)
    {
        bool busy;
        lock (_stateLock) busy = sess.Busy;
        if (busy)
            throw Err(ErrorCodes.WorkerBusy,
                $"worker {slot.WorkerId} session is busy; send only to idle workers (no queue)");
        var run = RunPromptAsync(slot, sess, text, source, skipDutyCompose, images: images);
        if (!wait)
        {
            _ = run.ContinueWith(
                t => _sink.Log("warn", $"[workers] background send failed: {t.Exception?.GetBaseException().Message}"),
                TaskContinuationOptions.OnlyOnFaulted);
            return;
        }
        await run.ConfigureAwait(false);
    }

    // ───────────────────────────── runPrompt ─────────────────────────────

    private async Task RunPromptAsync(WorkerSlot slot, WorkerSession sess, string text, string source, bool skipDutyCompose, bool autoContinue = false, JsonArray? images = null)
}
