using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace Coax.Desktop.Services.Todo;

/// <summary>可注入的用户活动源（调度器只依赖它，「30 分钟」这类断言才能自动化）。</summary>
public interface IUserActivityProbe
{
    /// <summary>最近一次用户活动（OS 键鼠或应用内交互，取更近者）。</summary>
    DateTimeOffset LastUserActivityUtc { get; }

    /// <summary>距最近一次活动的时长。</summary>
    TimeSpan Idle { get; }

    /// <summary>当前是否锁屏；无法判定时返回 false（按可接管处理，与 <c>allowWhenLocked</c> 默认一致）。</summary>
    bool IsScreenLocked { get; }

    /// <summary>应用内交互（发送、点击、滚轮、页签切换、输入框键入）。</summary>
    void Touch();
}

/// <summary>
/// 双源活动探测（设计文档 §5）：OS 级 <c>GetLastInputInfo</c> 覆盖别的程序里的键鼠，
/// 应用内 <see cref="Touch"/> 作为兜底（OS 探测失败时仍可判断 COAX 是否在被使用）。
/// </summary>
public sealed class UserActivityProbe : IUserActivityProbe
{
    public static UserActivityProbe Shared { get; } = new();

    private static readonly object Gate = new();
    private long _lastTouchTicks;
    private long _lockedCheckedTicks;
    private bool _locked;

    public UserActivityProbe()
    {
        _lastTouchTicks = Environment.TickCount64;
    }

    public DateTimeOffset LastUserActivityUtc
    {
        get
        {
            var now = DateTimeOffset.UtcNow;
            var idleMs = IdleOf();
            return idleMs <= 0 ? now : now - TimeSpan.FromMilliseconds(idleMs);
        }
    }

    public TimeSpan Idle => TimeSpan.FromMilliseconds(IdleOf());

    private long IdleOf()
    {
        var appIdle = Environment.TickCount64 - Volatile.Read(ref _lastTouchTicks);
        if (!OperatingSystem.IsWindows()) return Math.Max(0, appIdle);
        if (!TryGetLastInput(out var osIdle)) return Math.Max(0, appIdle);
        // 取更近的那个：OS 输入可能比应用内交互还新（用户在 IDE 里敲键盘）。
        return Math.Max(0, Math.Min(osIdle, appIdle));
    }

    public bool IsScreenLocked
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return false;
            var now = Environment.TickCount64;
            if (now - Volatile.Read(ref _lockedCheckedTicks) < 5_000)
                return Volatile.Read(ref _locked);
            var locked = DetectLocked();
            Volatile.Write(ref _locked, locked);
            Volatile.Write(ref _lockedCheckedTicks, now);
            return locked;
        }
    }

    public void Touch() => Volatile.Write(ref _lastTouchTicks, Environment.TickCount64);

    /// <summary>取证 / 单测：直接伪造应用内最后活动时刻（进程内唯一实例）。</summary>
    public void OverrideLastTouch(DateTimeOffset at)
    {
        var idle = DateTimeOffset.UtcNow - at;
        var ticks = Environment.TickCount64 - (long)Math.Max(0, idle.TotalMilliseconds);
        Volatile.Write(ref _lastTouchTicks, ticks);
    }

    private static bool TryGetLastInput(out long idleMs)
    {
        idleMs = 0;
        try
        {
            if (!GetLastInputInfo(out var info)) return false;
            // dwTime 是 32 位 tick；约 49.7 天回绕。用无符号差值，不能直接相减。
            var elapsed = unchecked((uint)GetTickCount() - info.dwTime);
            idleMs = elapsed;
            return true;
        }
        catch (Exception)
        {
            // 非常老的 Windows 或受限会话：退回应用内交互。
            return false;
        }
    }

    private static bool DetectLocked()
    {
        try
        {
            // 锁屏后当前会话拿不到输入桌面；成功打开即视为未锁定。
            var desktop = OpenInputDesktop(0, false, 0x0001 /* DESKTOP_READOBJECTS */);
            if (desktop != IntPtr.Zero)
            {
                CloseDesktop(desktop);
                return false;
            }
            return Marshal.GetLastWin32Error() == 5; // ERROR_ACCESS_DENIED
        }
        catch (Exception)
        {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(out LASTINPUTINFO plii);

    [DllImport("kernel32.dll")]
    private static extern uint GetTickCount();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint dwFlags, [MarshalAs(UnmanagedType.Bool)] bool fInherit,
        uint dwDesiredAccess);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseDesktop(IntPtr hDesktop);
}
