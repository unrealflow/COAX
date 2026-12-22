#if COAX_PROBE
using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

/// <summary>
/// 场景化性能取证（<c>COAX_PROBE_PERF=1</c>）：每个场景固定夹具 + 固定动作，记录
/// 「动作窗口耗时 / 动作到下一帧的时延 / 场景窗口内的 UI 线程帧间隔分位 / 长帧数」。
/// <para>
/// 同一份文件也编译进改动前的工作树（HEAD），两棵树跑同一个场景脚本，得到同口径的前后对照。
/// 帧间隔来自既有的 16 ms 后台档采样器：p50 稳定在 16、p95 落在 32 是采样粒度的量化结果，
/// 判读时看 &gt;40 ms / &gt;100 ms 的帧数与 fmax，而不是 p95 的小数位。
/// </para>
/// </summary>
public partial class MainWindow
{
    private const string PerfProbeFile = "72-perf-scenes.txt";

    private async Task RunPerfSceneProbeAsync(string dir)
    {
        var lines = new List<string>();
        // MainWindowViewModel is created on window.Opened at Background priority; running before it
        // made the whole perf suite bail out with vm=<null> (perf-scenes-4). Wait for it first.
        for (var i = 0; i < 120 && _vm is null; i++) await Task.Delay(250);
        var vm = _vm;
        if (vm is null)
        {
            lines.Add("[P] vm=<null>");
            lines.Add(MemoryProbeCaliberLine);
            lines.Add(FormatMemoryProbeLine());
            WriteProbe(dir, PerfProbeFile, lines);
            return;
        }

        try
        {
            // C-11：诊断分配采样默认关闭（热路径零 GC 查询），性能探针显式开启并输出 metrics=on。
            SessionController.DiagSamplingEnabledForTest = true;
            // ── 夹具：4 条会话（mock agent 即时就绪），供切换与后台收流复用 ──
            var locals = new List<string>();
            for (var i = 0; i < 4; i++)
            {
                await vm.ProbeNewSessionAsync();
                await vm.ProbeWaitReadyAsync(60000);
                locals.Add(vm.ProbeActiveLocalId);
            }
            lines.Add($"fixture sessions={locals.Count} tabs={vm.SessionTabs.Count} " +
                      $"active='{vm.ProbeActiveLocalId}'");

            // P1 会话切换：在已开的 4 条会话之间来回切 3 轮（纯 UI 路径，不再拉起 agent）。
            var switches = 0;
            var switchMs = new List<string>();
            await PerfSceneAsync(lines, "session-switch", async () =>
            {
                for (var round = 0; round < 3; round++)
                {
                    for (var k = 0; k < locals.Count; k++)
                    {
                        Program.ShotStage = $"switch-r{round}-s{k}";
                        var sw = Stopwatch.StartNew();
                        if (vm.ProbeActivate(locals[k])) switches++;
                        var ms = sw.Elapsed.TotalMilliseconds;
                        await Task.Delay(40);
                        switchMs.Add($"r{round}s{k}={ms:0}");
                    }
                }
            }, settleMs: 500);
            lines.Add($"session-switch.extra switches={switches} {string.Join(" ", switchMs)}");

            // P2 流式追加：贴底时逐条追加 200 行（会话行上限与跟随策略由各自的实现决定）。
            var appendFlushesBefore = vm.Stream.AppendFlushesForTest;
            await PerfSceneAsync(lines, "stream-append", () =>
            {
                for (var i = 0; i < 200; i++)
                {
                    vm.Rows.Add(new SystemRow($"流式追加 {i}：{new string('x', 80)}"));
                }
                return Task.CompletedTask;
            }, settleMs: 900);
            lines.Add($"stream-append.batch flushes={vm.Stream.AppendFlushesForTest - appendFlushesBefore} " +
                      $"maxBatch={vm.Stream.LastAppendBatchSizeForTest}");

            // P3 设置页：打开后按 8 拍滚到底再滚回来（同一段滚动脚本）。
            await PerfSceneAsync(lines, "settings-scroll", async () =>
            {
                vm.SettingsOpen = true;
                await Task.Delay(220);
                lines.Add($"settings-scroll.deferred {SettingsDeferredProbeText} {SettingsOpenProbeText}");
                var scroll = FindNamed<ScrollViewer>("SettingsScroll");
                if (scroll is null) throw new InvalidOperationException("SettingsScroll 未找到");
                var max = Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height);
                for (var i = 0; i <= 8; i++)
                {
                    Program.ShotStage = $"settings-scroll-{i}";
                    scroll.Offset = new Vector(0, max * i / 8.0);
                    await Task.Delay(40);
                }
                for (var i = 8; i >= 0; i--)
                {
                    Program.ShotStage = $"settings-back-{i}";
                    scroll.Offset = new Vector(0, max * i / 8.0);
                    await Task.Delay(40);
                }
                lines.Add($"settings-scroll.deferredEnd {SettingsDeferredProbeText}");
            }, settleMs: 700);
            await Dispatcher.UIThread.InvokeAsync(() => vm.SettingsOpen = false);
            await Task.Delay(300);

            // P4 浮层开合：设置卡连开三次（散点遮罩 / 卡片入场 / 焦点陷阱）。
            await PerfSceneAsync(lines, "overlay-open", async () =>
            {
                for (var i = 0; i < 3; i++)
                {
                    vm.SettingsOpen = true;
                    await Task.Delay(240);
                    vm.SettingsOpen = false;
                    await Task.Delay(240);
                }
            }, settleMs: 500);

            // P5 缩放分栏：右栏宽度按拖拽的同一入口（ApplyLayoutColumns）走 10 拍。
            var splitterDiag = new List<string>();
            await PerfSceneAsync(lines, "splitter", async () =>
            {
                for (var i = 0; i < 10; i++)
                {
                    Program.ShotStage = $"splitter-{i}";
                    _detailsWidth = 380 + (i % 5) * 90;
                    var alloc0 = GC.GetTotalAllocatedBytes();
                    var sw = Stopwatch.StartNew();
                    ApplyLayoutColumns();
                    var applyMs = sw.Elapsed.TotalMilliseconds;
                    await Task.Delay(40);
                    var cols = this.FindControl<Grid>("AppShell") is { } g && g.ColumnDefinitions.Count >= 4
                        ? $"{g.ColumnDefinitions[0].ActualWidth:0}/{g.ColumnDefinitions[3].ActualWidth:0}"
                        : "?";
                    splitterDiag.Add($"{i}:apply={applyMs:0.0}ms," +
                                     $"alloc={(GC.GetTotalAllocatedBytes() - alloc0) / 1024.0:0}KB," +
                                     $"cols={cols}");
                }
            }, settleMs: 500);
            lines.Add($"splitter.diag {string.Join(" ", splitterDiag)}");            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                _detailsWidth = DetailsDefault;
                ApplyLayoutColumns();
            });
            await Task.Delay(300);

            // P6 图片附加：6 MB 夹具一次 + 2 张小图（读盘 / Base64 / 缩略图全链路）。
            var big = Path.Combine(dir, "perf-attach-6mb.png");
            if (!File.Exists(big))
            {
                var bytes = new byte[6 * 1024 * 1024];
                bytes[0] = 0x89; bytes[1] = 0x50; bytes[2] = 0x4E; bytes[3] = 0x47;
                File.WriteAllBytes(big, bytes);
            }
            var attachMs = 0.0;
            var syncMs = 0.0;
            await PerfSceneAsync(lines, "image-attach", async () =>
            {
                var clock = Stopwatch.StartNew();
                var sync = Stopwatch.StartNew();
                vm.AddImageAttachment(big);
                vm.AddImageAttachment(big);
                vm.AddImageAttachment(big);
                // 同步段 = 调用在 UI 线程上实际占用的时间（读盘 / Base64 是否还压在这一拍）。
                syncMs = sync.Elapsed.TotalMilliseconds;
                // 附加完成是异步的（读盘下沉到线程池）：等到队列里真的出现 3 张再收尾。
                while (vm.PendingImages.Count < 3 && clock.ElapsedMilliseconds < 15000) await Task.Delay(10);
                attachMs = clock.Elapsed.TotalMilliseconds;
                await Task.Delay(200);
            }, settleMs: 600);
            lines.Add($"image-attach.extra attachMs={attachMs:0.0} syncMs={syncMs:0.0} pending={vm.PendingImages.Count}");
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                foreach (var image in vm.PendingImages.ToList()) vm.RemoveImageCommand.Execute(image);
            });

            // P7 字号档位：设置页 / 主题菜单一次连写五个字号属性，字体族另算。
            // 改动前每个属性回调各应用一遍应用级资源；改动后合并到下一拍只应用一次。
            await PerfSceneAsync(lines, "font-switch", async () =>
            {
                foreach (var size in new[] { 14.0, 12.0, 16.0, 13.0 })
                {
                    vm.ChatFontSize = size;
                    vm.InputFontSize = size;
                    vm.ChromeFontSize = size - 1;
                    vm.MonoFontSize = size - 1;
                    vm.ThoughtFontSize = size - 1;
                    await Task.Delay(90);
                }
            }, settleMs: 800);

            // P8 代码块：一条 300 行的围栏正文（CodeText 分片 / 语法着色）。
            await PerfSceneAsync(lines, "code-block", () =>
            {
                var fence = "```cs\n" +
                            string.Join("\n", Enumerable.Range(0, 300).Select(i => $"var value{i} = {i};")) +
                            "\n```";
                vm.Rows.Add(new AssistantRow(fence));
                return Task.CompletedTask;
            }, settleMs: 900);

            // P9 多会话并发：A 发一轮后切到 B，再给 B 发一轮——A 的流在后台继续。
            string multiSteps = "";
            var multiSend = "sendA=-:rows=0:waitMs=0 sendB=-:rows=0:waitMs=0";
            await PerfSceneAsync(lines, "multi-session", async () =>
            {
                vm.ResetFlushDiagFor(locals[0]);
                vm.ResetFlushDiagFor(locals[1]);
                var s0 = GC.GetTotalAllocatedBytes();
                vm.ProbeActivate(locals[0]);
                await Task.Delay(120);
                // 保留发送 Task 并轮询落行：发送异常 / 基线阻塞要显式报出来，不能静默丢弃。
                var sendA = vm.ProbeSendAsync("后台会话 A：请输出较长的说明，分多段。");
                var reportA = await WaitProbeSendAsync(vm, sendA, locals[0], 2, 8000);
                var s1 = GC.GetTotalAllocatedBytes();
                vm.ProbeActivate(locals[1]);
                await Task.Delay(120);
                var s2 = GC.GetTotalAllocatedBytes();
                var sendB = vm.ProbeSendAsync("前台会话 B：请输出较长的说明，分多段。");
                var reportB = await WaitProbeSendAsync(vm, sendB, locals[1], 2, 8000);
                var s3 = GC.GetTotalAllocatedBytes();
                multiSteps = $"startA={(s1 - s0) / 1048576.0:0}MB switch={(s2 - s1) / 1048576.0:0}MB " +
                             $"sendB+stream={(s3 - s2) / 1048576.0:0}MB";
                multiSend = $"sendA={reportA} sendB={reportB}";
            }, settleMs: 2500);
            lines.Add($"multi-session.extra rowsA={vm.ProbeRowCount(locals[0])} " +
                      $"rowsB={vm.ProbeRowCount(locals[1])} tabs={vm.SessionTabs.Count} {multiSend}");
            lines.Add($"multi-session.diag A={vm.ProbeFlushDiagText(locals[0])} B={vm.ProbeFlushDiagText(locals[1])}");
            if (multiSteps.Length > 0) lines.Add($"multi-session.steps {multiSteps}");

            await ShotAsync(dir, "72-perf-scenes");
        }
        catch (Exception ex)
        {
            lines.Add($"[P] 场景异常 {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            lines.Add(MemoryProbeCaliberLine);
            // 全部场景结束后强制 GC 取存活堆，避免把场景垃圾算进 liveHeapMB。
            lines.Add(FormatMemoryProbeLine(forceLiveHeap: true));
            WriteProbe(dir, PerfProbeFile, lines);
        }
    }

    /// <summary>等待探针发送完成且目标会话落到阈值行数（或超时）；失败 / 早退立即结束，返回状态摘要。</summary>
    private static async Task<string> WaitProbeSendAsync(MainWindowViewModel vm, Task<SendDispatchResult> send,
        string localId, int minRows, int timeoutMs)
    {
        var clock = Stopwatch.StartNew();
        // 行数到阈值即停；只有明确拒绝（Rejected / RejectedConsumed 不会再落行）时早退，
        // Queued 仍可能被排空后继续落行，继续等到阈值或超时。
        while (clock.ElapsedMilliseconds < timeoutMs && vm.ProbeRowCount(localId) < minRows)
        {
            if (send.IsFaulted || send.IsCanceled) break;
            if (send.IsCompletedSuccessfully &&
                send.Result is SendDispatchResult.Rejected or SendDispatchResult.RejectedConsumed) break;
            await Task.Delay(50);
        }
        var rows = vm.ProbeRowCount(localId);
        string outcome;
        if (send.IsCompletedSuccessfully)
        {
            outcome = send.Result.ToString();
        }
        else if (send.IsFaulted)
        {
            // 观察异常并把类型 / 消息写进 extra，避免未观察任务异常被静默吞掉。
            var ex = send.Exception?.GetBaseException();
            outcome = $"fault:{ex?.GetType().Name}:{ex?.Message}";
        }
        else if (send.IsCanceled)
        {
            outcome = "canceled";
        }
        else
        {
            // 行数已达标但任务仍未完成：挂 continuation 观察异常，避免未观察任务异常被静默吞掉。
            _ = send.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            outcome = "pending";
        }
        outcome = outcome.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (outcome.Length > 160) outcome = outcome[..160];
        return $"{outcome}:rows={rows}:waitMs={clock.ElapsedMilliseconds}";
    }

    /// <summary>
    /// 单个场景：清帧采样 → 在 UI 线程跑动作 → 等一个 Render 档回调量「动作到下一帧」→
    /// 静置后按分位汇总帧间隔。
    /// </summary>
    private async Task PerfSceneAsync(List<string> lines, string name, Func<Task> action, int settleMs)
    {
        try
        {
            await Task.Delay(250);
            Program.ShotStage = name;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                _frameGaps.Clear();
                _longFrameGaps.Clear();
                _midFrameGaps.Clear();
            });
            var gc0 = GC.CollectionCount(0);
            var gc2 = GC.CollectionCount(2);
            var alloc0 = GC.GetTotalAllocatedBytes();
            var pause0 = GC.GetTotalPauseDuration();

            var actClock = Stopwatch.StartNew();
            double actMs = 0;
            await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                await action();
                actMs = actClock.Elapsed.TotalMilliseconds;
            }, DispatcherPriority.Input);

            var paintClock = Stopwatch.StartNew();
            double paintMs = 0;
            await Dispatcher.UIThread.InvokeAsync(
                () => paintMs = paintClock.Elapsed.TotalMilliseconds, DispatcherPriority.Render);

            // 动作窗口结束后的收尾段单独打标：长帧落在「动作里」还是「动作后的落定」要能分开读。
            Program.ShotStage = name + ":settle";
            await Task.Delay(settleMs);
            List<double> gaps = [];
            string longText = "";
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                gaps = _frameGaps.OrderBy(x => x).ToList();
                // 长帧归属：这一拍落在哪个子阶段（场景内每步都改 ShotStage）。
                longText = string.Join(",", _midFrameGaps
                    .Select(g => $"{g.Stage}:{g.GapMs:0}"));
                _frameGaps.Clear();
                _longFrameGaps.Clear();
                _midFrameGaps.Clear();
            });

            var gt40 = gaps.Count(g => g > 40);
            var gt100 = gaps.Count(g => g > 100);
            var inpMs = await InputToRenderAsync();
            var allocMb = (GC.GetTotalAllocatedBytes() - alloc0) / (1024.0 * 1024.0);
            // 长帧里有可能是 GC 暂停（与场景分配量正相关）：单独报一段总暂停，别把 GC 当成布局热点。
            var pauseMs = (GC.GetTotalPauseDuration() - pause0).TotalMilliseconds;
            lines.Add($"scene={name} actMs={actMs:0.0} paintMs={paintMs:0.0} inpMs={inpMs:0.0} frames={gaps.Count} " +
                      $"f50={Pct(gaps, 0.50):0.0} f95={Pct(gaps, 0.95):0.0} " +
                      $"fmax={(gaps.Count > 0 ? gaps[^1] : 0):0.0} gt40={gt40} gt100={gt100} " +
                      $"gc0={GC.CollectionCount(0) - gc0} gc2={GC.CollectionCount(2) - gc2} allocMB={allocMb:0.0} " +
                      $"gcpauseMs={pauseMs:0.0} long={gt100} {longText}");
        }
        catch (Exception ex)
        {
            lines.Add($"scene={name} error={ex.GetType().Name}:{ex.Message}");
        }
    }

    /// <summary>
    /// 输入延迟：合成一次按键（走窗口真实 Tunnel 键盘处理链）→ 在 Input 档派发 →
    /// 等 Render 档回调，量这一整段耗时。与 <c>input.paint</c> 探针同口径。
    /// </summary>
    private async Task<double> InputToRenderAsync()
    {
        var clock = Stopwatch.StartNew();
        await Dispatcher.UIThread.InvokeAsync(
            () => RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F23 }),
            DispatcherPriority.Input);
        await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Render);
        return clock.Elapsed.TotalMilliseconds;
    }

    /// <summary>
    /// 性能场景收尾的内存读数：跨轮次对比用，单位 MB。
    /// 口径：privMB 是验收口径；heapMB 为 GC.GetTotalMemory(false)（未强制 GC）；
    /// gcFragMB 是 GC 碎片；liveHeapMB 为全部场景结束后 GC.GetTotalMemory(true)（强制 GC 后存活堆）。
    /// </summary>
    private const string MemoryProbeCaliberLine =
        "memory.caliber privMB=验收口径 heapMB=未强制GC gcFragMB=GC碎片 liveHeapMB=强制GC后存活堆";

    private static string FormatMemoryProbeLine(bool forceLiveHeap = false)
    {
        using var process = Process.GetCurrentProcess();
        var wsMb = process.WorkingSet64 / 1048576.0;
        var privMb = process.PrivateMemorySize64 / 1048576.0;
        var heapMb = GC.GetTotalMemory(false) / 1048576.0;
        var info = GC.GetGCMemoryInfo();
        var lohBytes = info.GenerationInfo.Length > 3 ? info.GenerationInfo[3].SizeAfterBytes : 0;
        var lohMb = lohBytes / 1048576.0;
        var fragMb = info.FragmentedBytes / 1048576.0;
        var liveField = forceLiveHeap
            ? string.Create(CultureInfo.InvariantCulture,
                $" liveHeapMB={(GC.GetTotalMemory(true) / 1048576.0):0.0}")
            : "";
        return string.Create(CultureInfo.InvariantCulture,
            $"memory.wsMB={wsMb:0.0} privMB={privMb:0.0} heapMB={heapMb:0.0} " +
            $"lohMB={lohMb:0.0} gcFragMB={fragMb:0.0}{liveField} threads={process.Threads.Count}");
    }

    private static double Pct(List<double> sorted, double q)
    {
        if (sorted.Count == 0) return 0;
        var index = (int)Math.Ceiling(sorted.Count * q) - 1;
        return sorted[Math.Clamp(index, 0, sorted.Count - 1)];
    }
}
#endif
