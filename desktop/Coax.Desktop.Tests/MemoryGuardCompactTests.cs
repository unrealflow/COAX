using Coax.Desktop.Services;
using Xunit;

using CollectionMode = System.GCCollectionMode;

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
    public void DefaultGatesStayInsideThe500MbPeakBudget()
    {
        // 2026-12-16：长回放默认 1024 MB 让路 → 全程 compact=0、privPeak 578 MB。
        // 默认门槛必须落在 500 MB 目标以内，否则回合中永远不会触发压缩。
        Assert.True(MemoryGuard.CommitCompactMbForTest <= 440,
            $"commit gate {MemoryGuard.CommitCompactMbForTest} MB exceeds the peak budget");
        Assert.True(MemoryGuard.BusyCompactPrivateMbForTest <= 430,
            $"busy gate {MemoryGuard.BusyCompactPrivateMbForTest} MB exceeds the peak budget");
        Assert.True(MemoryGuard.GapCompactBytesForTest / (1024 * 1024) <= 4);
        Assert.True(MemoryGuard.FragCompactBytesForTest / (1024 * 1024) <= 6);
    }

    [Fact]
    public void BusyDeferralReleasesAtTheGate()
    {
        var gate = MemoryGuard.BusyCompactPrivateMbForTest;
        Assert.True(MemoryGuard.DeferringCompactionForTest(gate - 1),
            "below the busy gate the turn keeps priority");
        Assert.False(MemoryGuard.DeferringCompactionForTest(gate),
            "at the busy gate compaction may interrupt the turn");
    }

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
    public void CommitTriggerRisesAboveThePostCompactBase()
    {
        // 2026-12-28 空闲日志：priv 稳定在 480–510 MB，压缩每 45 s 一次、gcPause 8 s/h。
        // 底座 490 MB 时提交触发线必须抬到 500 MB，否则整堆 gen2 会按固定 440 MB 线无限重复。
        try
        {
            MemoryGuard.ResetCompactCooldownForTest();
            MemoryGuard.SetCommitBaseMbForTest(490);
            Assert.Equal(500, MemoryGuard.CommitTriggerMbForTest);
            Assert.False(MemoryGuard.CompactDueForTest(499, 0, 0),
                "flat private commit below base + slack must not schedule another compaction");
            Assert.True(MemoryGuard.CompactDueForTest(500, 0, 0),
                "real growth past base + slack still schedules compaction");
            MemoryGuard.ResetCompactCooldownForTest();
            // 空段 / 碎片单独超线时不受提交底座影响。
            var gapMb = MemoryGuard.GapCompactBytesForTest / (1024 * 1024);
            Assert.True(MemoryGuard.CompactDueForTest(400, gapMb, 0));
        }
        finally
        {
            MemoryPolicy.ResetForTest();
            MemoryGuard.ResetCompactCooldownForTest();
        }
    }

    [Fact]
    public void GapAndFragStillTrigger()    {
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
    public void PauseInsideBudgetKeepsTheBaseInterval()
    {
        // 2026-12-16 回归：130–143 ms 的常见停顿在预算 150 ms 内，曾经因为只在
        // 「预算一半以内」复位而永久停在 60 s 间隔，回放峰值因此多攒 60 MB。
        const int budget = 150;
        Assert.Equal(0, MemoryGuard.NextPauseBackoff(1, 130, budget));
        Assert.Equal(0, MemoryGuard.NextPauseBackoff(2, 149, budget));
        Assert.Equal(1, MemoryGuard.NextPauseBackoff(0, 151, budget));
        Assert.Equal(1, MemoryGuard.NextPauseBackoff(0, 400, budget));
        Assert.Equal(2, MemoryGuard.NextPauseBackoff(1, 400, budget));
        Assert.Equal(2, MemoryGuard.NextPauseBackoff(2, 400, budget));
        var baseMs = MemoryGuard.CompactIntervalMsForTest(0, 0);
        Assert.Equal(baseMs * 2, MemoryGuard.CompactIntervalMsForTest(0, 1));
    }

    [Fact]
    public void CompactModeAvoidsAggressiveWithoutLohCompaction()
    {
        // 2026-12-16：`Aggressive` + `compacting:false` 在运行时抛 Argument_AggressiveGCRequiresCompacting，
        // 660 s 回放里 7 次压缩因此整段失败（压缩间隔被拖到批次末尾，privPeak 512 → 517）。
        Assert.Equal(CollectionMode.Aggressive, MemoryGuard.CompactMode(lohCompaction: true));
        Assert.Equal(CollectionMode.Forced, MemoryGuard.CompactMode(lohCompaction: false));
        Assert.Throws<ArgumentException>(() =>
            GC.Collect(GC.MaxGeneration, CollectionMode.Aggressive, blocking: true, compacting: false));
    }

    [Fact]
    public void EmergencyCompactWaitsOneFrameInsteadOfOneSecond()
    {
        // 2026-12-16：批次内布局间隔 25–125 ms，1 s 门槛把压缩推到回合结束（priv 489 → 505 MB）。
        var commit = MemoryGuard.CommitCompactMbForTest;
        Assert.Equal(1000, MemoryGuard.CompactIdleGateMsForTest(commit - 1));
        Assert.Equal(250, MemoryGuard.CompactIdleGateMsForTest(commit));
        Assert.Equal(250, MemoryGuard.CompactIdleGateMsForTest(commit + 60));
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
