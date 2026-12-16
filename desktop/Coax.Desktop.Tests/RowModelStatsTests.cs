using System;
using System.Globalization;
using System.Linq;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>M8：每小时内存日志带行模型计数，读数来自 UI 线程的缓存。</summary>
public sealed class RowModelStatsTests
{
    [Fact]
    public void MemoryLogLine_CarriesRowModelFields()
    {
        var mem = new MemoryGuard.Snapshot(
            PrivateMb: 120, WsMb: 128, PwspMb: 100, CommittedBytes: 300_000_000,
            HeapBytes: 200_000_000, FragBytes: 10_000_000, GapBytes: 5_000_000,
            AllocBytes: 0, Faults: 42, AvailMb: 4096);
        var rows = new RowModelStats.Snapshot(
            Sessions: 3, Rows: 1_200, Chars: 4_500_000, ToolChars: 2_000_000,
            LedgerBytes: 1_200_000, Realized: 48);

        // 在非默认区域下生成：日志字段应逐字节一致，并且能按 InvariantCulture 解析。
        var saved = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ar-SA");
            var line = MemoryLog.BuildLine(new DateTime(2026, 12, 14, 13, 0, 0), mem, rows);

            Assert.StartsWith("2026-12-14 13:00:00\t", line);
            // 旧字段顺序不变，新字段只追加在尾部（日志解析按制表符切片）。
            Assert.EndsWith(
                "sessions=3\trows=1200\tchars=4500000\ttoolChars=2000000\tledgerBytes=1200000\trealized=48",
                line);

            var fields = line.Split('\t').Skip(1)
                .Select(pair => pair.Split('=', 2))
                .ToDictionary(pair => pair[0], pair => pair[1]);
            Assert.Equal(3, int.Parse(fields["sessions"], CultureInfo.InvariantCulture));
            Assert.Equal(1_200, int.Parse(fields["rows"], CultureInfo.InvariantCulture));
            Assert.Equal(4_500_000, long.Parse(fields["chars"], CultureInfo.InvariantCulture));
            Assert.Equal(2_000_000, long.Parse(fields["toolChars"], CultureInfo.InvariantCulture));
            Assert.Equal(1_200_000, long.Parse(fields["ledgerBytes"], CultureInfo.InvariantCulture));
            Assert.Equal(48, int.Parse(fields["realized"], CultureInfo.InvariantCulture));
        }
        finally
        {
            CultureInfo.CurrentCulture = saved;
        }
    }

    [Fact]
    public void Snapshot_RoundTripsThroughCache()
    {
        var snapshot = new RowModelStats.Snapshot(2, 40, 1234, 567, 890, 12);
        RowModelStats.Update(snapshot);
        Assert.Equal(snapshot, RowModelStats.Read());
    }

    [Fact]
    public void MemoryLogLine_CarriesDiagnosticFields()
    {
        var mem = new MemoryGuard.Snapshot(
            PrivateMb: 650, WsMb: 460, PwspMb: 340, CommittedBytes: 300_000_000,
            HeapBytes: 300_000_000, FragBytes: 3_000_000, GapBytes: 0,
            AllocBytes: 8L * 1024 * 1024 * 1024, Faults: 4_000_000, AvailMb: 24_000,
            PrivatePeakMb: 712, WsPeakMb: 790, Threads: 42, Handles: 1300,
            CpuSeconds: 321.5, Gc0: 120, Gc1: 3, Gc2: 1,
            IntervalPrivPeakMb: 720, LiveBytes: 400L * 1024 * 1024, GcPauseMs: 1200,
            CompactCount: 4, CompactGainMb: 28, CompactPauseMs: 96, CompactAgeSec: 600, Layouts: 1234);
        var rows = new RowModelStats.Snapshot(
            Sessions: 8, Rows: 1899, Chars: 4_924_650, ToolChars: 2_519_966,
            LedgerBytes: 6_196_304, Realized: 17,
            ToolRows: 640, ThoughtRows: 210, BatchRows: 35, OtherRows: 1014,
            BackgroundSessions: 5, BackgroundRows: 900,
            Terms: 3, TermLines: 4200,
            PendingRows: 12, PendingBytes: 3456, SpillBytes: 789, Spilling: 1,
            Stalls: 5, PendingAgeMs: 4321, DiffChars: 6500, TermChars: 123456,
            Applied: 5000, Enqueued: 5200,
            AppliedBytes: 45L * 1024 * 1024, TextUpdates: 120, ToolUpdates: 30,
            MetaUpdates: 12, CompactUpdates: 2, UiAllocBytes: 3L * 1024 * 1024 * 1024,
            MdRebuilds: 40, MdAllocBytes: 12L * 1024 * 1024,
            RowRealizes: 300, RowRealizeBytes: 20L * 1024 * 1024);

        var saved = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ar-SA");
            var line = MemoryLog.BuildLine(new DateTime(2026, 12, 16, 10, 0, 0), mem, rows, "12/438 96,80,64");

            var fields = line.Split('\t').Skip(1)
                .Select(pair => pair.Split('=', 2))
                .ToDictionary(pair => pair[0], pair => pair[1]);
            Assert.Equal("640", fields["toolRows"]);
            Assert.Equal("210", fields["thoughtRows"]);
            Assert.Equal("35", fields["batchRows"]);
            Assert.Equal("1014", fields["otherRows"]);
            Assert.Equal("5", fields["bgSessions"]);
            Assert.Equal("900", fields["bgRows"]);
            Assert.Equal("3", fields["terms"]);
            Assert.Equal("4200", fields["termLines"]);
            Assert.Equal("712", fields["privPeak"]);
            Assert.Equal("720", fields["privMax"]);
            Assert.Equal("790", fields["wsPeak"]);
            Assert.Equal("42", fields["threads"]);
            Assert.Equal("1300", fields["handles"]);
            Assert.Equal("321.5", fields["cpuSec"]);
            Assert.Equal("120/3/1", fields["gc"]);
            Assert.Equal("8192", fields["alloc"]);
            Assert.Equal("1200", fields["gcPause"]);
            Assert.Equal("1234", fields["layouts"]);
            Assert.Equal("400", fields["live"]);
            Assert.Equal("4", fields["compact"]);
            Assert.Equal("28", fields["lastGain"]);
            Assert.Equal("96", fields["lastPause"]);
            Assert.Equal("600", fields["lastAge"]);
            Assert.Equal("12", fields["pending"]);
            Assert.Equal("3456", fields["pendingBytes"]);
            Assert.Equal("789", fields["spillBytes"]);
            Assert.Equal("1", fields["spilling"]);
            Assert.Equal("5", fields["stalls"]);
            Assert.Equal("4321", fields["pendingAge"]);
            Assert.Equal("5000", fields["applied"]);
            Assert.Equal("5200", fields["enqueued"]);
            Assert.Equal("45", fields["appliedBytes"]);
            Assert.Equal("120", fields["updText"]);
            Assert.Equal("30", fields["updTool"]);
            Assert.Equal("12", fields["updMeta"]);
            Assert.Equal("2", fields["updCompact"]);
            Assert.Equal("3072", fields["allocUi"]);
            Assert.Equal("5120", fields["allocBg"]);
            Assert.Equal("40", fields["mdRebuilds"]);
            Assert.Equal("12", fields["mdAlloc"]);
            Assert.Equal("300", fields["rowRealizes"]);
            Assert.Equal("20", fields["rowRealize"]);
            Assert.Equal("6500", fields["diffChars"]);
            Assert.Equal("123456", fields["termChars"]);
            Assert.Equal("12/438 96,80,64", fields["big"]);
            Assert.Equal(MemoryLog.FormatVersion.ToString(CultureInfo.InvariantCulture), fields["logfmt"]);
            Assert.False(string.IsNullOrWhiteSpace(fields["ver"]));
            Assert.Contains(fields["form"], new[] { "il", "aot" });
            Assert.True(long.TryParse(fields["up"], out _));
            Assert.Equal(Environment.ProcessId.ToString(CultureInfo.InvariantCulture), fields["pid"]);
            Assert.Contains("/", fields["imgCache"]);
            Assert.Contains("/", fields["imgDecode"]);
        }
        finally
        {
            CultureInfo.CurrentCulture = saved;
        }
    }
}
