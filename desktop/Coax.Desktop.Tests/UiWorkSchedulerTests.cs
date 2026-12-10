using System;
using System.Collections.Generic;
using System.Threading;
using Coax.Desktop.Services;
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
        var previous = UiWorkScheduler.SourceAttributionEnabled;
        UiWorkScheduler.SourceAttributionEnabled = true;
        try
        {
            var scheduler = new UiWorkScheduler();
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
            UiWorkScheduler.SourceAttributionEnabled = previous;
        }
    }

    [Fact]
    public void SourceAttributionIsOffByDefault()
    {
        var previous = UiWorkScheduler.SourceAttributionEnabled;
        UiWorkScheduler.SourceAttributionEnabled = false;
        try
        {
            var scheduler = new UiWorkScheduler();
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
            UiWorkScheduler.SourceAttributionEnabled = previous;
        }
    }
}
