using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

/// <summary>
/// 终端 §1.1 指标的端到端取证（<c>COAX_PROBE_TERMINAL_METRICS=1</c>）：真实 ConPTY + 真实窗口，
/// 逐项量「键入回显 / 持续输出帧 / Ctrl+C / resize / 4 页签帧 / 搜索 / 内存 / 空闲 CPU」。
/// <para>
/// 同一份文件原样编译进改动前的工作树（HEAD），两棵树跑同一段脚本，得到同口径前后对照；
/// 因此这里只用 HEAD 已存在的符号（<c>TerminalViewModel.SendRaw/Resize/SearchText/FindNext</c>、
/// <c>vm.Terminals</c>、<c>_frameGaps</c> 采样器），不引用本轮新增 API。
/// </para>
/// <para>
/// 帧间隔来自既有的 16 ms Render 档采样器：16/32 是采样粒度的量化值，判读看 P95、max 与
/// &gt;33 ms 的帧数。键入回显是「按键 → VM 行文本出现该字符 → 一帧 Render 回调完成」的总时长，
/// 与实际可见延迟同口径（多一次 Render 派发，约 1 帧）。
/// </para>
/// </summary>
public partial class MainWindow
{
    private const string TerminalMetricsFile = "66-terminal-metrics.probe.txt";

    /// <summary>
    /// 空闲 CPU 采样窗口。设计文档 §1.1 的口径是「性能计数器 30 s 均值」；窗口短于 30 s 时
    /// <see cref="Process.TotalProcessorTime"/> 的 15.6 ms 时间片会让读数按 ±0.5% 量化，
    /// 2 s 窗口下 31 ms 就报 1.56%，无法区分真占用和测量粒度。
    /// </summary>
    private const int IdleWindowMs = 30_000;

    private async Task RunTerminalMetricsProbeAsync(string dir)
    {
        var lines = new List<string>();
        var vm = _vm;
        var probePath = Path.Combine(dir, TerminalMetricsFile);
        // 逐条落盘：探针是长流程，卡在哪一段要能从文件里直接看出来。
        // 用一条常开的流（AutoFlush）而不是每条 AppendAllText：反复开关句柄在取证目录上会卡住。
        StreamWriter? trace = null;
        try
        {
            trace = new StreamWriter(
                new FileStream(probePath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite),
                System.Text.Encoding.UTF8) { AutoFlush = true };
        }
        catch (Exception) { /* 取证目录不可写时只保留内存行 */ }
        var lastProgress = Environment.TickCount64;
        var probeClock = Stopwatch.StartNew();
        void Add(string s)
        {
            // 步骤行带上探针内耗时：挂 30 s 时能直接看出是哪一步付的钱（2026-11-27 round5：
            // 发布包首次运行 TM1 报 49.9 s，没有时间戳就无法区分「PTY 创建卡住」和「等首屏输出」）。
            if (s.StartsWith("[step] ", StringComparison.Ordinal))
                s = $"[step@{probeClock.Elapsed.TotalMilliseconds:0}ms] {s[7..]}";
            lines.Add(s);
            Interlocked.Exchange(ref lastProgress, Environment.TickCount64);
            try { trace?.WriteLine(s); }
            catch (Exception) { /* 磁盘满 / 句柄关闭 */ }
        }
        // 看门狗：某一步挂死在 await 上时进程会一直不动。120 s 无新行就落盘并强制退出，
        // 让 run.ps1 拿到退出码、把「卡在哪一步」留在取证里，不用等人发现。
        _ = Task.Run(async () =>
        {
            while (true)
            {
                await Task.Delay(5000);
                if (Environment.TickCount64 - Interlocked.Read(ref lastProgress) < 120_000) continue;
                try
                {
                    trace?.WriteLine("[TM-WATCHDOG] 120s 无进展，强制退出");
                    trace?.Flush();
                }
                catch (Exception) { /* 已关闭 */ }
                Environment.Exit(79);
            }
        });
        if (vm is null)
        {
            Add("[TM0] vm=<null>");
            WriteProbe(dir, TerminalMetricsFile, lines);
            trace?.Dispose();
            return;
        }
        Add("[TM0] enter");

        var tag = Environment.TickCount64.ToString();
        try
        {
            // ── 夹具：清掉布局恢复出来的终端，只量本次点出来的 ──
            Add("[step] T0-close-restored");
            foreach (var row in vm.Terminals.ToList()) await CloseTabWithConfirmAsync(vm, row.Id);
            await Task.Delay(200);
            Add($"[TM0b] closed terminals={vm.Terminals.Count}");
            // 内存基线：没有任何终端时的托管堆 + 进程工作集。§1.1 的判据是「进程工作集前后差」，
            // 托管堆只作回滚数据占用的旁观量。
            Add("[step] T0-membase");
            var memBase = await ManagedMbAsync();
            var wsBase = Process.GetCurrentProcess().WorkingSet64 / (1024.0 * 1024.0);
            Add($"[TM0c] memBase={memBase:0.0} workingSetBaseMB={wsBase:0.0}");
            // 零页签空闲基线：判断空闲 CPU 是终端带来的还是应用本身的常驻循环。
            // 空态氛围动画（呼吸 3 轮 / 虚线环 1 轮 12 s）要先收敛，否则量到的是动画重绘而不是稳态。
            Add("[step] T0-idle-zero");
            await Task.Delay(13000);
            var idleZero = await MeasureIdleCpuAsync(IdleWindowMs);
            Add($"[TM0d] idleCpu zeroTabs oneCorePct={idleZero / IdleWindowMs * 100:0.00}% " +
                $"(窗口 {IdleWindowMs} ms；已等空态动画收敛)");

            // ── T1 冷启 / 热启：点「+」到首屏文本出现 ──
            Add("[step] T1-create-first");
            var coldClock = Stopwatch.StartNew();
            await Dispatcher.UIThread.InvokeAsync(() => vm.NewTerminalTabCommand.Execute(null));
            Add($"[step] T1-created tabs={vm.Terminals.Count}");
            var first = vm.Terminals[^1];
            await Dispatcher.UIThread.InvokeAsync(() => first.Terminal.EnsureStarted());
            // 拆成「建立 PTY」与「等到首屏输出」两段：前者卡住多是 ConPTY / 原生库首次装载，
            // 后者才是 shell 启动与提示符绘制。
            var coldStartMs = coldClock.Elapsed.TotalMilliseconds;
            Add($"[step] T1-started {first.Terminal.HostDiagnostics}");
            await WaitTailAsync(first.Terminal, static _ => true, 15000, 20);
            Add("[step] T1-first-output");
            var coldMs = coldClock.Elapsed.TotalMilliseconds;
            var warmMs = new List<double>();
            var warmStartMs = new List<double>();
            for (var i = 0; i < 2; i++)
            {
                Add($"[step] T1-warm-{i}-create");
                var clock = Stopwatch.StartNew();
                await Dispatcher.UIThread.InvokeAsync(() => vm.NewTerminalTabCommand.Execute(null));
                Add($"[step] T1-warm-{i}-created");
                var row = vm.Terminals[^1];
                await Dispatcher.UIThread.InvokeAsync(() => row.Terminal.EnsureStarted());
                warmStartMs.Add(clock.Elapsed.TotalMilliseconds);
                Add($"[step] T1-warm-{i}-started {row.Terminal.HostDiagnostics}");
                await WaitTailAsync(row.Terminal, static _ => true, 15000, 20);
                Add($"[step] T1-warm-{i}-output");
                warmMs.Add(clock.Elapsed.TotalMilliseconds);
                await CloseTabWithConfirmAsync(vm, row.Id);
                Add($"[step] T1-warm-{i}-closed tabs={vm.Terminals.Count} {row.Terminal.HostDiagnostics}");
                await Task.Delay(150);
            }
            Add($"[TM1] coldMs={coldMs:0.0} coldStartMs={coldStartMs:0.0} (目标 ≤800) " +
                $"warmMs=[{string.Join(",", warmMs.Select(m => m.ToString("0.0")))}] " +
                $"warmStartMs=[{string.Join(",", warmStartMs.Select(m => m.ToString("0.0")))}] (目标 ≤400) " +
                first.Terminal.HostDiagnostics);

            // 健壮性夹具：把被测页签切到前台。键入回显 / 滚动只对可见页签成立
            // （后台页签按 R7 只做 4 Hz 行集合同步，量到的是节流间隔）。
            await Dispatcher.UIThread.InvokeAsync(() => vm.SelectDetailsTabCommand.Execute(first.Id));
            await Task.Delay(300);

            // 键入回显只量「shell 已进入提示符循环」之后的按键：首行输出可能只是 banner，
            // PSReadLine 尚未接管时按键会被 shell 缓冲，量到的就成了启动延迟而不是回显。
            var readyMark = "COAX-READY-" + tag;
            await Dispatcher.UIThread.InvokeAsync(() =>
                first.Terminal.SendRaw("Write-Output \"" + readyMark + "\"\r"));
            await WaitTailAsync(first.Terminal,
                line => line.Contains(readyMark, StringComparison.Ordinal), 15000, 20);

            // ── T2 键入回显：逐字符键入 → 行集合更新出该字符 → Render 帧完成 ──
            // 用 CollectionChanged 触发而不是轮询：轮询会以更高优先级的回调把应用的刷新路径挤在后面，
            // 量出来的是测量器的开销。
            // 52 个字符：n=52 时 P95 取第 50 个样本，单次 GC 抖动不会直接把 P95 顶成最大值。
            // 偶发输入停摆（曾见第 31 字符起连续超时、随后 T3 又正常）单独记一行并整体重试一趟：
            // 停摆时的 pending / writeErr 是判断「PTY 写入丢了」还是「输出没回屏」的直接证据。
            const string typing = "coax-echo-probe-0123456789-abcdefghijklmnopqrstuvwxyz";
            Add("[step] T2-typing");
            var echoMs = new List<double>();
            var typed = "";
            var echoAttempts = 0;
            while (typed.Length < typing.Length && echoAttempts < 2)
            {
                echoAttempts++;
                echoMs.Clear();
                typed = "";
                if (echoAttempts > 1)
                {
                    // 清屏后再打：上一趟的半截输入还留在屏上，Contains 会命中旧行把耗时量成 0。
                    await Dispatcher.UIThread.InvokeAsync(() => first.Terminal.SendRaw("\u0003"));
                    await Task.Delay(300);
                    await Dispatcher.UIThread.InvokeAsync(() => first.Terminal.SendRaw("Clear-Host\r"));
                    await Task.Delay(400);
                }
                for (var i = 0; i < typing.Length; i++)
                {
                    typed += typing[i];
                    var ms = await TypeEchoAsync(first.Terminal, typing[i].ToString(), typed);
                    echoMs.Add(ms);
                    if (ms < 1499)
                    {
                        await Task.Delay(25);
                        continue;
                    }
                    Add($"[TM2s] echo stall char={i} attempt={echoAttempts} " +
                        $"pending={first.Terminal.PendingChars} rows={first.Terminal.Lines.Count} " +
                        $"{first.Terminal.HostDiagnostics}");
                    var stallPlain = await Dispatcher.UIThread.InvokeAsync(() => first.Terminal.PlainText);
                    var stallHash = stallPlain.GetHashCode();
                    var stallTail = stallPlain.Length <= 400 ? stallPlain : stallPlain[^400..];
                    Add($"[TM2s3] grid={first.Terminal.GridText} plainLen={stallPlain.Length} hash={stallHash} " +
                        $"tailOfTyped='{(typed.Length > 4 ? typed[^4..] : typed)}' " +
                        $"suffixHit={stallPlain.Contains(typed.Length > 4 ? typed[^4..] : typed, StringComparison.Ordinal)} " +
                        $"plainTail=[{stallTail.Replace("\n", " | ")}]");
                    // Lines 是渲染层缓存的投影；SnapshotText(false,...) 直接读 VtScreen 当前可见屏。
                    // 两者不一致 = 行集合没跟上屏幕（渲染缓存脏标记问题），不是 shell 没回显。
                    var visible = await Dispatcher.UIThread.InvokeAsync(
                        () => first.Terminal.SnapshotText(includeScrollback: false, 40, 8000).Text);
                    var visibleTail = visible.Length <= 300 ? visible : visible[^300..];
                    Add($"[TM2s4] screenHasTyped={visible.Contains(typed, StringComparison.Ordinal)} " +
                        $"cursorLine={first.Terminal.CursorLineIndex} cursorCol={first.Terminal.CursorColumn} " +
                        $"visibleTail=[{visibleTail.Replace("\n", " | ")}]");
                    var aliveMark = "COAX-ECHO-ALIVE-" + echoAttempts + "-" + tag;
                    await Dispatcher.UIThread.InvokeAsync(() => first.Terminal.SendRaw("\u0003"));
                    await Task.Delay(200);
                    await Dispatcher.UIThread.InvokeAsync(() =>
                        first.Terminal.SendRaw("Write-Output " + aliveMark + "\r"));
                    var alive = await WaitTailAsync(first.Terminal,
                        line => line.Contains(aliveMark, StringComparison.Ordinal), 5000, 20);
                    Add($"[TM2s2] echo alive={alive} {first.Terminal.HostDiagnostics}");
                    break;
                }
            }
            var echoSorted = echoMs.OrderBy(x => x).ToList();
            Add($"[TM2] typeEcho chars={echoMs.Count}/{typing.Length} attempts={echoAttempts} " +
                $"p50={Percentile(echoSorted, 0.50):0.0} " +
                $"p95={Percentile(echoSorted, 0.95):0.0} max={(echoSorted.Count > 0 ? echoSorted[^1] : 0):0.0} " +
                $"ms (目标 P50 ≤30 / P95 ≤80) samples=[{string.Join(",", echoMs.Select(m => m.ToString("0.0")))}]");
            // 诊断：回显测量失败时，尾行里到底有没有刚敲的文本。
            Add($"[TM2d] grid={first.Terminal.GridText} rows={first.Terminal.BufferRowCount} typed='{typed}' " +
                $"hit={await Dispatcher.UIThread.InvokeAsync(() => first.Terminal.PlainText.Replace("\n", "").Contains(typed, StringComparison.Ordinal))} " +
                $"tail=[{await Dispatcher.UIThread.InvokeAsync(() => TailText(first.Terminal, 4))}]");
            // 清掉半截输入行，避免它混进后面的输出。
            await Dispatcher.UIThread.InvokeAsync(() => first.Terminal.SendRaw("\u0003"));

            // ── T3 大输出总耗时：1 MB 文本（5000 行 × ~212 字符）到行集合稳定 ──
            Add("[step] T3-bulk-1mb");
            await ClearFrameSamplesAsync();
            var bulkBytes0 = first.Terminal.StatsBytesIn;
            var bulkClock = Stopwatch.StartNew();
            await Dispatcher.UIThread.InvokeAsync(() =>
                first.Terminal.SendRaw("1..5000 | ForEach-Object { \"COAX-B-$_ \" + ('x' * 200) }\r"));
            var bulkDone = await WaitTailAsync(first.Terminal,
                line => line.Contains("COAX-B-5000", StringComparison.Ordinal), 120000, 100);
            var bulkMs = bulkClock.Elapsed.TotalMilliseconds;
            await Task.Delay(400);
            var gaps = await TakeFrameGapsAsync();
            var gapsTick = await TakeFrameGapsTickAsync();
            Add($"[TM3] bulk1MB lines=5000 charsIn={first.Terminal.StatsBytesIn - bulkBytes0} done={bulkDone} " +
                $"totalMs={bulkMs:0} rows={first.Terminal.BufferRowCount} " +
                $"frames={gaps.Count} f50={Percentile(gaps, 0.50):0.0} f95={Percentile(gaps, 0.95):0.0} " +
                $"fmax={(gaps.Count > 0 ? gaps[^1] : 0):0.0} gt33={gaps.Count(g => g > 33)} " +
                $"gt100={gaps.Count(g => g > 100)} " +
                $"tickF95={Percentile(gapsTick, 0.95):0} " +
                $"(目标 total ≤1500 ms；帧 f95 ≤33、max ≤100)");
            // 旁观量：最后一次 Feed（一次 Flush 解析的整批）与累计渲染耗时，判断帧间隔是被解析还是被渲染吃掉。
            Add($"[TM3b] lastOutputAgeMs={Environment.TickCount64 - first.Terminal.LastOutputTicks} " +
                $"lastFeedMs={first.Terminal.LastFeedTicks * 1000.0 / Stopwatch.Frequency:0.0} " +
                $"statsFrames={first.Terminal.StatsFrames} " +
                $"statsRenderMs={first.Terminal.StatsRenderTicks * 1000.0 / Stopwatch.Frequency:0.0} " +
                $"statsRebuilt={first.Terminal.StatsRowsRebuilt} pending={first.Terminal.PendingChars}");

            // ── T3s 持续输出帧：pwsh 不停刷屏 10 s，期间逐帧采窗口帧间隔 ──
            // 口径对齐 §1.1「seq 1 200000 或 yes 持续 10 s」：命令自限 14 s，采样窗口 10.5 s，
            // 之后 Ctrl+C 收尾。帧间隔来自 16 ms Render 档采样器（16/32 是量化值，判读 P95/max/gt33）。
            Add("[step] T3s-sustained-10s");
            await ClearFrameSamplesAsync();
            await Dispatcher.UIThread.InvokeAsync(() => first.Terminal.ResetRenderPeak());
            var sustFrames0 = first.Terminal.StatsFrames;
            var sustRender0 = first.Terminal.StatsRenderTicks;
            var sustBytes0 = first.Terminal.StatsBytesIn;
            // 帧间隔超 100 ms 时，要能分清是「这一帧渲染慢」还是「线程被 GC 占住」：
            // 同时记渲染峰值与本窗口的 GC 暂停累计（.NET 7+ 的 GetTotalPauseDuration）。
            var gcPause0 = GC.GetTotalPauseDuration();
            var alloc0 = GC.GetTotalAllocatedBytes();
            var allocFeed0 = first.Terminal.StatsAllocFeed;
            var allocRender0 = first.Terminal.StatsAllocRender;
            var gen00 = GC.CollectionCount(0);
            var gen10 = GC.CollectionCount(1);
            var gen20 = GC.CollectionCount(2);
            await Dispatcher.UIThread.InvokeAsync(() =>
                first.Terminal.SendRaw(
                    "$sw=[Diagnostics.Stopwatch]::StartNew(); $i=0; while($sw.ElapsedMilliseconds -lt 14000)" +
                    "{$i++; \"COAX-SUST-$i\"}\r"));
            await Task.Delay(10_500);
            var sustGaps = await TakeFrameGapsAsync();
            var sustGapsTick = await TakeFrameGapsTickAsync();
            await Dispatcher.UIThread.InvokeAsync(() => first.Terminal.SendRaw("\u0003"));
            await WaitQuietAsync(first.Terminal, 400, 8000);
            Add($"[TM3s] sustained windowMs=10500 frames={sustGaps.Count} " +
                $"f50={Percentile(sustGaps, 0.50):0.0} f95={Percentile(sustGaps, 0.95):0.0} " +
                $"fmax={(sustGaps.Count > 0 ? sustGaps[^1] : 0):0.0} gt33={sustGaps.Count(g => g > 33)} " +
                $"gt100={sustGaps.Count(g => g > 100)} " +
                $"tickF95={Percentile(sustGapsTick, 0.95):0} " +
                $"tickMax={(sustGapsTick.Count > 0 ? sustGapsTick[^1] : 0):0} " +
                $"tickGt33={sustGapsTick.Count(g => g > 33)} " +
                $"renderBatches={first.Terminal.StatsFrames - sustFrames0} " +
                $"renderMs={(first.Terminal.StatsRenderTicks - sustRender0) * 1000.0 / Stopwatch.Frequency:0.0} " +
                $"renderMaxMs={first.Terminal.StatsMaxRenderTicks * 1000.0 / Stopwatch.Frequency:0.0} " +
                $"slowRenders={first.Terminal.StatsSlowRenders} " +
                $"gcPauseMs={(GC.GetTotalPauseDuration() - gcPause0).TotalMilliseconds:0.0} " +
                $"allocMB={(GC.GetTotalAllocatedBytes() - alloc0) / (1024.0 * 1024.0):0.0} " +
                $"allocFeedMB={(first.Terminal.StatsAllocFeed - allocFeed0) / (1024.0 * 1024.0):0.0} " +
                $"allocRenderMB={(first.Terminal.StatsAllocRender - allocRender0) / (1024.0 * 1024.0):0.0} " +
                $"gen0={GC.CollectionCount(0) - gen00} gen1={GC.CollectionCount(1) - gen10} " +
                $"gen2={GC.CollectionCount(2) - gen20} " +
                $"charsIn={first.Terminal.StatsBytesIn - sustBytes0} (目标 f95 ≤33、max ≤100)");

            // ── T4 Ctrl+C：刷屏中发送 \x03 → 输出停止（§1.1 口径）──
            // 判据是 LastFeedTicks（每次 Flush 重写的耗时戳）的最后一次变化：按键时间戳 → 不再有新输出
            // 进屏幕的毫秒数。命令往返只作补充读数（它不是「停止刷屏」的口径）。
            // 每趟按键前先确认两件事：① shell 在提示符上（握手标记整串回显）；② 刷屏循环的输出
            // 已经进屏（屏上出现 COAX-CCSPIN-）。只等 LastFeedTicks 变化会量到「命令行回显」——
            // 命令文本由 PSReadLine 回显也会改这个戳，那一刻命令还没开始执行，按下的 Ctrl+C 取消的
            // 是输入行，量到的数不是「中断正在刷屏的命令」。
            // 两处标记在命令文本里都拆开写（'COAX'+'-…'），所以回显的命令行不含连续标记：
            // 屏上出现整串标记只可能是命令自己的输出。
            Add("[step] T4-ctrlc-stop");
            var ccStop = new List<double>();
            var ccStarted = new List<bool>();
            var ccReady = new List<bool>();
            var ccFloodStopped = new List<bool>();
            var ccBytes = new List<long>();
            var ccRoundTrip = new List<double>();
            var ccSeen = new List<bool>();
            for (var pass = 0; pass < 3; pass++)
            {
                var rdy = "COAX-CCRDY-" + pass + "-" + tag;
                await Dispatcher.UIThread.InvokeAsync(() =>
                    first.Terminal.SendRaw("Write-Output ('COAX'+'-CCRDY-" + pass + "-" + tag + "')\r"));
                ccReady.Add(await WaitTailAsync(first.Terminal,
                    line => line.Contains(rdy, StringComparison.Ordinal), 10000, 20));
                await Dispatcher.UIThread.InvokeAsync(() =>
                    first.Terminal.SendRaw(
                        "$m='COAX'+'-CCSPIN'+'P'+ " + pass + " + '-'; $sw=[Diagnostics.Stopwatch]::StartNew(); $i=0; " +
                        "while($sw.ElapsedMilliseconds -lt 20000){$i++; \"$m$i\"}\r"));
                // 标记按趟唯一：沿用同一个串时，上一趟的残留行会让「已开始」立刻为真，
                // 按键就落在命令还没执行之前（实测 0x03 被当成取消输入行的按键吞掉）。
                var spinMark = "COAX-CCSPINP" + pass + "-";
                var started = await WaitTailAsync(first.Terminal,
                    line => line.Contains(spinMark, StringComparison.Ordinal), 5000, 5);
                ccStarted.Add(started);
                var bytesAtPress = first.Terminal.StatsBytesIn;
                var pressTs = Stopwatch.GetTimestamp();
                await Dispatcher.UIThread.InvokeAsync(() => first.Terminal.SendRaw("\u0003"));
                // 150 ms 静默算停止：pwsh 中断后补的提示符仍算在「停止刷屏」里。
                // 用 LastOutputTicks：控件模式的输出不经 FlushOutput，LastFeedTicks 不会更新。
                var lastTicks = first.Terminal.LastOutputTicks;
                var lastChange = pressTs;
                var waitClock = Stopwatch.StartNew();
                var stopped = false;
                while (waitClock.ElapsedMilliseconds < 4000)
                {
                    await Task.Delay(4);
                    var now = Stopwatch.GetTimestamp();
                    var ticks = first.Terminal.LastOutputTicks;
                    if (ticks != lastTicks) { lastTicks = ticks; lastChange = now; }
                    else if ((now - lastChange) * 1000.0 / Stopwatch.Frequency >= 150) { stopped = true; break; }
                }
                ccStop.Add((lastChange - pressTs) * 1000.0 / Stopwatch.Frequency);
                ccFloodStopped.Add(stopped);
                ccBytes.Add(first.Terminal.StatsBytesIn - bytesAtPress);
                if (!stopped)
                {
                    // 失败样本照实记一行（不折进中位数），补一发 Ctrl+C 把 shell 拉回提示符，
                    // 后续项才量得下去；补射不覆盖首按读数。
                    Add($"[TM4f] ctrlC pass={pass} floodStop=False started={started} ready={ccReady[^1]} " +
                        $"spinBytes={ccBytes[^1]} {first.Terminal.HostDiagnostics}");
                    await Dispatcher.UIThread.InvokeAsync(() => first.Terminal.SendRaw("\u0003"));
                    await WaitQuietAsync(first.Terminal, 300, 8000);
                }
                var ccMarker = "COAX-CC-" + pass + "-" + tag;
                var rtClock = Stopwatch.StartNew();
                await Dispatcher.UIThread.InvokeAsync(() =>
                    first.Terminal.SendRaw("Write-Output " + ccMarker + "\r"));
                ccSeen.Add(await WaitTailAsync(first.Terminal,
                    line => line.Contains(ccMarker, StringComparison.Ordinal), 8000, 20));
                ccRoundTrip.Add(rtClock.Elapsed.TotalMilliseconds);
            }
            // §1.1 按「每趟都满足」验收：给逐趟读数与最大样本，中位数只作对照。
            var ccMax = ccStop.Count > 0 ? ccStop.Max() : 0;
            Add($"[TM4] ctrlC stopMs=[{string.Join(",", ccStop.Select(m => m.ToString("0.0")))}] " +
                $"max={ccMax:0.0} median={Median(ccStop):0.0} " +
                $"allPass={ccStop.Count > 0 && ccStop.All(m => m <= 100) && ccStarted.All(x => x)} " +
                $"started=[{string.Join(",", ccStarted)}] ready=[{string.Join(",", ccReady)}] " +
                $"floodStopped=[{string.Join(",", ccFloodStopped)}] bytesIn=[{string.Join(",", ccBytes)}] " +
                "(目标 每趟 ≤100 ms 停止刷屏；静默判据 150 ms)");
            Add($"[TM4b] ctrlC roundTrip seen=[{string.Join(",", ccSeen)}] " +
                $"ms=[{string.Join(",", ccRoundTrip.Select(m => m.ToString("0.0")))}] " +
                "(补充：含提示符写入与下一次命令往返，不作 §1.1 判据)");

            // ── T4c 关闭确认：命令在跑时关页签先弹确认，取消不关（§9.3-11）──
            Add("[step] T4c-close-confirm");
            await Dispatcher.UIThread.InvokeAsync(() =>
                first.Terminal.SendRaw(
                    "$sw=[Diagnostics.Stopwatch]::StartNew(); $i=0; " +
                    "while($sw.ElapsedMilliseconds -lt 8000){$i++; \"COAX-CLOSE-$i\"}\r"));
            await WaitTailAsync(first.Terminal,
                line => line.Contains("COAX-CLOSE-1", StringComparison.Ordinal), 5000, 20);
            var busy = false;
            for (var w = 0; w < 40 && !busy; w++)
            {
                busy = await Dispatcher.UIThread.InvokeAsync(() => first.Terminal.ShellBusy);
                if (!busy) await Task.Delay(50);
            }
            var (pendingId, pendingText, tabsAfterCancel) = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                vm.CloseTerminalTabCommand.Execute(first.Id);
                var id = vm.PendingCloseTerminalId;
                var text = vm.PendingCloseTerminalText;
                vm.CancelCloseTerminalCommand.Execute(null);
                return (id, text, vm.Terminals.Count);
            });
            Add($"[TM4c] closeConfirm integrated={first.Terminal.ShellIntegrationOn} shellBusy={busy} " +
                $"pending={string.Equals(pendingId, first.Id, StringComparison.Ordinal)} " +
                $"tabsAfterCancel={tabsAfterCancel} text='{pendingText}' " +
                "(无 shell 集成时按进程存活确认)");
            await Dispatcher.UIThread.InvokeAsync(() => first.Terminal.SendRaw("\u0003"));
            await WaitQuietAsync(first.Terminal, 400, 8000);

            // ── T5 resize：模拟拖拽 2 s，每帧改网格，逐次记 UI 与整帧耗时 ──
            // §1.1 的口径是「拖拽 2 s 采样，每帧 ≤33 ms，无 >300 ms 冻结」，所以不取中位数：
            // 每次 resize 都是一个样本，判读 p95 / max / >33 / >300 的帧数。
            Add("[step] T5-drag-resize-2s");
            var dragUi = new List<double>();
            var dragFrame = new List<double>();
            // 0.3 s 预热：第一帧要建行容器 / 解析布局，预热后再采，避免把冷启动算进拖拽。
            var warmClock = Stopwatch.StartNew();
            while (warmClock.ElapsedMilliseconds < 300)
            {
                var phase = warmClock.Elapsed.TotalSeconds;
                var cols = 100 + (int)Math.Round((Math.Sin(phase * 2.5) + 1) / 2 * 32);
                var rows = 26 + (int)Math.Round((Math.Cos(phase * 1.9) + 1) / 2 * 8);
                await Dispatcher.UIThread.InvokeAsync(() => first.Terminal.Resize(cols, rows),
                    DispatcherPriority.Input);
                await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Render);
                await Task.Delay(15);
            }
            var gc0 = GC.CollectionCount(0);
            var gc1 = GC.CollectionCount(1);
            var gc2 = GC.CollectionCount(2);
            var dragClock = Stopwatch.StartNew();
            var dragSlow = new List<int>();
            while (dragClock.ElapsedMilliseconds < 2000)
            {
                var phase = dragClock.Elapsed.TotalSeconds;
                var cols = 100 + (int)Math.Round((Math.Sin(phase * 2.5) + 1) / 2 * 32);   // 100..132
                var rows = 26 + (int)Math.Round((Math.Cos(phase * 1.9) + 1) / 2 * 8);     // 26..34
                var resizeUiMs = 0.0;
                var frameClock = Stopwatch.StartNew();
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var sw = Stopwatch.StartNew();
                    first.Terminal.Resize(cols, rows);
                    resizeUiMs = sw.Elapsed.TotalMilliseconds;
                }, DispatcherPriority.Input);
                await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Render);
                dragUi.Add(resizeUiMs);
                var frameMs = frameClock.Elapsed.TotalMilliseconds;
                if (frameMs > 33) dragSlow.Add(dragFrame.Count);
                dragFrame.Add(frameMs);
                await Task.Delay(15);
            }
            // 恢复标准网格，后面的滚动 / 搜索按 120×30 取数。
            await Dispatcher.UIThread.InvokeAsync(() => first.Terminal.Resize(120, 30), DispatcherPriority.Input);
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Render);
            var dragUiSorted = dragUi.OrderBy(x => x).ToList();
            dragFrame.Sort();
            Add($"[TM5] dragResize windowMs={dragClock.ElapsedMilliseconds} steps={dragFrame.Count} " +
                $"uiP95={Percentile(dragUiSorted, 0.95):0.0} uiMax={(dragUiSorted.Count > 0 ? dragUiSorted[^1] : 0):0.0} " +
                $"frameP50={Percentile(dragFrame, 0.50):0.0} frameP95={Percentile(dragFrame, 0.95):0.0} " +
                $"frameMax={(dragFrame.Count > 0 ? dragFrame[^1] : 0):0.0} gt33={dragFrame.Count(g => g > 33)} " +
                $"gt300={dragFrame.Count(g => g > 300)} slowIdx=[{string.Join(",", dragSlow)}] " +
                $"gc={GC.CollectionCount(0) - gc0}/{GC.CollectionCount(1) - gc1}/{GC.CollectionCount(2) - gc2} " +
                $"(目标 每帧 ≤33 ms，无 >300 ms 冻结) grid={first.Terminal.GridText}");

            // ── T5b 滚动 / 翻页：scrollback 满后，滚轮 + PageUp 连续 3 s 采样 ──
            // 滚轮事件发在 ItemsControl 上（隧道到 TerminalPanel，再交给 ScrollViewer 默认的 3 行/格）；
            // PageUp/PageDown 走真实键盘落点。判据是「事件派发 → 下一帧 Render 完成」。
            Add("[step] T5b-scroll-3s");
            if (TerminalViewModel.ControlRendering)
            {
                // 控件模式：滚动由 TerminalControl 自己处理（ViewportY），没有 TermScroller / TerminalKeySink。
                var ctl = this.GetVisualDescendants().OfType<TerminalPanel>()
                    .FirstOrDefault(p => p.IsEffectivelyVisible)?.Control;
                if (ctl is null)
                {
                    Add("[TM5b] scroll skipped (终端控件未挂上)");
                }
                else
                {
                    // 合成滚轮事件在无头桌面不触发控件的滚动处理（ViewportY 恒定），
                    // 改测控件自己的翻页入口；滚轮本身留给真实桌面人工验收。
                    // 口径分开：handlerMs = 滚动调用本身的主线程耗时（判据 ≤16.7 ms）；
                    // e2e = 派发到下一帧渲染完成，受 60 Hz 刷新节奏支配，只作参考。
                    var handlerMs = new List<double>();
                    var endToEnd = new List<double>();
                    var viewports = new List<double>();
                    var begin = Stopwatch.GetTimestamp();
                    var iteration = 0;
                    while ((Stopwatch.GetTimestamp() - begin) * 1000.0 / Stopwatch.Frequency < 3000)
                    {
                        var clock = Stopwatch.StartNew();
                        var up = iteration / 12 % 2 == 0;
                        var cost = await Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            var inner = Stopwatch.StartNew();
                            if (up) ctl.ScrollPageUp();
                            else ctl.ScrollPageDown();
                            return inner.Elapsed.TotalMilliseconds;
                        }, DispatcherPriority.Input);
                        await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Render);
                        handlerMs.Add(cost);
                        endToEnd.Add(clock.Elapsed.TotalMilliseconds);
                        viewports.Add(await Dispatcher.UIThread.InvokeAsync(() => (double)ctl.ViewportY));
                        iteration++;
                        await Task.Delay(4);
                    }
                    handlerMs.Sort();
                    endToEnd.Sort();
                    Add($"[TM5b] scrollPage n={handlerMs.Count} " +
                        $"handlerP50={Percentile(handlerMs, 0.50):0.0} handlerP95={Percentile(handlerMs, 0.95):0.0} " +
                        $"handlerMax={(handlerMs.Count > 0 ? handlerMs[^1] : 0):0.0} " +
                        $"e2eP50={Percentile(endToEnd, 0.50):0.0} e2eP95={Percentile(endToEnd, 0.95):0.0} " +
                        $"viewportMin={(viewports.Count > 0 ? viewports.Min() : 0):0} " +
                        $"viewportMax={(viewports.Count > 0 ? viewports.Max() : 0):0} " +
                        $"distinctViewports={viewports.Distinct().Count()} " +
                        $"(目标 滚动处理 P95 ≤16.7，3 s 连续采样；e2e 含刷新节奏只作参考；" +
                        $"distinctViewports=1 记为未滚动)");
                    Add("[TM5b2] scrollWheel n/a（合成滚轮事件不驱动控件滚动；滚轮与 Shift+PgUp 留给真实桌面）");
                }
            }
            else
            {
                // 自绘路径：滚轮事件发在 ItemsControl 上（隧道到 TerminalPanel，再交给 ScrollViewer 的 3 行/格）；
                // PageUp/PageDown 走真实键盘落点。判据是「事件派发 → 下一帧 Render 完成」。
                var panel = this.GetVisualDescendants().OfType<TerminalPanel>()
                    .FirstOrDefault(p => p.IsEffectivelyVisible);
                var scroller = panel?.FindControl<ScrollViewer>("TermScroller");
                var wheelTarget = panel?.FindControl<ItemsControl>("TermItems") as Control ?? scroller;
                var sink = this.GetVisualDescendants().OfType<Coax.Desktop.Controls.TerminalKeySink>()
                    .FirstOrDefault(x => x.IsEffectivelyVisible);
                if (scroller is null || wheelTarget is null)
                {
                    Add("[TM5b] scroll skipped (终端面板未挂上)");
                }
                else
                {
                    var wheelLat = new List<double>();
                    var pageLat = new List<double>();
                    var offsets = new List<double>();
                    var pointer = new Pointer(1, PointerType.Mouse, true);
                    var topLevel = TopLevel.GetTopLevel(wheelTarget);
                    var begin = Stopwatch.GetTimestamp();
                    var iteration = 0;
                    while ((Stopwatch.GetTimestamp() - begin) * 1000.0 / Stopwatch.Frequency < 3000)
                    {
                        var clock = Stopwatch.StartNew();
                        if (iteration % 6 == 5 && sink is not null)
                        {
                            var key = iteration % 12 == 5 ? Key.PageUp : Key.PageDown;
                            await Dispatcher.UIThread.InvokeAsync(() => sink.RaiseEvent(new KeyEventArgs
                            {
                                RoutedEvent = InputElement.KeyDownEvent,
                                Key = key,
                                Source = sink,
                            }), DispatcherPriority.Input);
                            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Render);
                            pageLat.Add(clock.Elapsed.TotalMilliseconds);
                        }
                        else if (topLevel is not null)
                        {
                            var up = iteration / 18 % 2 == 0;   // 约每 300 ms 换向，避免顶到边界后不再滚动
                            var args = new PointerWheelEventArgs(wheelTarget, pointer, topLevel, new Point(10, 10),
                                (ulong)Environment.TickCount64, new PointerPointProperties(), KeyModifiers.None,
                                new Vector(0, up ? 3 : -3));
                            await Dispatcher.UIThread.InvokeAsync(() => wheelTarget.RaiseEvent(args),
                                DispatcherPriority.Input);
                            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Render);
                            wheelLat.Add(clock.Elapsed.TotalMilliseconds);
                            offsets.Add(await Dispatcher.UIThread.InvokeAsync(() => scroller.Offset.Y));
                        }
                        iteration++;
                        await Task.Delay(4);
                    }
                    wheelLat.Sort();
                    pageLat.Sort();
                    Add($"[TM5b] scrollWheel n={wheelLat.Count} p50={Percentile(wheelLat, 0.50):0.0} " +
                        $"p95={Percentile(wheelLat, 0.95):0.0} max={(wheelLat.Count > 0 ? wheelLat[^1] : 0):0.0} " +
                        $"offsetMin={(offsets.Count > 0 ? offsets.Min() : 0):0} " +
                        $"offsetMax={(offsets.Count > 0 ? offsets.Max() : 0):0} " +
                        $"distinctOffsets={offsets.Distinct().Count()} (目标 P95 ≤16.7，3 s 连续采样)");
                    Add($"[TM5b2] scrollPage n={pageLat.Count} p50={Percentile(pageLat, 0.50):0.0} " +
                        $"p95={Percentile(pageLat, 0.95):0.0} max={(pageLat.Count > 0 ? pageLat[^1] : 0):0.0} " +
                        "(同一 3 s 窗口，每 6 次滚轮夹 1 次 PageUp/PageDown)");
                }
            }

            // ── T6 搜索：5000 行里查一个串（赋值 + 首次定位） ──
            Add("[step] T6-search");
            // 先写一条唯一标记：T3/T3s 的刷屏已经把更早的行挤出 5000 行回滚区，
            // 固定串可能不在窗口里；标记行保证「回滚满 + 确有命中」的测量前提。
            var searchMark = "COAX-SEARCH-" + tag;
            await Dispatcher.UIThread.InvokeAsync(() =>
                first.Terminal.SendRaw("Write-Output " + searchMark + "\r"));
            await WaitTailAsync(first.Terminal,
                line => line.Contains(searchMark, StringComparison.Ordinal), 8000, 20);
            var searchMs = 0.0;
            var searchHit = 0;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var sw = Stopwatch.StartNew();
                first.Terminal.SearchText = searchMark;
                searchHit = first.Terminal.FindNext(1);
                searchMs = sw.Elapsed.TotalMilliseconds;
            }, DispatcherPriority.Input);
            Add($"[TM6] search5000 rows={first.Terminal.BufferRowCount} ms={searchMs:0.0} hit={searchHit} (目标 ≤100)");
            // 键入不阻塞：连续 10 次改搜索串（每次触发 5000 行扫描），记单次 UI 阻塞时间。
            var searchKeyMs = new List<double>();
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var prefixes = new[]
                {
                    "C", "CO", "COA", "COAX", "COAX-", "COAX-S", "COAX-SE", "COAX-SEA", "COAX-SEAR", "COAX-SEARC",
                };
                foreach (var prefix in prefixes)
                {
                    var sw = Stopwatch.StartNew();
                    first.Terminal.SearchText = prefix;
                    searchKeyMs.Add(sw.Elapsed.TotalMilliseconds);
                }
            }, DispatcherPriority.Input);
            searchKeyMs.Sort();
            Add($"[TM6b] searchTyping keys={searchKeyMs.Count} " +
                $"p95={Percentile(searchKeyMs, 0.95):0.0} max={searchKeyMs[^1]:0.0} " +
                "(目标 键入不阻塞 >50 ms)");

            // ── T7 单页签内存：5000 行回滚 + 屏幕（工作集前后差为判据）──
            Add("[step] T7-memory");
            var memOne = await ManagedMbAsync();
            var wsOne = Process.GetCurrentProcess().WorkingSet64 / (1024.0 * 1024.0);
            Add($"[TM7] memory oneTab managedMB={memOne:0.0} baseMB={memBase:0.0} deltaMB={memOne - memBase:0.0} " +
                $"workingSetMB={wsOne:0.0} wsBaseMB={wsBase:0.0} wsDeltaMB={wsOne - wsBase:0.0} " +
                $"rows={first.Terminal.BufferRowCount} (目标 单页签工作集增量 ≤80 MB)");

            // 单页签空闲 CPU：光标闪烁开、无输出。帧采样器自己每 16 ms 打一拍，量空闲必须先停掉它。
            Add("[step] T7b-idle-one");
            var idleOne = await MeasureIdleCpuAsync(IdleWindowMs);
            Add($"[TM7b] idleCpu oneTab cpuMs={idleOne:0} oneCorePct={idleOne / IdleWindowMs * 100:0.00}% " +
                $"(窗口 {IdleWindowMs} ms；目标 ≤1% 空闲 / ≤2% 闪烁)");

            // ── T8 4 页签：各自起 PTY + 各自输出，窗口帧间隔与总内存 ──
            Add("[step] T8-open-tabs");
            var tabs = new List<TerminalTabRow> { first };
            for (var i = 0; i < 3; i++)
            {
                Add($"[step] T8-tab-{i}");
                await Dispatcher.UIThread.InvokeAsync(() => vm.NewTerminalTabCommand.Execute(null));
                var row = vm.Terminals[^1];
                await Dispatcher.UIThread.InvokeAsync(() => row.Terminal.EnsureStarted());
                await WaitTailAsync(row.Terminal, static _ => true, 15000, 20);
                // 首行输出多半只是 banner：PSReadLine 接管前的按键会被缓冲甚至丢弃，
                // 直接灌「1..800」会让这一页签静默无输出（曾出现 seen=2/4）。先握手再发命令。
                var ready = "COAX-TAB-READY-" + i + "-" + tag;
                await Dispatcher.UIThread.InvokeAsync(() =>
                    row.Terminal.SendRaw("Write-Output \"" + ready + "\"\r"));
                await WaitTailAsync(row.Terminal,
                    line => line.Contains(ready, StringComparison.Ordinal), 15000, 20);
                tabs.Add(row);
                await Task.Delay(120);
            }
            Add($"[TM8a] tabs={vm.Terminals.Count} distinctPids=" +
                $"{tabs.Select(t => t.Terminal.HostDiagnostics).Distinct(StringComparer.Ordinal).Count()}/{tabs.Count}");

            // 四条页签同时收流：帧间隔最能代表「后台页签也在解析」时的窗口表现。
            Add("[step] T8b-multi-output");
            await ClearFrameSamplesAsync();
            for (var i = 0; i < tabs.Count; i++)
            {
                var term = tabs[i].Terminal;
                var index = i;
                var end = "COAX-MULTI-" + index + "-" + tag + "-END";
                await Dispatcher.UIThread.InvokeAsync(() =>
                    term.SendRaw("1..800 | ForEach-Object { \"COAX-MULTI-" + index + "-" + tag + "-\" + $_ }; " +
                                 "Write-Output \"" + end + "\"\r"));
                await Task.Delay(40);
            }
            var multiSeen = 0;
            for (var wait = 0; wait < 180; wait++)
            {
                await Task.Delay(100);
                multiSeen = 0;
                for (var i = 0; i < tabs.Count; i++)
                {
                    var term = tabs[i].Terminal;
                    var end = "COAX-MULTI-" + i + "-" + tag + "-END";
                    var ok = await Dispatcher.UIThread.InvokeAsync(() => TailHas(term, end, 40));
                    if (ok) multiSeen++;
                }
                if (multiSeen == tabs.Count) break;
            }
            // 输出全部落定后再采帧：END 行出现只代表命令执行完，渲染队列还没排空。
            await Task.Delay(800);
            var multiGaps = await TakeFrameGapsAsync();
            Add($"[TM8b] fourTabsOutput seen={multiSeen}/{tabs.Count} frames={multiGaps.Count} " +
                $"f50={Percentile(multiGaps, 0.50):0.0} f95={Percentile(multiGaps, 0.95):0.0} " +
                $"fmax={(multiGaps.Count > 0 ? multiGaps[^1] : 0):0.0} gt33={multiGaps.Count(g => g > 33)} " +
                $"gt100={multiGaps.Count(g => g > 100)} (目标 P95 ≤33) " +
                $"hosts=[{string.Join("; ", tabs.Select(t => t.Terminal.HostDiagnostics))}]");

            // 切页签：每次激活一条，量切页期间的帧间隔。
            await ClearFrameSamplesAsync();
            foreach (var t in tabs)
            {
                await Dispatcher.UIThread.InvokeAsync(() => vm.SelectDetailsTabCommand.Execute(t.Id));
                await Task.Delay(200);
            }
            var switchGaps = await TakeFrameGapsAsync();
            Add($"[TM8c] tabSwitch frames={switchGaps.Count} f95={Percentile(switchGaps, 0.95):0.0} " +
                $"fmax={(switchGaps.Count > 0 ? switchGaps[^1] : 0):0.0} gt33={switchGaps.Count(g => g > 33)}");

            var memFour = await ManagedMbAsync();
            var wsFour = Process.GetCurrentProcess().WorkingSet64 / (1024.0 * 1024.0);
            var totalRows = 0;
            foreach (var t in tabs) totalRows += t.Terminal.BufferRowCount;
            Add($"[TM8d] memory fourTabs managedMB={memFour:0.0} baseMB={memBase:0.0} " +
                $"deltaFromBaseMB={memFour - memBase:0.0} workingSetMB={wsFour:0.0} " +
                $"wsBaseMB={wsBase:0.0} wsDeltaMB={wsFour - wsBase:0.0} rows={totalRows} " +
                $"(目标 4 页签工作集增量 ≤250 MB)");

            // ── T8e 隐藏页签（§9.3-16）：隐藏期间内容照常落缓冲、CPU 回落，切回立即可见 ──
            Add("[step] T8e-hidden-tab");
            var hidden = tabs[^1];
            await Dispatcher.UIThread.InvokeAsync(() => vm.SelectDetailsTabCommand.Execute(first.Id));
            await Task.Delay(400);
            async Task<(double F95, bool Seen, string End)> FloodAsync(string phase)
            {
                var end = "COAX-HIDDEN-" + phase + "-" + tag + "-END";
                await ClearFrameSamplesAsync();
                await Dispatcher.UIThread.InvokeAsync(() =>
                    hidden.Terminal.SendRaw("1..1500 | ForEach-Object { \"COAX-HIDDEN-" + phase + "-" + tag + "-\" + $_ }; " +
                                             "Write-Output \"" + end + "\"\r"));
                var seen = false;
                for (var w = 0; w < 150; w++)
                {
                    await Task.Delay(100);
                    seen = await Dispatcher.UIThread.InvokeAsync(() => TailHas(hidden.Terminal, end, 40));
                    if (seen) break;
                }
                await Task.Delay(400);
                var gaps = await TakeFrameGapsAsync();
                return (Percentile(gaps, 0.95), seen, end);
            }

            var hid = await FloodAsync("hid");
            // 切回：不等渲染直接读缓冲——能读到尾行说明隐藏期间一直在解析，只是没画。
            var fresh = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                vm.SelectDetailsTabCommand.Execute(hidden.Id);
                return TailHas(hidden.Terminal, hid.End, 40);
            });
            await Task.Delay(400);
            var vis = await FloodAsync("vis");
            Add($"[TM8e] hiddenTab hidden f95={hid.F95:0.0} seenEnd={hid.Seen} " +
                $"| visible f95={vis.F95:0.0} seenEnd={vis.Seen} " +
                $"| freshOnSwitch={fresh} rows={hidden.Terminal.BufferRowCount} " +
                "(目标 隐藏期间照常解析、切回立即可见；CPU 对照见 TM8e2)");

            // 8e 的前两段都在刷整屏：解析本身占大头，先后顺序不同时 CPU 读数差到 4 倍（见 round-04
            // 的 12.4% / 3.0%），不能当「渲染有没有停」的判据。改成同一份匀速流、四个等长窗口交替取：
            // 隐藏 / 可见 / 隐藏 / 可见。工作负载在每个窗口里相同，顺序抖动被交替抵消。
            async Task<double> CpuWindowAsync(int ms)
            {
                var cpu0 = Process.GetCurrentProcess().TotalProcessorTime;
                await Task.Delay(ms);
                var cpu = (Process.GetCurrentProcess().TotalProcessorTime - cpu0).TotalMilliseconds;
                return cpu / ms * 100;
            }

            async Task SelectAsync(string id) =>
                await Dispatcher.UIThread.InvokeAsync(() => vm.SelectDetailsTabCommand.Execute(id));

            Add("[step] T8e2-sustained-windows");
            await SelectAsync(first.Id);
            await Task.Delay(800);
            // 8000 次 × 4 ms ≈ 32 s：四个 4 s 窗口 + 换页签留白全在流内，窗口本身不被起停边界污染。
            await Dispatcher.UIThread.InvokeAsync(() =>
                hidden.Terminal.SendRaw("for ($i=0; $i -lt 8000; $i++) { \"COAX-SUS-" + tag + "-\" + $i; " +
                                         "Start-Sleep -Milliseconds 4 }\r"));
            // 前 4 s 是管道缓冲的爬坡段（实测首窗与末窗差到 2 倍），跳过后再取等长窗口。
            // 顺序 H,V,V,H（ABBA）：流的速率在整段里缓慢下降，对称取样才能把这个漂移抵掉。
            await Task.Delay(4000);
            var susH1 = await CpuWindowAsync(4000);
            await SelectAsync(hidden.Id);
            await Task.Delay(800);
            var susV1 = await CpuWindowAsync(4000);
            var susV2 = await CpuWindowAsync(4000);
            await SelectAsync(first.Id);
            await Task.Delay(800);
            var susH2 = await CpuWindowAsync(4000);
            var hidAvg = (susH1 + susH2) / 2;
            var visAvg = (susV1 + susV2) / 2;
            Add($"[TM8e2] sustained hidden cpuPct=[{susH1:0.00},{susH2:0.00}] avg={hidAvg:0.00}% " +
                $"| visible cpuPct=[{susV1:0.00},{susV2:0.00}] avg={visAvg:0.00}% " +
                $"rows={hidden.Terminal.BufferRowCount} " +
                $"(同一份 250 行/s 的流、4 s 等长窗口交替取；匀速流以解析为主，单窗口噪声 ±3 pp，" +
                $"渲染判据看 TM8e3)");
            // 收尾：停掉流并等它落定，否则下面的空闲 CPU 窗口会把还在跑的解析算进去。
            await Dispatcher.UIThread.InvokeAsync(() => hidden.Terminal.SendRaw("\u0003"));
            await SelectAsync(first.Id);
            await Task.Delay(2500);

            // 8e3：整屏重写 + 六窗口交替（H,V,H,V,H,V），取中位数。匀速流（8e2）里解析占大头，
            // 单窗口噪声可到 ±3 pp，判不了「渲染有没有停」；整屏重写每帧只解析 38 行、却要刷满
            // 整块字形网格，绘制份额被放大，再用三对样本压噪声。
            Add("[step] T8e3-heavy-repaint");
            await SelectAsync(first.Id);
            await Task.Delay(600);
            await Dispatcher.UIThread.InvokeAsync(() =>
                hidden.Terminal.SendRaw(
                    "$e=[char]27; $f=New-Object Text.StringBuilder; " +
                    "for ($i=0; $i -lt 1800; $i++) { [void]$f.Clear(); [void]$f.Append($e+'[H'); " +
                    "for ($r=0; $r -lt 38; $r++) { [void]$f.Append('COAX-HVY-" + tag + "-'+$i+'-'+$r+'-0123456789abcdef0123456789abcdef'); " +
                    "if ($r -lt 37) { [void]$f.Append(\"`n\") } }; " +
                    "[Console]::Out.Write($f.ToString()); [Console]::Out.Flush(); Start-Sleep -Milliseconds 16 }\r"));
            await Task.Delay(2000);
            var hvyHidWindows = new List<double>();
            var hvyVisWindows = new List<double>();
            for (var w = 0; w < 6; w++)
            {
                // 偶数窗停在 first（hidden 不可见），奇数窗切到 hidden。
                if (w % 2 == 1) await SelectAsync(hidden.Id);
                else await SelectAsync(first.Id);
                await Task.Delay(800);
                var cpu = await CpuWindowAsync(4000);
                (w % 2 == 1 ? hvyVisWindows : hvyHidWindows).Add(cpu);
            }
            static double Median(List<double> values)
            {
                var sorted = values.OrderBy(v => v).ToList();
                var mid = sorted.Count / 2;
                return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
            }
            var hvyHid = Median(hvyHidWindows);
            var hvyVis = Median(hvyVisWindows);
            Add($"[TM8e3] fullScreenRepaint hidden cpuPct=[{string.Join(",", hvyHidWindows.Select(v => v.ToString("0.00")))}] " +
                $"median={hvyHid:0.00}% " +
                $"| visible cpuPct=[{string.Join(",", hvyVisWindows.Select(v => v.ToString("0.00")))}] " +
                $"median={hvyVis:0.00}% delta={hvyVis - hvyHid:0.00} rows={hidden.Terminal.BufferRowCount} " +
                "(60 fps 整屏重写、三对 4 s 窗口 H,V,H,V,H,V 取中位数；可见应高于隐藏，差值即逐帧绘制开销)");
            await Dispatcher.UIThread.InvokeAsync(() => hidden.Terminal.SendRaw("\u0003"));
            await SelectAsync(first.Id);
            await Task.Delay(2500);

            // ── T9 空闲 CPU：无输出，30 秒窗口；四条页签都停在提示符上 ──
            Add("[step] T9-idle-four");
            await Dispatcher.UIThread.InvokeAsync(() => vm.SelectDetailsTabCommand.Execute(first.Id));
            await Task.Delay(400);
            Add($"[TM9a] blink motion={Coax.Desktop.Services.MotionPolicy.Enabled} " +
                $"(闪烁开 → 门槛 ≤2%；关 → ≤1%)");
            var idleFour = await MeasureIdleCpuAsync(IdleWindowMs);
            Add($"[TM9] idleCpu fourTabs cpuMs={idleFour:0} oneCorePct={idleFour / IdleWindowMs * 100:0.00}% " +
                $"(窗口 {IdleWindowMs} ms；目标 ≤1% 空闲 / ≤2% 闪烁；已停帧采样器)");

            // 关掉动效（光标常亮，不再有 600 ms 一拍的重绘）再量一次：同一台机器上把
            // 「应用常驻开销」和「光标闪烁开销」分开，空闲 CPU 的归属才有直接证据。
            Add("[step] T9b-idle-four-noblink");
            await Dispatcher.UIThread.InvokeAsync(() => vm.MotionEnabled = false);
            await Task.Delay(1200);
            var idleFourStill = await MeasureIdleCpuAsync(IdleWindowMs);
            await Dispatcher.UIThread.InvokeAsync(() => vm.MotionEnabled = true);
            Add($"[TM9b] idleCpu fourTabsNoBlink cpuMs={idleFourStill:0} " +
                $"oneCorePct={idleFourStill / IdleWindowMs * 100:0.00}% (窗口 {IdleWindowMs} ms；光标常亮)");

            // 收尾：全部关掉再量一次空闲。启动收尾的噪声已经过去，这一拍是「应用常驻 vs 终端」的干净对照。
            // 关掉页签后主区回到空态，同样等氛围动画收敛（12 s 一轮的虚线环）。
            Add("[step] T10-idle-zero-steady");
            foreach (var t in tabs.ToList()) await CloseTabWithConfirmAsync(vm, t.Id);
            await Task.Delay(13000);
            var idleZeroSteady = await MeasureIdleCpuAsync(IdleWindowMs);
            Add($"[TM10] idleCpu zeroTabsSteady terminals={vm.Terminals.Count} " +
                $"oneCorePct={idleZeroSteady / IdleWindowMs * 100:0.00}% (窗口 {IdleWindowMs} ms；与上面的页签读数对照)");

            // ── T3c 20 万行：§9.4「终端持续输出 200 000 行不卡顿」单独一趟 ──
            // 放在收尾之后：前面的内存 / 空闲读数不受这一趟的堆峰值影响。
            Add("[step] T3c-200k-lines");
            await Dispatcher.UIThread.InvokeAsync(() => vm.NewTerminalTabCommand.Execute(null));
            var bulkTab = vm.Terminals[^1];
            await Dispatcher.UIThread.InvokeAsync(() => bulkTab.Terminal.EnsureStarted());
            await WaitTailAsync(bulkTab.Terminal, static _ => true, 15000, 20);
            await ClearFrameSamplesAsync();
            var clock200 = Stopwatch.StartNew();
            await Dispatcher.UIThread.InvokeAsync(() =>
                bulkTab.Terminal.SendRaw("1..200000 | ForEach-Object { \"COAX-200K-$_\" }\r"));
            var done200 = await WaitTailAsync(bulkTab.Terminal,
                line => line.Contains("COAX-200K-200000", StringComparison.Ordinal), 300000, 250);
            var ms200 = clock200.Elapsed.TotalMilliseconds;
            await Task.Delay(600);
            var gaps200 = await TakeFrameGapsAsync();
            Add($"[TM3c] bulk200k lines=200000 done={done200} totalMs={ms200:0} " +
                $"bufferRows={bulkTab.Terminal.BufferRowCount} frames={gaps200.Count} " +
                $"f50={Percentile(gaps200, 0.50):0.0} f95={Percentile(gaps200, 0.95):0.0} " +
                $"fmax={(gaps200.Count > 0 ? gaps200[^1] : 0):0.0} " +
                $"gt33={gaps200.Count(g => g > 33)} gt100={gaps200.Count(g => g > 100)} " +
                "(目标 不卡顿：帧 f95 ≤33、max ≤100)");
            // 命令结束后关闭不再弹确认（§9.3-11）：pending 应为空，页签数减一。
            var (idleBusy, idlePending, tabsBefore, tabsAfter) = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var before = vm.Terminals.Count;
                var wasBusy = bulkTab.Terminal.ShellBusy;
                vm.CloseTerminalTabCommand.Execute(bulkTab.Id);
                var pending = vm.PendingCloseTerminalId;
                if (pending.Length > 0) vm.ConfirmCloseTerminalCommand.Execute(null);
                return (wasBusy, pending, before, vm.Terminals.Count);
            });
            Add($"[TM4d] closeIdle integrated={bulkTab.Terminal.ShellIntegrationOn} shellBusy={idleBusy} " +
                $"pending='{(idlePending.Length == 0 ? "none" : idlePending)}' tabs={tabsBefore}->{tabsAfter} " +
                "(无 shell 集成时仍按进程存活确认；注入集成的路径见 TM4e/TM4f)");

            // ── T4e/T4f 关闭确认（注入 shell 集成）：命令在跑弹确认，回到提示符不弹（§9.3-11）──
            Add("[step] T4e-close-confirm-integration");
            await Dispatcher.UIThread.InvokeAsync(() => vm.ShellIntegrationEnabled = true);
            await Dispatcher.UIThread.InvokeAsync(() => vm.NewTerminalTabCommand.Execute(null));
            var intTab = vm.Terminals[^1];
            await Dispatcher.UIThread.InvokeAsync(() => intTab.Terminal.EnsureStarted());
            await WaitTailAsync(intTab.Terminal, static _ => true, 15000, 20);
            await Task.Delay(500);
            await Dispatcher.UIThread.InvokeAsync(() =>
                intTab.Terminal.SendRaw(
                    "$sw=[Diagnostics.Stopwatch]::StartNew(); $i=0; " +
                    "while($sw.ElapsedMilliseconds -lt 6000){$i++; \"COAX-CLOSE-INT-$i\"}\r"));
            await WaitTailAsync(intTab.Terminal,
                line => line.Contains("COAX-CLOSE-INT-1", StringComparison.Ordinal), 8000, 20);
            var intBusy = false;
            for (var w = 0; w < 40 && !intBusy; w++)
            {
                intBusy = await Dispatcher.UIThread.InvokeAsync(() => intTab.Terminal.ShellBusy);
                if (!intBusy) await Task.Delay(50);
            }
            // busy 为 false 时不要走关闭：那会把被测页签直接关掉，后面的空闲关闭就无从验证。
            var intPendingId = "";
            var intText = "";
            var intTabs = await Dispatcher.UIThread.InvokeAsync(() => vm.Terminals.Count);
            if (intBusy)
            {
                (intPendingId, intText, intTabs) = await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    vm.CloseTerminalTabCommand.Execute(intTab.Id);
                    var id = vm.PendingCloseTerminalId;
                    var text = vm.PendingCloseTerminalText;
                    vm.CancelCloseTerminalCommand.Execute(null);
                    return (id, text, vm.Terminals.Count);
                });
            }
            Add($"[TM4e] closeConfirmIntegration integrated={intTab.Terminal.ShellIntegrationOn} shellBusy={intBusy} " +
                $"pending={string.Equals(intPendingId, intTab.Id, StringComparison.Ordinal)} " +
                $"tabsAfterCancel={intTabs} text='{intText}' (目标 命令运行中关页签先确认)");
            await Dispatcher.UIThread.InvokeAsync(() => intTab.Terminal.SendRaw("\u0003"));
            await WaitQuietAsync(intTab.Terminal, 600, 10000);
            var idleBusyInt = await Dispatcher.UIThread.InvokeAsync(() => intTab.Terminal.ShellBusy);
            var stillOpen = await Dispatcher.UIThread.InvokeAsync(
                () => vm.Terminals.Any(t => string.Equals(t.Id, intTab.Id, StringComparison.Ordinal)));
            if (!stillOpen)
            {
                Add("[TM4f] skipped（页签已在 TM4e 关闭）");
            }
            else
            {
                var (idlePendingInt, intTabsBefore, intTabsAfter) = await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var before = vm.Terminals.Count;
                    vm.CloseTerminalTabCommand.Execute(intTab.Id);
                    var pending = vm.PendingCloseTerminalId;
                    if (pending.Length > 0) vm.ConfirmCloseTerminalCommand.Execute(null);
                    return (pending, before, vm.Terminals.Count);
                });
                Add($"[TM4f] closeIdleIntegration shellBusy={idleBusyInt} " +
                    $"pending='{(idlePendingInt.Length == 0 ? "none" : idlePendingInt)}' " +
                    $"tabs={intTabsBefore}->{intTabsAfter} (目标 命令结束后不弹确认)");
            }

            await ShotAsync(dir, "66-terminal-metrics");
        }
        catch (Exception ex)
        {
            Add($"[TM] 探针异常 {ex.GetType().Name}: {ex.Message}");
            Add(ex.StackTrace ?? "");
        }
        finally
        {
            try { trace?.Dispose(); } catch (Exception) { /* 已关闭 */ }
            WriteProbe(dir, TerminalMetricsFile, lines);
        }
    }

    /// <summary>
    /// 单字符回显耗时：按键 → 行文本出现累积文本。
    /// 轮询只读尾行文本（不遍历整屏），2 ms 一次：测量器本身的占用约等于一次空派发。
    /// 行是按网格折开的：输入行跨行时 <c>Lines</c> 会在折点插一个换行，比较前先去掉换行，
    /// 否则「第 22 字符后不再回显」其实是折行导致的串不连续。
    /// </summary>
    private static async Task<double> TypeEchoAsync(TerminalViewModel term, string ch, string expected)
    {
        var clock = Stopwatch.StartNew();
        await Dispatcher.UIThread.InvokeAsync(() => term.SendRaw(ch));
        while (clock.ElapsedMilliseconds < 1500)
        {
            if (await Dispatcher.UIThread.InvokeAsync(() =>
                    term.PlainText.Replace("\n", "").Contains(expected, StringComparison.Ordinal)))
                return clock.Elapsed.TotalMilliseconds;
            await Task.Delay(2);
        }
        return clock.Elapsed.TotalMilliseconds;
    }

    private async Task ClearFrameSamplesAsync() =>
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            _frameGaps.Clear();
            _frameGapsTick.Clear();
            _midFrameGaps.Clear();
            _longFrameGaps.Clear();
        });

    private async Task<List<double>> TakeFrameGapsAsync() =>
        await Dispatcher.UIThread.InvokeAsync(() => _frameGaps.OrderBy(x => x).ToList());

    /// <summary>同一段采样的旧刻度读数（TickCount64，~15.6 ms 量化），与 round-01…04 的口径对照。</summary>
    private async Task<List<double>> TakeFrameGapsTickAsync() =>
        await Dispatcher.UIThread.InvokeAsync(() => _frameGapsTick.OrderBy(x => x).ToList());

    /// <summary>尾若干行里是否已有满足条件的文本（避免整屏 PlainText 拼接干扰采样）。</summary>
    /// <summary>尾若干行的文本（诊断用）：一眼看出回显有没有进 VM。</summary>
    private static string TailText(TerminalViewModel term, int take)
    {
        var rows = term.Lines;
        var start = Math.Max(0, rows.Count - take);
        var parts = new List<string>(take);
        for (var i = start; i < rows.Count; i++) parts.Add(rows[i].Text.TrimEnd());
        return string.Join(" | ", parts);
    }

    /// <summary>
    /// 等输出安静：<see cref="TerminalViewModel.LastOutputTicks"/> 连续 <paramref name="quietMs"/> 不变即视为停止。
    /// 控件模式的输出不经 <c>FlushOutput</c>，这个时钟两条路径都会更新。
    /// </summary>
    private static async Task<bool> WaitQuietAsync(TerminalViewModel term, int quietMs, int timeoutMs)
    {
        var clock = Stopwatch.StartNew();
        var last = term.LastOutputTicks;
        var lastChange = Stopwatch.GetTimestamp();
        while (clock.ElapsedMilliseconds < timeoutMs)
        {
            await Task.Delay(5);
            var ticks = term.LastOutputTicks;
            if (ticks != last) { last = ticks; lastChange = Stopwatch.GetTimestamp(); }
            else if ((Stopwatch.GetTimestamp() - lastChange) * 1000.0 / Stopwatch.Frequency >= quietMs) return true;
        }
        return false;
    }

    private static bool TailHas(TerminalViewModel term, string marker, int take)
    {
        if (TerminalViewModel.ControlRendering)
        {
            // 控件模式的行集合在控件缓冲：从 PlainText 末尾取 take 行匹配。
            var text = term.PlainText;
            if (text.Length == 0) return false;
            foreach (var line in text.Split('\n').TakeLast(Math.Max(1, take)))
                if (line.Length > 0 && line.Contains(marker, StringComparison.Ordinal)) return true;
            return false;
        }
        var rows = term.Lines;
        for (var i = Math.Max(0, rows.Count - take); i < rows.Count; i++)
        {
            var text = rows[i].Text;
            if (text.Length > 0 && text.Contains(marker, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    private static async Task<bool> WaitTailAsync(TerminalViewModel term, Func<string, bool> predicate,
        int timeoutMs, int pollMs)
    {
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < timeoutMs)
        {
            var hit = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                // 控件模式的行集合由控件持有（VM.Lines 只有本地回显）：从 PlainText 的末尾行匹配。
                if (TerminalViewModel.ControlRendering)
                {
                    var text = term.PlainText;
                    if (text.Length == 0) return false;
                    foreach (var line in text.Split('\n').TakeLast(60))
                    {
                        var trimmed = line.TrimEnd('\r');
                        if (trimmed.Length > 0 && predicate(trimmed)) return true;
                    }
                    return false;
                }
                var rows = term.Lines;
                if (rows.Count == 0) return false;
                for (var i = Math.Max(0, rows.Count - 60); i < rows.Count; i++)
                {
                    var text = rows[i].Text;
                    if (text.Length > 0 && predicate(text)) return true;
                }
                return false;
            });
            if (hit) return true;
            await Task.Delay(pollMs);
        }
        return false;
    }

    /// <summary>空闲 CPU：停掉帧采样器（它每 16 ms 打一拍，约 2–3% 单核）再计时。</summary>
    private async Task<double> MeasureIdleCpuAsync(int windowMs)
    {
        _frameTimer?.Stop();
        await Task.Delay(300);
        var proc = Process.GetCurrentProcess();
        var cpu0 = proc.TotalProcessorTime;
        await Task.Delay(windowMs);
        proc.Refresh();
        var ms = (proc.TotalProcessorTime - cpu0).TotalMilliseconds;
        _frameTimer?.Start();
        return ms;
    }

    /// <summary>
    /// 托管堆大小。GC 必须在有 UI 线程之外的线程上跑：收尾刚关掉的 PTY 时终结器会排到 UI 线程，
    /// 在 UI 线程上 <c>WaitForPendingFinalizers</c> 会和它互相等待。
    /// </summary>
    private static async Task<double> ManagedMbAsync()
    {
        await Dispatcher.UIThread.InvokeAsync(() => { });
        return await Task.Run(() =>
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            return GC.GetTotalMemory(true) / (1024.0 * 1024.0);
        });
    }

    private static double Median(List<double> values)
    {
        if (values.Count == 0) return 0;
        var sorted = values.OrderBy(v => v).ToList();
        return sorted[sorted.Count / 2];
    }

    /// <summary>
    /// 关掉一条终端页签；运行中的页签会先弹关闭确认（R1），探针按真实 UI 流程确认。
    /// 不确认的话页签会留在集合里，后续「4 页签」读数就不是 4 条。
    /// </summary>
    private static async Task CloseTabWithConfirmAsync(MainWindowViewModel vm, string id)
    {
        await Dispatcher.UIThread.InvokeAsync(() => vm.CloseTerminalTabCommand.Execute(id));
        if (string.Equals(vm.PendingCloseTerminalId, id, StringComparison.Ordinal))
            await Dispatcher.UIThread.InvokeAsync(() => vm.ConfirmCloseTerminalCommand.Execute(null));
    }

    /// <summary>
    /// 走按钮自己的点击入口（<c>IClickableControl.RaiseClick</c>）：Click 事件与 Command 都会执行，
    /// 与指针点击的差别只剩命中测试。锁屏期间无法注入真实指针，R1 设置页验收用这一条。
    /// </summary>
    private static void PerformClick(Button? button)
    {
        if (button is null) return;
        // 直接 RaiseEvent 不会走 Button.OnClick；Click 处理器与 Command 这里各补一次。
        button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        if (button.Command?.CanExecute(button.CommandParameter) == true)
            button.Command.Execute(button.CommandParameter);
    }

    private static double Percentile(List<double> sorted, double q)
    {
        if (sorted.Count == 0) return 0;
        var index = (int)Math.Ceiling(sorted.Count * q) - 1;
        return sorted[Math.Clamp(index, 0, sorted.Count - 1)];
    }

    /// <summary>
    /// 拖放专项取证：用真实文件项构造 <see cref="DataTransfer"/>，向终端面板投递 <see cref="DragDrop.DropEvent"/>，
    /// 断言面板把含空格的路径加引号后粘贴进 PTY 并在终端输出里看到回显。
    /// 处理器在两种形态各自注册（控件形态 <see cref="TerminalPanel"/>，LEGACY <see cref="LegacyTerminalPanel"/>）。
    /// </summary>
    private async Task RunTerminalDropProbeAsync(string dir)
    {
        var probePath = Path.Combine(dir, "13e-terminal-drop.probe.txt");
        var droppedFile = Path.Combine(dir, "drop probe.txt");
        var lines = new List<string>();
        await File.WriteAllTextAsync(droppedFile, "coax drop probe\n");
        var itemPath = droppedFile;
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            // 拖放处理器：控件形态挂在 TerminalPanel、LEGACY 形态挂在 LegacyTerminalPanel。
            // 右栏页签 / 工作台里可能同时存在多个面板：按 DataContext 认准主终端那一个，优先可见实例，
            // 避免把事件投到隐藏面板导致「投递成功但没人显示」。
            var control = TerminalViewModel.ControlRendering;
            Control? panel = null;
            var candidates = 0;
            if (control)
            {
                var panels = this.GetVisualDescendants().OfType<TerminalPanel>()
                    .Where(p => ReferenceEquals(p.DataContext, _vm?.Terminal)).ToArray();
                candidates = panels.Length;
                panel = panels.FirstOrDefault(p => p.IsEffectivelyVisible) ?? panels.FirstOrDefault();
            }
            else
            {
                var panels = this.GetVisualDescendants().OfType<LegacyTerminalPanel>()
                    .Where(p => ReferenceEquals(p.DataContext, _vm?.Terminal)).ToArray();
                candidates = panels.Length;
                panel = panels.FirstOrDefault(p => p.IsEffectivelyVisible) ?? panels.FirstOrDefault();
            }
            var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
            var file = storage is null || !File.Exists(droppedFile)
                ? null
                : await storage.TryGetFileFromPathAsync(new Uri(droppedFile));
            lines.Add($"mode={(control ? "control" : "legacy")} panel={panel is not null} candidates={candidates} " +
                      $"visible={(panel?.IsEffectivelyVisible ?? false)} running={_vm?.Terminal.Running} " +
                      $"allowDrop={panel is not null && DragDrop.GetAllowDrop(panel)} storageFile={file is not null}");
            if (panel is not null)
            {
                var panelVm = panel switch
                {
                    TerminalPanel tp => tp.VmForProbe,
                    LegacyTerminalPanel lp => lp.VmForProbe,
                    _ => null,
                };
                lines.Add($"panelVmSame={ReferenceEquals(panelVm, _vm?.Terminal)} panelVmRunning={panelVm?.Running} " +
                          $"panelDataContextSame={ReferenceEquals(panel.DataContext, _vm?.Terminal)}");
            }
            if (panel is null || file is null)
            {
                lines.Add("skip: 未找到绑定主终端的可见面板，或文件项构造失败");
                return;
            }
            // 文件项走 URI 往返后会规范化（短名 → 长名），期望文本以它自己的 Path 为准。
            itemPath = file.Path.LocalPath;
            lines.Add($"itemPath='{itemPath}'");
            lines.Add($"beforeLen={_vm?.Terminal.PlainText.Length ?? -1}");
            var transfer = new DataTransfer();
            transfer.Add(DataTransferItem.Create(DataFormat.File, file));
            var args = new DragEventArgs(DragDrop.DropEvent, transfer, panel, new Point(8, 8), KeyModifiers.None);
            panel.RaiseEvent(args);
            lines.Add($"dropHandled={args.Handled} dropEffects={args.DragEffects}");
        });
        if (lines[^1].StartsWith("skip", StringComparison.Ordinal))
        {
            await File.WriteAllTextAsync(probePath, string.Join("\n", lines) + "\n");
            return;
        }
        await Task.Delay(1400);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var afterDrop = _vm?.Terminal.PlainText ?? "";
            var flatDrop = string.Concat(afterDrop.Split('\n').Select(l => l.TrimEnd()));
            lines.Add($"afterDropLen={afterDrop.Length} " +
                      $"afterDropEcho={flatDrop.Contains("drop probe.txt", StringComparison.Ordinal)}");
            File.WriteAllText(probePath, string.Join("\n", lines) + "\n");
        });
        // 对照组：同一 VM 直接粘贴一个标记。用来区分「拖放事件没到处理器」与「粘贴本身没回显」。
        await Dispatcher.UIThread.InvokeAsync(() => _vm?.Terminal.SendPaste("probe-direct-paste-marker"));
        await Task.Delay(1200);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var text = _vm?.Terminal.PlainText ?? "";
            // 终端按列宽折行：把行尾空白去掉再拼成一整串，才能断言跨行的路径与引号。
            var flat = string.Concat(text.Split('\n').Select(l => l.TrimEnd()));
            var quoted = "\"" + itemPath + "\"";
            lines.Add($"afterLen={text.Length} " +
                      $"echoedQuoted={flat.Contains(quoted, StringComparison.Ordinal)} " +
                      $"echoedAny={flat.Contains("drop probe.txt", StringComparison.Ordinal)} " +
                      $"directPaste={flat.Contains("probe-direct-paste-marker", StringComparison.Ordinal)}");
            var dropRow = text.Split('\n').Select(l => l.TrimEnd())
                .FirstOrDefault(l => l.Contains("drop probe.txt", StringComparison.Ordinal)) ?? "";
            lines.Add($"dropRow='{dropRow}'");
            lines.Add($"tail='{TailLines(text, 3)}'");
            File.WriteAllText(probePath, string.Join("\n", lines) + "\n");
        });
        await ShotAsync(dir, "13e-terminal-drop");
        // 清掉输入行里刚粘贴的路径与对照标记，避免后续命令把它们当参数执行。
        await Dispatcher.UIThread.InvokeAsync(() => _vm?.Terminal.SendControl("\u0003"));
        await Task.Delay(400);
    }
}
