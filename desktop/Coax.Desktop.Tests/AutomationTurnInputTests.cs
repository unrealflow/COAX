using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// turn 作业「直接运行」的会话输入选择（2026-12-18）：当前会话优先，跳过运行中 / 空回答，
/// 多个会话时取最后一条已完成回答。
/// </summary>
public sealed class AutomationTurnInputTests
{
    [Fact]
    public void PrefersActiveSession()
    {
        var active = Session("active", "当前会话的回答");
        var other = Session("other", "另一个会话的回答");
        var result = MainWindowViewModel.FindCompletedTurn([other, active], active);
        Assert.NotNull(result);
        Assert.Equal("当前会话的回答", result!.Text);
        Assert.Equal(active.TurnSeq, result.TurnId);
        Assert.Equal("active", result.SessionId);
    }

    [Fact]
    public void SkipsBusyAndEmptySessions()
    {
        var busy = Session("busy", "正在跑的回答");
        busy.Busy = true;
        var empty = new SessionRuntime { LocalId = "empty" };
        empty.Rows.Add(new AssistantRow("   "));
        var ready = Session("ready", "最后一条回答");
        var result = MainWindowViewModel.FindCompletedTurn([busy, empty, ready], busy);
        Assert.NotNull(result);
        Assert.Equal("ready", result!.SessionId);
    }

    [Fact]
    public void ReturnsNullWithoutCompletedAnswer()
    {
        var empty = new SessionRuntime { LocalId = "empty" };
        Assert.Null(MainWindowViewModel.FindCompletedTurn([empty], empty));
        Assert.Null(MainWindowViewModel.FindCompletedTurn([], null));
    }

    [Fact]
    public void TakesLastAssistantMessageOfSelectedSession()
    {
        var session = new SessionRuntime { LocalId = "s", TurnSeq = 4 };
        session.SetSessionId("sess");
        session.Rows.Add(new UserRow("第一轮"));
        session.Rows.Add(new AssistantRow("第一轮回答"));
        session.Rows.Add(new UserRow("第二轮"));
        session.Rows.Add(new AssistantRow("第二轮回答"));
        var result = MainWindowViewModel.FindCompletedTurn([session], session);
        Assert.NotNull(result);
        Assert.Equal("第二轮回答", result!.Text);
        Assert.Equal(4, result.TurnId);
    }

    private static SessionRuntime Session(string id, string answer)
    {
        var runtime = new SessionRuntime { LocalId = id, TurnSeq = 1 };
        runtime.SetSessionId(id);
        runtime.Rows.Add(new AssistantRow(answer));
        return runtime;
    }
}
