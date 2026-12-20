#if COAX_PROBE
using System.Diagnostics;
using Avalonia.Threading;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

/// <summary>
/// 30 分钟稳定性（R7）：持续输出 + 每 30 s 采一次工作集 / 托管堆 / 帧时间，
/// 末尾给内存趋势与帧 P95，写入 <c>67-terminal-soak.probe.txt</c>。
/// <para>
/// 触发：<c>COAX_PROBE_TERMINAL_SOAK=1</c>（默认 30 分钟）或 <c>=分钟数</c>。
/// 帧间隔复用窗口的 16 ms Render 采样器（<see cref="_frameGaps"/>），与 §1.1 同口径。
/// </para>
/// </summary>
public partial class MainWindow
{
    private const string TerminalSoakFile = "67-terminal-soak.probe.txt";

    private async Task RunTerminalSoakProbeAsync(string dir)
    {
        var lines = new List<string>();
        // P1 启动骨架把 VM 构造排在 Opened 之后（App.OnFrameworkInitializationCompleted 的 Background Post），
        // 探针在 Opened 里同步拉起时 _vm 还没挂上：先等 VM 接管再取样（与其它探针的等待口径一致）。
        for (var i = 0; i < 200 && _vm is null; i++) await Task.Delay(50);
        var vm = _vm;
        var probePath = Path.Combine(dir, TerminalSoakFile);
        StreamWriter? trace = null;
        try
        {
            trace = new StreamWriter(
                new FileStream(probePath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite),
                System.Text.Encoding.UTF8) { AutoFlush = true };
        }
        catch (Exception) { /* 取证目录不可写时只保留内存行 */ }
        void Add(string s)
        {
            lines.Add(s);
            try { trace?.WriteLine(s); }
            catch (Exception) { /* 句柄关闭 */ }
        }
        if (vm is null)
        {
            Add("[SOAK0] vm=<null>");
            trace?.Dispose();
            return;
        }

        var minutes = int.TryParse(Environment.GetEnvironmentVariable("COAX_PROBE_TERMINAL_SOAK"), out var m)
            ? Math.Clamp(m, 1, 240)
            : 30;
        var duration = TimeSpan.FromMinutes(minutes);
        var tag = DateTime.Now.ToString("HHmmss");
        var process = Process.GetCurrentProcess();
        var managedBase = GC.GetTotalMemory(forceFullCollection: true);
        var wsBase = process.WorkingSet64;
        Add($"[SOAK0] minutes={minutes} pid={Environment.ProcessId} managedBaseMB={managedBase / 1048576.0:0.0} " +
            $"wsBaseMB={wsBase / 1048576.0:0.0}");

        // 先清掉布局恢复出来的终端，保证只有一条被测页签。
        foreach (var row in vm.Terminals.ToList())
            await Dispatcher.UIThread.InvokeAsync(() => vm.CloseTerminalTabCommand.Execute(row.Id));
        await Dispatcher.UIThread.InvokeAsync(() => vm.NewTerminalTabCommand.Execute(null));
        var term = vm.Terminals[^1].Terminal;
        await Dispatcher.UIThread.InvokeAsync(() => term.EnsureStarted());
        await WaitTailAsync(term, static _ => true, 15000, 20);
        var ready = "COAX-SOAK-READY-" + tag;
        await Dispatcher.UIThread.InvokeAsync(() => term.SendRaw("Write-Output \"" + ready + "\"\r"));
        await WaitTailAsync(term, line => line.Contains(ready, StringComparison.Ordinal), 15000, 20);

        // 持续输出：约 50 行/秒，30 分钟约 9 万行；回滚区按 5000 行上限裁剪，长期内存应保持平稳。
        await Dispatcher.UIThread.InvokeAsync(() => term.SendRaw(
            "$i=0; while($true){ $i++; Write-Output (\"COAX-SOAK-{0} {1}\" -f $i, ('x'*72)); Start-Sleep -Milliseconds 15 }\r"));

        var clock = Stopwatch.StartNew();
        var samples = new List<(double Min, double WsMB, double ManagedMB, double F95, int Frames, long Chars, int Rows)>();
        var index = 0;
        while (clock.Elapsed < duration)
        {
            await Task.Delay(TimeSpan.FromSeconds(30));
            await ClearFrameSamplesAsync();
            await Task.Delay(1000);
            var gaps = await TakeFrameGapsAsync();
            var managed = GC.GetTotalMemory(false) / 1048576.0;
            process.Refresh();
            var ws = process.WorkingSet64 / 1048576.0;
            var f95 = gaps.Count > 0 ? Percentile(gaps, 0.95) : 0;
            var chars = await Dispatcher.UIThread.InvokeAsync(() => term.StatsBytesIn);
            var rows = await Dispatcher.UIThread.InvokeAsync(() => term.Lines.Count);
            samples.Add((clock.Elapsed.TotalMinutes, ws, managed, f95, gaps.Count, chars, rows));
            index++;
            Add($"[SOAK{index}] t={clock.Elapsed.TotalMinutes:0.0}min wsMB={ws:0.0} managedMB={managed:0.0} " +
                $"wsDeltaMB={ws - wsBase / 1048576.0:0.0} f95={f95:0.0} frames={gaps.Count} " +
                $"gt33={gaps.Count(g => g > 33)} rows={rows} charsIn={chars}");
        }

        await Dispatcher.UIThread.InvokeAsync(() => term.SendRaw("\u0003"));
        await WaitQuietAsync(term, 600, 8000);
        await Task.Delay(500);
        process.Refresh();
        var wsEnd = process.WorkingSet64 / 1048576.0;
        var managedEnd = GC.GetTotalMemory(true) / 1048576.0;
        var maxWs = samples.Count == 0 ? wsEnd : samples.Max(s => s.WsMB);
        var maxDelta = Math.Max(maxWs, wsEnd) - wsBase / 1048576.0;

        // 预热：滚动区灌到 5000 行上限（50 行/秒约 100 s）之前，工作集随分配上升属启动成本，
        // 由 §1.1 单页签内存项（[TM7] 工作集前后差）单独衡量；「无增长趋势」从稳态样本算。
        var warm = samples.FindIndex(s => s.Rows >= 5000);
        var warmIdx = warm < 0 ? Math.Max(0, samples.Count - 1) : warm;
        var steady = samples.Skip(warmIdx).ToList();
        var steadyDelta = steady.Count == 0 ? 0 : steady.Max(s => s.WsMB) - steady[0].WsMB;
        var steadySlope = steady.Count >= 2
            ? (steady[^1].WsMB - steady[0].WsMB) / Math.Max(0.1, steady[^1].Min - steady[0].Min)
            : 0;
        var p95All = samples.Count == 0 ? 0 : samples.Average(s => s.F95);
        var verdict = steadyDelta <= 32 && steadySlope <= 2.0 ? "PASS" : "FAIL";
        Add($"[SOAK-END] durationMin={clock.Elapsed.TotalMinutes:0.0} samples={samples.Count} " +
            $"warmupEndMin={(steady.Count > 0 ? steady[0].Min : 0):0.0} steadySamples={steady.Count} " +
            $"wsEndMB={wsEnd:0.0} wsMaxMB={maxWs:0.0} wsDeltaFromBaseMB={maxDelta:0.0} " +
            $"steadyDeltaMB={steadyDelta:0.0} steadySlopeMBPerMin={steadySlope:0.00} " +
            $"managedEndMB={managedEnd:0.0} avgF95={p95All:0.0} charsIn={term.StatsBytesIn} " +
            $"(门槛：滚动区到上限后工作集漂移 ≤32 MB、斜率 ≤2 MB/min) RESULT: {verdict}");
        Add($"[SOAK-HOST] {term.HostDiagnostics}");
        trace?.Dispose();
        WriteProbe(dir, TerminalSoakFile, lines);
    }
}
#endif
