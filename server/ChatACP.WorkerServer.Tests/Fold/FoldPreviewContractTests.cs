using Coax.Acp;
using Xunit;

namespace ChatACP.WorkerServer.Tests.Fold;

/// <summary>折叠预览的行预算：视觉行计数、首尾行取真实末尾、长提示省略号留在最后一行。</summary>
public sealed class FoldPreviewContractTests
{
    [Fact]
    public void ExactFitWithTrailingNewlineHasNoEllipsis()
    {
        // 8 行正好填满 read 的 5+3；末尾换行不能多算出一行并伪造省略号。
        var text = "1\n2\n3\n4\n5\n6\n7\n8\n";
        var preview = FoldPreviewContract.For("read", text);
        Assert.DoesNotContain("…", preview);
        Assert.Equal(8, preview.Split('\n').Length);
    }

    [Fact]
    public void OneLineOverBudgetAddsEllipsis()
    {
        var text = "1\n2\n3\n4\n5\n6\n7\n8\n9";
        var preview = FoldPreviewContract.For("read", text);
        Assert.Equal(9, preview.Split('\n').Length);
        Assert.Equal("…", preview.Split('\n')[5]);
    }

    [Fact]
    public void ReadKeepsFiveHeadAndThreeTailVisualLines()
    {
        var text = string.Join('\n', Enumerable.Range(1, 12));
        var lines = FoldPreviewContract.For("read", text).Split('\n');
        Assert.Equal("1", lines[0]);
        Assert.Equal("5", lines[4]);
        Assert.Equal("…", lines[5]);
        Assert.Equal("10", lines[6]);
        Assert.Equal("12", lines[8]);
    }

    [Fact]
    public void ExecuteCountsHiddenVisualLines()
    {
        var text = string.Join('\n', Enumerable.Range(1, 9));
        var lines = FoldPreviewContract.For("execute", text).Split('\n');
        Assert.Equal("1", lines[0]);
        Assert.Equal("2", lines[1]);
        Assert.Equal("… +4 lines", lines[2]);
        Assert.Equal("7", lines[3]);
        Assert.Equal("9", lines[5]);
    }

    [Fact]
    public void LargeOutputTakesTheRealTail()
    {
        // 超过 256 KiB 的正文：预览尾行必须来自真实末尾，而不是内联段的前缀。
        var body = string.Join('\n', Enumerable.Range(0, 40_000).Select(i => $"line-{i}"));
        var preview = FoldPreviewContract.For("execute", body);
        Assert.EndsWith("line-39999", preview);
        Assert.StartsWith("line-0", preview);
        // 超过精确计数上限后行数不可知，省略行必须是裸 `…`。
        Assert.Contains("\n…\n", preview);
        Assert.DoesNotContain(" lines", preview);
    }

    [Fact]
    public void PreviewMarkerProducesBareEllipsisForEveryKind()
    {
        // 预览源已被夹到首尾片段（含 PreviewMarker）时，中间行数不可知：
        // read / execute / 默认工具都必须写裸 `…`，不能展示伪精确的 `+N lines`。
        var lines = Enumerable.Range(1, 14).Select(i => $"line-{i}").ToArray();
        var text = string.Join('\n', lines);
        text = text.Replace("line-7\nline-8", "line-7" + ToolOutputStore.PreviewMarker + "line-8");
        Assert.Contains(ToolOutputStore.PreviewMarker, text);

        foreach (var kind in new[] { "read", "execute", "list", "other" })
        {
            var preview = FoldPreviewContract.For(kind, text);
            Assert.Contains("\n…", preview);
            Assert.DoesNotContain(" lines", preview);
        }

        // read：首 5 + 裸省略号 + 尾 3；省略行就是第 6 行。
        var read = FoldPreviewContract.For("read", text).Split('\n');
        Assert.Equal("line-5", read[4]);
        Assert.Equal("…", read[5]);
        Assert.Equal("line-12", read[6]);
        Assert.Equal("line-14", read[8]);

        // 默认工具：首 3 + 裸省略号（无尾行）。
        var other = FoldPreviewContract.For("other", text).Split('\n');
        Assert.Equal(4, other.Length);
        Assert.Equal("line-3", other[2]);
        Assert.Equal("…", other[3]);
    }

    [Fact]
    public void SoftWrapCountsTowardTheVisualBudget()
    {
        // 一条 200 字符的物理行按列宽折成多个视觉行：默认桶（前 3）必须截断。
        var text = new string('a', 200);
        var preview = FoldPreviewContract.For("other", text);
        var lines = preview.Split('\n');
        var wrapped = (200 + FoldPreviewContract.PreviewColumns - 1) / FoldPreviewContract.PreviewColumns;
        Assert.Equal(4, lines.Length);
        Assert.Equal($"… +{wrapped - 3} lines", lines[3]);
        Assert.Equal(FoldPreviewContract.PreviewColumns, lines[0].Length);
    }

    [Fact]
    public void CjkCharactersCountAsTwoColumns()
    {
        // 31 个汉字 = 62 列：60 列预算下折成 2 个视觉行，而不是按 31 个 UTF-16 字符算成 1 行。
        var text = new string('汉', 31);
        Assert.Equal(2, FoldPreviewContract.WrapLines(text, 60).Count);
        Assert.Equal(62, FoldPreviewContract.DisplayWidth(text));
    }

    [Fact]
    public void WrapLinesDropsTrailingEmptySegment()
    {
        Assert.Equal(2, FoldPreviewContract.WrapLines("a\nb\n").Count);
        Assert.Equal(3, FoldPreviewContract.WrapLines("a\n\nb").Count);
        Assert.Empty(FoldPreviewContract.WrapLines(""));
    }

    [Fact]
    public void LongPromptEllipsisStaysOnTheLastVisibleLine()
    {
        var text = string.Join(' ', Enumerable.Repeat("word", 120));
        var preview = FoldPreviewContract.HeadVisual(text, lines: 3);
        var lines = preview.Split('\n');
        Assert.Equal(3, lines.Length);
        Assert.EndsWith(" …", lines[2]);
        Assert.DoesNotContain("…", lines[0]);
    }

    [Fact]
    public void ShortPromptIsNotFolded()
    {
        var preview = FoldPreviewContract.HeadVisual("short prompt", lines: 3);
        Assert.Equal("short prompt", preview);
        Assert.Equal(1, FoldPreviewContract.VisualLineCount("short prompt"));
    }
}
