using System;
using System.IO;
using Coax.Desktop.ViewModels;
using Coax.Desktop.Views;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>U-17：粘性提示头 StickyText 只扫描前两行、与旧实现等价且不做全文分配。</summary>
public sealed class StickyTextTests
{
    private static string Baseline(string text)
    {
        var lines = text.Replace("\r", "").Split('\n');
        var head = string.Join(" ", System.Linq.Enumerable.Take(
            System.Linq.Enumerable.Where(
                System.Linq.Enumerable.Select(System.Linq.Enumerable.Take(lines, 2), x => x.Trim()),
                x => x.Length > 0), 2));
        return head.Length > 160 ? head[..160] + "…" : head;
    }

    [Fact]
    public void StickyText_MatchesOldImplementation_AcrossEdgeCases()
    {
        var cases = new[]
        {
            "",
            "single line",
            "a\nb",
            "a\nb\nc",
            "  a  \n  b  \n  c  ",
            "\nsecond",
            "first\n\nthird",
            "a\r\nb",
            "a\rb\nc",
            "a\rb\rc",
            "trailing\n",
            "\n\n\n",
            "\r\r\r",
            "   \n   \nthird",
            new string('x', 160),
            new string('x', 161),
            new string('x', 500) + "\nsecond",
            new string('a', 150) + "\n" + new string('b', 50),
            new string('a', 160) + "\n" + "b",
            "short\n" + new string('b', 300),
            "line1\nlong line 2 " + new string('z', 200) + "\nline3",
            "中文第一行\n中文第二行\n第三行",
        };

        foreach (var text in cases)
        {
            var row = new UserRow(text);
            var expected = Baseline(text);
            var actual = MainWindow.StickyTextForTest(row);
            Assert.Equal(expected, actual);
            Assert.True(actual.Length <= 161, $"text case length={text.Length} => {actual.Length}");
        }
    }

    [Fact]
    public void StickyText_LongInput_DoesNotAllocateFullLineArray()
    {
        var sb = new System.Text.StringBuilder(120_000);
        for (var i = 0; i < 4000; i++) sb.Append("line ").Append(i).Append('\n');
        var text = sb.ToString();
        var row = new UserRow(text);
        var expected = Baseline(text);

        // 预热后连续调用，单次分配应远低于全文 Replace + Split 的行数组规模（> 100 KB）。
        Assert.Equal(expected, MainWindow.StickyTextForTest(row));
        for (var i = 0; i < 5; i++) MainWindow.StickyTextForTest(row);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 10; i++)
        {
            var actual = MainWindow.StickyTextForTest(row);
            Assert.Equal(expected, actual);
        }
        var perCall = (GC.GetAllocatedBytesForCurrentThread() - before) / 10;
        Assert.True(perCall < 8192, $"StickyText allocated {perCall} B/call on 120 KB input");
    }
}
