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
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(Math.Max(1000, timeoutMs));
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (Exception) { /* 已退出 */ }
                return -1;
            }
            // 输出必须读完，否则子进程可能卡在管道缓冲上。
            _ = await stdout.ConfigureAwait(false);
            _ = await stderr.ConfigureAwait(false);
            return process.ExitCode;
        }
        catch (Exception)
        {
            return -3;
        }
    }
}
