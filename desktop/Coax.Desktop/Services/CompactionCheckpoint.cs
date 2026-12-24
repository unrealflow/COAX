using System.Text.Json.Nodes;
using Coax.Acp;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Services;

/// <summary>
/// 一次上下文压缩的磁盘检查点：<c>compaction_checkpoint</c> 标记 + checkpoint JSON 里
/// <c>compacted_history</c> 的摘要条目。摘要正文不走 ACP wire，只能读会话目录。
/// </summary>
public sealed record CompactionCheckpointInfo(
    string? CheckpointId,
    /// <summary>相对会话目录的 checkpoint 路径（正斜杠）。</summary>
    string CheckpointFile,
    string Summary,
    string? CreatedAt)
{
    public string FullPath(string sessionDir) =>
        System.IO.Path.Combine(sessionDir, CheckpointFile.Replace('/', System.IO.Path.DirectorySeparatorChar));
}

/// <summary>一条 <c>compaction_checkpoint</c> 标记：完成事件按到达顺序与最近的前置标记配对。</summary>
public sealed record CompactionMarker(string? CheckpointId, string CheckpointFile);

/// <summary>一次完成事件的处理结果：<c>Skip</c> 表示命中 15 s 去重、不插卡；否则 <c>Marker</c> 为配对到的标记。</summary>
public readonly record struct CompactionCompletion(bool Skip, CompactionMarker? Marker);

/// <summary>
/// 压缩事件配对：<c>compaction_checkpoint</c> 先到、<c>auto_compact_completed</c> 后到。
/// 完成事件与最近的前置标记配对；同签名在 15 s 窗口内重复的完成事件不插卡，并把重试带来的
/// 重复标记一起清掉。标记与去重状态都按会话隔离：一个会话的重试不会影响另一个会话的配对。
/// </summary>
public sealed class CompactionPairing
{
    private static readonly TimeSpan DedupeWindow = TimeSpan.FromSeconds(15);

    private sealed class SessionState
    {
        public List<CompactionMarker> Pending { get; } = new();
        public string? LastSignature;
        public DateTime LastAt = DateTime.MinValue;
    }

    private readonly Dictionary<SessionRuntime, SessionState> _sessions = new();

    /// <summary>记录一条 <c>compaction_checkpoint</c> 标记（按到达顺序追加）。</summary>
    public void Observe(SessionRuntime runtime, GrokCompaction? compaction)
    {
        if (compaction?.CheckpointFile is not { Length: > 0 } file) return;
        State(runtime).Pending.Add(new CompactionMarker(compaction.CheckpointId, file));
    }

    /// <summary>
    /// 处理一次完成事件。<paramref name="dedupe"/> 为 true 且签名与同一会话上次相同、未超过 15 s 时，
    /// 返回 <see cref="CompactionCompletion.Skip"/> 并丢弃最近一条标记（重试会重发 checkpoint + completed）；
    /// 否则消费并返回最近的前置标记。标记缺失时返回 null，读取层按 mtime 兜底。
    /// </summary>
    public CompactionCompletion Complete(SessionRuntime? runtime, string signature, bool dedupe, DateTime now)
    {
        if (runtime is null) return new CompactionCompletion(false, null);
        var state = State(runtime);
        if (dedupe && state.LastSignature == signature && now - state.LastAt < DedupeWindow)
        {
            DropLatest(state.Pending);
            return new CompactionCompletion(true, null);
        }
        if (dedupe)
        {
            state.LastSignature = signature;
            state.LastAt = now;
        }
        if (state.Pending.Count == 0) return new CompactionCompletion(false, null);
        var marker = state.Pending[^1];
        DropLatest(state.Pending);
        return new CompactionCompletion(false, marker);
    }

    /// <summary>丢弃这条会话的配对状态（换会话 / 重新载入前调用：旧 checkpoint 标记不再参与配对）。</summary>
    public void Reset(SessionRuntime runtime)
    {
        _sessions.Remove(runtime);
    }

    private SessionState State(SessionRuntime runtime)
    {
        if (!_sessions.TryGetValue(runtime, out var state))
            _sessions[runtime] = state = new SessionState();
        return state;
    }

    private static void DropLatest(List<CompactionMarker> pending)
    {
        if (pending.Count > 0) pending.RemoveAt(pending.Count - 1);
    }
}

/// <summary>
/// 按 ChatACP <c>compactionCard.ts</c> 的规则定位并解析压缩摘要：
/// <list type="number">
/// <item>按完成事件配对到的 <c>compaction_checkpoint</c> 标记读它自己的 checkpoint 文件；</item>
/// <item>该标记的文件尚未落盘时，先按 checkpoint id 在目录里找同名文件，仍没有才取 mtime 最新的一份；</item>
/// <item>读取重试 5 次、间隔 200ms×n（shell 的持久化通道可能晚几百毫秒）。</item>
/// </list>
/// 摘要取 <c>compacted_history</c> 中 <c>synthetic_reason == "compaction_meta"</c> 的
/// <c>content.text</c>：优先 lead 句子开头的那条，否则在排除 <c>&lt;user_info&gt;</c> 的候选里取最长；
/// 正文去掉 lead 句子。异步、可取消。
/// </summary>
public static class CompactionCheckpoint
{
    /// <summary>Grok 压缩摘要的固定 lead 句子。</summary>
    public const string SummaryLead =
        "This session is being continued from a previous conversation that ran out of context.";

    private const int TailBytes = 1024 * 1024;

    /// <summary>
    /// 读指定标记对应的压缩；<paramref name="marker"/> 为 null 时退回「尾部最后一条标记 / 最新文件」。
    /// 目录/文件缺失或摘不到正文时返回 null（卡片只留表头）。
    /// </summary>
    public static async Task<CompactionCheckpointInfo?> ReadAsync(
        string sessionDir, CompactionMarker? marker, CancellationToken ct,
        int attempts = 5, int delayMs = 200)
    {
        if (string.IsNullOrWhiteSpace(sessionDir)) return null;
        var tries = Math.Max(1, attempts);
        for (var attempt = 0; attempt < tries; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var found = marker?.CheckpointFile is { Length: > 0 } file
                ? await TryReadMarkerAsync(sessionDir, file, marker.CheckpointId, ct).ConfigureAwait(false)
                : await TryReadLatestAsync(sessionDir, ct).ConfigureAwait(false);
            if (found is not null) return found;
            if (attempt < tries - 1)
                await Task.Delay(Math.Max(0, delayMs) * (attempt + 1), ct).ConfigureAwait(false);
        }

        // 本次标记的文件始终没落盘：只在重试耗尽后兜底到最新一份。
        if (marker is null) return null;
        var newest = await NewestCheckpointFileAsync(sessionDir, ct).ConfigureAwait(false);
        return string.IsNullOrEmpty(newest)
            ? null
            : await TryReadFileAsync(sessionDir, newest, marker.CheckpointId, ct).ConfigureAwait(false);
    }

    /// <summary>读最近一次压缩（无配对标记的调用方；测试与降级路径使用）。</summary>
    public static Task<CompactionCheckpointInfo?> ReadLatestAsync(
        string sessionDir, CancellationToken ct, int attempts = 5, int delayMs = 200) =>
        ReadAsync(sessionDir, null, ct, attempts, delayMs);

    private static async Task<CompactionCheckpointInfo?> TryReadMarkerAsync(
        string sessionDir, string checkpointFile, string? expectedId, CancellationToken ct)
    {
        var found = await TryReadFileAsync(sessionDir, checkpointFile, expectedId, ct).ConfigureAwait(false);
        if (found is not null) return found;
        // 标记里的文件还没写入，但同 id 的检查点可能已经落到另一个文件名下。
        if (expectedId is not { Length: > 0 } id) return null;
        var byId = await FindCheckpointByIdAsync(sessionDir, id, ct).ConfigureAwait(false);
        return byId is null
            ? null
            : await TryReadFileAsync(sessionDir, byId, expectedId, ct).ConfigureAwait(false);
    }

    private static async Task<CompactionCheckpointInfo?> TryReadLatestAsync(
        string sessionDir, CancellationToken ct)
    {
        var last = await ReadLastMarkerAsync(sessionDir, ct).ConfigureAwait(false);
        if (last is { CheckpointFile.Length: > 0 } marker)
        {
            var found = await TryReadMarkerAsync(sessionDir, marker.CheckpointFile,
                marker.CheckpointId, ct).ConfigureAwait(false);
            if (found is not null) return found;
        }
        var newest = await NewestCheckpointFileAsync(sessionDir, ct).ConfigureAwait(false);
        return string.IsNullOrEmpty(newest)
            ? null
            : await TryReadFileAsync(sessionDir, newest, null, ct).ConfigureAwait(false);
    }

    private static async Task<CompactionCheckpointInfo?> TryReadFileAsync(
        string sessionDir, string checkpointFile, string? expectedId, CancellationToken ct)
    {
        try
        {
            var full = System.IO.Path.Combine(sessionDir,
                checkpointFile.Replace('/', System.IO.Path.DirectorySeparatorChar));
            if (!System.IO.File.Exists(full)) return null;
            var text = await System.IO.File.ReadAllTextAsync(full, ct).ConfigureAwait(false);
            if (JsonNode.Parse(text) is not JsonObject checkpoint) return null;
            var summary = ExtractSummary(checkpoint);
            if (string.IsNullOrWhiteSpace(summary)) return null;
            var id = Json.StrOf(checkpoint, "checkpoint_id") ?? expectedId;
            return new CompactionCheckpointInfo(id, checkpointFile, summary,
                Json.StrOf(checkpoint, "created_at"));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>按 checkpoint id 在目录里找文件名（不依赖 updates 标记里的路径）。</summary>
    private static async Task<string?> FindCheckpointByIdAsync(
        string sessionDir, string checkpointId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var dir = System.IO.Path.Combine(sessionDir, "compaction_checkpoints");
        try
        {
            foreach (var path in System.IO.Directory.EnumerateFiles(dir, "*.json"))
            {
                ct.ThrowIfCancellationRequested();
                var text = await System.IO.File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
                if (JsonNode.Parse(text) is not JsonObject checkpoint) continue;
                if (Json.StrOf(checkpoint, "checkpoint_id") != checkpointId) continue;
                return "compaction_checkpoints/" + System.IO.Path.GetFileName(path);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
        return null;
    }

    /// <summary>updates.jsonl 尾部窗口里最后一条 compaction_checkpoint 标记。</summary>
    private static async Task<(string? CheckpointId, string CheckpointFile)?> ReadLastMarkerAsync(
        string sessionDir, CancellationToken ct)
    {
        var updates = System.IO.Path.Combine(sessionDir, "updates.jsonl");
        string raw;
        try
        {
            raw = await ReadTailAsync(updates, TailBytes, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }

        var lines = raw.Split('\n');
        for (var i = lines.Length - 1; i >= 0; i--)
        {
            var line = lines[i].Trim();
            if (line.Length == 0 || !line.Contains("compaction_checkpoint", StringComparison.Ordinal))
                continue;
            try
            {
                if (JsonNode.Parse(line) is not JsonObject root) continue;
                if (Json.Obj(Json.Obj(root["params"])?["update"]) is not { } update) continue;
                if (Json.StrOf(update, "sessionUpdate") != "compaction_checkpoint") continue;
                var file = Json.StrOf(update, "checkpoint_file");
                if (string.IsNullOrEmpty(file)) continue;
                return (Json.StrOf(update, "checkpoint_id"), file);
            }
            catch
            {
                // 半行 / 坏行：继续向前找。
            }
        }
        return null;
    }

    /// <summary>标记缺失或未落盘时，取目录里 mtime 最新的一份 checkpoint。</summary>
    private static Task<string?> NewestCheckpointFileAsync(string sessionDir, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var dir = System.IO.Path.Combine(sessionDir, "compaction_checkpoints");
        string? best = null;
        DateTime bestWrite = DateTime.MinValue;
        try
        {
            foreach (var path in System.IO.Directory.EnumerateFiles(dir, "*.json"))
            {
                ct.ThrowIfCancellationRequested();
                var at = System.IO.File.GetLastWriteTimeUtc(path);
                if (best is null || at > bestWrite)
                {
                    best = "compaction_checkpoints/" + System.IO.Path.GetFileName(path);
                    bestWrite = at;
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return Task.FromResult<string?>(null);
        }
        return Task.FromResult(best);
    }

    /// <summary>读文件尾部窗口；起点不在行首时丢掉残行。</summary>
    private static async Task<string> ReadTailAsync(string path, int maxBytes, CancellationToken ct)
    {
        await using var stream = new System.IO.FileStream(path, System.IO.FileMode.Open,
            System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite);
        var start = Math.Max(0, stream.Length - maxBytes);
        var length = (int)(stream.Length - start);
        if (length <= 0) return "";
        var buffer = new byte[length];
        stream.Seek(start, System.IO.SeekOrigin.Begin);
        var read = 0;
        while (read < length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read, length - read), ct).ConfigureAwait(false);
            if (n <= 0) break;
            read += n;
        }
        var text = System.Text.Encoding.UTF8.GetString(buffer, 0, read);
        if (start > 0)
        {
            var nl = text.IndexOf('\n');
            return nl >= 0 ? text[(nl + 1)..] : "";
        }
        return text;
    }

    /// <summary>
    /// 从 checkpoint JSON 取摘要正文：<c>compacted_history</c> 里
    /// <c>synthetic_reason == "compaction_meta"</c> 的 content.text。
    /// </summary>
    internal static string? ExtractSummary(JsonObject checkpoint)
    {
        if (Json.Arr(checkpoint["compacted_history"]) is not { } history) return null;
        var texts = new List<string>();
        foreach (var item in history)
        {
            if (item is not JsonObject entry) continue;
            if (Json.StrOf(entry, "synthetic_reason") != "compaction_meta") continue;
            var text = ItemText(entry);
            if (!string.IsNullOrWhiteSpace(text)) texts.Add(text);
        }
        if (texts.Count == 0) return null;

        var summary = texts.FirstOrDefault(t => t.TrimStart().StartsWith(SummaryLead, StringComparison.Ordinal));
        if (summary is not null) return StripLead(summary);

        var candidates = texts.Where(t => !t.TrimStart().StartsWith("<user_info", StringComparison.Ordinal)).ToList();
        var pool = candidates.Count > 0 ? candidates : texts;
        var pick = pool.OrderByDescending(t => t.Length).First();
        return StripLead(pick);
    }

    /// <summary>content 可能是字符串、{text}，或块数组。</summary>
    private static string? ItemText(JsonObject item)
    {
        var content = item["content"];
        if (Json.Str(content) is { } direct) return direct;
        if (content is JsonObject obj && Json.Str(obj["text"]) is { } text) return text;
        if (content is JsonArray parts)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var part in parts)
                if (part is JsonObject p && Json.Str(p["text"]) is { } t) sb.Append(t);
            return sb.Length > 0 ? sb.ToString() : null;
        }
        return null;
    }

    private static string StripLead(string text)
    {
        var trimmed = text.TrimStart();
        if (!trimmed.StartsWith(SummaryLead, StringComparison.Ordinal)) return text;
        var rest = trimmed[SummaryLead.Length..].TrimStart();
        const string continuation =
            "The summary below covers the earlier portion of the conversation.";
        if (rest.StartsWith(continuation, StringComparison.Ordinal)) rest = rest[continuation.Length..];
        rest = rest.Trim();
        return rest.Length > 0 ? rest : text;
    }
}
