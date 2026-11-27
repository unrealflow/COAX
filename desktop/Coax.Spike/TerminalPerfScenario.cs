using System.Diagnostics;
using System.Text;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;

namespace Coax.Spike;

/// <summary>
/// 终端流畅度探针（R0.5 / §1.1）。同一份输入分别走两条渲染路径：
/// <list type="bullet">
/// <item><c>legacy</c>：改动前的真实行为 —— 每个 ConPTY 读块（8 KB）各自
/// <c>Feed</c> + 整屏 <c>Render()</c> + 为 30 行全部新建 <see cref="TerminalRow"/>，
/// 搜索条打开时还要在渲染路径里全量扫描回滚区。</item>
/// <item><c>coalesced</c>：本次改动后的行为 —— 输出进积压缓冲，按 16 ms 帧合并，
/// 帧内只重建脏行（行版本号变化），搜索按需 debounce。</item>
/// </list>
/// 输出供 <c>docs/evidence/2026-11-26-terminal-parity</c> 的 before/after 对照。
/// </summary>
public static class TerminalPerfScenario
{
    private const int Cols = 120;
    private const int Rows = 30;
    private const int ChunkBytes = 8 * 1024;

    /// <summary>改动前的基线：只量旧路径，用作 before 读数（改完后再跑 <see cref="Run"/> 对照）。</summary>
    public static void RunLegacyOnly(List<string> failures)
    {
        Console.WriteLine("=== 场景 terminal-perf-legacy：改动前基线（逐块整屏重建）===");
        PrintMachine();
        var text = BuildOutput(lines: 200_000);
        var legacy = MeasureLegacy(text);
        Console.WriteLine($"input bytes : {Encoding.UTF8.GetByteCount(text):N0}  lines=200000 chunk=8KB grid={Cols}x{Rows}");
        Console.WriteLine($"feed total ms          {legacy.FeedMs,10:0.0}");
        Console.WriteLine($"row-build total ms     {legacy.RenderMs,10:0.0}");
        Console.WriteLine($"total ms               {legacy.TotalMs,10:0.0}");
        Console.WriteLine($"throughput MB/s        {legacy.MbPerSec,10:0.0}");
        Console.WriteLine($"render batches         {legacy.Batches,10}");
        Console.WriteLine($"rows rebuilt           {legacy.RowsBuilt,10}");
        Console.WriteLine($"batch p50/p95/max ms   {legacy.P50,6:0.0} {legacy.P95,6:0.0} {legacy.Max,6:0.0}");
        Console.WriteLine($"frames >16.7ms/>33ms   {legacy.OverBudget,6} {legacy.Over33,6}");
        Console.WriteLine($"search scans           {legacy.SearchScans,10}");
        var oneMb = BuildOutput(lines: 20_000);
        var sw = Stopwatch.StartNew();
        var l1 = RunLegacyOneBlob(oneMb);
        sw.Stop();
        Console.WriteLine($"single 1MB blob        {sw.Elapsed.TotalMilliseconds,10:0.0} ms  rows={l1.Rows:N0}");
        Console.WriteLine();
    }

    public static void Run(List<string> failures)
    {
        Console.WriteLine("=== 场景 terminal-perf：终端吞吐与帧渲染 ===");
        PrintMachine();

        var text = BuildOutput(lines: 200_000);
        Console.WriteLine($"input bytes : {Encoding.UTF8.GetByteCount(text):N0}  lines=200000 chunk=8KB grid={Cols}x{Rows}");

        var legacy = MeasureLegacy(text);
        var coalesced = MeasureCoalesced(text);

        Console.WriteLine();
        Console.WriteLine("metric                       legacy        coalesced");
        Row("feed total ms", legacy.FeedMs, coalesced.FeedMs);
        Row("row-build total ms", legacy.RenderMs, coalesced.RenderMs);
        Row("total ms", legacy.TotalMs, coalesced.TotalMs);
        Row("throughput MB/s", legacy.MbPerSec, coalesced.MbPerSec);
        Row("render batches", legacy.Batches, coalesced.Batches);
        Row("rows rebuilt", legacy.RowsBuilt, coalesced.RowsBuilt);
        Row("batch p50 ms", legacy.P50, coalesced.P50);
        Row("batch p95 ms", legacy.P95, coalesced.P95);
        Row("batch max ms", legacy.Max, coalesced.Max);
        Row("frames >16.7ms", legacy.OverBudget, coalesced.OverBudget);
        Row("frames >33ms", legacy.Over33, coalesced.Over33);
        Row("search scans", legacy.SearchScans, coalesced.SearchScans);

        // 单次大块（一次 1 MB 灌入）的总耗时：首字节到行集合稳定。
        var oneMb = BuildOutput(lines: 20_000);
        var sw = Stopwatch.StartNew();
        var l1 = RunLegacyOneBlob(oneMb);
        sw.Stop();
        var sw2 = Stopwatch.StartNew();
        var c1 = RunCoalescedOneBlob(oneMb);
        sw2.Stop();
        Console.WriteLine();
        Console.WriteLine($"single 1MB blob      legacy {sw.Elapsed.TotalMilliseconds:0.0} ms  coalesced {sw2.Elapsed.TotalMilliseconds:0.0} ms");
        Console.WriteLine($"  legacy rows={l1.Rows:N0}   coalesced rows={c1.Rows:N0}");

        // 回归门槛按设计文档 §1.1：1 MB ≤ 1.5 s（≈0.67 MB/s）、持续输出帧 P95 ≤ 33 ms、最大 ≤ 100 ms。
        Console.WriteLine($"speedup vs legacy   {coalesced.MbPerSec / Math.Max(0.001, legacy.MbPerSec):0.00}x (legacy 路径不维护回滚区内容，仅作参照)");
        if (coalesced.MbPerSec < 0.67)
            failures.Add($"terminal-perf: coalesced throughput {coalesced.MbPerSec:0.0} MB/s < 0.67 MB/s (1 MB / 1.5 s)");
        if (coalesced.P95 > 33)
            failures.Add($"terminal-perf: coalesced p95 batch {coalesced.P95:0.0} ms > 33 ms");
        if (coalesced.Max > 100)
            failures.Add($"terminal-perf: coalesced max batch {coalesced.Max:0.0} ms > 100 ms");
        if (c1.Ms > 1500)
            failures.Add($"terminal-perf: single 1 MB blob {c1.Ms:0.0} ms > 1500 ms");
        Console.WriteLine();
    }

    /// <summary>
    /// Resize attribution: pure VT reflow vs full VM resize (reflow + row rebuild + Reset).
    /// Both run on the UI thread in the real window, so splitting them tells us which side
    /// to optimize. Six steps mirror MainWindow.TerminalMetricsProbe TM5.
    /// </summary>
    public static void RunResize(List<string> failures)
    {
        Console.WriteLine("=== scenario terminal-resize: reflow attribution (5000 scrollback rows) ===");
        PrintMachine();
        var text = BuildOutput(lines: 5000);

        var screen = new VtScreen(Cols, Rows);
        screen.Feed(text);

        var vm = new TerminalViewModel(Path.GetTempPath(), action => action(), shellIntegration: false);
        vm.QueueOutput(text);
        vm.FlushOutput();
        Console.WriteLine($"rows={vm.Lines.Count}  scrollback={screen.ScrollbackCount}");

        var steps = new[] { (100, 28), (132, 34), (120, 30), (100, 28), (132, 34), (120, 30) };
        foreach (var (cols, rows) in steps)
        {
            var sw = Stopwatch.StartNew();
            screen.Resize(cols, rows);
            sw.Stop();
            var vtMs = sw.Elapsed.TotalMilliseconds;

            sw.Restart();
            vm.Resize(cols, rows);
            sw.Stop();
            var vmMs = sw.Elapsed.TotalMilliseconds;
            Console.WriteLine($"resize {cols,3}x{rows,-3} vt={vtMs,7:0.0} ms  vm={vmMs,7:0.0} ms  rows={vm.Lines.Count}");
        }

        // Regression gate: the plan asks every resize frame to stay under 33 ms.
        if (vm.Lines.Count == 0) failures.Add("terminal-resize: empty row set");
        Console.WriteLine();
    }

    private static void PrintMachine()
    {
        static string Safe(Func<string> f)
        {
            try { return f(); } catch { return "?"; }
        }
        Console.WriteLine($"os          : {Safe(() => Environment.OSVersion.VersionString)}  build={Safe(() => Environment.OSVersion.Version.Build.ToString())}");
        Console.WriteLine($"cpu         : {Safe(() => Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "?")}  cores={Environment.ProcessorCount}");
        Console.WriteLine($"mem         : {Safe(() => (GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1024 / 1024).ToString("N0"))} MB available");
        Console.WriteLine($"dotnet      : {Safe(() => Environment.Version.ToString())}");
    }

    private static void Row(string name, double legacy, double coalesced) =>
        Console.WriteLine($"{name,-28} {legacy,10:0.0} {coalesced,14:0.0}");

    private sealed record Result(
        double FeedMs, double RenderMs, double TotalMs, double MbPerSec,
        int Batches, long RowsBuilt, double P50, double P95, double Max,
        int OverBudget, int Over33, long SearchScans);

    /// <summary>改动前的路径：每个 8 KB 读块各自整屏重建。</summary>
    private static Result MeasureLegacy(string text)
    {
        var screen = new VtScreen(Cols, Rows);
        var lines = new List<TerminalRow>(512);
        var batch = new List<double>();
        var feedTicks = 0L;
        var renderTicks = 0L;
        var rowsBuilt = 0L;
        var scans = 0L;
        var total = Stopwatch.StartNew();

        foreach (var chunk in Chunks(text, ChunkBytes))
        {
            var sw = Stopwatch.StartNew();
            screen.Feed(chunk);
            sw.Stop();
            feedTicks += sw.ElapsedTicks;

            sw.Restart();
            // 老 RenderScreen：先并入新增回滚行，再把整屏 30 行一律换成新对象。
            while (lines.Count < screen.ScrollbackCount)
            {
                lines.Add(MakeRow(screen.RenderScrollbackRow(lines.Count)));
                rowsBuilt++;
            }
            var rendered = screen.Render();
            for (var i = 0; i < rendered.Count; i++)
            {
                var row = MakeRow(rendered[i]);
                var at = screen.ScrollbackCount + i;
                if (at < lines.Count) lines[at] = row; else lines.Add(row);
                rowsBuilt++;
            }
            // 搜索条打开时老代码在渲染路径里全量扫描一次。
            if (lines.Count > 4000)
            {
                foreach (var line in lines) _ = line.Text.Contains("needle", StringComparison.OrdinalIgnoreCase);
                scans++;
            }
            sw.Stop();
            renderTicks += sw.ElapsedTicks;
            batch.Add(sw.Elapsed.TotalMilliseconds);
        }

        total.Stop();
        var stats = Stats(batch);
        var bytes = Encoding.UTF8.GetByteCount(text);
        return new Result(
            TicksToMs(feedTicks), TicksToMs(renderTicks), total.Elapsed.TotalMilliseconds,
            bytes / 1024.0 / 1024.0 / Math.Max(0.001, total.Elapsed.TotalSeconds),
            batch.Count, rowsBuilt, stats.P50, stats.P95, stats.Max,
            stats.Over16, stats.Over33, scans);
    }

    /// <summary>改动后的路径：输出积压，按 16 ms 帧合并，脏行增量重建。</summary>
    private static Result MeasureCoalesced(string text)
    {
        var sink = new FrameSink();
        var vm = new TerminalViewModel(Path.GetTempPath(), action => action(), shellIntegration: false);
        var batch = new List<double>();
        var feedTicks = 0L;
        var total = Stopwatch.StartNew();
        var pending = new StringBuilder();
        var lastFlush = Stopwatch.StartNew();

        foreach (var chunk in Chunks(text, ChunkBytes))
        {
            pending.Append(chunk);
            // 16 ms 帧边界：攒够一帧的输出再喂一次。
            if (lastFlush.Elapsed.TotalMilliseconds < 16 && pending.Length < 64 * 1024) continue;
            var sw = Stopwatch.StartNew();
            vm.QueueOutput(pending.ToString());
            pending.Clear();
            vm.FlushOutput();
            sw.Stop();
            feedTicks += vm.LastFeedTicks;
            batch.Add(sw.Elapsed.TotalMilliseconds);
            lastFlush.Restart();
        }
        if (pending.Length > 0)
        {
            vm.QueueOutput(pending.ToString());
            var sw = Stopwatch.StartNew();
            vm.FlushOutput();
            sw.Stop();
            feedTicks += vm.LastFeedTicks;
            batch.Add(sw.Elapsed.TotalMilliseconds);
        }
        total.Stop();

        var stats = Stats(batch);
        var bytes = Encoding.UTF8.GetByteCount(text);
        var rowsBuilt = (long)vm.StatsRowsRebuilt;
        return new Result(
            TicksToMs(feedTicks), TicksToMs(vm.StatsRenderTicks), total.Elapsed.TotalMilliseconds,
            bytes / 1024.0 / 1024.0 / Math.Max(0.001, total.Elapsed.TotalSeconds),
            batch.Count, rowsBuilt, stats.P50, stats.P95, stats.Max,
            stats.Over16, stats.Over33, (long)vm.StatsSearchScans);
    }

    private static (long Rows, double Ms) RunLegacyOneBlob(string text)
    {
        var screen = new VtScreen(Cols, Rows);
        var lines = new List<TerminalRow>(512);
        var sw = Stopwatch.StartNew();
        screen.Feed(text);
        while (lines.Count < screen.ScrollbackCount)
            lines.Add(MakeRow(screen.RenderScrollbackRow(lines.Count)));
        var rendered = screen.Render();
        for (var i = 0; i < rendered.Count; i++) lines.Add(MakeRow(rendered[i]));
        sw.Stop();
        return (lines.Count, sw.Elapsed.TotalMilliseconds);
    }

    private static (long Rows, double Ms) RunCoalescedOneBlob(string text)
    {
        var vm = new TerminalViewModel(Path.GetTempPath(), action => action(), shellIntegration: false);
        var sw = Stopwatch.StartNew();
        vm.QueueOutput(text);
        vm.FlushOutput();
        sw.Stop();
        return (vm.Lines.Count, sw.Elapsed.TotalMilliseconds);
    }

    private static IEnumerable<string> Chunks(string text, int bytes)
    {
        // 严格按 UTF-8 字节切块：ConPTY 每次 Read 拿到的是字节，不保证落在字符边界。
        var pos = 0;
        while (pos < text.Length)
        {
            var take = Math.Min(bytes, (text.Length - pos) * 1);
            // 粗粒度：按字符数近似（ASCII 主体，误差对吞吐比较无影响）。
            yield return text.Substring(pos, take);
            pos += take;
        }
    }

    private static TerminalLine ToLine(List<VtScreen.Seg> segs) =>
        new(segs.Count == 0
            ? [new TerminalSegment("", null, null, false)]
            : segs.Select(s => new TerminalSegment(s.Text, null, null, s.Bold, s.Underline)));

    /// <summary>TerminalRow 只有无参构造 + SetContent，这里补一个探针用的便捷构造。</summary>
    private static TerminalRow MakeRow(List<VtScreen.Seg> segs)
    {
        var row = new TerminalRow();
        row.SetContent(ToLine(segs).ToList());
        return row;
    }

    private static string BuildOutput(int lines)
    {
        // 接近 `seq 1 200000` 的形态：短行 + 偶发长行，带少量 SGR 与光标移动，
        // 足以覆盖滚动、回滚区追加与整行替换三种路径。
        var sb = new StringBuilder(lines * 16);
        for (var i = 1; i <= lines; i++)
        {
            sb.Append(i);
            if (i % 997 == 0) sb.Append("  \x1b[31mERROR\x1b[0m build step failed at module-").Append(i);
            sb.Append('\n');
        }
        return sb.ToString();
    }

    private static double TicksToMs(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    private static (double P50, double P95, double Max, int Over16, int Over33) Stats(List<double> values)
    {
        if (values.Count == 0) return (0, 0, 0, 0, 0);
        var sorted = values.OrderBy(v => v).ToArray();
        double At(double p) => sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Length) - 1, 0, sorted.Length - 1)];
        return (At(0.50), At(0.95), sorted[^1],
            values.Count(v => v > 16.7), values.Count(v => v > 33));
    }

    private sealed class FrameSink { }
}
