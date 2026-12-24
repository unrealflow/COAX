using System;
using System.Text;
using ChatACP.WorkerServer.Core.Text;
using Coax.Acp;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>U-13：流式行增量 ANSI 清洗与思考预览围栏缓存。</summary>
public sealed class RowsStreamingIncrementalTests
{
    private static string Feed(IncrementalAnsiText state, StringBuilder stream, string chunk, ref string current)
    {
        stream.Append(chunk);
        var next = state.Update(stream, current);
        if (next is not null) current = next;
        return current;
    }

    [Fact]
    public void IncrementalAnsi_2000NoEscapeChunks_StripsEachCharOnce_WithoutFullFallback()
    {
        var state = new IncrementalAnsiText();
        var stream = new StringBuilder();
        var current = "";
        state.Reset(current);
        var expected = new StringBuilder();

        for (var i = 0; i < 2000; i++)
        {
            var chunk = $"c{i:D4}-payload-";
            expected.Append(chunk);
            var next = Feed(state, stream, chunk, ref current);
            Assert.Equal(expected.ToString(), next);
        }

        Assert.Equal(expected.Length, state.StrippedCharsForTest);
        Assert.Equal(0, state.FullStripsForTest);
        Assert.Equal(expected.ToString(), current);
    }

    [Fact]
    public void IncrementalAnsi_MatchesFullStripAcrossChunkBoundaries()
    {
        var chunks = new[]
        {
            "plain ",
            "text\x1b[31",
            "mred\x1b[0m tail ",
            "\x1b]0;window-title",
            "\u0007after-osc ",
            "\x1b]8;;https://example.test\x1b",
            "\\link\x1b]8;;\x1b\\ done ",
            "\x1b",
            "(Bcharset ",
            "\x1b",
            "7save ",
            "\x1b",
            "8 ",
            "\x1b[?25",
            "lhide ",
            "\x1b[1;2;3",
            "m sgr ",
            "\x1b[",
            "\u0001invalid ",
            "\x1b]0;unterminated-osc ",
            "still-osc ",
            "\u0007visible ",
            "\x1b",
            "a ",
            "tail",
        };

        var state = new IncrementalAnsiText();
        var stream = new StringBuilder();
        var current = "";
        state.Reset(current);

        foreach (var chunk in chunks)
        {
            Feed(state, stream, chunk, ref current);
            Assert.Equal(AnsiText.Strip(stream.ToString()), current);
        }
        Assert.Equal(0, state.FullStripsForTest);
    }

    [Fact]
    public void IncrementalAnsi_IsolatedTrailingEscAfterPending_FallsBackAndMatchesFull()
    {
        var state = new IncrementalAnsiText();
        var stream = new StringBuilder();
        var current = "";
        state.Reset(current);

        // 片 A 的未闭合 CSI 后紧跟一个孤立 ESC：待定尾部以 ESC 结尾，必须回落整段清洗。
        Feed(state, stream, "a\x1b[31\x1b", ref current);
        Assert.True(state.FullStripsForTest >= 1);
        Assert.Equal(AnsiText.Strip(stream.ToString()), current);

        // 片 B 以 [31m 开头：与上一片末尾 ESC 拼成新的 CSI，增量结果仍与整段 Strip 等价。
        Feed(state, stream, "[31mred", ref current);
        Assert.Equal(AnsiText.Strip(stream.ToString()), current);
        Assert.Contains("red", current);
    }

    [Fact]
    public void IncrementalAnsi_LoneEscBeforeRemovedSequence_DoesNotRePairAcrossChunks()
    {
        // 评审 P2-2 反例：已结算前缀末尾是孤立 ESC，随后是跨片 OSC；OSC 闭合后接 [31m 形态文本。
        // 整段 Strip 先移除 OSC，孤立 ESC 与 [31m 拼成 CSI 一并移除；增量必须逐片与整段等价。
        var state = new IncrementalAnsiText();
        var stream = new StringBuilder();
        var current = "";
        state.Reset(current);

        foreach (var chunk in new[] { "X", "\u001b", "\u001b]0;t", "\u0007[31m" })
        {
            Feed(state, stream, chunk, ref current);
            Assert.Equal(AnsiText.Strip(stream.ToString()), current);
        }
        Assert.Equal("X", current);

        // 同型变体：未闭合 CSI 后紧跟 ESC + OSC，OSC 闭合后接 m 补全 CSI。
        var state2 = new IncrementalAnsiText();
        var stream2 = new StringBuilder();
        var current2 = "";
        state2.Reset(current2);
        foreach (var chunk in new[] { "a\u001b[31", "\u001b]0;t", "\u0007m-tail" })
        {
            Feed(state2, stream2, chunk, ref current2);
            Assert.Equal(AnsiText.Strip(stream2.ToString()), current2);
        }
    }

    [Fact]
    public void IncrementalAnsi_UnclosedPendingOverThreshold_FallsBackAndStillMatchesFull()
    {
        var state = new IncrementalAnsiText();
        var stream = new StringBuilder();
        var current = "";
        state.Reset(current);

        Feed(state, stream, "head", ref current);
        Feed(state, stream, "\x1b]0;" + new string('x', 5000), ref current);
        Assert.True(state.FullStripsForTest >= 1);
        Assert.Equal(AnsiText.Strip(stream.ToString()), current);

        Feed(state, stream, "tail\u0007end", ref current);
        Assert.Equal(AnsiText.Strip(stream.ToString()), current);
    }

    [Fact]
    public void IncrementalAnsi_PendingTailAfterStablePrefixOverThreshold_FallsBackAndStillMatchesFull()
    {
        var state = new IncrementalAnsiText();
        var stream = new StringBuilder();
        var current = "";
        state.Reset(current);

        // 评审 P2-7：pending 落在块中段（稳定前缀之后）时，待定尾部同样受 MaxPendingRawChars 约束。
        Feed(state, stream, "head", ref current);
        Feed(state, stream, "prefix\x1b[31" + new string('2', 5000), ref current);
        Assert.True(state.FullStripsForTest >= 1);
        Assert.Equal(AnsiText.Strip(stream.ToString()), current);

        // 后续以 'm' 闭合 CSI：之前回落时展示的待定尾部整体回收，仍与整段 Strip 等价。
        Feed(state, stream, "m-end", ref current);
        Assert.Equal(AnsiText.Strip(stream.ToString()), current);
        Assert.Equal("headprefix-end", current);
    }

    [Fact]
    public void IncrementalAnsi_ExternalTextReplacement_FallsBackToFullStrip()
    {
        var state = new IncrementalAnsiText();
        var stream = new StringBuilder();
        var current = "";
        state.Reset(current);
        Feed(state, stream, "abc\x1b[31m", ref current);

        var replaced = "replaced";
        var next = state.Update(stream, replaced);
        Assert.NotNull(next);
        Assert.Equal(AnsiText.Strip(stream.ToString()), next);
        Assert.True(state.FullStripsForTest >= 1);
    }

    [Fact]
    public void UserRow_ResumeAfterEndStreaming_MatchesFullStrip()
    {
        var row = new UserRow("前缀");
        row.AppendStreaming("abc\x1b[31m");
        row.FlushStreaming();
        row.EndStreaming();
        Assert.Equal(AnsiText.Strip("前缀abc\x1b[31m"), row.Text);

        row.AppendStreaming("\x1b[32mred");
        row.FlushStreaming();
        Assert.Equal("前缀abcred", row.Text);
    }

    [Fact]
    public void AssistantRow_AnsiBoundaryAndTruncation_MatchFullStrip()
    {
        var row = new AssistantRow("");
        row.AppendStreaming("a\x1b[31");
        row.FlushStreaming();
        row.AppendStreaming("mred");
        row.FlushStreaming();
        Assert.Equal(AnsiText.Strip("a\x1b[31mred"), row.Text);

        var capped = new AssistantRow("");
        var raw = "\x1b[32m" + new string('y', StreamCap.MaxChars + 50);
        capped.AppendStreaming(raw);
        capped.FlushStreaming();
        var truncated = raw[..StreamCap.MaxChars] + StreamCap.Marker;
        Assert.Equal(AnsiText.Strip(truncated), capped.Text);

        capped.AppendStreaming("ignored-after-cap");
        capped.FlushStreaming();
        Assert.Equal(AnsiText.Strip(truncated), capped.Text);
    }

    [Fact]
    public void ThoughtRow_AbsorbAndResume_MatchesFullStrip()
    {
        var first = new ThoughtRow("a");
        first.AppendStreaming("b");
        first.FlushStreaming();
        var second = new ThoughtRow("c");
        second.AppendStreaming("d");
        second.FlushStreaming();

        first.Absorb(second);
        Assert.Equal("abcd", first.Text);

        first.AppendStreaming("\x1b[33me");
        first.FlushStreaming();
        Assert.Equal("abcde", first.Text);
    }

    [Fact]
    public void AllThreeStreamingRows_MaintainCrossChunkAnsiState()
    {
        foreach (var row in new IStreamingRow[] { new UserRow(""), new AssistantRow(""), new ThoughtRow("") })
        {
            var raw = new StringBuilder();
            for (var i = 0; i < 200; i++)
            {
                var chunk = (i % 5) switch
                {
                    0 => $"t{i}\x1b[31",
                    1 => "mred\x1b[0m ",
                    2 => "\x1b]0;title",
                    3 => "\u0007x ",
                    _ => $"plain-{i} ",
                };
                raw.Append(chunk);
                row.AppendStreaming(chunk);
                row.FlushStreaming();
                var expected = AnsiText.Strip(raw.ToString());
                string actual = row switch
                {
                    UserRow u => u.Text,
                    AssistantRow a => a.Text,
                    ThoughtRow t => t.Text,
                    _ => throw new InvalidOperationException(),
                };
                Assert.Equal(expected, actual);
            }
            row.EndStreaming();
        }
    }

    [Fact]
    public void ThoughtPreview_FenceCache_StreamingUnclosedFenceMatchesFreshRecompute()
    {
        var prefix = "intro\n" + new string('p', 3000) + "\n\n";
        var row = new ThoughtRow(prefix + "```cs\n");
        row.SetFoldMode(FoldMode.Preview);

        for (var i = 0; i < 1200; i++)
        {
            row.AppendStreaming($"var v{i} = {i};\n");
            row.FlushStreaming();
            if (i % 100 == 0)
            {
                var fresh = new ThoughtRow(row.Text).PreviewMarkdown;
                Assert.Equal(fresh, row.PreviewMarkdown);
            }
        }

        var expected = new ThoughtRow(row.Text).PreviewMarkdown;
        Assert.Equal(expected, row.PreviewMarkdown);
        Assert.StartsWith("```cs", row.PreviewMarkdown, StringComparison.Ordinal);
        Assert.True(row.PreviewFenceScanCharsForTest < row.Text.Length * 3,
            $"fence scan should be incremental: scans={row.PreviewFenceScanCharsForTest} len={row.Text.Length}");

        // 关栏后再追加足够长正文，预览起点越过关栏行，不再回退到开栏。
        // 尾部行数控制在单行上限（96K）内，保证仍走完整正文的预览计算。
        row.AppendStreaming("```\n");
        row.FlushStreaming();
        for (var i = 0; i < 2000; i++)
        {
            row.AppendStreaming($"tail line {i}\n");
            row.FlushStreaming();
        }
        var afterClose = new ThoughtRow(row.Text).PreviewMarkdown;
        Assert.Equal(afterClose, row.PreviewMarkdown);
        Assert.DoesNotContain("```cs", row.PreviewMarkdown);
    }

    [Fact]
    public void ThoughtPreview_TildeFenceAndExternalTextReplacement_MatchFreshRecompute()
    {
        var prefix = "intro\n" + new string('q', 3000) + "\n\n";
        var row = new ThoughtRow(prefix + "~~~text\n");
        row.SetFoldMode(FoldMode.Preview);
        for (var i = 0; i < 1200; i++)
        {
            row.AppendStreaming($"tilde line {i}\n");
            row.FlushStreaming();
            if (i % 100 == 0)
                Assert.Equal(new ThoughtRow(row.Text).PreviewMarkdown, row.PreviewMarkdown);
        }
        Assert.StartsWith("~~~text", row.PreviewMarkdown, StringComparison.Ordinal);

        row.Text = "完全不同的一段正文，没有围栏。";
        Assert.Equal("完全不同的一段正文，没有围栏。", row.PreviewMarkdown);
    }
}
