using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Coax.Acp;

/// <summary>
/// Windows 作业对象：把一条终端命令的进程与它此后派生的子孙绑成一组。
/// 孙进程即使脱离父链（Playwright CLI 这类工具会把 daemon detach 出去）仍在作业里，
/// <see cref="Terminate"/> 能一次带走整组；句柄关闭只解除分组、不杀进程，所以命令正常退出后
/// 仍活着的 daemon 可以留给后续命令复用。非 Windows 上 <see cref="TryCreate"/> 返回 null，
/// 调用方回退 <see cref="Process.Kill(bool)"/>。
/// </summary>
public sealed class ProcessJob : IDisposable
{
    private IntPtr _handle;

    private ProcessJob(IntPtr handle) => _handle = handle;

    public static ProcessJob? TryCreate()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var handle = Native.CreateJobObjectW(IntPtr.Zero, null);
        return handle == IntPtr.Zero ? null : new ProcessJob(handle);
    }

    /// <summary>把已启动的进程放进作业。失败（权限 / 作业嵌套限制）时返回 false，调用方继续用树杀。</summary>
    public bool Assign(Process process)
    {
        if (_handle == IntPtr.Zero) return false;
        try { return Native.AssignProcessToJobObject(_handle, process.Handle); }
        catch (Exception) { return false; }
    }

    /// <summary>终止作业内所有进程（含已脱离父链、树杀找不到的子孙）。</summary>
    public bool Terminate()
    {
        if (_handle == IntPtr.Zero) return false;
        // 用 -1 作退出码，与 Process.Kill 的口径一致：agent 侧把「用户停止」读成 exitCode=-1。
        return Native.TerminateJobObject(_handle, uint.MaxValue);
    }

    public void Dispose()
    {
        var handle = _handle;
        _handle = IntPtr.Zero;
        if (handle != IntPtr.Zero) Native.CloseHandle(handle);
    }

    private static class Native
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern IntPtr CreateJobObjectW(IntPtr attributes, string? name);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool TerminateJobObject(IntPtr job, uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool CloseHandle(IntPtr handle);
    }
}
