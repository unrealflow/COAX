using System.Diagnostics;

namespace Coax.Desktop.Services;

/// <summary>
/// F6：cron 作业的前置检查。命令按 PowerShell 语义执行，不弹窗、不抢焦点；
/// 退出码 0 才允许投递，其余（非零 / 超时 / 启动失败）一律跳过并记录原因。
/// </summary>
public static class CronPrecheck
{
    public const int DefaultTimeoutMs = 60_000;

    /// <summary>跑一次 precheck，返回退出码；超时与启动失败返回负数。</summary>
    public static async Task<int> RunAsync(string command, int timeoutMs = DefaultTimeoutMs)
    {
        if (string.IsNullOrWhiteSpace(command)) return 0;
        var info = new ProcessStartInfo
        {
            FileName = "pwsh",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = AppContext.BaseDirectory,
        };
        info.ArgumentList.Add("-NoLogo");
        info.ArgumentList.Add("-NoProfile");
        info.ArgumentList.Add("-NonInteractive");
        info.ArgumentList.Add("-Command");
        info.ArgumentList.Add(command);

        try
        {
            using var process = Process.Start(info);
            if (process is null) return -2;
            // 只排空丢弃、不保留输出：超限流式读取避免无限内存增长。
            var drainOut = DrainAsync(process.StandardOutput);
            var drainErr = DrainAsync(process.StandardError);
            using var timeout = new CancellationTokenSource(Math.Max(1000, timeoutMs));
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (Exception) { /* 已退出 */ }
                // 超时路径也要等读取任务收尾（带短超时），避免任务与管道残留。
                await WaitDrainAsync(drainOut, drainErr).ConfigureAwait(false);
                return -1;
            }
            // 输出必须读完，否则子进程可能卡在管道缓冲上。
            await WaitDrainAsync(drainOut, drainErr).ConfigureAwait(false);
            return process.ExitCode;
        }
        catch (Exception)
        {
            return -3;
        }
    }

    private const int DrainWaitTimeoutMs = 2000;
    private static int _outstandingDrains;
    internal static int OutstandingDrainsForTest => Volatile.Read(ref _outstandingDrains);

    private static async Task DrainAsync(StreamReader reader)
    {
        Interlocked.Increment(ref _outstandingDrains);
        try
        {
            var buffer = new char[8192];
            while (await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false) > 0)
            {
            }
        }
        catch (Exception)
        {
            // 超时杀进程后管道关闭：结束排空即可。
        }
        finally
        {
            Interlocked.Decrement(ref _outstandingDrains);
        }
    }

    private static async Task WaitDrainAsync(params Task[] drains)
    {
        try
        {
            await Task.WhenAny(Task.WhenAll(drains), Task.Delay(DrainWaitTimeoutMs)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // drain 内部已吞异常。
        }
    }
}
