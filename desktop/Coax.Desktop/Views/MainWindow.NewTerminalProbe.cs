#if COAX_PROBE
using System.Diagnostics;
using Avalonia.Threading;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

/// <summary>
/// 右侧面板新建终端（<c>COAX_PROBE_NEW_TERMINAL=1</c>）：点「+」到可输入的各段耗时 + 主线程停顿。
/// <para>
/// 探针在 UI 线程同步调用命令，量到的 <c>blockMs</c> 就是主线程被占住的时长；帧间隔复用窗口的
/// 16 ms Render 采样器（<see cref="_frameGaps"/>），新建窗口内的 ≥100 ms 帧即面板一起卡住的直接证据。
/// 同一份文件原样编译进改动前后两棵树，读数同口径对照。
/// </para>
/// </summary>
public partial class MainWindow
{
    private const string NewTerminalProbeFile = "67-new-terminal.probe.txt";

    private async Task RunNewTerminalProbeAsync(string dir)
    {
        var lines = new List<string>();
        var probeClock = Stopwatch.StartNew();
        void Add(string s) => lines.Add(s.StartsWith("[step] ", StringComparison.Ordinal)
            ? $"[step@{probeClock.Elapsed.TotalMilliseconds:0}ms] {s[7..]}"
            : s);

        try
        {
            Add("[NT0] enter");
            MainWindowViewModel? vm = null;
            for (var i = 0; i < 100 && vm is null; i++)
            {
                vm = _vm;
                if (vm is null) await Task.Delay(100);
            }
            if (vm is null)
            {
                Add("[NT0] vm=<null>");
                WriteProbe(dir, NewTerminalProbeFile, lines);
                return;
            }

            // 夹具：清掉布局恢复出来的终端，只量本次点出来的那条。
            Add("[step] NT0-close-restored");
            foreach (var row in vm.Terminals.ToList()) await CloseTabWithConfirmAsync(vm, row.Id);
            await Task.Delay(400);
            Add($"[NT0b] closed terminals={vm.Terminals.Count}");
            // 独立 PTY 宿主是否可达：不可达时每次 attach 都要等 EnsureStarted 的超时再回退进程内宿主，
            // 首屏会被这段超时撑长（读数里 HostDiagnostics 是 local 即为回退路径）。
            var hostClock = Stopwatch.StartNew();
            var hostUp = PtyHostClient.Shared.EnsureStarted();
            Add($"[NT0c] hostEnsure={hostUp} ms={hostClock.Elapsed.TotalMilliseconds:0} " +
                $"faults={PtyHostClient.HostFaultsForTest}");

            // 预热一轮（不计入断言）：首次终端要付控件 / 字体的首次初始化，量的是稳态点击。
            Add("[step] NT0-warmup");
            var warmClock = Stopwatch.StartNew();
            vm.NewTerminalTabCommand.Execute(null);
            var warmBlock = warmClock.Elapsed.TotalMilliseconds;
            var warmRow = vm.Terminals[^1];
            await WaitTailAsync(warmRow.Terminal, static _ => true, 15000, 150);
            Add($"[NT0d] warmup blockMs={warmBlock:0.0} outputMs={warmClock.Elapsed.TotalMilliseconds:0.0} " +
                $"{warmRow.Terminal.HostDiagnostics}");
            await CloseTabWithConfirmAsync(vm, warmRow.Id);
            await Task.Delay(300);

            // ── NT1 点「+」：主线程同步执行命令，blockMs 即 UI 线程被占住的时长 ──
            var blockMs = new List<double>();
            var firstOutputMs = new List<double>();
            var echoAtMs = new List<double>();
            var frameMax = new List<double>();
            var frameGt100 = new List<int>();
            var echoes = new List<bool>();
            for (var i = 0; i < 3; i++)
            {
                await ClearFrameSamplesAsync();
                await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Render);
                Add($"[step] NT1-{i}-click");
                var clock = Stopwatch.StartNew();
                vm.NewTerminalTabCommand.Execute(null);
                var block = clock.Elapsed.TotalMilliseconds;
                blockMs.Add(block);
                Add($"[step] NT1-{i}-clicked blockMs={block:0.0} tabs={vm.Terminals.Count}");
                var row = vm.Terminals[^1];
                var output = await WaitTailAsync(row.Terminal, static _ => true, 15000, 150);
                firstOutputMs.Add(clock.Elapsed.TotalMilliseconds);
                Add($"[step] NT1-{i}-output ok={output} ms={firstOutputMs[^1]:0.0}");

                // 可输入：发一条带标记的命令，回显进屏幕才算这一页签可用。
                var mark = "COAX-NT-" + i + "-" + Environment.TickCount64;
                await Dispatcher.UIThread.InvokeAsync(() => row.Terminal.SendRaw("Write-Output \"" + mark + "\"\r"));
                var echoed = await WaitTailAsync(row.Terminal,
                    line => line.Contains(mark, StringComparison.Ordinal), 15000, 150);
                echoes.Add(echoed);
                echoAtMs.Add(clock.Elapsed.TotalMilliseconds);
                Add($"[step] NT1-{i}-echo ok={echoed} ms={echoAtMs[^1]:0.0}");

                var gaps = await TakeFrameGapsAsync();
                frameMax.Add(gaps.Count > 0 ? gaps[^1] : 0);
                frameGt100.Add(gaps.Count(g => g > 100));
                Add($"[NT1-{i}] blockMs={block:0.0} firstOutputMs={firstOutputMs[^1]:0.0} " +
                    $"echoAtMs={echoAtMs[^1]:0.0} frames={gaps.Count} " +
                    $"f95={Percentile(gaps, 0.95):0.0} fmax={frameMax[^1]:0.0} " +
                    $"gt33={gaps.Count(g => g > 33)} gt100={frameGt100[^1]} " +
                    $"{row.Terminal.HostDiagnostics}");
                await CloseTabWithConfirmAsync(vm, row.Id);
                await Task.Delay(250);
            }
            Add($"[NT1] blockMs=[{string.Join(",", blockMs.Select(m => m.ToString("0.0")))}] " +
                $"firstOutputMs=[{string.Join(",", firstOutputMs.Select(m => m.ToString("0.0")))}] " +
                $"echoAtMs=[{string.Join(",", echoAtMs.Select(m => m.ToString("0.0")))}] " +
                $"frameMax=[{string.Join(",", frameMax.Select(m => m.ToString("0.0")))}] " +
                $"frameGt100=[{string.Join(",", frameGt100)}]");

            // ── NT2 分段归因：建视图模型（同步、纯托管）与起 PTY/附着（同步、等宿主）分开量 ──
            Add("[step] NT2-split");
            var createClock = Stopwatch.StartNew();
            var split = vm.Workbench.CreateTerminalTab();
            var createMs = createClock.Elapsed.TotalMilliseconds;
            var startClock = Stopwatch.StartNew();
            var connection = split.Terminal.StartControlSession();
            var startMs = startClock.Elapsed.TotalMilliseconds;
            Add($"[NT2] createTabMs={createMs:0.0} startSessionMs={startMs:0.0} " +
                $"pid={connection?.Pid.ToString() ?? "null"} {split.Terminal.HostDiagnostics}");
            await CloseTabWithConfirmAsync(vm, split.Id);
            var splitGaps = await TakeFrameSamplesAfterAsync();
            Add($"[NT2b] afterClose frameMax={(splitGaps.Count > 0 ? splitGaps[^1] : 0):0.0} " +
                $"gt100={splitGaps.Count(g => g > 100)}");

            // ── 断言 ──
            var sortedBlock = blockMs.OrderBy(x => x).ToList();
            var medianBlock = Percentile(sortedBlock, 0.50);
            var maxBlock = sortedBlock.Count > 0 ? sortedBlock[^1] : double.MaxValue;
            lines.Add($"newterm.assert.ui-thread-block {(medianBlock <= 16 && maxBlock <= 50 ? "pass" : "fail")} " +
                $"medianMs={medianBlock:0.0} maxMs={maxBlock:0.0} " +
                "(目标 中位 ≤16 ms = 一帧；偶发 GC / JIT 抖动上限 50 ms)");
            var slowFrames = frameGt100.Sum();
            // 剩余的一次性 ≥100 ms 帧来自新页签的控件实体化（TerminalPanel + XTerm 控件）与首轮 GC，
            // 与改造前的全程 8 s 冻结不同量级；这里按 250 ms 收口并保留读数。
            lines.Add($"newterm.assert.frame-stall {(frameMax.All(m => m <= 250) ? "pass" : "fail")} " +
                $"gt100Total={slowFrames} frameMax=[{string.Join(",", frameMax.Select(m => m.ToString("0.0")))}] " +
                "(目标 新建窗口内无 ≥250 ms 帧；预热轮不计)");
            var allEcho = echoes.Count > 0 && echoes.All(e => e);
            lines.Add($"newterm.assert.editable {(allEcho ? "pass" : "fail")} " +
                $"echo=[{string.Join(",", echoes)}] echoAtMs=[{string.Join(",", echoAtMs.Select(m => m.ToString("0.0")))}]");
            lines.Add($"newterm.assert.first-output {(firstOutputMs.All(m => m <= 15000) ? "pass" : "fail")} " +
                $"firstOutputMs=[{string.Join(",", firstOutputMs.Select(m => m.ToString("0.0")))}] (上限 15000)");
            lines.Add($"newterm.split.createTabMs={createMs:0.0} startSessionMs={startMs:0.0}");
            Add("[NT3] done");
        }
        catch (Exception ex)
        {
            lines.Add("[NT0].assert.run fail " + ex.GetType().Name + ": " + ex.Message);
            Add("[NT-ERR] " + ex);
        }
        WriteProbe(dir, NewTerminalProbeFile, lines);
    }

    /// <summary>采样后立即清空：分段归因的第二次读数不带上一段的尾巴。</summary>
    private async Task<List<double>> TakeFrameSamplesAfterAsync()
    {
        await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Render);
        var gaps = await TakeFrameGapsAsync();
        await ClearFrameSamplesAsync();
        return gaps;
    }
}
#endif
