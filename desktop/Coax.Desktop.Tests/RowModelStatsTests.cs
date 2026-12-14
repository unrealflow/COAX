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
}
