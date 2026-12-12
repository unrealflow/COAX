using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// 进程级专用字节读数：并行用例的分配会串进 before/after 差值，本组独占运行。
/// </summary>
[CollectionDefinition("hibernation-serial", DisableParallelization = true)]
public sealed class HibernationSerialCollection
{
}

/// <summary>
/// F7: hibernation releases the transcript, wake reloads it from the archive, restores the draft,
/// and the release shows up as a managed-heap drop (in-process readings).
/// </summary>
[Collection("hibernation-serial")]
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
    /// F7 验收：真实会话流（约 2.4 MB 正文）休眠释放后托管堆下降；唤醒走 VM 命令同一条
    /// <see cref="MainWindowViewModel.RestoreAfterHibernationAsync"/>，从磁盘档案重载行并放回草稿。
    /// </summary>
    [Fact]
    public async Task WakeFromHibernation_ReloadsArchiveAndRestoresDraft()
    {
        var runtime = new SessionRuntime(new SynchronousUiDispatcher())
        {
            LocalId = "hib-heap",
            Session = null!,
        };

        // 驻留一段真实体量的正文：正文驻留托管堆，释放后才能看到托管堆下降。
        var line = new string('x', 8 * 1024);
        for (var i = 0; i < 1200; i++) runtime.Rows.Add(new AssistantRow($"{i:D4} {line}"));
        var rows = runtime.Rows.Count;
        Assert.True(rows >= 1200);

        var privateBefore = MemoryGuard.PrivateMb;
        var heapBefore = GC.GetTotalMemory(forceFullCollection: true);

        var snapshot = HibernationService.Enter("hib-heap", "draft from hibernation");
        runtime.ReleaseTranscriptForHibernation();
        Assert.Equal(rows, runtime.HibernationReleasedRows);
        Assert.Empty(runtime.Rows);
        // 归档是后台写链：等它落成再断言，否则 Count 还是 0（生产路径在唤醒时早已写完）。
        for (var i = 0; i < 200 && runtime.ArchivedRemaining == 0; i++) await Task.Delay(25);
        Assert.True(runtime.ArchivedRemaining > 0, "released rows must land in the disk archive");
        // 归档写链还在写盘时测进程提交，会把写缓冲算进来；先等它排空（生产路径同样在唤醒前写完）。
        await runtime.WhenArchiveSettledAsync();

        for (var i = 0; i < 3; i++)
        {
            System.Runtime.GCSettings.LargeObjectHeapCompactionMode =
                System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
        var privateAfter = MemoryGuard.PrivateMb;
        var heapAfter = GC.GetTotalMemory(forceFullCollection: true);

        Assert.True(snapshot.PrivateMb >= 0);
        // 托管堆下降是可归属断言；进程专用字节是共享量，只作观测、不设上限；手动换页已删除。
        // 释放的 1200 行正文约 9.8 MB，托管堆应拿到其中大部分。
        Assert.True(heapBefore - heapAfter >= 6 * 1024 * 1024,
            $"managed heap must drop: before={heapBefore} after={heapAfter}");
        Console.WriteLine($"F7 privateMb={privateBefore}->{privateAfter} " +
                          $"heapMb={heapBefore / (1024 * 1024)}->{heapAfter / (1024 * 1024)} rows={rows}");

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
