using System.Diagnostics;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// B2-4 T-02 / T-03：TerminalHost 有界输入队列与异步写循环（子进程不读 stdin 时
/// SendAsync / Resize / Stop / Dispose 都不阻塞）以及 StartCore 启动失败统一回滚。
/// 走真实 ConPTY（Windows），串行执行（xunit.runner.json parallelizeTestCollections=false）。
/// </summary>
public sealed class TerminalHostInputTests
{
    private static bool WaitProcessGone(int pid, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                if (process.HasExited) return true;
            }
            catch (ArgumentException)
            {
                return true;
            }
            catch (InvalidOperationException)
            {
                return true;
            }
            Thread.Sleep(20);
        }
        return false;
    }

    [Fact]
    public async Task SendAsync_Returns_Immediately_When_Child_Ignores_Stdin()
    {
        var host = new TerminalHost();
        try
        {
            host.StartForControl(new TerminalStartOptions
            {
                Cwd = Path.GetTempPath(),
                ShellPath = "cmd.exe",
                ShellArgs = "/d /c ping -n 30 127.0.0.1 >nul",
            });
            Assert.True(host.IsRunning);
            Assert.NotNull(host.InputStream);

            var text = new string('x', 8 * 1024 * 1024);
            var clock = Stopwatch.StartNew();
            var send = host.SendAsync(text);
            clock.Stop();
            Assert.True(clock.ElapsedMilliseconds <= 100,
                $"SendAsync(8 MiB) 耗时 {clock.ElapsedMilliseconds}ms，应在 100ms 内入队返回");
            Assert.True(send.IsCompleted);

            // 子进程不读 stdin：写循环阻塞在管道，队列满后丢最旧块并记 LastWriteError。
            var deadline = Environment.TickCount64 + 1000;
            while (host.LastWriteError is null && Environment.TickCount64 < deadline) Thread.Sleep(5);
            Assert.False(string.IsNullOrEmpty(host.LastWriteError));

            clock.Restart();
            host.Resize(100, 40);
            clock.Stop();
            Assert.True(clock.ElapsedMilliseconds <= 200, $"Resize 耗时 {clock.ElapsedMilliseconds}ms");

            clock.Restart();
            host.Stop();
            clock.Stop();
            Assert.True(clock.ElapsedMilliseconds <= 200, $"Stop 耗时 {clock.ElapsedMilliseconds}ms");

            clock.Restart();
            host.Dispose();
            clock.Stop();
            Assert.True(clock.ElapsedMilliseconds <= 200, $"Dispose 耗时 {clock.ElapsedMilliseconds}ms");
        }
        finally
        {
            host.Dispose();
        }
        await Task.CompletedTask;
    }

    private static void TryStartFail(string shellPath, string shellArgs, string cwd)
    {
        using var host = new TerminalHost();
        Assert.ThrowsAny<Exception>(() => host.StartForControl(new TerminalStartOptions
        {
            Cwd = cwd,
            ShellPath = shellPath,
            ShellArgs = shellArgs,
        }));
        Assert.False(host.IsRunning);
        Assert.Equal(IntPtr.Zero, host.PseudoConsoleHandle);
    }

    [Fact]
    public void Start_Failure_100_Times_Does_Not_Leak_Handles()
    {
        var missingCwd = Path.Combine(Path.GetTempPath(), "coax-missing-" + Guid.NewGuid().ToString("N"));
        Assert.False(Directory.Exists(missingCwd));
        // 预热，排除一次性初始化（conpty 后端加载 / 线程池）的句柄增量。
        for (var i = 0; i < 3; i++) TryStartFail("cmd.exe", "/d /c exit 0", missingCwd);
        using var process = Process.GetCurrentProcess();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Thread.Sleep(300);
        process.Refresh();
        var before = process.HandleCount;

        for (var i = 0; i < 50; i++) TryStartFail("cmd.exe", "/d /c exit 0", missingCwd);
        for (var i = 0; i < 50; i++)
            TryStartFail(Path.Combine(Path.GetTempPath(), "coax-no-such-shell-" + Guid.NewGuid().ToString("N") + ".exe"),
                "", Path.GetTempPath());

        GC.Collect();
        GC.WaitForPendingFinalizers();
        Thread.Sleep(500);
        process.Refresh();
        var after = process.HandleCount;
        Assert.True(after - before <= 4, $"启动失败 100 次后进程句柄数 before={before} after={after}");
    }

    [Theory]
    [InlineData("attr")]
    [InlineData("process")]
    [InlineData("session")]
    [InlineData("reparent")]
    public void Start_Failure_After_Process_Created_Rolls_Back(string stage)
    {
        try
        {
            TerminalHost.StartStageHookForTest = s =>
            {
                if (s == stage) throw new InvalidOperationException("inject-" + s);
            };
            var host = new TerminalHost();
            try
            {
                var ex = Assert.Throws<InvalidOperationException>(() => host.StartForControl(new TerminalStartOptions
                {
                    Cwd = Path.GetTempPath(),
                    ShellPath = "cmd.exe",
                    ShellArgs = "/d /c exit 0",
                }));
                Assert.Contains("inject-", ex.Message);
                Assert.False(host.IsRunning);
                Assert.Equal(IntPtr.Zero, host.PseudoConsoleHandle);
                if (stage is "process" or "session" or "reparent")
                {
                    var pid = host.ChildPid;
                    Assert.True(pid > 0);
                    Assert.True(WaitProcessGone(pid, 1500), $"stage={stage} pid={pid} 未在回滚中终止");
                }
            }
            finally
            {
                host.Dispose();
            }
        }
        finally
        {
            TerminalHost.StartStageHookForTest = null;
        }
    }
}