using System;
using Avalonia.Threading;

namespace Coax.Desktop.Services.Ui;

/// <summary>生产计时器：包 <see cref="DispatcherTimer"/>，优先级走 <see cref="UiDispatchPriority"/>。</summary>
public sealed class AvaloniaUiScheduler : IUiScheduler
{
    public static AvaloniaUiScheduler Shared { get; } = new();

    public IUiTimer Create(TimeSpan interval, Action tick,
        UiDispatchPriority priority = UiDispatchPriority.Background) =>
        new Timer(interval, tick, Map(priority));

    public void RunOnce(TimeSpan delay, Action action,
        UiDispatchPriority priority = UiDispatchPriority.Background) =>
        DispatcherTimer.RunOnce(action, delay, Map(priority));

    private static DispatcherPriority Map(UiDispatchPriority priority) => priority switch
    {
        UiDispatchPriority.Background => DispatcherPriority.Background,
        UiDispatchPriority.ContextIdle => DispatcherPriority.ContextIdle,
        UiDispatchPriority.Loaded => DispatcherPriority.Loaded,
        UiDispatchPriority.Send => DispatcherPriority.Send,
        _ => DispatcherPriority.Normal,
    };

    private sealed class Timer : IUiTimer
    {
        private readonly DispatcherTimer _timer;
        private bool _disposed;

        public Timer(TimeSpan interval, Action tick, DispatcherPriority priority)
        {
            _timer = new DispatcherTimer(interval, priority, (_, _) =>
            {
                if (!_disposed) tick();
            });
            _timer.Stop();
        }

        public bool IsEnabled => !_disposed && _timer.IsEnabled;

        public TimeSpan Interval => _timer.Interval;

        public void Start()
        {
            if (!_disposed) _timer.Start();
        }

        public void Stop()
        {
            if (!_disposed) _timer.Stop();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _timer.Stop();
        }
    }
}
