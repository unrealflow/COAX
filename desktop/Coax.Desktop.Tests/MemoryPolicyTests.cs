using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// U-05：阈值单一来源（MemoryPolicy）与高成本诊断守卫。
/// 与 MemoryGuardCompactTests 同一串行集合，避免阈值覆盖影响其他内存用例。
/// </summary>
[Collection("hibernation-serial")]
public sealed class MemoryPolicyTests
{
    [Fact]
    public void ThresholdOverrides_AreReflected_AndResetRestoresDefaults()
    {
        MemoryPolicy.ResetForTest();
        try
        {
            var defaultCommit = MemoryGuard.CommitCompactMbForTest;
            var defaultBusy = MemoryGuard.BusyCompactPrivateMbForTest;
            var defaultGap = MemoryGuard.GapCompactBytesForTest;
            var defaultFrag = MemoryGuard.FragCompactBytesForTest;
            var defaultInterval = MemoryGuard.CompactIntervalMsForTest(0, 0);

            MemoryPolicy.CommitCompactMb = defaultCommit - 20;
            MemoryPolicy.BusyCompactMb = defaultBusy - 20;
            MemoryPolicy.GapCompactMb = 8;
            MemoryPolicy.FragCompactMb = 9;
            MemoryPolicy.CompactIntervalMs = 10_000;
            MemoryPolicy.LohCompactMb = 20;
            MemoryPolicy.CompactPauseBudgetMs = 200;

            Assert.Equal(defaultCommit - 20, MemoryGuard.CommitCompactMbForTest);
            Assert.Equal(defaultBusy - 20, MemoryGuard.BusyCompactPrivateMbForTest);
            Assert.Equal(8 * MemoryPolicy.Mb, MemoryGuard.GapCompactBytesForTest);
            Assert.Equal(9 * MemoryPolicy.Mb, MemoryGuard.FragCompactBytesForTest);
            Assert.Equal(10_000, MemoryGuard.CompactIntervalMsForTest(0, 0));
            Assert.True(MemoryGuard.DeferringCompactionForTest(defaultBusy - 21));
            Assert.False(MemoryGuard.DeferringCompactionForTest(defaultBusy - 20));
            Assert.Equal(20 * MemoryPolicy.Mb, MemoryPolicy.LohCompactBytes);
            Assert.Equal(200, MemoryPolicy.CompactPauseBudgetMs);
            Assert.False(MemoryGuard.CompactDueForTest(0, 0, 7));

            MemoryPolicy.ResetForTest();

            Assert.Equal(defaultCommit, MemoryGuard.CommitCompactMbForTest);
            Assert.Equal(defaultBusy, MemoryGuard.BusyCompactPrivateMbForTest);
            Assert.Equal(defaultGap, MemoryGuard.GapCompactBytesForTest);
            Assert.Equal(defaultFrag, MemoryGuard.FragCompactBytesForTest);
            Assert.Equal(defaultInterval, MemoryGuard.CompactIntervalMsForTest(0, 0));
            Assert.Equal(12 * MemoryPolicy.Mb, MemoryPolicy.LohCompactBytes);
            Assert.Equal(150, MemoryPolicy.CompactPauseBudgetMs);
            Assert.True(MemoryGuard.CompactDueForTest(0, 0, 7));
        }
        finally
        {
            MemoryPolicy.ResetForTest();
        }
    }

    [Fact]
    public void DiagnosticsDisabled_SkipsVirtualQueryScan()
    {
        MemoryPolicy.ResetForTest();
        try
        {
            MemoryGuard.DiagnosticsEnabled = false;
            var scans = MemoryGuard.BigRegionsScansForTest;
            Assert.Equal("off", MemoryGuard.BigPrivateRegionsSummary());
            Assert.Equal(scans, MemoryGuard.BigRegionsScansForTest);
            _ = MemoryGuard.Attribution();
            Assert.Equal(scans, MemoryGuard.BigRegionsScansForTest);

            MemoryGuard.DiagnosticsEnabled = true;
            _ = MemoryGuard.BigPrivateRegionsSummary();
            Assert.Equal(scans + 1, MemoryGuard.BigRegionsScansForTest);
        }
        finally
        {
            MemoryPolicy.ResetForTest();
        }
    }
}
