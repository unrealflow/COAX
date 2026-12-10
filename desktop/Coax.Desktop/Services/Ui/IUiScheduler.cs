using System;

namespace Coax.Desktop.Services.Ui;

/// <summary>UI 线程计时器句柄；Start/Stop 可反复调用，Dispose 后不再触发。</summary>
public interface IUiTimer : IDisposable
{
    bool IsEnabled { get; }

    TimeSpan Interval { get; }

    void Start();

    void Stop();
}

/// <summary>
/// UI 节拍边界（plan §2.4）：VM 不直接 new <c>DispatcherTimer</c>。
/// 生产实现挂在 Avalonia Dispatcher 上；测试用手动推进的 <see cref="ManualUiScheduler"/>。
/// </summary>
public interface IUiScheduler
{
    /// <summary>建计时器。默认不启动，调用方决定 Start 时机。</summary>
    IUiTimer Create(TimeSpan interval, Action tick,
        UiDispatchPriority priority = UiDispatchPriority.Background);

    /// <summary>延迟执行一次（对标 <c>DispatcherTimer.RunOnce</c>）。</summary>
    void RunOnce(TimeSpan delay, Action action,
        UiDispatchPriority priority = UiDispatchPriority.Background);
}
