using System.Linq;
using System.Text;
using Coax.Acp;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>折叠态思考正文只把尾部切片交给 MarkdownBlock（P2 前置，2026-12-14）。</summary>
public sealed class ThoughtPreviewTests
{
    [Fact]
    public void LongThought_PreviewIsTailSlice_AndKeepsLastKilobyte()
    {
        // 控制在 StreamCap.MaxChars（96K）以内：超过会被单行截断，预览源不再是完整正文。
        var row = new ThoughtRow(LongThought(40_000));
        var text = row.Text;

        Assert.True(text.Length > 16_384);
        Assert.True(row.PreviewMarkdown.Length < text.Length);
        Assert.EndsWith(text[^1_024..], row.PreviewMarkdown, StringComparison.Ordinal);
        Assert.Equal(row.PreviewMarkdown, row.DisplayMarkdown);
    }

    [Fact]
    public void LongThought_ExpandedUsesFullText()
    {
        var row = new ThoughtRow(LongThought(40_000));
        var text = row.Text;
        Assert.True(row.DisplayMarkdown.Length < text.Length);

        row.SetFoldMode(FoldMode.Expanded);

        Assert.Equal(text, row.DisplayMarkdown);
    }

    [Fact]
    public void ShortThought_IsNeverSliced()
    {
        var text = "**短**正文\n\n```cs\nvar x = 1;\n```\n";
        var row = new ThoughtRow(text);

        Assert.Equal(text, row.PreviewMarkdown);
        Assert.Equal(text, row.DisplayMarkdown);
    }

    [Fact]
    public void FencedTail_PreviewBacksUpToOpeningFence()
    {
        var prefix = LongThought(20_000);
        var code = string.Join('\n', Enumerable.Range(0, 1_200).Select(i => $"var value{i} = {i};"));
        foreach (var marker in new[] { "```cs", "~~~cs" })
        {
            var text = prefix + "\n\n" + marker + "\n" + code + "\n" + marker[..3] + "\n";
            var row = new ThoughtRow(text);

            Assert.True(row.PreviewMarkdown.Length < text.Length);
            Assert.StartsWith(marker, row.PreviewMarkdown, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void LooseListTail_PreviewStartsAtAnItemAndShrinks()
    {
        var prefix = LongThought(20_000);
        var items = string.Join("\n\n", Enumerable.Range(0, 60).Select(i =>
            "- item " + i + "：" + new string((char)('a' + i % 26), 300)));
        var row = new ThoughtRow(prefix + "\n\n" + items);

        Assert.True(row.PreviewMarkdown.Length < row.Text.Length);
        Assert.StartsWith("- item ", row.PreviewMarkdown, StringComparison.Ordinal);
        Assert.True(row.PreviewMarkdown.Length <= row.Text.Length * 0.85);
    }

    [Fact]
    public void FenceOpeningBeyondLookback_FallsBackToFullText()
    {
        var prefix = "开头段落\n\n";
        var code = string.Join('\n', Enumerable.Range(0, 2_000).Select(i => $"var value{i} = {i};"));
        var row = new ThoughtRow(prefix + "\n\n```text\n" + code + "\n```\n");

        Assert.Equal(row.Text, row.PreviewMarkdown);
    }

    [Fact]
    public void TableHeaderBeyondLookback_FallsBackToFullText()
    {
        var prefix = LongThought(5_000);
        var rows = string.Join('\n', Enumerable.Range(0, 1_200).Select(i => $"| row-{i} | {new string('t', 24)} |"));
        var row = new ThoughtRow(prefix + "\n\n| name | value |\n| --- | --- |\n" + rows);

        Assert.Equal(row.Text, row.PreviewMarkdown);
    }

    [Fact]
    public void TableTail_PreviewStartsAtHeader()
    {
        var prefix = LongThought(20_000);
        var rows = string.Join('\n', Enumerable.Range(0, 500).Select(i => $"| row-{i} | {new string('t', 24)} |"));
        var table = "| name | value |\n| --- | --- |\n" + rows;
        var row = new ThoughtRow(prefix + "\n\n" + table);

        Assert.True(row.PreviewMarkdown.Length < row.Text.Length);
        Assert.StartsWith("| name |", row.PreviewMarkdown, StringComparison.Ordinal);
    }

    [Fact]
    public void TextUpdate_InvalidatesPreviewCache()
    {
        var row = new ThoughtRow(LongThought(40_000, 'a'));
        var preview = row.PreviewMarkdown;
        Assert.EndsWith(row.Text[^1_024..], preview, StringComparison.Ordinal);

        row.Text = LongThought(40_000, 'b');

        var updated = row.PreviewMarkdown;
        Assert.NotEqual(preview, updated);
        Assert.EndsWith(row.Text[^1_024..], updated, StringComparison.Ordinal);
    }

    private static string LongThought(int chars, char fill = 'a')
    {
        var sb = new StringBuilder(chars + 64);
        var paragraph = 0;
        while (sb.Length < chars)
        {
            sb.Append("## 段落 ").Append(paragraph++).Append("\n\n");
            sb.Append(fill, 480).Append("\n\n");
        }
        return sb.ToString();
    }
}
