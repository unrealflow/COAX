using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// P0-5 commit gate: private commit alone must schedule compaction, and the cooldown must hold.
/// Shares the process-wide memory collection: these read process counters and submit finish-GC
/// requests (manual page-out is deleted).
/// </summary>
[Collection("hibernation-serial")]
public sealed class MemoryGuardCompactTests
{
    [Fact]
    public void CommitAloneSchedulesCompaction()
    {
        MemoryGuard.ResetCompactCooldownForTest();
        var commit = MemoryGuard.CommitCompactMbForTest;
        Assert.True(MemoryGuard.CompactDueForTest(commit + 1, 0, 0),
            "private commit over the gate must schedule compaction with gap=frag=0");
    }

    [Fact]
    public void CooldownBlocksRepeatedCompaction()
    {
        MemoryGuard.ResetCompactCooldownForTest();
        var commit = MemoryGuard.CommitCompactMbForTest;
        Assert.True(MemoryGuard.CompactDueForTest(commit + 1, 0, 0));
        MemoryGuard.MarkCompactCooldownForTest();
        Assert.False(MemoryGuard.CompactDueForTest(commit + 1, 0, 0),
            "a just-finished compaction must respect the cooldown");
        MemoryGuard.ResetCompactCooldownForTest();
    }

    [Fact]
    public void GapAndFragStillTrigger()
    {
        MemoryGuard.ResetCompactCooldownForTest();
        Assert.False(MemoryGuard.CompactDueForTest(0, 0, 0));
        var gapMb = MemoryGuard.GapCompactBytesForTest / (1024 * 1024);
        var fragMb = MemoryGuard.FragCompactBytesForTest / (1024 * 1024);
        Assert.True(MemoryGuard.CompactDueForTest(0, gapMb, 0));
        MemoryGuard.ResetCompactCooldownForTest();
        Assert.True(MemoryGuard.CompactDueForTest(0, 0, fragMb));
        MemoryGuard.ResetCompactCooldownForTest();
    }

    [Fact]
    public void CollectionRefreshAdvancesSampleVersion()
    {
        // after 必须来自 GC 后成功的新采样：版本号只在 EX2 读取成功时递增，
        // 失败时读数是旧值、版本号不动，本测试因此能区分「刷新成功」与「假绿」。
        var (before, after, beforeVersion, afterVersion, refreshed) = MemoryGuard.CollectOnceForTest();
        Assert.True(refreshed,
            "post-GC EX2 refresh must succeed; stale counters would make the version check blind");
        Assert.True(afterVersion > beforeVersion,
            $"after reading must be a fresh sample: version {beforeVersion} -> {afterVersion}");
        Assert.True(before.PrivateMb >= 0);
        Assert.True(after.PrivateMb >= 0);
        Assert.True(after.WsMb >= 0);
    }

    [Fact]
    public void CachedCountersSampleLazilyWithoutWorker()
    {
        // HibernationTests read these before MemoryGuard.Start(); a lazy first sample keeps them real.
        // Working set is observable but no longer trimmed: manual page-out is deleted by rule.
        Assert.True(MemoryGuard.PrivateMb > 0);
        Assert.True(MemoryGuard.WorkingSetMb >= 0);
    }
}
