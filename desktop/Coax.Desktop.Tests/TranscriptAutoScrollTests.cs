using System;
using Avalonia.Controls;
using Coax.Desktop.Controls;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>U-15：TranscriptAutoScroll 离树保护、单定时器复用与订阅者异常隔离。</summary>
public sealed class TranscriptAutoScrollTests
{
    [Fact]
    public void DetachedHost_StaticNotifyAndFollow_DoNotCreateBehavior()
    {
        var baseline = TranscriptAutoScroll.LiveCount;
        var host = new ScrollViewer();
        try
        {
            TranscriptAutoScroll.NotifyNewTail(host);
            TranscriptAutoScroll.NotifyStreaming(host);
            TranscriptAutoScroll.Follow(host);
            TranscriptAutoScroll.Rehydrate(host);
            TranscriptAutoScroll.ScrollToEnd(host);
            TranscriptAutoScroll.RestoreBrowsing(host, 120);
            TranscriptAutoScroll.HoldForLayout(host);
            TranscriptAutoScroll.SetEnabled(host, true);
            TranscriptAutoScroll.SetIsEnabled(host, true);

            Assert.Equal(baseline, TranscriptAutoScroll.LiveCount);
            Assert.Null(TranscriptAutoScroll.Of(host));
        }
        finally
        {
            TranscriptAutoScroll.SetEnabled(host, false);
            TranscriptAutoScroll.SetIsEnabled(host, false);
            if (TranscriptAutoScroll.Of(host) is { } created) created.Dispose();
        }
    }

    [Fact]
    public void RepeatedScheduleHydration_ReusesSingleTimerInstance()
    {
        var host = new ScrollViewer();
        var behavior = TranscriptAutoScroll.EnsureForTest(host);
        try
        {
            var timer = behavior.HydrationTimerForTest;
            Assert.NotNull(timer);
            var allocations = behavior.HydrationTimerAllocationsForTest;
            Assert.Equal(1, allocations);

            for (var i = 0; i < 5; i++)
            {
                behavior.ScheduleHydrationForTest(100 + i * 10);
                Assert.Same(timer, behavior.HydrationTimerForTest);
                Assert.Equal(allocations, behavior.HydrationTimerAllocationsForTest);
            }

            behavior.CancelHydrationForTest();
            Assert.Same(timer, behavior.HydrationTimerForTest);
            Assert.False(((Avalonia.Threading.DispatcherTimer)timer!).IsEnabled);
            behavior.ScheduleHydrationForTest(600);
            Assert.Same(timer, behavior.HydrationTimerForTest);
            Assert.Equal(allocations, behavior.HydrationTimerAllocationsForTest);
            Assert.True(((Avalonia.Threading.DispatcherTimer)timer).IsEnabled);
        }
        finally
        {
            behavior.Dispose();
        }

        Assert.Null(TranscriptAutoScroll.Of(host));
    }

    [Fact]
    public void EarlyHydrationTick_RearmsWithoutEndingProtectionWindow()
    {
        var host = new ScrollViewer();
        var behavior = TranscriptAutoScroll.EnsureForTest(host);
        try
        {
            behavior.SetModeForTest(TranscriptAutoScroll.Mode.Hydrating);
            behavior.ScheduleHydrationForTest(1000);
            var timer = (Avalonia.Threading.DispatcherTimer)behavior.HydrationTimerForTest!;
            var generation = behavior.HydrationTimerGenerationForTest;
            var dueAt = behavior.HydrationDueAtForTest;
            Assert.True(dueAt > Environment.TickCount64 + 500);
            Assert.True(timer.IsEnabled);

            // 早到 tick（未到期）不结束保护窗，按剩余时间重新排程。
            behavior.OnHydrationElapsedForTest(generation);
            Assert.Equal(TranscriptAutoScroll.Mode.Hydrating, behavior.State);
            Assert.True(timer.IsEnabled);
            Assert.Equal(dueAt, behavior.HydrationDueAtForTest);

            // 代际不符的晚到回调同样不得提前结束保护窗。
            behavior.SetHydrationDueAtForTest(Environment.TickCount64 - 10);
            behavior.OnHydrationElapsedForTest(generation - 1);
            Assert.Equal(TranscriptAutoScroll.Mode.Hydrating, behavior.State);

            // 到期后正常收尾（空宿主已在底部 → Following）。
            behavior.OnHydrationElapsedForTest(generation);
            Assert.Equal(TranscriptAutoScroll.Mode.Following, behavior.State);
        }
        finally
        {
            behavior.Dispose();
        }
    }

    [Fact]
    public void ThrowingSubscribers_AreIsolated_ModeAndIntentCompletionStillRun()
    {
        var host = new ScrollViewer();
        var baseline = TranscriptAutoScroll.LiveCount;
        var behavior = TranscriptAutoScroll.EnsureForTest(host);
        var stateCalls = 0;
        var intentCalls = 0;
        Action<ScrollViewer, TranscriptAutoScroll.Mode> badState = (_, _) =>
            throw new InvalidOperationException("state boom");
        Action<ScrollViewer, TranscriptAutoScroll.Mode> goodState = (_, _) => stateCalls++;
        Action<ScrollViewer, TranscriptAutoScroll.IntentKind> badIntent = (_, _) =>
            throw new InvalidOperationException("intent boom");
        Action<ScrollViewer, TranscriptAutoScroll.IntentKind> goodIntent = (_, _) => intentCalls++;
        TranscriptAutoScroll.StateChanged += badState;
        TranscriptAutoScroll.StateChanged += goodState;
        TranscriptAutoScroll.ScrollIntent += badIntent;
        TranscriptAutoScroll.ScrollIntent += goodIntent;
        try
        {
            behavior.SetModeForTest(TranscriptAutoScroll.Mode.Browsing);
            Assert.Equal(TranscriptAutoScroll.Mode.Browsing, behavior.State);
            Assert.False(behavior.IsPinned);
            Assert.False(TranscriptAutoScroll.GetIsPinned(host));
            Assert.Equal(1, stateCalls);

            behavior.SetModeForTest(TranscriptAutoScroll.Mode.Following);
            Assert.Equal(TranscriptAutoScroll.Mode.Following, behavior.State);
            Assert.True(behavior.IsPinned);
            Assert.True(TranscriptAutoScroll.GetIsPinned(host));
            Assert.Equal(2, stateCalls);

            behavior.RaiseIntentForTest(TranscriptAutoScroll.IntentKind.Wheel);
            Assert.Equal(1, intentCalls);
            behavior.RaiseIntentForTest(TranscriptAutoScroll.IntentKind.Key);
            Assert.Equal(2, intentCalls);
        }
        finally
        {
            TranscriptAutoScroll.StateChanged -= badState;
            TranscriptAutoScroll.StateChanged -= goodState;
            TranscriptAutoScroll.ScrollIntent -= badIntent;
            TranscriptAutoScroll.ScrollIntent -= goodIntent;
            behavior.Dispose();
        }

        Assert.Equal(baseline, TranscriptAutoScroll.LiveCount);
        TranscriptAutoScroll.NotifyNewTail(host);
        Assert.Null(TranscriptAutoScroll.Of(host));
        Assert.Equal(baseline, TranscriptAutoScroll.LiveCount);
    }
}
