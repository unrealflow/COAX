using System.Globalization;
using System.Text;

namespace Coax.Desktop.Services;

/// <summary>
/// 上下文压缩的追加式记忆日志 <c>.vscode/.wci/memory/compactions.md</c>（对齐 ChatACP
/// <c>appendCompactionMemory</c>）：每次压缩一节，按 checkpoint id 去重，供人和后续回合直接阅读。
/// 与顶部条 <see cref="ViewModels.SessionRuntime.CompactionSummary"/>（行预算裁掉的历史摘要）无关。
/// </summary>
public static class CompactionMemoryLog
{
    /// <summary>相对工作区根的日志路径（卡片底部按这个显示）。</summary>
    public const string RelativePath = ".vscode/.wci/memory/compactions.md";

    /// <summary>去重扫描窗口：只看文件尾部，避免几 MB 的日志整读。</summary>
    private const int TailBytes = 1024 * 1024;

    /// <summary>病态摘要的上限，避免一次写入撑爆日志。</summary>
    private const int SummaryMaxChars = 64 * 1024;

    private const string Header =
        "# Context compactions\n\n" +
        "Post-compaction summaries captured by ChatACP (Grok `auto_compact_completed`).\n" +
        "Newest entries are appended at the bottom.\n\n";

    /// <summary>同进程并发 append 排队；跨进程并发由调用方单实例保证。</summary>
    private static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>
    /// 追加一条压缩记录；已记录过同一 checkpoint 时跳过。
    /// 返回相对工作区的路径（写入或已存在都算），工作区根缺失 / 写失败返回 null。
    /// </summary>
    public static async Task<string?> AppendAsync(
        string? workspaceRoot,
        string? sessionId,
        CompactionCheckpointInfo checkpoint,
        string summary,
        string? agentName,
        long? tokensBefore = null,
        long? tokensAfter = null,
        long? elapsedMs = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) || string.IsNullOrWhiteSpace(summary)) return null;
        var dir = Path.Combine(workspaceRoot, ".vscode", ".wci", "memory");
        var file = Path.Combine(dir, "compactions.md");
        var marker = Marker(checkpoint);
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(dir);
            long size = 0;
            try { size = new FileInfo(file).Length; }
            catch (FileNotFoundException) { /* 首次写入 */ }
            if (size > 0 && marker is not null && TailContains(file, marker))
                return RelativePath;

            var text = (size > 0 ? "\n" : Header) +
                       Render(checkpoint, summary, sessionId, agentName, tokensBefore, tokensAfter, elapsedMs);
            var bytes = Encoding.UTF8.GetBytes(text);
            await using var stream = new FileStream(file, FileMode.Append, FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete, 4096, useAsync: true);
            await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
            return RelativePath;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // 记忆日志是旁路：写不进不影响卡片本身。
            return null;
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>
    /// 去重标记。沿用 ChatACP 的 <c>chatacp-compaction</c> 注释名：两个客户端写同一份日志，
    /// 复用同一标记才能互相跳过已记录的 checkpoint。
    /// </summary>
    private static string? Marker(CompactionCheckpointInfo checkpoint)
    {
        var key = string.IsNullOrEmpty(checkpoint.CheckpointId)
            ? checkpoint.CheckpointFile
            : checkpoint.CheckpointId;
        return string.IsNullOrEmpty(key) ? null : $"<!-- chatacp-compaction: {key} -->";
    }

    private static bool TailContains(string file, string marker)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        var start = Math.Max(0, stream.Length - TailBytes);
        var length = (int)(stream.Length - start);
        if (length <= 0) return false;
        var buffer = new byte[length];
        stream.Seek(start, SeekOrigin.Begin);
        var read = 0;
        while (read < length)
        {
            var n = stream.Read(buffer, read, length - read);
            if (n <= 0) break;
            read += n;
        }
        var text = Encoding.UTF8.GetString(buffer, 0, read);
        return text.Contains(marker, StringComparison.Ordinal);
    }

    private static string Render(CompactionCheckpointInfo checkpoint, string summary,
        string? sessionId, string? agentName,
        long? tokensBefore, long? tokensAfter, long? elapsedMs)
    {
        var lines = new List<string>();
        if (Marker(checkpoint) is { } marker) lines.Add(marker);
        lines.Add($"## Context compacted — {DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}");
        lines.Add("");

        var facts = new List<string>();
        if (tokensBefore is not null || tokensAfter is not null)
        {
            var before = tokensBefore is { } b ? Thousands(b) : "?";
            var after = tokensAfter is { } a ? Thousands(a) : "?";
            var secs = elapsedMs is { } ms && ms >= 0
                ? $" ({(ms / 1000.0).ToString("0.0", CultureInfo.InvariantCulture)}s)"
                : "";
            facts.Add($"- tokens: {before} → {after}{secs}");
        }
        if (!string.IsNullOrEmpty(sessionId)) facts.Add($"- session: `{sessionId}`");
        if (!string.IsNullOrEmpty(agentName)) facts.Add($"- agent: {agentName}");
        if (!string.IsNullOrEmpty(checkpoint.CheckpointFile))
            facts.Add($"- checkpoint: `{checkpoint.CheckpointFile}`");
        if (facts.Count > 0)
        {
            lines.AddRange(facts);
            lines.Add("");
        }

        var body = summary.TrimEnd();
        if (body.Length > SummaryMaxChars) body = body[..SummaryMaxChars];
        lines.Add("### Summary");
        lines.Add("");
        lines.Add(body);
        lines.Add("");
        lines.Add("---");
        lines.Add("");
        return string.Join('\n', lines);
    }

    /// <summary>千分位，日志给人读（对齐 ChatACP <c>formatThousands</c>）。</summary>
    private static string Thousands(long n) =>
        n.ToString("N0", CultureInfo.InvariantCulture);
}
