#if COAX_PROBE
using System.Diagnostics;
using Avalonia.Threading;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

/// <summary>
/// Ctrl+C 投递实验（<c>COAX_PROBE_CTRLC=1</c>）。
/// <para>
/// 现象：往 ConPTY 输入管道写 <c>0x03</c> 偶发不生效（§1.1 的 T4 见 4 s 不停、补一发即停）。
/// 本探针按不同按下时刻复跑「刷屏 → 按一次 → 看输出是否 150 ms 静默」，第一发未停时补第二发，
/// 逐趟记录两发的读数，用来区分「按键没被 conhost 翻成 CTRL_C_EVENT」与「停止判据不灵」。
/// </para>
/// </summary>
public partial class MainWindow
{
    private const string CtrlCProbeFile = "68-ctrlc.probe.txt";

    private async Task RunCtrlCProbeAsync(string dir)
    {
        var lines = new List<string>();
        var vm = _vm;
        void Add(string s) => lines.Add(s);
        if (vm is null)
        {
            Add("[CC0] vm=<null>");
            WriteProbe(dir, CtrlCProbeFile, lines);
            return;
        }
        try
        {
            foreach (var open in vm.Terminals.ToList()) await CloseTabWithConfirmAsync(vm, open.Id);
            await Task.Delay(150);
            await Dispatcher.UIThread.InvokeAsync(() => vm.NewTerminalTabCommand.Execute(null));
            var row = vm.Terminals[^1];
            await Dispatcher.UIThread.InvokeAsync(() => row.Terminal.EnsureStarted());
            await WaitTailAsync(row.Terminal, static _ => true, 15000, 20);
            var term = row.Terminal;
            var ready = "COAX-CCREADY-" + Environment.TickCount64;
            await Dispatcher.UIThread.InvokeAsync(() => term.SendRaw("Write-Output " + ready + "\r"));
            await WaitTailAsync(term, l => l.Contains(ready, StringComparison.Ordinal), 15000, 20);
            Add($"[CC0] pty={term.HostDiagnostics}");

            // 按下时刻相对「屏上出现本趟刷屏坐标」的延时：0 / 25 / 75 / 150 ms，各 3 趟。
            var delays = new[] { 0, 25, 75, 150 };
            var trial = 0;
            foreach (var delay in delays)
            {
                for (var repeat = 0; repeat < 3; repeat++)
                {
                    trial++;
                    var mark = "COAX-CCSPIN" + trial + "-";
                    // 标记串在命令文本里拆开写：回显的命令行不含连续标记，屏上出现只可能是循环输出。
                    var cmd = "$m='COAX'+'-CCSPIN" + trial + "-'; $sw=[Diagnostics.Stopwatch]::StartNew(); $i=0; " +
                              "while($sw.ElapsedMilliseconds -lt 20000){$i++; \"$m$i\"}\r";
                    await Dispatcher.UIThread.InvokeAsync(() => term.SendRaw(cmd));
                    var started = await WaitTailAsync(term,
                        l => l.Contains(mark, StringComparison.Ordinal), 5000, 5);
                    var seenAt = Stopwatch.StartNew();
                    if (delay > 0) await Task.Delay(delay);
                    var pressGap = seenAt.Elapsed.TotalMilliseconds;
                    var bytes0 = term.StatsBytesIn;
                    await Dispatcher.UIThread.InvokeAsync(() => term.SendRaw("\u0003"));
                    var (firstMs, firstStopped) = await WaitSilenceAsync(term, 150, 800);
                    var firstBytes = term.StatsBytesIn - bytes0;
                    double secondMs = 0;
                    var secondStopped = false;
                    long secondBytes = 0;
                    if (!firstStopped)
                    {
                        var bytes1 = term.StatsBytesIn;
                        await Dispatcher.UIThread.InvokeAsync(() => term.SendRaw("\u0003"));
                        (secondMs, secondStopped) = await WaitSilenceAsync(term, 150, 3000);
                        secondBytes = term.StatsBytesIn - bytes1;
                    }
                    Add($"[CC{trial}] delay={delay} pressGap={pressGap:0.0} started={started} " +
                        $"first={firstMs:0.0}ms stopped={firstStopped} bytes={firstBytes} " +
                        $"second={(firstStopped ? "-" : secondMs.ToString("0.0") + "ms")} stopped2={secondStopped} " +
                        $"bytes2={secondBytes}");
                    if (!firstStopped && !secondStopped)
                    {
                        // 两发都没停：补发到安静，避免后面的趟被这条刷屏占住。
                        for (var extra = 0; extra < 3; extra++)
                        {
                            await Dispatcher.UIThread.InvokeAsync(() => term.SendRaw("\u0003"));
                            await Task.Delay(300);
                        }
                    }
                    await WaitQuietAsync(term, 250, 8000);
                }
            }
        }
        catch (Exception ex)
        {
            Add($"[CC-ERR] {ex.GetType().Name}: {ex.Message}");
            Add(ex.StackTrace ?? "");
        }
        finally
        {
            WriteProbe(dir, CtrlCProbeFile, lines);
        }
    }

    /// <summary>
    /// 等输出安静：<see cref="TerminalViewModel.LastOutputTicks"/> 连续 <paramref name="quietMs"/> 不变
    /// （控件模式的输出不经 FlushOutput，LastFeedTicks 在默认路径上不会更新）。
    /// 返回（最后一次输出变化距按键的毫秒数，是否在超时内安静下来）。
    /// </summary>
    private static async Task<(double Ms, bool Quiet)> WaitSilenceAsync(TerminalViewModel term, int quietMs, int timeoutMs)
    {
        var start = Stopwatch.GetTimestamp();
        var clock = Stopwatch.StartNew();
        var last = term.LastOutputTicks;
        var lastChange = start;
        while (clock.ElapsedMilliseconds < timeoutMs)
        {
            await Task.Delay(4);
            var now = Stopwatch.GetTimestamp();
            var ticks = term.LastOutputTicks;
            if (ticks != last)
            {
                last = ticks;
                lastChange = now;
            }
            else if ((now - lastChange) * 1000.0 / Stopwatch.Frequency >= quietMs)
            {
                return ((lastChange - start) * 1000.0 / Stopwatch.Frequency, true);
            }
        }
        return ((lastChange - start) * 1000.0 / Stopwatch.Frequency, false);
    }
}
#endif
