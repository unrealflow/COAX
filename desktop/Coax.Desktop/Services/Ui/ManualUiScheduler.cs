using System;
using System.Collections.Generic;

namespace Coax.Desktop.Services.Ui;

/// <summary>
/// 测试用调度器：不依赖 UI 线程，由 <see cref="Advance"/> 手动推进时间并按到期顺序触发。
/// 计时器按固定间隔重复；回调内 Start/Stop 立即生效。
/// </summary>
public sealed class ManualUiScheduler : IUiScheduler
{
    private readonly List<ManualTimer> _timers = [];
    private readonly List<(DateTime Due, Action Action)> _once = [];

    public DateTime Now { get; private set; } = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public IUiTimer Create(TimeSpan interval, Action tick,
        UiDispatchPriority priority = UiDispatchPriority.Background)
    {
        var timer = new ManualTimer(this, interval, tick);
        _timers.Add(timer);
        return timer;
    }

    public void RunOnce(TimeSpan delay, Action action,
        UiDispatchPriority priority = UiDispatchPriority.Background) =>
        _once.Add((Now + delay, action));

    /// <summary>推进时间；每个到期回调触发一次，同一时刻有多个时按登记顺序。</summary>
    public void Advance(TimeSpan delta)
    {
        var target = Now + delta;
        while (true)
        {
            var nextTimer = NextDueTimer(target);
            var nextOnce = NextDueOnce(target);
            if (nextTimer is null && nextOnce is null) break;

            var timerDue = nextTimer?.Due ?? DateTime.MaxValue;
            var onceDue = nextOnce?.Due ?? DateTime.MaxValue;
            if (timerDue <= onceDue)
            {
                Now = timerDue;
                nextTimer!.Due += nextTimer.Interval;
                nextTimer.Tick();
            }
            else if (nextOnce is { } once)
            {
                Now = onceDue;
                _once.RemoveAt(once.Index);
                once.Action();
            }
            else
            {
                break;
            }
        }
        Now = target;
    }

    private ManualTimer? NextDueTimer(DateTime target)
    {
        ManualTimer? best = null;
        foreach (var timer in _timers)
        {
            if (!timer.IsEnabled) continue;
            if (timer.Due > target) continue;
            if (best is null || timer.Due < best.Due) best = timer;
        }
        return best;
    }

    private (DateTime Due, Action Action, int Index)? NextDueOnce(DateTime target)
    {
        for (var i = 0; i < _once.Count; i++)
        {
            if (_once[i].Due <= target) return (_once[i].Due, _once[i].Action, i);
        }
        return null;
    }

    private void Remove(ManualTimer timer) => _timers.Remove(timer);

    private sealed class ManualTimer(ManualUiScheduler owner, TimeSpan interval, Action tick) : IUiTimer
    {
        public DateTime Due { get; set; } = owner.Now + interval;

        public bool IsEnabled { get; private set; }

        public TimeSpan Interval => interval;

        public void Start()
        {
            Due = owner.Now + interval;
            IsEnabled = true;
        }

        public void Stop() => IsEnabled = false;

        public void Dispose() => owner.Remove(this);

        internal void Tick() => tick();
    }
}
