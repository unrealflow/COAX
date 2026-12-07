using Coax.Acp;
using Xunit;

namespace ChatACP.WorkerServer.Tests.Scroll;

/// <summary>真实末尾只看末行底边：高末行、短会话与布局未定三种边界。</summary>
public sealed class TranscriptEndContractTests
{
    [Theory]
    [InlineData(625, 625, true)]    // 普通末行贴底
    [InlineData(600, 625, true)]    // 短会话：内容不足一屏，末行落在视口内
    [InlineData(614, 625, true)]    // 高末行滚到末尾（容器底边距视口底 12px 容器下边距）
    [InlineData(627, 625, false)]   // 末行底边越过视口 +1px 容差
    [InlineData(1100, 625, false)]  // 高末行只滚到中段
    [InlineData(0, 625, false)]     // 布局未定的零高容器
    public void EndIsTheBottomEdgeInsideTheViewport(double bottom, double viewport, bool expected) =>
        Assert.Equal(expected, TranscriptEndContract.IsAtEnd(bottom, viewport));

    [Fact]
    public void TallLastRowAtItsEndCountsAsEnd()
    {
        // 2000px 高的末行，视口 625：滚到底时容器底边在 613，仍算到底。
        Assert.True(TranscriptEndContract.IsAtEnd(613, 625));
        // 停在末行中段时底边在视口下方，不能恢复跟随。
        Assert.False(TranscriptEndContract.IsAtEnd(1100, 625));
    }
}
