using System;
using System.Threading;

namespace Coax.Desktop.Services.Superagent;

/// <summary>
/// COAX 窗口内的输入时间戳（设计文档 §3.6）。只记录应用内 PointerPressed / KeyDown / PointerWheelChanged；
/// 不混入 OS 级 <c>GetLastInputInfo</c>，否则别的程序里的操作会误取消回报观察窗。
/// </summary>
public interface ISuperagentInputClock
{
    DateTimeOffset LastInputUtc { get; }

    /// <summary>应用内任意输入到达（UI 线程调用）。</summary>
    void Touch();

    /// <summary>输入时间戳变化（观察窗据此立即取消）。</summary>
    event Action? Touched;
}

/// <summary>进程内唯一应用内输入时钟；初值是 1970，启动本身不会被当成用户操作。</summary>
public sealed class SuperagentInputClock : ISuperagentInputClock
{
    public static SuperagentInputClock Shared { get; } = new();

    private long _lastTouchUnixMs;

    public DateTimeOffset LastInputUtc =>
        DateTimeOffset.FromUnixTimeMilliseconds(Volatile.Read(ref _lastTouchUnixMs));

    public event Action? Touched;

    public void Touch()
    {
        Volatile.Write(ref _lastTouchUnixMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        Touched?.Invoke();
    }

    /// <summary>取证 / 单测：直接伪造应用内最后输入时刻。</summary>
    public void OverrideLastInput(DateTimeOffset at)
    {
        Volatile.Write(ref _lastTouchUnixMs, at.ToUnixTimeMilliseconds());
        Touched?.Invoke();
    }
}
