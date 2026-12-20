using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Coax.Acp;

/// <summary>
/// 工具正文后台释放的进程级登记：观察 <c>Task.Run(store.Dispose)</c> / 延迟删除任务的异常，
/// 并在应用退出路径有界等待，避免失败成为未观测任务异常或被进程退出截断。
/// 裁剪路径仍保持异步登记，不因登记同步等待写线程。
/// </summary>
public static class ToolOutputReleaseRegistry
{
    private static int _pending;
    private static int _faults;
    private static long _completed;
    private static string? _lastFaultLog;

    /// <summary>进程内尚未结束的后台释放任务数（诊断 / 退出超时读数）。</summary>
    public static int PendingCount => Volatile.Read(ref _pending);

    /// <summary>测试缝：尚未结束的后台释放任务数。</summary>
    internal static int PendingForTest => PendingCount;

    /// <summary>测试缝：已观察到的后台释放失败次数。</summary>
    internal static int FaultsForTest => Volatile.Read(ref _faults);

    /// <summary>测试缝：已结束的后台释放任务总数（含失败）。</summary>
    internal static long CompletedForTest => Interlocked.Read(ref _completed);

    /// <summary>测试缝：最近一次后台释放失败 / 取消诊断文本。</summary>
    internal static string? LastFaultLogForTest => Volatile.Read(ref _lastFaultLog);

    /// <summary>登记一个后台释放任务；完成时递减计数并观察异常（记录诊断，不外抛）。</summary>
    public static void Track(Task task, string label)
    {
        ArgumentNullException.ThrowIfNull(task);
        Interlocked.Increment(ref _pending);
        _ = task.ContinueWith(t =>
        {
            // 先在计数归零前完成观察与诊断：WaitForPending 返回后调用方读到的失败数 / 日志已稳定。
            if (t.IsFaulted) Interlocked.Increment(ref _faults);
            var error = t.Exception?.GetBaseException();
            if (t.IsFaulted || t.IsCanceled)
            {
                var log = error is null
                    ? $"[tool-output] 后台释放取消 label={label}"
                    : $"[tool-output] 后台释放失败 label={label} err={error.GetType().Name}: {error.Message}";
                Volatile.Write(ref _lastFaultLog, log);
                Trace.WriteLine(log);
            }
            Interlocked.Increment(ref _completed);
            Interlocked.Decrement(ref _pending);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>有界等待正在进行中的后台释放全部结束；超时返回 false（剩余数由调用方读 <see cref="PendingCount"/>）。</summary>
    public static bool WaitForPending(TimeSpan timeout) => WaitForPending(timeout, out _);

    /// <summary>有界等待并输出超时后仍未完成的任务数。</summary>
    public static bool WaitForPending(TimeSpan timeout, out int remaining)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(Math.Max(0, timeout.TotalSeconds) * Stopwatch.Frequency);
        while (Volatile.Read(ref _pending) > 0)
        {
            if (Stopwatch.GetTimestamp() >= deadline)
            {
                remaining = Volatile.Read(ref _pending);
                return false;
            }
            Thread.Sleep(5);
        }
        remaining = 0;
        return true;
    }
}
