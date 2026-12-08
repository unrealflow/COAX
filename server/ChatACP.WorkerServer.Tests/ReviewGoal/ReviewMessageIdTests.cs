using Coax.Desktop.Services;
using Xunit;

namespace ChatACP.WorkerServer.Tests.ReviewGoal;

/// <summary>
/// 用户行消息 id 与发送链的捕获判定。前者修「跨会话 u1 撞车导致目标亮错气泡」，
/// 后者是 <c>SessionController</c> 判定「这一回合是否让复核回路捕获」的纯逻辑。
/// </summary>
public sealed class ReviewMessageIdTests
{
    [Fact]
    public void SameTurnInDifferentSessionsGetsDistinctIds()
    {
        Assert.NotEqual(ReviewMessageIds.ForUser("session-1", 1), ReviewMessageIds.ForUser("session-2", 1));
        Assert.Equal("u:session-1:1", ReviewMessageIds.ForUser("session-1", 1));
        Assert.Equal("h:session-1:3", ReviewMessageIds.ForHost("session-1", 3));
    }

    [Fact]
    public void SessionKeyRoundTripsThroughTheMessageId()
    {
        Assert.Equal("session-9", ReviewMessageIds.SessionOf(ReviewMessageIds.ForUser("session-9", 4)));
        Assert.Equal("session-9", ReviewMessageIds.SessionOf(ReviewMessageIds.ForHost("session-9", 7)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("u1")]
    [InlineData("u::1")]
    [InlineData("x:session-1:1")]
    [InlineData("u:session-1:")]
    [InlineData("u:session-1:1:2")]
    public void MalformedIdsHaveNoSessionKey(string? messageId)
    {
        Assert.Null(ReviewMessageIds.SessionOf(messageId));
    }

    [Theory]
    [InlineData(false, true, false, true)]  // 真实用户回合
    [InlineData(false, false, true, true)]  // 复核回路自己注入的返工回合
    [InlineData(false, false, false, false)] // 普通宿主注入
    [InlineData(false, true, true, true)]
    [InlineData(true, false, false, false)] // auto-continue：沿用链首标记，不在本回合开启
    public void CapturesReviewDecidesByTurnOrigin(
        bool autoContinue, bool revisionEligible, bool reviewChain, bool expected)
    {
        Assert.Equal(expected, ReviewChainPolicy.CapturesReview(autoContinue, revisionEligible, reviewChain));
    }
}
