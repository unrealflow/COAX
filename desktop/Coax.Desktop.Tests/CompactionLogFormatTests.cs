using System.Text;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// 压缩日志的解析口径（ChatACP compactionDigest splitCompactionLog）：条目计数、切批、
/// 输入预算。口径错了要么永远不合并（数成 0 条），要么一次塞爆上下文。
/// </summary>
public sealed class CompactionLogFormatTests
{
    private const string Header =
        "# Context compactions\n\n" +
        "Post-compaction summaries captured by ChatACP (Grok `auto_compact_completed`).\n" +
        "Newest entries are appended at the bottom.\n\n";

    private static string Log(params string[] bodies)
    {
        var sb = new StringBuilder(Header);
        foreach (var body in bodies)
        {
            sb.Append("<!-- chatacp-compaction: ck-").Append(body).Append(" -->\n");
            sb.Append("## Context compacted — 2026-12-15 10:00:00\n\n");
            sb.Append("- tokens: 100 → 20\n\n");
            sb.Append("### Summary\n\n").Append(body).Append("\n\n---\n\n");
        }
        return sb.ToString();
    }

    [Fact]
    public void CountsEntriesDropsHeader()
    {
        var entries = CompactionLogFormat.SplitEntries(Log("a", "b", "c"));
        Assert.Equal(3, entries.Count);
        Assert.Contains("### Summary", entries[0]);
        Assert.Contains("a", entries[0]);
        // 文件头（标题与说明）不属于任何条目。
        Assert.DoesNotContain("Post-compaction summaries", entries[0]);
    }

    [Fact]
    public void EmptyLogHasNoEntries()
    {
        Assert.Empty(CompactionLogFormat.SplitEntries(""));
        Assert.Empty(CompactionLogFormat.SplitEntries(Header));
    }

    [Fact]
    public void BatchRespectsCapacity()
    {
        var entries = new[] { new string('x', 100), new string('y', 100), new string('z', 100) };
        // 容量 250：前两条一批（202），第三条单独一批。
        var batches = CompactionLogFormat.Batch(entries, 250);
        Assert.Equal(2, batches.Count);
        Assert.Equal(2, batches[0].Count);
        Assert.Single(batches[1]);
    }

    [Fact]
    public void BatchNeverDropsOversizedEntry()
    {
        // 单条就超容量：仍要单独成批（否则这条永远合并不进去）。
        var batches = CompactionLogFormat.Batch([new string('x', 10_000)], 100);
        Assert.Single(batches);
        Assert.Single(batches[0]);
    }

    [Fact]
    public void InputBudgetReservesOutputSpace()
    {
        // 256k 上下文的预算 = 256k − (80k 硬上限 + 8k 余量) − 2k 提示词开销。
        Assert.Equal(256 * 1024 - (80_000 + 8_000) - 2_000,
            CompactionLogFormat.InputBudgetChars(256 * 1024));
        // 小模型兜底：预算不低于 4000，不出现负数容量。
        Assert.Equal(4_000, CompactionLogFormat.InputBudgetChars(8_000));
    }
}
