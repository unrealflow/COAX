using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// F7: hibernation releases the transcript, wake reloads it from the archive, restores the draft,
/// and the release is visible as a working-set drop (RSS / PrivateMb measured in-process).
/// </summary>
public sealed class HibernationTests
{
    [Fact]
    public void Release_DropsRows_AndWakeMarksRestored()
    {
        var runtime = new SessionRuntime(new SynchronousUiDispatcher())
        {
            LocalId = "hib-1",
            Session = null!,
        };
        runtime.Rows.Add(new UserRow("问题"));
        runtime.Rows.Add(new AssistantRow("回答"));

        runtime.ReleaseTranscriptForHibernation();

        Assert.True(runtime.HibernationReleased);
        Assert.Equal(2, runtime.HibernationReleasedRows);
        Assert.Empty(runtime.Rows);

        runtime.MarkTranscriptRestored();
        Assert.False(runtime.HibernationReleased);
    }

    /// <summary>
    /// F7 验收：真实会话流（约 2.4 MB 正文）休眠释放后工作集下降；唤醒走 VM 命令同一条
    /// <see cref="MainWindowViewModel.RestoreAfterHibernationAsync"/>，从磁盘档案重载行并放回草稿。
    /// </summary>
    [Fact]
    public async Task WakeFromHibernation_ReloadsArchiveAndRestoresDraft_WithWorkingSetDrop()
    {
        var runtime = new SessionRuntime(new SynchronousUiDispatcher())
        {
            LocalId = "hib-rss",
            Session = null!,
        };

        // 驻留一段真实体量的正文：正文页提交进工作集，释放后才能看到下降。
        var line = new string('x', 8 * 1024);
        for (var i = 0; i < 1200; i++) runtime.Rows.Add(new AssistantRow($"{i:D4} {line}"));
        var rows = runtime.Rows.Count;
        Assert.True(rows >= 1200);

        var workingSetBefore = MemoryGuard.WorkingSetMb;
        var privateBefore = MemoryGuard.PrivateMb;

        var snapshot = HibernationService.Enter("hib-rss", "draft from hibernation");
        runtime.ReleaseTranscriptForHibernation();
        Assert.Equal(rows, runtime.HibernationReleasedRows);
        Assert.Empty(runtime.Rows);
        // 归档是后台写链：等它落成再断言，否则 Count 还是 0（生产路径在唤醒时早已写完）。
        for (var i = 0; i < 200 && runtime.ArchivedRemaining == 0; i++) await Task.Delay(25);
        Assert.True(runtime.ArchivedRemaining > 0, "released rows must land in the disk archive");

        for (var i = 0; i < 3; i++)
        {
            System.Runtime.GCSettings.LargeObjectHeapCompactionMode =
                System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
        MemoryGuard.TrimWorkingSetNow("unit-test");
        var workingSetAfter = MemoryGuard.WorkingSetMb;
        var privateAfter = MemoryGuard.PrivateMb;

        Assert.True(snapshot.PrivateMb >= 0);
        // 私有提交的噪声来自归档写链的缓冲：允许少量增长，工作集（RSS）必须实质下降。
        Assert.True(privateAfter <= privateBefore + 8,
            $"PrivateMb must not grow beyond slack: before={privateBefore} after={privateAfter}");
        Assert.True(workingSetAfter < workingSetBefore,
            $"WorkingSet must drop: before={workingSetBefore} after={workingSetAfter}");
        Assert.True(workingSetBefore - workingSetAfter >= 8,
            $"WorkingSet drop too small: before={workingSetBefore} after={workingSetAfter} " +
            $"(privateMb {privateBefore}->{privateAfter})");
        Console.WriteLine($"F7 workingSetMb={workingSetBefore}->{workingSetAfter} " +
                          $"privateMb={privateBefore}->{privateAfter} rows={rows}");

        // 唤醒：与 WakeFromHibernationCommand 共用 RestoreAfterHibernationAsync。
        var reloaded = 0;
        var draft = await MainWindowViewModel.RestoreAfterHibernationAsync(runtime, async () =>
        {
            var page = await runtime.RevealArchivedAsync(400);
            reloaded = page.Count;
            Assert.NotEmpty(page);
        });

        Assert.Equal("draft from hibernation", draft);
        Assert.True(reloaded > 0, "wake must reload transcript rows from the archive");
        Assert.False(runtime.HibernationReleased);
        Assert.False(HibernationService.IsHibernating);
    }
}
