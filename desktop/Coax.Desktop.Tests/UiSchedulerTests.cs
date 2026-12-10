using System;
using Coax.Desktop.Services.Ui;
using Xunit;

namespace Coax.Desktop.Tests;

public sealed class UiSchedulerTests
{
    [Fact]
    public void TimerFiresAfterInterval()
    {
        var scheduler = new ManualUiScheduler();
        var ticks = 0;
        var timer = scheduler.Create(TimeSpan.FromMilliseconds(100), () => ticks++);
        timer.Start();

        scheduler.Advance(TimeSpan.FromMilliseconds(99));
        Assert.Equal(0, ticks);

        scheduler.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(1, ticks);
    }

    [Fact]
    public void TimerRepeatsAndStopStops()
    {
        var scheduler = new ManualUiScheduler();
        var ticks = 0;
        var timer = scheduler.Create(TimeSpan.FromMilliseconds(10), () => ticks++);
        timer.Start();

        scheduler.Advance(TimeSpan.FromMilliseconds(30));
        Assert.Equal(3, ticks);

        timer.Stop();
        scheduler.Advance(TimeSpan.FromMilliseconds(30));
        Assert.Equal(3, ticks);
    }

    [Fact]
    public void RestartReanchorsFromNow()
    {
        var scheduler = new ManualUiScheduler();
        var ticks = 0;
        var timer = scheduler.Create(TimeSpan.FromMilliseconds(100), () => ticks++);
        timer.Start();
        scheduler.Advance(TimeSpan.FromMilliseconds(50));
        timer.Stop();
        timer.Start();
        scheduler.Advance(TimeSpan.FromMilliseconds(99));
        Assert.Equal(0, ticks);
        scheduler.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(1, ticks);
    }

    [Fact]
    public void RunOnceFiresExactlyOnce()
    {
        var scheduler = new ManualUiScheduler();
        var ran = 0;
        scheduler.RunOnce(TimeSpan.FromMilliseconds(20), () => ran++);

        scheduler.Advance(TimeSpan.FromMilliseconds(10));
        Assert.Equal(0, ran);
        scheduler.Advance(TimeSpan.FromMilliseconds(10));
        Assert.Equal(1, ran);
        scheduler.Advance(TimeSpan.FromMilliseconds(100));
        Assert.Equal(1, ran);
    }

    [Fact]
    public void TimerCreatedWithoutStartDoesNotFire()
    {
        var scheduler = new ManualUiScheduler();
        var ticks = 0;
        _ = scheduler.Create(TimeSpan.FromMilliseconds(10), () => ticks++);
        scheduler.Advance(TimeSpan.FromMilliseconds(100));
        Assert.Equal(0, ticks);
    }

    [Fact]
    public void DisposedTimerDoesNotFire()
    {
        var scheduler = new ManualUiScheduler();
        var ticks = 0;
        var timer = scheduler.Create(TimeSpan.FromMilliseconds(10), () => ticks++);
        timer.Start();
        timer.Dispose();
        scheduler.Advance(TimeSpan.FromMilliseconds(100));
        Assert.Equal(0, ticks);
    }
}
