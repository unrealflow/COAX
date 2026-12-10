using System;
using System.Runtime.InteropServices;
using Avalonia.Controls;

namespace Coax.Desktop.Services.Ui;

/// <summary>生产窗口服务：主窗口在构造时登记，关闭时摘掉。</summary>
public sealed class AvaloniaWindowService : IWindowService
{
    public static AvaloniaWindowService Shared { get; } = new();

    private Window? _window;

    public void Attach(Window window) => _window = window;

    public void Detach(Window window)
    {
        if (ReferenceEquals(_window, window)) _window = null;
    }

    public bool IsActive => _window?.IsActive == true;

    public nint Handle
    {
        get
        {
            try { return _window?.TryGetPlatformHandle()?.Handle ?? 0; }
            catch (Exception) { return 0; }
        }
    }

    public int FlashCount { get; private set; }

    public void Activate()
    {
        try
        {
            var window = _window;
            if (window is null) return;
            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
            window.Activate();
        }
        catch (Exception)
        {
            // 窗口已销毁：激活失败不抛给调用方。
        }
    }

    public void FlashTaskbar()
    {
        if (!OperatingSystem.IsWindows()) return;
        var handle = Handle;
        if (handle == 0) return;
        var info = new FlashInfo
        {
            Size = (uint)Marshal.SizeOf<FlashInfo>(),
            Hwnd = handle,
            // FLASHW_ALL：标题栏 + 任务栏按钮各闪 4 次后自行停止，不做无限循环。
            Flags = 0x3,
            Count = 4,
        };
        try
        {
            // 计数按「已请求闪烁」记：窗口不在前台时 FlashWindowEx 可能返回 false，
            // 但提示确实发出去了。
            FlashCount++;
            FlashWindowEx(ref info);
        }
        catch (Exception)
        {
            // 非 Win32 桌面 / 句柄失效：按未提示处理，不打断会话。
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashInfo
    {
        public uint Size;
        public nint Hwnd;
        public uint Flags;
        public uint Count;
        public uint Timeout;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlashWindowEx(ref FlashInfo info);
}
