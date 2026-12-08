using Coax.Desktop.Services;
using Xunit;

namespace ChatACP.WorkerServer.Tests.ReviewGoal;

/// <summary>
/// 复核目标状态机与 epoch（对齐 ChatACP reviewLoopService.setGoal 的点击矩阵）。
/// 纯 BCL 逻辑，直接挂桌面端的 ReviewGoal.cs 源码，不拖 Avalonia。
/// </summary>
public sealed class ReviewGoalMachineTests
{
    [Fact]
    public void FirstClickBindsMessageAndArms()
    {
        var machine = new ReviewGoalMachine();
        var transition = machine.SetGoal("u1", "任务原话");

        Assert.Equal(ReviewGoalAction.Arm, transition.Action);
        Assert.NotNull(machine.Goal);
        Assert.Equal("u1", machine.Goal!.MessageId);
        Assert.Equal("任务原话", machine.Goal.Text);
        Assert.Equal(ReviewGoalStatus.Active, machine.Goal.Status);
        Assert.Equal(0, machine.Goal.Round);
        Assert.Equal(1, machine.Epoch);
    }

    [Fact]
    public void SecondClickOnActiveCancelsAndStops()
    {
        var machine = new ReviewGoalMachine();
        machine.SetGoal("u1", "任务原话");
        var epoch = machine.Epoch;

        var transition = machine.SetGoal("u1", "任务原话");

        Assert.Equal(ReviewGoalAction.Stop, transition.Action);
        Assert.Equal(ReviewGoalStatus.Cancelled, machine.Goal!.Status);
        Assert.True(machine.Epoch > epoch);
    }

    [Fact]
    public void ClickOnDoneCancels()
    {
        var machine = new ReviewGoalMachine();
        machine.SetGoal("u1", "任务原话");
        machine.MarkDone();

        var transition = machine.SetGoal("u1", "任务原话");

        Assert.Equal(ReviewGoalAction.Stop, transition.Action);
        Assert.Equal(ReviewGoalStatus.Cancelled, machine.Goal!.Status);
    }

    [Theory]
    [InlineData("PAUSED")]
    [InlineData("CANCELLED")]
    public void ClickOnStoppedGoalReactivatesFromRoundZero(string state)
    {
        var machine = new ReviewGoalMachine();
        machine.SetGoal("u1", "任务原话");
        machine.SetRound(3);
        if (state == "PAUSED") machine.PauseGoal("MAX_ROUNDS");
        else machine.CancelGoal();

        var transition = machine.SetGoal("u1", "任务原话");

        Assert.Equal(ReviewGoalAction.Arm, transition.Action);
        Assert.Equal(ReviewGoalStatus.Active, machine.Goal!.Status);
        Assert.Equal(0, machine.Goal.Round);
        Assert.Null(machine.Goal.Reason);
    }

    [Fact]
    public void ClickOnAnotherMessageReplacesTheOldTarget()
    {
        var machine = new ReviewGoalMachine();
        machine.SetGoal("u1", "第一条");
        var epoch = machine.Epoch;

        var transition = machine.SetGoal("u2", "第二条");

        Assert.Equal(ReviewGoalAction.Arm, transition.Action);
        Assert.Equal("u2", machine.Goal!.MessageId);
        Assert.Equal("第二条", machine.Goal.Text);
        Assert.Equal(ReviewGoalStatus.Active, machine.Goal.Status);
        Assert.True(machine.Epoch > epoch);
    }

    [Fact]
    public void PauseKeepsTargetAndReason()
    {
        var machine = new ReviewGoalMachine();
        machine.SetGoal("u1", "任务原话");
        machine.SetRound(4);

        var transition = machine.PauseGoal("MAX_ROUNDS");

        Assert.Equal(ReviewGoalAction.Stop, transition.Action);
        Assert.Equal(ReviewGoalStatus.Paused, machine.Goal!.Status);
        Assert.Equal("MAX_ROUNDS", machine.Goal.Reason);
        Assert.Equal(4, machine.Goal.Round);
        Assert.Equal("u1", machine.Goal.MessageId);
    }

    [Fact]
    public void MarkDoneRecordsPassAndStops()
    {
        var machine = new ReviewGoalMachine();
        machine.SetGoal("u1", "任务原话");

        var transition = machine.MarkDone();

        Assert.Equal(ReviewGoalAction.Stop, transition.Action);
        Assert.Equal(ReviewGoalStatus.Done, machine.Goal!.Status);
        Assert.Equal("PASS", machine.Goal.Reason);
    }

    [Fact]
    public void ResumeOnlyWorksFromStoppedStates()
    {
        var machine = new ReviewGoalMachine();
        machine.SetGoal("u1", "任务原话");

        var active = machine.ResumeGoal();
        Assert.Equal(ReviewGoalAction.None, active.Action);

        machine.PauseGoal("TAKEN_OVER");
        var resumed = machine.ResumeGoal();

        Assert.Equal(ReviewGoalAction.Arm, resumed.Action);
        Assert.Equal(ReviewGoalStatus.Active, machine.Goal!.Status);
        Assert.Equal(0, machine.Goal.Round);
    }

    [Fact]
    public void ClearRemovesTargetAndInvalidatesEpoch()
    {
        var machine = new ReviewGoalMachine();
        machine.SetGoal("u1", "任务原话");
        var epoch = machine.Epoch;

        var transition = machine.ClearGoal();

        Assert.Equal(ReviewGoalAction.Stop, transition.Action);
        Assert.Null(machine.Goal);
        Assert.True(machine.Epoch > epoch);
        Assert.False(machine.Matches(epoch));
    }

    [Fact]
    public void ExternalGoalHasNoMessageIdAndUserGoalWinsOnOrchestration()
    {
        var machine = new ReviewGoalMachine();
        machine.SetGoal("u7", "用户原话");
        var epoch = machine.Epoch;

        // 已有用户目标：编排 Goal 保留原话，只刷新代次与状态。
        var reopened = machine.ReopenUserGoal();

        Assert.Equal(ReviewGoalAction.Arm, reopened.Action);
        Assert.Equal("u7", machine.Goal!.MessageId);
        Assert.Equal("用户原话", machine.Goal.Text);
        Assert.Equal(ReviewGoalStatus.Active, machine.Goal.Status);
        Assert.True(machine.Epoch > epoch);
    }

    [Fact]
    public void ExternalGoalIsReplacedByUserMessage()
    {
        var machine = new ReviewGoalMachine();
        machine.AttachExternalGoal("计划 Goal");

        Assert.Null(machine.Goal!.MessageId);

        machine.SetGoal("u3", "用户原话");

        Assert.Equal("u3", machine.Goal!.MessageId);
        Assert.Equal("用户原话", machine.Goal.Text);
    }

    [Fact]
    public void EpochGuardDropsLateVerdictsAfterTargetSwitch()
    {
        var machine = new ReviewGoalMachine();
        machine.SetGoal("u1", "第一条");
        var captured = machine.Epoch;

        machine.SetGoal("u2", "第二条");

        Assert.False(machine.Matches(captured));
        Assert.True(machine.Matches(machine.Epoch));
    }

    [Fact]
    public void RoundIsMirroredToTheGoal()
    {
        var machine = new ReviewGoalMachine();
        machine.SetGoal("u1", "任务原话");

        machine.SetRound(2);

        Assert.Equal(2, machine.Goal!.Round);
    }
}
