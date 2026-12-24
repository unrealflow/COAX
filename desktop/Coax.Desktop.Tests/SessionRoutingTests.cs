using Coax.Acp;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// 会话路由规则表：网络层（<c>allowWhenUnbound=false</c>）与视图模型（<c>true</c>）共用同一份判定。
/// </summary>
public sealed class SessionRoutingTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Empty_Id_Always_Passes(bool allowWhenUnbound) =>
        Assert.True(SessionRouting.Accepts(null, Bound("cur"), allowWhenUnbound));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Bound_Session_Accepts_Current_And_Live_Id(bool allowWhenUnbound)
    {
        var state = new SessionRouteState("cur", null, "live");
        Assert.True(SessionRouting.Accepts("cur", state, allowWhenUnbound));
        Assert.True(SessionRouting.Accepts("live", state, allowWhenUnbound));
        Assert.False(SessionRouting.Accepts("stranger", state, allowWhenUnbound));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Loading_In_Flight_Only_Accepts_Target_Live_And_Known(bool allowWhenUnbound)
    {
        var state = new SessionRouteState("old", "target", "live", ["known-1"]);
        Assert.True(SessionRouting.Accepts("target", state, allowWhenUnbound));
        Assert.True(SessionRouting.Accepts("live", state, allowWhenUnbound));
        Assert.True(SessionRouting.Accepts("known-1", state, allowWhenUnbound));
        // 旧会话的迟到更新不能混进正在重建的会话流。
        Assert.False(SessionRouting.Accepts("old", state, allowWhenUnbound));
        Assert.False(SessionRouting.Accepts("stranger", state, allowWhenUnbound));
    }

    [Fact]
    public void Unbound_Runtime_Only_Passes_For_Injection_Path()
    {
        var unbound = default(SessionRouteState);
        Assert.True(SessionRouting.Accepts("anything", unbound, allowWhenUnbound: true));
        Assert.False(SessionRouting.Accepts("anything", unbound, allowWhenUnbound: false));
    }

    [Fact]
    public void Loading_Target_Without_Current_Id_Passes()
    {
        var state = new SessionRouteState("", "target", null);
        Assert.True(SessionRouting.Accepts("target", state, allowWhenUnbound: false));
        Assert.False(SessionRouting.Accepts("other", state, allowWhenUnbound: false));
        Assert.False(SessionRouting.Accepts("other", state, allowWhenUnbound: true));
    }

    [Fact]
    public void MultiSession_Known_Set_Passes_Outside_Loading()
    {
        var state = new SessionRouteState("cur", null, null, ["cur", "bg-1"]);
        Assert.True(SessionRouting.Accepts("bg-1", state, allowWhenUnbound: false));
        Assert.False(SessionRouting.Accepts("unknown", state, allowWhenUnbound: false));
    }

    private static SessionRouteState Bound(string current) => new(current, null, null);
}
