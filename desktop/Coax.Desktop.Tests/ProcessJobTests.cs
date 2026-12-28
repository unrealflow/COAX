using System.Diagnostics;
using Coax.Acp;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// 终端作业对象：根命令退出后，它派生过的孙进程仍留在作业里；
/// Playwright CLI 这类把 daemon detach 出去的命令，树杀找不到这些孤儿，只有作业能带走。
/// </summary>
public sealed class ProcessJobTests
{
    [Fact]
    public async Task Terminate_Kills_Grandchild_After_Intermediate_Exits()
    {
        if (!OperatingSystem.IsWindows()) return;

        var dir = Path.Combine(Path.GetTempPath(), "coax-job-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var shell = Path.Combine(
                Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows",
                "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
            Assert.True(File.Exists(shell), "Windows PowerShell 不可用");

            var pidFile = Path.Combine(dir, "sleeper.pid");
            var sleeper = Path.Combine(dir, "sleeper.ps1");
            File.WriteAllText(sleeper,
                $"$PID | Set-Content -LiteralPath '{pidFile}'\r\nStart-Sleep -Seconds 60\r\n");

            // launcher 起完 sleeper 立刻退出：sleeper 的父进程消失，树杀从此找不到它。
            var launcher = Path.Combine(dir, "launcher.ps1");
            File.WriteAllText(launcher,
                "Start-Sleep -Milliseconds 600\r\n" +
                $"Start-Process -NoNewWindow -FilePath '{shell}' -ArgumentList '-NoProfile','-File','{sleeper}'\r\n" +
                "exit\r\n");

            using var job = ProcessJob.TryCreate();
            Assert.NotNull(job);

            using var root = new Process();
            root.StartInfo = new ProcessStartInfo(shell, $"-NoProfile -File \"{launcher}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            root.Start();
            Assert.True(job!.Assign(root), "进程应能加入作业");

            var pid = await ReadPidAsync(pidFile, TimeSpan.FromSeconds(15));
            Assert.NotNull(pid);
            await Task.WhenAny(root.WaitForExitAsync(), Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.True(IsAlive(pid!.Value), "sleeper 应仍在运行（根进程已退出）");

            Assert.True(job.Terminate());
            Assert.True(await WaitForDeathAsync(pid.Value, TimeSpan.FromSeconds(10)),
                "终止作业后 sleeper 应退出");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (Exception) { /* 进程仍占文件 */ }
        }
    }

    private static async Task<int?> ReadPidAsync(string path, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                if (File.Exists(path) && int.TryParse(File.ReadAllText(path).Trim(), out var pid)) return pid;
            }
            catch (IOException) { /* 正在写入 */ }
            await Task.Delay(50);
        }
        return null;
    }

    private static bool IsAlive(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static async Task<bool> WaitForDeathAsync(int pid, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (!IsAlive(pid)) return true;
            await Task.Delay(50);
        }
        return false;
    }
}
