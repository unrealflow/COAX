using System;
using System.Linq;
using Coax.Acp;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// M2 / M3 的区间语义：助手分段与工具段 / 预览必须与旧整串实现等价，
/// 文本只在读取时切片（行为层；字节层由 <see cref="RowMemoryTests"/> 覆盖）。
/// </summary>
public sealed class RowRangeSemanticsTests
{
    [Fact]
    public void AssistantRow_DualSegment_MatchesScannerStrings()
    {
        var text = new string('a', 999) + "\n\n" + new string('b', 999);
        var row = new AssistantRow(text);
        var scanner = new StreamingMarkdown.Scanner();
        var (body, tail) = scanner.Scan(text);
        Assert.Equal(body, row.BodyText);
        Assert.Equal(tail, row.TailText);
        Assert.Equal(tail, row.TailMarkdown);
        Assert.Equal(0, row.TailPlainRest.Length);
        Assert.True(row.HasTail);
        Assert.True(row.HasMarkdownTail);
        Assert.False(row.HasPlainTail);
    }

    [Fact]
    public void AssistantRow_Finalize_ClearsTailTextAndKeepsRenderSegments()
    {
        var text = new string('a', 120) + "\n\n" + new string('b', 400);
        var row = new AssistantRow(text);
        var body = row.BodyText;
        var tailMarkdown = row.TailMarkdown;
        row.FinalizeStreaming();
        Assert.Equal(body, row.BodyText);
        Assert.Equal(tailMarkdown, row.TailMarkdown);
        Assert.Equal("", row.TailText);
        Assert.False(row.HasTail);
        Assert.True(row.HasMarkdownTail);
    }

    [Fact]
    public void AssistantRow_StreamedChunks_MatchSingleShot()
    {
        var text = new string('x', 700) + "\n\n" + new string('y', 900);
        var single = new AssistantRow(text);
        single.FinalizeStreaming();
        var streamed = new AssistantRow("");
        for (var i = 0; i < text.Length; i += 97)
        {
            streamed.AppendStreaming(text.Substring(i, Math.Min(97, text.Length - i)));
            streamed.FlushStreaming();
        }

        streamed.EndStreaming();
        streamed.FinalizeStreaming();
        Assert.Equal(single.Text, streamed.Text);
        Assert.Equal(single.BodyText, streamed.BodyText);
        Assert.Equal(single.TailMarkdown, streamed.TailMarkdown);
        Assert.Equal(single.TailPlainRest, streamed.TailPlainRest);
        Assert.Equal(single.HasTail, streamed.HasTail);
    }

    [Fact]
    public void AssistantRow_LongTail_FreezesMarkdownHead()
    {
        // 尾部超过 4096：Markdown 头段在最后一个换行处冻结，余量进纯文本续段。
        var tail = string.Join("\n", Enumerable.Range(0, 1_200).Select(i => "line-" + i));
        var row = new AssistantRow("body\n\n" + tail);
        Assert.InRange(row.TailMarkdown.Length, 1, AssistantRow.TailMarkdownCap);
        Assert.True(row.TailPlainRest.Length > 0);
        Assert.Equal(row.TailText, row.TailMarkdown + row.TailPlainRest);
        var frozen = row.TailMarkdown;
        row.AppendStreaming("\nmore");
        row.FlushStreaming();
        Assert.Equal(frozen, row.TailMarkdown);
        Assert.EndsWith("\nmore", row.TailPlainRest);
    }

    [Fact]
    public void AssistantRow_SameLengthTailRewrite_NotifiesTail()
    {
        var row = new AssistantRow("body\n\nabcd");
        var notified = 0;
        row.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AssistantRow.TailText)) notified++;
        };
        // 同长改写（ANSI 序列跨片补齐 / 截断标记替换）：只比长度会把这一片丢掉。
        row.Text = "body\n\nwxyz";
        Assert.Equal("wxyz", row.TailText);
        Assert.True(notified > 0, "同长改写也要发 TailText 通知");
    }

    [Fact]
    public void AssistantRow_FinalizedTextReplaced_RescansRanges()
    {
        var row = new AssistantRow("head\n\nold tail");
        row.FinalizeStreaming();
        Assert.Equal("", row.TailText);
        // 收尾后 worker 行仍可能被改写：区间必须跟着新串重算。
        row.Text = "head\n\nnew tail";
        Assert.Equal("head\n", row.BodyText);
        Assert.Equal("new tail", row.TailText);
        Assert.Equal("new tail", row.TailMarkdown);
        Assert.True(row.HasTail);
    }

    [Fact]
    public void ToolRow_LargeJson_IsJsonStableAcrossUpdatesAndSpill()
    {
        // 内联段按 64K 截断：尾部字符落在 token 中间，不能据此判「已退出 JSON」。
        var json = "{\"items\":[" + string.Join(",",
            Enumerable.Range(0, 10_000).Select(i => "{\"i\":" + i + "}")) + "]}";
        Assert.True(json.Length > SessionRuntime.MaxToolBodyChars);
        var row = new ToolRow("call", "read", "read", "src/data.json");
        try
        {
            for (var round = 0; round < 3; round++)
            {
                var text = round == 0 ? json : json + new string(' ', round);
                row.SetFullOutput(text);
                row.BindOutputBody(text);
                Assert.True(row.OutputSection!.IsJson);
            }

            row.SpillOutputToDisk();
            Assert.True(row.OutputSpilled);
            Assert.True(row.OutputSection!.IsJson);
            Assert.Equal(
                json[..SessionRuntime.MaxToolBodyChars] + ToolRow.InlineTruncationNote,
                row.OutputSection.Body[..(SessionRuntime.MaxToolBodyChars + ToolRow.InlineTruncationNote.Length)]);
        }
        finally
        {
            row.Dispose();
        }
    }

    [Fact]
    public void ToolSection_TruncatedRegion_UsesParseBudgetForJsonExit()
    {
        var section = new ToolSection("输出", "output", "");
        section.SetBodySlice("[1,2,3]", 0, 7);
        Assert.True(section.IsJson);

        // 截断区间取 200K（远大于 64K 门槛）：开头是 '{' 但截断处落在 token 中间、没有可配平前缀。
        // 门槛按「是否截断」判定时仍会在 256K 预算内确认；按长度判定会跳过复查、停在 JSON 卡。
        var source = "{\"a\":" + new string('1', 300_000);
        section.SetBodySlice(source, 0, 200_000);
        Assert.True(200_000 > 64 * 1024);
        Assert.False(section.IsJson);
    }

    [Fact]
    public async Task ToolRow_SpillToDisk_RebindsSectionToInlinePrefix()
    {
        var line = new string('q', 99);
        var full = string.Join("\n", Enumerable.Repeat(line, 1_000)); // 约 100 KB，高于内联上限、低于 128K 默认落盘阈值
        Assert.True(full.Length > SessionRuntime.MaxToolBodyChars);
        var row = new ToolRow("call", "read", "read", "src/app.cs");
        row.SetFullOutput(full);
        row.BindOutputBody(full);
        var section = Assert.IsType<ToolSection>(row.OutputSection);
        Assert.False(row.OutputSpilled);
        try
        {
            row.SpillOutputToDisk();
            Assert.True(row.OutputSpilled);
            Assert.Equal(0, row.OutputMemoryChars);
            // 落盘只释放 store 自己那份引用：段必须改挂独立前缀，不能继续钉住全文。
            Assert.Equal(
                SessionRuntime.MaxToolBodyChars + ToolRow.InlineTruncationNote.Length,
                section.BodyLength);
            Assert.False(ReferenceEquals(full, section.Body));
            Assert.Equal(
                full[..SessionRuntime.MaxToolBodyChars] + ToolRow.InlineTruncationNote,
                section.Body);
            Assert.Equal(full.Length, (await row.ReadFullOutputAsync()).Length);
        }
        finally
        {
            row.Dispose();
        }
    }

    [Fact]
    public void ToolSection_BodySlice_ClampsToSourceRemainder()
    {
        var source = new string('a', 100);
        var section = new ToolSection("输出", "output", "");
        section.SetBodySlice(source, 40, 100, "!");
        Assert.Equal(61, section.BodyLength);
        Assert.Equal(new string('a', 60) + "!", section.Body);
    }

    [Fact]
    public async Task ToolRow_InlineBody_IsPrefixWithNote()
    {
        var line = new string('q', 99);
        var full = string.Join("\n", Enumerable.Repeat(line, 1001)); // 约 100 KB
        Assert.True(full.Length > SessionRuntime.MaxToolBodyChars);
        var row = new ToolRow("call", "read", "read", "src/app.cs");
        row.SetFullOutput(full);
        row.BindOutputBody(full);

        var section = Assert.IsType<ToolSection>(row.OutputSection);
        Assert.Equal(SessionRuntime.MaxToolBodyChars + ToolRow.InlineTruncationNote.Length, section.BodyLength);
        Assert.StartsWith(full[..SessionRuntime.MaxToolBodyChars], section.Body);
        Assert.EndsWith(ToolRow.InlineTruncationNote, section.Body);
        Assert.True(row.HasMoreOutput);
        Assert.Equal(full.Length, (await row.ReadFullOutputAsync()).Length);
    }

    [Fact]
    public void ToolRow_PreviewSource_IsHeadTailSlice()
    {
        var line = new string('q', 99);
        var full = string.Join("\n", Enumerable.Repeat(line, 1001));
        var row = new ToolRow("call", "read", "read", "src/app.cs");
        row.SetFullOutput(full);
        row.BindOutputBody(full);

        var expected = ToolOutputStore.BuildPreviewSource(full);
        Assert.Equal(expected, row.PreviewSource);
        Assert.Equal(FoldPreviewContract.For(row.KindKey, expected), row.PreviewText);
        Assert.Contains(ToolOutputStore.PreviewMarker, row.PreviewSource);
        Assert.True(row.PreviewSource.Length < full.Length);
    }

    [Fact]
    public void ToolRow_ShortOutput_HasNoTruncationNote()
    {
        var full = string.Join("\n", Enumerable.Range(0, 500).Select(i => "line-" + i));
        Assert.True(full.Length < SessionRuntime.MaxToolBodyChars);
        var row = new ToolRow("call", "read", "read", "src/app.cs");
        row.SetFullOutput(full);
        row.BindOutputBody(full);
        var section = Assert.IsType<ToolSection>(row.OutputSection);
        Assert.Equal(full.Length, section.BodyLength);
        Assert.Equal(full, section.Body);
        Assert.False(row.HasMoreOutput);
        Assert.Equal(full, row.PreviewSource);
    }
}
