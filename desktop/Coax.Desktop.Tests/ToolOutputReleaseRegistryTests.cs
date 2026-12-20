using System;
using System.IO;
using System.Threading.Tasks;
using Coax.Acp;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>U-20：工具正文后台释放的异常观察、退出路径有界等待与超时报告。</summary>
[Collection("hibernation-serial")]
public sealed class ToolOutputReleaseRegistryTests
{
    [Fact]
    public void Faulted_Dispose_Is_Observed_And_Logged()
    {
        var faultsBefore = ToolOutputReleaseRegistry.FaultsForTest;
        var completedBefore = ToolOutputReleaseRegistry.CompletedForTest;
        var row = new ToolRow("fault-1", "read_file", "read", "读取 a.cs");
        row.FullOutputStoreForTest.DisposeFaultForTest = new InvalidOperationException("injected-dispose-boom");

        row.Dispose();

        Assert.True(ToolOutputReleaseRegistry.WaitForPending(TimeSpan.FromSeconds(5), out var remaining),
            $"pending release not drained, remaining={remaining}");
        Assert.Equal(0, remaining);
        Assert.Equal(0, ToolOutputReleaseRegistry.PendingForTest);
        Assert.Equal(faultsBefore + 1, ToolOutputReleaseRegistry.FaultsForTest);
        Assert.True(ToolOutputReleaseRegistry.CompletedForTest >= completedBefore + 1);
        var log = ToolOutputReleaseRegistry.LastFaultLogForTest ?? "";
        Assert.Contains("injected-dispose-boom", log);
        Assert.Contains("fault-1", log);
    }

    [Fact]
    public async Task WaitForPending_Drains_To_Zero()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completedBefore = ToolOutputReleaseRegistry.CompletedForTest;
        ToolOutputReleaseRegistry.Track(tcs.Task, "test-drain");
        Assert.True(ToolOutputReleaseRegistry.PendingForTest >= 1);

        var waiter = Task.Run(() => ToolOutputReleaseRegistry.WaitForPending(TimeSpan.FromSeconds(5), out var remaining)
            ? remaining
            : -1);
        await Task.Delay(80);
        Assert.False(waiter.IsCompleted, "wait should block while release task pending");

        tcs.SetResult();
        Assert.Equal(0, await waiter);
        Assert.Equal(0, ToolOutputReleaseRegistry.PendingForTest);
        Assert.True(ToolOutputReleaseRegistry.CompletedForTest >= completedBefore + 1);
    }

    [Fact]
    public void WaitForPending_Timeout_Reports_Remaining()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ToolOutputReleaseRegistry.Track(tcs.Task, "test-timeout");

        var ok = ToolOutputReleaseRegistry.WaitForPending(TimeSpan.FromMilliseconds(30), out var remaining);

        Assert.False(ok);
        Assert.True(remaining >= 1, $"remaining={remaining}");
        tcs.SetResult();
        Assert.True(ToolOutputReleaseRegistry.WaitForPending(TimeSpan.FromSeconds(5), out var drained));
        Assert.Equal(0, drained);
        Assert.Equal(0, ToolOutputReleaseRegistry.PendingForTest);
    }

    [Fact]
    public void SpilledStoreDelete_IsTrackedAndDrained()
    {
        var dir = Path.Combine(Path.GetTempPath(), "coax-release-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var completedBefore = ToolOutputReleaseRegistry.CompletedForTest;
            var store = new ToolOutputStore(memoryLimit: 16, directory: dir);
            store.Set(new string('a', 40_000));
            Assert.NotNull(store.SpilledPath);

            store.Dispose();

            Assert.True(ToolOutputReleaseRegistry.WaitForPending(TimeSpan.FromSeconds(5), out var remaining),
                $"delete continuation not drained, remaining={remaining}");
            Assert.Equal(0, remaining);
            Assert.True(ToolOutputReleaseRegistry.CompletedForTest > completedBefore);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (Exception) { /* 测试清理 */ }
        }
    }

    [Fact]
    public void ProgramExitWait_DrainsPendingToolOutputReleases()
    {
        var row = new ToolRow("exit-1", "read_file", "read", "读取 b.cs");
        row.Dispose();

        Program.WaitForToolOutputReleases();

        Assert.Equal(0, ToolOutputReleaseRegistry.PendingForTest);
    }
}
