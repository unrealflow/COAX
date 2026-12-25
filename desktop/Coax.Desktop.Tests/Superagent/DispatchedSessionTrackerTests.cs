using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Coax.Desktop.Services.Superagent;
using Xunit;

namespace Coax.Desktop.Tests.Superagent;

/// <summary>
/// 派发会话观察窗（设计文档 §3.6）：等待 → 已回报 / 已取消；只认应用内输入时间戳，短窗口可注入。
/// </summary>
public sealed class DispatchedSessionTrackerTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-12-15T10:00:00Z");

    [Fact]
    public void Reports_After_Window_When_No_App_Input()
    {
        var harness = new Harness();
        harness.Tracker.Track("D:/ws", "session-1", "sess-1", "修登录");
        harness.Tracker.NoteTurnEnded("D:/ws", "session-1", "sess-1", "修登录",
            DispatchedTurnStatus.Completed, "已改好");
        Assert.Equal(DispatchedReportPhase.Waiting, harness.Tracker.PhaseOf("D:/ws", "session-1"));
        Assert.Contains("Awaiting report", harness.Tracker.TipOf("D:/ws", "session-1"));

        harness.Now = Start.AddSeconds(6);
        harness.FireTimers();

        var due = Assert.Single(harness.Due);
        Assert.Equal(DispatchedTurnStatus.Completed, due.Status);
        Assert.Equal("已改好", due.LastAssistant);
        Assert.Equal(DispatchedReportPhase.Reported, harness.Tracker.PhaseOf("D:/ws", "session-1"));
        Assert.Contains("Reported", harness.Tracker.TipOf("D:/ws", "session-1"));
    }

    [Fact]
    public void App_Input_Inside_Window_Cancels_Immediately()
    {
        var harness = new Harness();
        harness.Tracker.Track("D:/ws", "session-1", "sess-1", "修登录");
        harness.Tracker.NoteTurnEnded("D:/ws", "session-1", "sess-1", "修登录",
            DispatchedTurnStatus.Completed, "已改好");

        // 回合结束后 1 s 用户在 Coax 内点了一下 / 滚了一下。
        harness.Input.OverrideLastInput(Start.AddSeconds(1));
        Assert.Equal(DispatchedReportPhase.Cancelled, harness.Tracker.PhaseOf("D:/ws", "session-1"));
        Assert.Contains("Report cancelled", harness.Tracker.TipOf("D:/ws", "session-1"));

        harness.Now = Start.AddSeconds(6);
        harness.FireTimers();
        Assert.Empty(harness.Due);
        Assert.Equal(DispatchedReportPhase.Cancelled, harness.Tracker.PhaseOf("D:/ws", "session-1"));
    }

    [Fact]
    public void Untracked_Sessions_Are_Ignored()
    {
        var harness = new Harness();
        harness.Tracker.NoteTurnEnded("D:/ws", "manual-1", "sess-1", "手建",
            DispatchedTurnStatus.Completed, "");
        Assert.Equal(DispatchedReportPhase.None, harness.Tracker.PhaseOf("D:/ws", "manual-1"));
        Assert.Empty(harness.Tracker.Turns);
        Assert.Empty(harness.Due);
    }

    [Fact]
    public void Consecutive_Turns_In_One_Chain_Open_Separate_Windows_And_Reports()
    {
        var harness = new Harness();
        harness.Tracker.Track("D:/ws", "session-1", "sess-1", "修登录");
        // 同一条回合链内两个助手回合（用户回合 + auto-continue 续跑）先后结束。
        harness.Tracker.NoteTurnEnded("D:/ws", "session-1", "sess-1", "修登录",
            DispatchedTurnStatus.Completed, "第一段");
        harness.Tracker.NoteTurnEnded("D:/ws", "session-1", "sess-1", "修登录",
            DispatchedTurnStatus.Completed, "第二段");

        var turns = harness.Tracker.Turns;
        Assert.Equal(2, turns.Count);
        Assert.Equal([1, 2], turns.Select(t => t.TurnSeq));
        Assert.All(turns, t => Assert.Equal(DispatchedReportPhase.Waiting, t.Phase));

        harness.Now = Start.AddSeconds(6);
        harness.FireTimers();
        var due = harness.Due.OrderBy(t => t.TurnSeq).ToList();
        Assert.Equal(2, due.Count);
        Assert.Equal(["第一段", "第二段"], due.Select(t => t.LastAssistant));

        // 两份回报文档不得互相覆盖：文件名含跟踪器分配的回合序号。
        var root = Path.Combine(Path.GetTempPath(), "coax-superagent-tracker-" + Guid.NewGuid().ToString("N"));
        try
        {
            var writer = new SuperagentReportWriter();
            var paths = due.Select(t => writer.Write(root, t, []).Path).ToList();
            Assert.Equal(2, paths.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (Exception) { }
        }
    }

    [Fact]
    public void Turns_Are_Pruned_Per_Session()
    {
        var harness = new Harness();
        harness.Tracker.Track("D:/ws", "session-1", "sess-1", "修登录");
        for (var i = 0; i < 10; i++)
            harness.Tracker.NoteTurnEnded("D:/ws", "session-1", "sess-1", "修登录",
                DispatchedTurnStatus.Completed, "第" + i);

        var turns = harness.Tracker.Turns;
        Assert.Equal(DispatchedSessionTracker.MaxTurnsPerSession, turns.Count);
        Assert.Equal([3, 4, 5, 6, 7, 8, 9, 10], turns.Select(t => t.TurnSeq));
    }

    [Fact]
    public void Session_Keys_Normalize_Workspace_And_Ignore_Case()
    {
        var root = Path.Combine(Path.GetTempPath(), "coax-tracker-case-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var harness = new Harness();
            Assert.True(harness.Tracker.Track(root, "session-1", "sess-1", "修登录"));
            // 同一工作区的不同写法（大小写 / 末尾分隔符）与不同大小写的 localId 都是同一条会话。
            Assert.False(harness.Tracker.Track(
                root.ToUpperInvariant() + Path.DirectorySeparatorChar, "SESSION-1", "sess-2", "x"));
            Assert.True(harness.Tracker.IsTracked(root.ToUpperInvariant(), "Session-1"));

            harness.Tracker.NoteTurnEnded(root.ToUpperInvariant(), "SESSION-1", "sess-1", "修登录",
                DispatchedTurnStatus.Completed, "改好了");
            Assert.Equal(DispatchedReportPhase.Waiting, harness.Tracker.PhaseOf(root, "session-1"));
            Assert.Single(harness.Tracker.Turns);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (Exception) { }
        }
    }

    [Fact]
    public void Dispose_Drops_Pending_Windows()
    {
        var harness = new Harness();
        harness.Tracker.Track("D:/ws", "session-1", "sess-1", "修登录");
        harness.Tracker.NoteTurnEnded("D:/ws", "session-1", "sess-1", "修登录",
            DispatchedTurnStatus.Completed, "");
        harness.Tracker.Dispose();

        harness.Now = Start.AddSeconds(6);
        harness.FireTimers();
        Assert.Empty(harness.Due);
    }

    private sealed class Harness
    {
        private readonly List<(TimeSpan Delay, Action Action)> _timers = [];

        public Harness()
        {
            Input = new SuperagentInputClock();
            Tracker = new DispatchedSessionTracker(Input, TimeSpan.FromSeconds(5), () => Now,
                (delay, action) =>
                {
                    _timers.Add((delay, action));
                    return new NoopScope();
                });
            Tracker.ReportDue += Due.Add;
        }

        public DateTimeOffset Now { get; set; } = Start;

        public SuperagentInputClock Input { get; }

        public DispatchedSessionTracker Tracker { get; }

        public List<DispatchedTurn> Due { get; } = [];

        public void FireTimers()
        {
            foreach (var (delay, action) in _timers.ToArray())
            {
                Assert.Equal(TimeSpan.FromSeconds(5), delay);
                action();
            }
            _timers.Clear();
        }

        private sealed class NoopScope : IDisposable
        {
            public void Dispose() { }
        }
    }
}
