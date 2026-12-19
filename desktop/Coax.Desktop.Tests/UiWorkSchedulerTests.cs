using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// 调度器队列机制的单测（G1/G2）。走 <see cref="UiWorkScheduler.RunSliceForTest"/>，
/// 不依赖 Avalonia 的 Dispatcher，也不需要 UI 线程。
/// </summary>
public sealed class UiWorkSchedulerTests
{
    [Fact]
    public void BlockingTierRunsBeforeBackground()
    {
        var scheduler = new UiWorkScheduler();
        var order = new List<string>();

        scheduler.RunSliceForTest(
            (UiWorkTier.Background, () => { order.Add("background"); return true; }, null),
            (UiWorkTier.UserVisible, () => { order.Add("visible"); return true; }, null),
            (UiWorkTier.UserBlocking, () => { order.Add("blocking"); return true; }, null));

        Assert.Equal(["blocking", "visible", "background"], order);
        Assert.Equal(0, scheduler.PendingCountForTest);
    }

    [Fact]
    public void StepReturningFalseIsRequeued()
    {
        var scheduler = new UiWorkScheduler();
        var calls = 0;

        scheduler.RunSliceForTest((
            UiWorkTier.UserVisible,
            () =>
            {
                calls++;
                return calls >= 3;
            },
            null));

        Assert.True(calls >= 2, $"一步返回 false 后应继续被排队，实际调用 {calls} 次");
    }

    [Fact]
    public void CancelledItemIsDroppedWithoutRunning()
    {
        var scheduler = new UiWorkScheduler();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var ran = false;

        scheduler.RunSliceForTest((UiWorkTier.UserBlocking, () => { ran = true; return true; }, null));
        Assert.True(ran, "预热：未取消的项应执行");

        ran = false;
        scheduler.Post(UiWorkTier.UserBlocking, () => { ran = true; return true; }, cts.Token);
        Assert.False(ran);
        Assert.Equal(0, scheduler.PendingCountForTest);
    }

    [Fact]
    public void ThrowingStepIsReportedAndDoesNotBlockQueue()
    {
        var scheduler = new UiWorkScheduler();
        Exception? captured = null;
        var after = false;

        scheduler.RunSliceForTest(
            (UiWorkTier.UserBlocking, () => throw new InvalidOperationException("boom"), ex => captured = ex),
            (UiWorkTier.UserBlocking, () => { after = true; return true; }, null));

        Assert.IsType<InvalidOperationException>(captured);
        Assert.True(after, "前一项抛异常后，后续项仍应执行");
        Assert.Equal(1, scheduler.Stats.Errors);
    }

    [Fact]
    public void StatsCountExecutedSteps()
    {
        var scheduler = new UiWorkScheduler();
        scheduler.RunSliceForTest(
            (UiWorkTier.UserVisible, () => true, null),
            (UiWorkTier.Background, () => true, null));

        Assert.True(scheduler.Stats.Steps >= 2);
        Assert.True(scheduler.Stats.Slices >= 1);
        Assert.Equal(0, scheduler.Stats.Errors);
    }

    [Fact]
    public void SourceAttributionRecordsOver12Slices()
    {
        var scheduler = new UiWorkScheduler();
        var previous = scheduler.SourceAttributionEnabled;
        scheduler.SourceAttributionEnabled = true;
        try
        {
            scheduler.RunSliceForTest((
                UiWorkTier.UserVisible,
                () => { Thread.Sleep(13); return true; },
                null,
                "test.slow"));

            var entry = Assert.Single(scheduler.TopSources());
            Assert.Equal("test.slow", entry.Source);
            Assert.True(entry.Over12Slices >= 1, $"over12={entry.Over12Slices}");
            Assert.True(entry.OverBudgetSteps >= 1, $"over8={entry.OverBudgetSteps}");
            Assert.True(entry.MaxMs >= 12, $"max={entry.MaxMs:0.0}ms");
            Assert.Contains("test.slow", scheduler.Describe());
        }
        finally
        {
            scheduler.SourceAttributionEnabled = previous;
        }
    }

    [Fact]
    public void SourceAttributionIsOffByDefault()
    {
        var scheduler = new UiWorkScheduler();
        var previous = scheduler.SourceAttributionEnabled;
        scheduler.SourceAttributionEnabled = false;
        try
        {
            scheduler.RunSliceForTest((
                UiWorkTier.UserVisible,
                () => { Thread.Sleep(13); return true; },
                null,
                "test.ignored"));

            Assert.Empty(scheduler.TopSources());
            Assert.DoesNotContain("test.ignored", scheduler.Describe());
        }
        finally
        {
            scheduler.SourceAttributionEnabled = previous;
        }
    }

    private static long DescribeOldest(UiWorkScheduler scheduler)
    {
        var describe = scheduler.Describe();
        const string key = "oldest=";
        var at = describe.IndexOf(key, StringComparison.Ordinal);
        Assert.True(at >= 0, describe);
        var start = at + key.Length;
        var end = start;
        while (end < describe.Length && char.IsDigit(describe[end])) end++;
        Assert.True(end > start, describe);
        return long.Parse(describe[start..end]);
    }

    private static void PumpUntil(UiWorkScheduler scheduler, Func<bool> condition, int maxPumps, out long firstAtCompletedSlices)
    {
        firstAtCompletedSlices = -1;
        for (var i = 0; i < maxPumps; i++)
        {
            var completed = scheduler.Stats.Slices;
            scheduler.PumpSlicesForTest(1);
            if (condition())
            {
                firstAtCompletedSlices = completed;
                return;
            }
        }
    }

    [Fact]
    public void Background_Long_Task_Progresses_Within_StarvationSlices()
    {
        var scheduler = new UiWorkScheduler();
        var highSteps = 0;
        var lowSteps = 0;
        scheduler.RunSliceForTest(
            (UiWorkTier.UserVisible, () => { highSteps++; return false; }, null),
            (UiWorkTier.UserVisible, () => { highSteps++; return false; }, null),
            (UiWorkTier.Background, () => { lowSteps++; return true; }, null));

        Assert.Equal(0, lowSteps);
        PumpUntil(scheduler, () => lowSteps > 0, 14, out var firstAt);
        Assert.True(lowSteps > 0, "低档长任务在老化阈值内应至少推进一次");
        Assert.True(firstAt <= UiWorkScheduler.StarvationSlices,
            $"低档首次推进发生在已完成 {firstAt} 片（阈值 {UiWorkScheduler.StarvationSlices} 片）");
        Assert.True(highSteps > 0);
    }

    [Fact]
    public void Aged_Preemption_Does_Not_Starve_Higher_Tiers()
    {
        var scheduler = new UiWorkScheduler();
        var highSteps = 0;
        var lowSteps = 0;
        scheduler.RunSliceForTest(
            (UiWorkTier.UserVisible, () => { highSteps++; return false; }, null),
            (UiWorkTier.UserVisible, () => { highSteps++; return false; }, null),
            (UiWorkTier.Background, () => { lowSteps++; return false; }, null));

        PumpUntil(scheduler, () => lowSteps > 0, 14, out var firstAt);
        Assert.True(lowSteps > 0);
        Assert.True(firstAt <= UiWorkScheduler.StarvationSlices, $"firstAt={firstAt}");

        // 老化插队后低档项重新计时：下一片起高档恢复优先，不被长期低档任务每片抢占。
        var highBefore = highSteps;
        scheduler.PumpSlicesForTest(1);
        Assert.True(highSteps > highBefore, $"highBefore={highBefore} highAfter={highSteps}");
        Assert.Equal(1, lowSteps);
    }

    [Fact]
    public void OldestAgeSlices_Reports_True_Age()
    {
        var scheduler = new UiWorkScheduler();
        scheduler.RunSliceForTest((UiWorkTier.Background, () => { Thread.Sleep(2); return false; }, null));
        var first = DescribeOldest(scheduler);
        Assert.True(first >= 4, $"4 片后 oldest={first}");
        scheduler.PumpSlicesForTest(2);
        var second = DescribeOldest(scheduler);
        Assert.Equal(first + 2, second);
        Assert.Contains($"oldest={second}", scheduler.Describe());
    }

    [Fact]
    public void CrossThread_Posts_Coalesce_Into_Single_Wake()
    {
        var dispatcher = new ControllableUiDispatcher();
        var scheduler = new UiWorkScheduler(dispatcher);
        var order = new List<int>();

        for (var i = 0; i < 50; i++)
        {
            var value = i;
            scheduler.Post(UiWorkTier.UserVisible, () => { order.Add(value); return true; });
        }

        Assert.Equal(1, dispatcher.PostCount);
        Assert.Equal(UiDispatchPriority.Background, dispatcher.LastPostPriority);
        Assert.Equal(0, scheduler.PendingCountForTest);

        dispatcher.Drain();

        Assert.Equal(50, order.Count);
        for (var i = 0; i < 50; i++) Assert.Equal(i, order[i]);
        Assert.Equal(0, scheduler.PendingCountForTest);
    }

    [Fact]
    public void Background_Queue_Does_Not_Merge_Different_Producers_Sharing_Source()
    {
        var dispatcher = new ControllableUiDispatcher { OnUiThread = true };
        var scheduler = new UiWorkScheduler(dispatcher);
        var order = new List<string>();

        scheduler.Post(UiWorkTier.Background, () => { order.Add("session-a"); return true; }, source: "same");
        scheduler.Post(UiWorkTier.Background, () => { order.Add("session-b"); return true; }, source: "same");
        scheduler.Post(UiWorkTier.Background, () => { order.Add("session-c"); return true; }, source: "same");

        Assert.Equal(3, scheduler.PendingCountForTest);
        Assert.Equal(0, scheduler.Stats.Overflow);
        Assert.Contains("overflow=0", scheduler.Describe());

        dispatcher.Drain();

        Assert.Equal(["session-a", "session-b", "session-c"], order);
        Assert.Equal(0, scheduler.PendingCountForTest);
    }

    [Fact]
    public void Capacity_Overflow_Notifies_Dropped_Callback()
    {
        var dispatcher = new ControllableUiDispatcher { OnUiThread = true };
        var scheduler = new UiWorkScheduler(dispatcher);
        var dropped = 0;

        scheduler.Post(UiWorkTier.Background, () => true, onDropped: () => Interlocked.Increment(ref dropped));
        for (var i = 0; i < UiWorkScheduler.BackgroundCapacity; i++)
            scheduler.Post(UiWorkTier.Background, () => true);

        Assert.Equal(1, Volatile.Read(ref dropped));
        Assert.Equal(1, scheduler.Stats.Overflow);
        Assert.Equal(UiWorkScheduler.BackgroundCapacity, scheduler.PendingCountForTest);
    }

    [Fact]
    public void Tier_Queue_Cap_Drops_Oldest_And_Counts_Overflow()
    {
        var dispatcher = new ControllableUiDispatcher { OnUiThread = true };
        var scheduler = new UiWorkScheduler(dispatcher);
        var firstRan = false;
        var lastRan = false;

        for (var i = 0; i < UiWorkScheduler.BackgroundCapacity + 3; i++)
        {
            if (i == 0) scheduler.Post(UiWorkTier.Background, () => { firstRan = true; return true; });
            else if (i == UiWorkScheduler.BackgroundCapacity + 2)
                scheduler.Post(UiWorkTier.Background, () => { lastRan = true; return true; });
            else scheduler.Post(UiWorkTier.Background, () => true);
        }

        Assert.Equal(UiWorkScheduler.BackgroundCapacity, scheduler.PendingCountForTest);
        Assert.Equal(3, scheduler.Stats.Overflow);

        dispatcher.Drain();

        Assert.False(firstRan, "容量满时应丢弃最旧项");
        Assert.True(lastRan, "最新项必须保留并执行");
        Assert.Equal(0, scheduler.PendingCountForTest);
    }

    [Fact]
    public void Cancelled_Items_Are_Purged_Periodically()
    {
        var dispatcher = new ControllableUiDispatcher { OnUiThread = true };
        var scheduler = new UiWorkScheduler(dispatcher);
        using var cts = new CancellationTokenSource();
        var cancelledRan = false;
        var blockerCalls = 0;

        scheduler.RunSliceForTest((UiWorkTier.UserBlocking, () => { blockerCalls++; return false; }, null));
        for (var i = 0; i < 4; i++)
        {
            scheduler.Post(
                UiWorkTier.Background,
                () => { cancelledRan = true; return true; },
                cts.Token);
        }
        Assert.True(scheduler.PendingCountForTest >= 1);
        cts.Cancel();
        scheduler.PumpSlicesForTest(UiWorkScheduler.PurgeEverySlices);

        Assert.False(cancelledRan);
        Assert.True(blockerCalls > 0);
        Assert.Equal(1, scheduler.PendingCountForTest);
        Assert.True(scheduler.Stats.Cancelled >= 4, $"cancelled={scheduler.Stats.Cancelled}");
    }

    [Fact]
    public void Slow_Consumer_Keeps_Queue_Bounded()
    {
        var dispatcher = new ControllableUiDispatcher { OnUiThread = true };
        var scheduler = new UiWorkScheduler(dispatcher);
        var ran = false;

        for (var i = 0; i < UiWorkScheduler.UserVisibleCapacity + 200; i++)
            scheduler.Post(UiWorkTier.UserVisible, () => { ran = true; return true; });

        Assert.True(scheduler.PendingCountForTest <= UiWorkScheduler.UserVisibleCapacity,
            $"pending={scheduler.PendingCountForTest}");
        Assert.Equal(1, dispatcher.PostCount);
        Assert.False(ran);
        Assert.True(scheduler.Stats.Overflow >= 200, $"overflow={scheduler.Stats.Overflow}");
    }

    [Fact]
    public async Task YieldBelowInput_Uses_Injected_Dispatcher_At_Background_Priority()
    {
        var dispatcher = new ControllableUiDispatcher();
        var scheduler = new UiWorkScheduler(dispatcher);

        await scheduler.YieldBelowInputAsync();

        Assert.Equal(1, dispatcher.InvokeCount);
        Assert.Equal(UiDispatchPriority.Background, dispatcher.LastInvokePriority);
    }

    private sealed class ControllableUiDispatcher : IUiDispatcher
    {
        private readonly Queue<Action> _posted = new();

        public bool OnUiThread { get; set; }
        public int PostCount { get; private set; }
        public int InvokeCount { get; private set; }
        public UiDispatchPriority LastPostPriority { get; private set; }
        public UiDispatchPriority LastInvokePriority { get; private set; }

        public bool CheckAccess() => OnUiThread;

        public void Post(Action action, UiDispatchPriority priority = UiDispatchPriority.Normal)
        {
            PostCount++;
            LastPostPriority = priority;
            _posted.Enqueue(action);
        }

        public Task InvokeAsync(Action action, UiDispatchPriority priority = UiDispatchPriority.Normal)
        {
            InvokeCount++;
            LastInvokePriority = priority;
            action();
            return Task.CompletedTask;
        }

        public Task InvokeAsync(Func<Task> action, UiDispatchPriority priority = UiDispatchPriority.Normal)
        {
            InvokeCount++;
            LastInvokePriority = priority;
            return action();
        }

        public Task<T> InvokeAsync<T>(Func<T> action, UiDispatchPriority priority = UiDispatchPriority.Normal)
        {
            InvokeCount++;
            LastInvokePriority = priority;
            return Task.FromResult(action());
        }

        public Task<T> InvokeAsync<T>(Func<Task<T>> action, UiDispatchPriority priority = UiDispatchPriority.Normal)
        {
            InvokeCount++;
            LastInvokePriority = priority;
            return action();
        }

        public void Drain()
        {
            var previous = OnUiThread;
            OnUiThread = true;
            try
            {
                while (_posted.Count > 0)
                {
                    var action = _posted.Dequeue();
                    action();
                }
            }
            finally
            {
                OnUiThread = previous;
            }
        }
    }
}
