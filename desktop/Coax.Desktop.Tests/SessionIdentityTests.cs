using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// 会话身份的状态迁移：载入在飞与旧会话 id 共存，成功 / 失败 / 取消各自只改自己该改的字段。
/// </summary>
public sealed class SessionIdentityTests
{
    [Fact]
    public void BeginLoad_Keeps_Old_Id_Until_Commit()
    {
        var runtime = NewRuntime();
        runtime.SetSessionId("old");
        runtime.BeginLoad("target");

        Assert.Equal("old", runtime.SessionId);
        Assert.Equal("target", runtime.LoadingSessionId);
        Assert.True(runtime.IsLoading);

        runtime.CommitLoaded("live");

        Assert.Equal("live", runtime.SessionId);
        Assert.Equal("", runtime.LoadingSessionId);
        Assert.False(runtime.IsLoading);
    }

    [Fact]
    public void FailLoad_Keeps_Old_Id()
    {
        var runtime = NewRuntime();
        runtime.SetSessionId("old");
        runtime.BeginLoad("target");

        runtime.FailLoad();

        Assert.Equal("old", runtime.SessionId);
        Assert.Equal("", runtime.LoadingSessionId);
    }

    [Fact]
    public void CommitLoaded_With_Empty_Live_Id_Only_Clears_Loading()
    {
        var runtime = NewRuntime();
        runtime.SetSessionId("old");
        runtime.BeginLoad("target");

        runtime.CommitLoaded("");

        Assert.Equal("old", runtime.SessionId);
        Assert.Equal("", runtime.LoadingSessionId);
    }

    [Fact]
    public void BeginLoad_Rejects_Empty_Target()
    {
        var runtime = NewRuntime();
        Assert.Throws<ArgumentException>(() => runtime.BeginLoad(""));
    }

    [Fact]
    public void CopyIdentityTo_Copies_Current_And_Loading()
    {
        var runtime = NewRuntime();
        runtime.SetSessionId("old");
        runtime.BeginLoad("target");
        var scratch = NewRuntime();

        runtime.CopyIdentityTo(scratch);

        Assert.Equal("old", scratch.SessionId);
        Assert.Equal("target", scratch.LoadingSessionId);
    }

    private static SessionRuntime NewRuntime() =>
        new(new SynchronousUiDispatcher()) { LocalId = "identity-test" };
}

