using System;
using System.Linq;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// <see cref="MarkdownAppendPolicy"/>：流式追加时只有引用相同的块能复用 InlineModel。
/// 解析器对已封口的前缀块保留实例身份，尾部未封口段落换新实例。
/// </summary>
public sealed class MarkdownAppendPolicyTests
{
    [Fact]
    public void StablePrefix_KeepsSealedBlocksAndDropsReplacedTail()
    {
        var lines = new[]
        {
            "第一段正文。",
            "",
            "第二段正文。",
            "",
            "未完的尾部段落",
        };
        var parser = new MarkdownParser();
        parser.ParseLines(lines, 0, 3);
        parser.Finish(lines);
        var first = parser.Blocks.ToArray();
        Assert.NotEmpty(first);

        // 追加一段正文：已封口的前缀块实例保持不变，尾部未封口段落被重解析。
        var grown = lines.Concat(new[] { " half", "", "第三段正文。", "" }).ToArray();
        parser.ParseLines(grown, 3, grown.Length);
        parser.Finish(grown);
        var second = parser.Blocks.ToArray();

        var stable = MarkdownAppendPolicy.StablePrefixCount(first, second);
        Assert.True(stable > 0, "sealed prefix blocks should keep their identity");
        Assert.True(stable < second.Length, "the tail block should be a new instance");
        Assert.Same(first[0], second[0]);
    }

    [Fact]
    public void StablePrefix_IsZeroWhenPreviousParseIsMissing()
    {
        var parser = new MarkdownParser();
        var lines = new[] { "正文。", "" };
        parser.ParseLines(lines, 0, lines.Length);
        parser.Finish(lines);

        Assert.Equal(0, MarkdownAppendPolicy.StablePrefixCount(null, parser.Blocks));
        Assert.Equal(0, MarkdownAppendPolicy.StablePrefixCount(Array.Empty<MdBlock>(), parser.Blocks));
        Assert.Equal(0, MarkdownAppendPolicy.StablePrefixCount(parser.Blocks, Array.Empty<MdBlock>()));
    }

    [Fact]
    public void StablePrefix_StopsAtFirstDifferentBlock()
    {
        var parser = new MarkdownParser();
        var lines = new[] { "# 标题", "", "- 列表项", "", "正文。", "" };
        parser.ParseLines(lines, 0, lines.Length);
        parser.Finish(lines);
        var blocks = parser.Blocks.ToArray();
        Assert.True(blocks.Length >= 3, $"expected at least 3 blocks, got {blocks.Length}");

        var changed = blocks.ToArray();
        changed[1] = blocks[2];
        Assert.Equal(1, MarkdownAppendPolicy.StablePrefixCount(blocks, changed));
    }
}
