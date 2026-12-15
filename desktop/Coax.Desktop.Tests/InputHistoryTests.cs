using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// InputHistory：↑/↓ 召回已发送文本的语义（ChatACP Composer.tsx 对齐）。
/// 服务自带 <c>SelfCheck</c>；这里把它接进测试套件，并补几条显式断言。
/// </summary>
public sealed class InputHistoryTests
{
    [Fact]
    public void SelfCheck_ReportsNoFailures()
    {
        Assert.Empty(InputHistory.SelfCheck());
    }

    [Fact]
    public void Remember_TrimsSkipsBlankAndDeduplicatesOnlyAdjacent()
    {
        var history = new InputHistory();
        Assert.True(history.Remember("  a  "));
        Assert.False(history.Remember("   "));
        Assert.False(history.Remember("a"));
        Assert.True(history.Remember("b"));
        Assert.True(history.Remember("a"));
        Assert.Equal(["a", "b", "a"], history.Entries);
    }

    [Fact]
    public void UpDown_RestoresSavedDraftExactly()
    {
        var history = new InputHistory();
        history.Remember("one");
        history.Remember("two");

        const string draft = "  未发送的草稿  ";
        Assert.True(history.TryMoveUp(draft, out var up1));
        Assert.Equal("two", up1);
        Assert.True(history.TryMoveUp("two", out var up2));
        Assert.Equal("one", up2);
        // 停在最早一条：仍然消费按键，但文本不变。
        Assert.True(history.TryMoveUp("one", out var stuck));
        Assert.Null(stuck);

        Assert.True(history.TryMoveDown(out var down1));
        Assert.Equal("two", down1);
        Assert.True(history.TryMoveDown(out var restored));
        Assert.Equal(draft, restored);
        Assert.False(history.IsBrowsing);
    }

    [Fact]
    public void Up_RequiresCaretAtAbsoluteStart()
    {
        var history = new InputHistory();
        history.Remember("hello");
        Assert.False(history.TryMoveUp("正文", 3, 3, out _));
        Assert.True(history.TryMoveUp("正文", 0, 0, out var value));
        Assert.Equal("hello", value);
    }

    [Fact]
    public void Capacity_TrimsOldest()
    {
        var history = new InputHistory(2);
        history.Remember("a");
        history.Remember("b");
        history.Remember("c");
        Assert.Equal(["b", "c"], history.Entries);
    }
}
