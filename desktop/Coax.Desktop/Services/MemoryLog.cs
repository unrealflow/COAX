using System.Globalization;
using System.IO;

namespace Coax.Desktop.Services;

/// <summary>
/// 每小时一条的内存记录：进程启动后每满 1 小时写一行（不按整点，启动时不写）。
/// 落盘 <c>%LOCALAPPDATA%\Coax\logs\memory-yyyyMMdd.log</c>，只保留最近 3 天
/// （今天 / 昨天 / 前天），跨天时删掉更早的文件。
/// <c>COAX_MEM_LOG=0</c> 关闭；<c>COAX_MEM_LOG_DIR</c> 覆盖目录；
/// <c>COAX_MEM_LOG_INTERVAL_MS</c> 覆盖间隔（取证用，默认 3600000）。
/// 每行制表符分隔，单位 MB：<c>时间 ws= pwsp= priv= comm= heap= frag= gap= avail= faults=</c>，
/// 其中 <c>priv</c> 是专用字节（private commit），<c>pwsp=NA</c> 表示系统取不到专用工作集。
/// 行模型段（M8）追加 <c>sessions= rows= chars= toolChars= ledgerBytes= realized=</c>；
/// 这些读数来自 UI 线程按分钟刷新的 <see cref="RowModelStats"/> 缓存。
/// 尾段诊断字段：<c>toolRows / thoughtRows / batchRows / otherRows</c>、<c>bgSessions / bgRows</c>、
/// <c>terms / termLines / termChars</c>、<c>pending / pendingBytes / spillBytes / spilling / stalls / pendingAge</c>、
/// <c>applied / enqueued / appliedBytes / updText / updTool / updMeta / updCompact</c>、<c>diffChars</c>、<c>privPeak / privMax / wsPeak</c>（进程峰值与区间峰值）、
/// <c>threads / handles / cpuSec / gc=0/1/2 / gcPause / layouts / live / alloc / allocUi / allocBg / mdRebuilds / mdAlloc / rowRealizes / rowRealize / compact / lastGain / lastPause / lastAge</c>、
/// <c>imgCache=entries/MB/hits/misses</c>、<c>imgDecode=decodes/offscreen/evictions/holds/blocked</c>、
/// <c>big=个数/合计MB 各段</c>（含托管 LOH；仅 <c>COAX_MEM_DIAG=1</c> 时扫描，默认记 <c>off</c>）。
/// 每行尾部固定带 <c>logfmt=5 ver=&lt;ProductVersion&gt; form=aot|il up=&lt;秒&gt; pid=&lt;进程&gt;</c>：
/// 缺 <c>logfmt</c> 的行是 2026-12-16 之前的旧格式；跨版本对比先对齐 <c>ver</c> 与 <c>form</c>，
/// <c>up</c> 变小说明进程已重启。
/// </summary>
internal static class MemoryLog
{
    /// <summary>行格式版本：字段集合变化时递增。缺 <c>logfmt</c> 的行是 2026-12-16 之前的旧格式。</summary>
    internal const int FormatVersion = 5;

    private const long HourMs = 3_600_000;
    private const long Mb = 1024 * 1024;
    private const int KeepDays = 3;

    /// <summary>构建标识（ProductVersion，含 git 提交）；<c>form</c> 区分 AOT / IL。</summary>
    private static readonly string BuildVersion = ReadBuildVersion();
    private static readonly string RuntimeForm =
        System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported ? "il" : "aot";

    private static readonly bool Enabled = Environment.GetEnvironmentVariable("COAX_MEM_LOG") != "0";
    private static readonly string? Folder = ResolveFolder();
    private static readonly long IntervalMs = ResolveInterval();

    private static readonly object Gate = new();
    private static long _nextTicks;
    private static string _sweptDay = "";
    private static bool _broken;

    /// <summary>由 memory guard 的 250 ms 心跳调用；未到期时只是一次 TickCount 比较。</summary>
    public static void Tick()
    {
        if (!Enabled || Folder is null) return;
        var now = Environment.TickCount64;
        if (_nextTicks == 0)
        {
            // 启动时只排期，不写第一条：首次落盘发生在启动满 1 小时之后。
            SweepIfNewDay();
            _nextTicks = now + IntervalMs;
            return;
        }
        if (now < _nextTicks) return;
        // 从上次落盘再排下一跳，系统休眠跨过多个间隔时不补写历史。
        _nextTicks = now + IntervalMs;
        SweepIfNewDay();
        try { Append(MemoryGuard.ReadSnapshotForLog()); }
        catch { /* 记录失败不影响收口 */ }
    }

    private static void Append(MemoryGuard.Snapshot snapshot)
    {
        lock (Gate)
        {
            if (_broken) return;
            try
            {
                var now = DateTime.Now;
                Directory.CreateDirectory(Folder!);
                var path = Path.Combine(Folder!, $"memory-{now:yyyyMMdd}.log");
                File.AppendAllText(path, BuildLine(now, snapshot, RowModelStats.Read(),
                    MemoryGuard.BigPrivateRegionsSummary()) + Environment.NewLine);
            }
            catch
            {
                // 目录不可写时停在这一条，不再每小时重试。
                _broken = true;
            }
        }
    }

    /// <summary>一行日志（制表符分隔）：进程内存读数 + M8 行模型计数。</summary>
    /// <remarks>所有数值一律 <see cref="CultureInfo.InvariantCulture"/>：日志要跨区域可解析。</remarks>
    internal static string BuildLine(DateTime now, MemoryGuard.Snapshot snapshot, RowModelStats.Snapshot rowModel) =>
        BuildLine(now, snapshot, rowModel, bigRegions: null);

    /// <summary>同上，并在尾部追加 <c>big=</c>（≥16 MB 私有提交区段）与进程 / 图片缓存的旁证字段。</summary>
    internal static string BuildLine(DateTime now, MemoryGuard.Snapshot snapshot, RowModelStats.Snapshot rowModel,
        string? bigRegions)
    {
        var line = string.Join('\t',
            now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            $"ws={snapshot.WsMb.ToString(CultureInfo.InvariantCulture)}",
            $"pwsp={(snapshot.PwspMb < 0 ? "NA" : snapshot.PwspMb.ToString(CultureInfo.InvariantCulture))}",
            $"priv={snapshot.PrivateMb.ToString(CultureInfo.InvariantCulture)}",
            $"comm={(snapshot.CommittedBytes / Mb).ToString(CultureInfo.InvariantCulture)}",
            $"heap={(snapshot.HeapBytes / Mb).ToString(CultureInfo.InvariantCulture)}",
            $"frag={(snapshot.FragBytes / Mb).ToString(CultureInfo.InvariantCulture)}",
            $"gap={(snapshot.GapBytes / Mb).ToString(CultureInfo.InvariantCulture)}",
            $"avail={snapshot.AvailMb.ToString(CultureInfo.InvariantCulture)}",
            $"faults={snapshot.Faults.ToString(CultureInfo.InvariantCulture)}",
            $"sessions={rowModel.Sessions.ToString(CultureInfo.InvariantCulture)}",
            $"rows={rowModel.Rows.ToString(CultureInfo.InvariantCulture)}",
            $"chars={rowModel.Chars.ToString(CultureInfo.InvariantCulture)}",
            $"toolChars={rowModel.ToolChars.ToString(CultureInfo.InvariantCulture)}",
            $"ledgerBytes={rowModel.LedgerBytes.ToString(CultureInfo.InvariantCulture)}",
            $"realized={rowModel.Realized.ToString(CultureInfo.InvariantCulture)}");
        if (string.IsNullOrEmpty(bigRegions)) return line;

        var (hits, misses, entries, cacheBytes) = ImageDecoder.DescribeSharedCache();
        var (decodes, offscreen, evictions, holds, blocked) = ImageDecoder.DescribeOwnership();
        return string.Join('\t', line,
            $"toolRows={rowModel.ToolRows.ToString(CultureInfo.InvariantCulture)}",
            $"thoughtRows={rowModel.ThoughtRows.ToString(CultureInfo.InvariantCulture)}",
            $"batchRows={rowModel.BatchRows.ToString(CultureInfo.InvariantCulture)}",
            $"otherRows={rowModel.OtherRows.ToString(CultureInfo.InvariantCulture)}",
            $"bgSessions={rowModel.BackgroundSessions.ToString(CultureInfo.InvariantCulture)}",
            $"bgRows={rowModel.BackgroundRows.ToString(CultureInfo.InvariantCulture)}",
            $"terms={rowModel.Terms.ToString(CultureInfo.InvariantCulture)}",
            $"termLines={rowModel.TermLines.ToString(CultureInfo.InvariantCulture)}",
            $"termChars={rowModel.TermChars.ToString(CultureInfo.InvariantCulture)}",
            $"pending={rowModel.PendingRows.ToString(CultureInfo.InvariantCulture)}",
            $"pendingBytes={rowModel.PendingBytes.ToString(CultureInfo.InvariantCulture)}",
            $"spillBytes={rowModel.SpillBytes.ToString(CultureInfo.InvariantCulture)}",
            $"spilling={rowModel.Spilling.ToString(CultureInfo.InvariantCulture)}",
            $"stalls={rowModel.Stalls.ToString(CultureInfo.InvariantCulture)}",
            $"pendingAge={rowModel.PendingAgeMs.ToString(CultureInfo.InvariantCulture)}",
            $"applied={rowModel.Applied.ToString(CultureInfo.InvariantCulture)}",
            $"enqueued={rowModel.Enqueued.ToString(CultureInfo.InvariantCulture)}",
            $"appliedBytes={(rowModel.AppliedBytes / Mb).ToString(CultureInfo.InvariantCulture)}",
            $"updText={rowModel.TextUpdates.ToString(CultureInfo.InvariantCulture)}",
            $"updTool={rowModel.ToolUpdates.ToString(CultureInfo.InvariantCulture)}",
            $"updMeta={rowModel.MetaUpdates.ToString(CultureInfo.InvariantCulture)}",
            $"updCompact={rowModel.CompactUpdates.ToString(CultureInfo.InvariantCulture)}",
            $"diffChars={rowModel.DiffChars.ToString(CultureInfo.InvariantCulture)}",
            $"privPeak={snapshot.PrivatePeakMb.ToString(CultureInfo.InvariantCulture)}",
            $"privMax={snapshot.IntervalPrivPeakMb.ToString(CultureInfo.InvariantCulture)}",
            $"wsPeak={snapshot.WsPeakMb.ToString(CultureInfo.InvariantCulture)}",
            $"threads={snapshot.Threads.ToString(CultureInfo.InvariantCulture)}",
            $"handles={snapshot.Handles.ToString(CultureInfo.InvariantCulture)}",
            $"cpuSec={snapshot.CpuSeconds.ToString("0.0", CultureInfo.InvariantCulture)}",
            $"gc={snapshot.Gc0.ToString(CultureInfo.InvariantCulture)}/" +
            $"{snapshot.Gc1.ToString(CultureInfo.InvariantCulture)}/" +
            $"{snapshot.Gc2.ToString(CultureInfo.InvariantCulture)}",
            $"gcPause={snapshot.GcPauseMs.ToString("0", CultureInfo.InvariantCulture)}",
            $"layouts={snapshot.Layouts.ToString(CultureInfo.InvariantCulture)}",
            $"live={(snapshot.LiveBytes / Mb).ToString(CultureInfo.InvariantCulture)}",
            $"alloc={(snapshot.AllocBytes / Mb).ToString(CultureInfo.InvariantCulture)}",
            $"allocUi={(rowModel.UiAllocBytes / Mb).ToString(CultureInfo.InvariantCulture)}",
            $"allocBg={(Math.Max(0, snapshot.AllocBytes - rowModel.UiAllocBytes) / Mb).ToString(CultureInfo.InvariantCulture)}",
            $"mdRebuilds={rowModel.MdRebuilds.ToString(CultureInfo.InvariantCulture)}",
            $"mdAlloc={(rowModel.MdAllocBytes / Mb).ToString(CultureInfo.InvariantCulture)}",
            $"rowRealizes={rowModel.RowRealizes.ToString(CultureInfo.InvariantCulture)}",
            $"rowRealize={(rowModel.RowRealizeBytes / Mb).ToString(CultureInfo.InvariantCulture)}",
            $"compact={snapshot.CompactCount.ToString(CultureInfo.InvariantCulture)}",
            $"lastGain={snapshot.CompactGainMb.ToString(CultureInfo.InvariantCulture)}",
            $"lastPause={snapshot.CompactPauseMs.ToString(CultureInfo.InvariantCulture)}",
            $"lastAge={snapshot.CompactAgeSec.ToString(CultureInfo.InvariantCulture)}",
            $"imgCache={entries.ToString(CultureInfo.InvariantCulture)}/" +
            $"{(cacheBytes / Mb).ToString(CultureInfo.InvariantCulture)}/" +
            $"{hits.ToString(CultureInfo.InvariantCulture)}/{misses.ToString(CultureInfo.InvariantCulture)}",
            $"imgDecode={decodes.ToString(CultureInfo.InvariantCulture)}/" +
            $"{offscreen.ToString(CultureInfo.InvariantCulture)}/" +
            $"{evictions.ToString(CultureInfo.InvariantCulture)}/" +
            $"{holds.ToString(CultureInfo.InvariantCulture)}/" +
            $"{blocked.ToString(CultureInfo.InvariantCulture)}",
            $"big={bigRegions}",
            $"logfmt={FormatVersion.ToString(CultureInfo.InvariantCulture)}",
            $"ver={BuildVersion}",
            $"form={RuntimeForm}",
            $"up={UpSeconds.ToString(CultureInfo.InvariantCulture)}",
            $"pid={Environment.ProcessId.ToString(CultureInfo.InvariantCulture)}");
    }

    /// <summary>本进程启动以来的秒数：重启边界与「这条数据来自哪个实例」。</summary>
    private static long UpSeconds
    {
        get
        {
            try
            {
                using var process = System.Diagnostics.Process.GetCurrentProcess();
                return (long)Math.Max(0, (DateTime.Now - process.StartTime).TotalSeconds);
            }
            catch { return 0; }
        }
    }

    /// <summary>构建标识：ProductVersion（含 git 提交）；AOT 与 IL 都写在 exe 版本资源里。</summary>
    private static string ReadBuildVersion()
    {
        try
        {
            var path = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(path))
            {
                var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(path);
                var text = info.ProductVersion ?? info.FileVersion;
                if (!string.IsNullOrWhiteSpace(text)) return text;
            }
        }
        catch { }
        return "unknown";
    }

    /// <summary>每天最多扫一次目录：删掉日期早于「今天 - 2 天」的 memory-yyyyMMdd.log。</summary>
    private static void SweepIfNewDay()
    {
        var today = DateTime.Today;
        var key = today.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        if (key == _sweptDay) return;
        _sweptDay = key;
        try
        {
            if (!Directory.Exists(Folder)) return;
            var oldest = today.AddDays(-(KeepDays - 1));
            const string prefix = "memory-";
            foreach (var file in Directory.EnumerateFiles(Folder!, "memory-*.log"))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (name.Length != prefix.Length + 8 || !name.StartsWith(prefix, StringComparison.Ordinal))
                    continue;
                if (!DateTime.TryParseExact(name[prefix.Length..], "yyyyMMdd", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var day))
                    continue;
                if (day < oldest) File.Delete(file);
            }
        }
        catch
        {
            // 清理失败不拦记录：下次跨天再试。
        }
    }

    internal static string? ResolveFolder(string? envName = null)
    {
        try
        {
            var raw = Environment.GetEnvironmentVariable(envName ?? "COAX_MEM_LOG_DIR");
            if (!string.IsNullOrWhiteSpace(raw)) return Path.GetFullPath(raw);
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Coax", "logs");
        }
        catch
        {
            return null;
        }
    }

    private static long ResolveInterval()
    {
        var raw = Environment.GetEnvironmentVariable("COAX_MEM_LOG_INTERVAL_MS");
        return long.TryParse(raw, out var ms) ? Math.Clamp(ms, 1_000, 24 * HourMs) : HourMs;
    }
}
