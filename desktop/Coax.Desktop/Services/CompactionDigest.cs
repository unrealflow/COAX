using System.Text;

namespace Coax.Desktop.Services;

/// <summary>
/// 压缩日志 → 持久记忆文档的本地合并通道（零 token）：<c>.vscode/.wci/memory/compactions.md</c>
/// 超过 <see cref="TriggerEntries"/> 条时，把条目原样并入 <c>store.md</c>，再截断已搬运的日志字节。
/// <para>
/// 不调用模型：条目按文本原样拼接并去重；文档超过 <see cref="StoreMaxChars"/> 时丢弃最旧的条目。
/// </para>
/// </summary>
public static class CompactionDigest
{
    /// <summary>合并后的持久记忆文档。</summary>
    public const string StoreFileName = "store.md";

    /// <summary>日志超过这么多条才合并。</summary>
    public const int TriggerEntries = 10;

    /// <summary>文档硬上限（字符）；超过时丢弃最旧的条目。</summary>
    public const int StoreMaxChars = 80_000;

    /// <summary>不阻塞调用方：抢不到锁说明另一个窗口正在合并，本轮直接跳过。</summary>
    internal const int LockWaitMs = 2_000;

    internal const string Header =
        "# Context memory\n\n" +
        "Compaction summaries merged from `.vscode/.wci/memory/compactions.md`.\n" +
        "Newest entries are appended at the bottom.\n\n";
}

/// <summary>一次合并的结算。<see cref="Ran"/> 为 false 时 <see cref="Reason"/> 说明为什么没合并。</summary>
public sealed record CompactionDigestResult(
    bool Ran, string? Reason = null, int Entries = 0, int StoreChars = 0)
{
    public static CompactionDigestResult Skip(string reason) => new(false, reason);
}

/// <summary>日志与记忆文档的条目切分、合并口径（纯函数）。</summary>
public static class CompactionLogFormat
{
    /// <summary>每条压缩记录的开头（<see cref="CompactionMemoryLog"/> 的 Render 头一行）。</summary>
    private const string EntryHeading = "## Context compacted";

    /// <summary>
    /// 把日志/文档切成条目：每条从自有去重标记或 <c>## Context compacted</c> 起，到下一条开头之前。
    /// 文件头（标题与说明行）不属于任何条目；不含条目头的旧格式内容同样不计条目。
    /// </summary>
    public static IReadOnlyList<string> SplitEntries(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var entries = new List<string>();
        var current = new StringBuilder();
        var hasHeading = false;
        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
        {
            if (line.StartsWith(EntryHeading, StringComparison.Ordinal))
            {
                // 标记行已开头的条目（hasHeading=false）把标题续进同一条，不单独切条。
                if (current.Length > 0 && hasHeading)
                {
                    entries.Add(current.ToString().TrimEnd());
                    current.Clear();
                }
                current.AppendLine(line);
                hasHeading = true;
                continue;
            }
            if (line.StartsWith(CompactionMemoryLog.MarkerPrefix, StringComparison.Ordinal))
            {
                if (current.Length > 0 && hasHeading)
                {
                    entries.Add(current.ToString().TrimEnd());
                    current.Clear();
                }
                current.AppendLine(line);
                hasHeading = false;
                continue;
            }
            // 第一条之前是文件头（标题与说明行），不属于任何条目。
            if (current.Length == 0) continue;
            current.AppendLine(line);
        }
        if (current.Length > 0) entries.Add(current.ToString().TrimEnd());
        return entries;
    }

    /// <summary>
    /// 本地合并：把 <paramref name="incoming"/> 里尚未出现在文档中的条目追加到尾部，
    /// 超过 <see cref="CompactionDigest.StoreMaxChars"/> 时从最旧的条目开始丢弃；
    /// 只剩最后一条仍超上限时按字符截断。返回完整文档文本。
    /// </summary>
    public static string Merge(string? storeText, IReadOnlyList<string> incoming)
    {
        var entries = new List<string>(SplitEntries(storeText));
        var seen = new HashSet<string>(entries, StringComparer.Ordinal);
        foreach (var entry in incoming)
        {
            if (entry.Length == 0 || !seen.Add(entry)) continue;
            entries.Add(entry);
        }
        var text = Render(entries);
        while (entries.Count > 1 && text.Length > CompactionDigest.StoreMaxChars)
        {
            entries.RemoveAt(0);
            text = Render(entries);
        }
        return text.Length <= CompactionDigest.StoreMaxChars ? text : text[..CompactionDigest.StoreMaxChars];
    }

    private static string Render(IReadOnlyList<string> entries) =>
        entries.Count == 0
            ? CompactionDigest.Header.TrimEnd() + "\n"
            : CompactionDigest.Header + string.Join("\n\n", entries) + "\n";
}

/// <summary>合并流程本体（I/O）。</summary>
public sealed class CompactionDigestRunner(Action<string>? log = null)
{
    /// <summary>同一进程内一次只跑一份，避免两个窗口同时写 store.md。</summary>
    private static readonly SemaphoreSlim Gate = new(1, 1);

    private readonly Action<string>? _log = log;

    private void Log(string message) => _log?.Invoke(message);

    /// <summary>
    /// 跑一次合并。返回 <see cref="CompactionDigestResult.Ran"/> = false 时没有写任何文件；
    /// <c>Reason</c>：no_workspace / empty_log / too_few_entries / locked。
    /// </summary>
    public async Task<CompactionDigestResult> RunAsync(string? workspaceRoot, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot)) return CompactionDigestResult.Skip("no_workspace");
        var dir = WorkspaceMemory.Dir(workspaceRoot);
        var logPath = WorkspaceMemory.CompactionsPath(workspaceRoot);
        var storePath = Path.Combine(dir, CompactionDigest.StoreFileName);

        // 便宜的预检：条数不够连锁都不抢（调度会反复调进来）。
        var initial = ReadText(logPath);
        if (string.IsNullOrWhiteSpace(initial)) return CompactionDigestResult.Skip("empty_log");
        var initialEntries = CompactionLogFormat.SplitEntries(initial).Count;
        if (initialEntries <= CompactionDigest.TriggerEntries)
            return new CompactionDigestResult(false, "too_few_entries", initialEntries);

        IDisposable scope;
        try
        {
            scope = WorkspaceStore.Acquire(storePath, TimeSpan.FromMilliseconds(CompactionDigest.LockWaitMs));
        }
        catch (TimeoutException)
        {
            return CompactionDigestResult.Skip("locked");
        }

        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // 抢到锁后再读一次：另一个窗口可能刚刚合并完并把日志截短了。
            var logText = ReadText(logPath);
            if (string.IsNullOrWhiteSpace(logText)) return CompactionDigestResult.Skip("empty_log");
            var entries = CompactionLogFormat.SplitEntries(logText);
            if (entries.Count <= CompactionDigest.TriggerEntries)
                return new CompactionDigestResult(false, "too_few_entries", entries.Count);

            var consumedBytes = Encoding.UTF8.GetByteCount(logText);
            var storeText = CompactionLogFormat.Merge(ReadText(storePath), entries);
            WorkspaceStore.CreateDirectory(dir);
            WorkspaceStore.WriteAllText(storePath, storeText);
            TruncateConsumed(logPath, consumedBytes);
            Log($"[compaction] 已把 {entries.Count} 条压缩摘要并入 store.md（{storeText.Length} 字符）");
            return new CompactionDigestResult(true, null, entries.Count, storeText.Length);
        }
        finally
        {
            Gate.Release();
            scope.Dispose();
        }
    }

    /// <summary>只读文本：不存在返回 null（不抛）。</summary>
    private static string? ReadText(string path)
    {
        try { return WorkspaceStore.FileExists(path) ? WorkspaceStore.ReadAllText(path) : null; }
        catch (Exception) { return null; }
    }

    /// <summary>
    /// 丢掉本轮已消费的字节。
    /// <para>
    /// 期间没有新追加时直接截成 0；如果合并期间又来了条目，把尾巴留下。锁拿不到就原样留着——
    /// 多留几条下次还能并，合并按条目文本去重，不会写重。
    /// </para>
    /// </summary>
    private void TruncateConsumed(string logPath, int consumedBytes)
    {
        try
        {
            using var gate = WorkspaceStore.Acquire(logPath, TimeSpan.FromMilliseconds(CompactionDigest.LockWaitMs));
            byte[] bytes = WorkspaceStore.ReadAllBytes(logPath) ?? [];
            if (bytes.Length <= consumedBytes)
            {
                WorkspaceStore.WriteAllText(logPath, "");
                return;
            }
            var tail = Encoding.UTF8.GetString(bytes, consumedBytes, bytes.Length - consumedBytes)
                .TrimStart('\n');
            if (tail.Trim().Length == 0)
            {
                WorkspaceStore.WriteAllText(logPath, "");
                return;
            }
            WorkspaceStore.WriteAllText(logPath, tail);
        }
        catch (TimeoutException)
        {
            Log("[compaction] 记忆日志正被占用：已消费的条目留在 compactions.md 里");
        }
        catch (Exception ex)
        {
            Log("[compaction] 记忆日志截断失败：" + ex.GetType().Name);
        }
    }
}
