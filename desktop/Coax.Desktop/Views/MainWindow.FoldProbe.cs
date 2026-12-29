#if COAX_PROBE
using System.Text;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Coax.Acp;
using Coax.Desktop.Controls;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

/// <summary>
/// 折叠三态 / 选中反白 / 粘性提示头的真实宿主取证（<c>COAX_PROBE_FOLD=1</c>）。
/// <para>
/// 每个阶段都走生产路径：表头 <see cref="Button"/> 发一次 <c>Click</c>，命中 XAML 上挂的
/// <c>App.OnFoldHeaderClick</c>（一次单击 = 一次 next_fold_mode），随后同样执行 run 重整与视口锚定；
/// 每次点击都回读 <c>ScrollViewer.Offset/Extent</c> 与被点行的 <c>TranslatePoint</c> 顶边，
/// 读数写 <c>70-fold.probe.txt</c>，每阶段落一张整窗图与布局树。
/// 静默运行（配合 <c>--shot-quiet</c>），不注入鼠标、不抢前台。
/// </para>
/// </summary>
public partial class MainWindow
{
    private const string FoldProbeFile = "70-fold.probe.txt";

    /// <summary>
    /// 逐动画帧采样：回调挂在 <see cref="TopLevel.RequestAnimationFrame"/> 上，每帧绘制前执行一次，
    /// 读到的几何就是该帧交付给合成器的状态。布局拍（<c>LayoutUpdated</c>）一帧内可能连跑多趟，
    /// 抓到的是未提交的中间态；两者要分开统计。
    /// </summary>
    private sealed class AnimationFrameSampler : IDisposable
    {
        private readonly TopLevel _target;
        private readonly Action _sample;
        private bool _running;

        public AnimationFrameSampler(TopLevel target, Action sample)
        {
            _target = target;
            _sample = sample;
        }

        /// <summary>已采到的帧数。</summary>
        public int Ticks { get; private set; }

        public void Start()
        {
            if (_running) return;
            _running = true;
            _target.RequestAnimationFrame(OnFrame);
        }

        private void OnFrame(TimeSpan _)
        {
            if (!_running) return;
            Ticks++;
            _sample();
            _target.RequestAnimationFrame(OnFrame);
        }

        public void Dispose() => _running = false;
    }

    private async Task RunFoldProbeAsync(string dir)
    {
        Directory.CreateDirectory(dir);

        // 等回合收尾再取证：流式追加会同时改变 extent、行高与视口偏移，测量窗口里混进这些变化
        // 会把「点击 / 折叠后的行顶」读成虚拟化重估的位移。回放 / restart 档不在这里等。
        if (Environment.GetEnvironmentVariable("COAX_PROBE_FOLD") != "restart")
        {
            for (var i = 0; i < 450; i++)
            {
                var busy = await Dispatcher.UIThread.InvokeAsync(() => _vm?.IsBusy == true);
                if (!busy) break;
                await Task.Delay(200);
            }
        }

        // 重启档：只读启动态（ui.showThinking 的读路径 + 思考行是否重建），用来核对持久化。
        if (Environment.GetEnvironmentVariable("COAX_PROBE_FOLD") == "restart")
        {
            // 等这一轮产生正文 / 工具行再读数：思考行是否被持久化的 false 挡在渲染窗口外，
            // 只有数据到达之后才有意义。
            for (var i = 0; i < 100; i++)
            {
                var ready = await Dispatcher.UIThread.InvokeAsync(() =>
                    _vm is { } vm && vm.DisplayRows.Count > 3 &&
                    vm.DisplayRows.Any(r => r is ToolRow or ToolBatchRow));
                if (ready) break;
                await Task.Delay(200);
            }
            await Task.Delay(800);

            var restartReport = new StringBuilder();
            var state = await Dispatcher.UIThread.InvokeAsync(() =>
                $"showThinking={_vm?.ShowThinking} thoughtRows={_vm?.DisplayRows.OfType<ThoughtRow>().Count()} " +
                $"rows={_vm?.DisplayRows.Count}");
            restartReport.AppendLine("# Coax 隐藏思考重启回读");
            restartReport.AppendLine(state);
            await CaptureAsync("80-restart-hidden", restartReport);
            await Dispatcher.UIThread.InvokeAsync(() =>
                File.WriteAllText(Path.Combine(dir, "80-restart.probe.txt"), restartReport.ToString()));
            return;
        }

        // --autorun 的回合是流式的：等到截断组样本的收尾工具（probe_tail）落地再开始，
        // 之后的折叠不再受流式追加干扰。回放档没有 mock 回合，等会话载入即可。
        if (Program.LoadSessionId is null)
        {
            for (var i = 0; i < 300; i++)
            {
                var ready = await Dispatcher.UIThread.InvokeAsync(() =>
                    _vm?.DisplayRows.OfType<ToolRow>().Any(t => t.Name == "probe_tail") == true);
                if (ready) break;
                await Task.Delay(200);
            }
            await Task.Delay(1200);
        }
        Console.WriteLine($"PROBE-STAGE fold.ready appMs={Program.StartedAt.ElapsedMilliseconds}");

        // 定向档位：只跑顶部可达性一站（合成长会话，或 --load-session 的真实回放）。
        if (Environment.GetEnvironmentVariable("COAX_PROBE_FOLD_ONLY") is { Length: > 0 } foldOnly)
        {
            var only = new StringBuilder($"# {foldOnly} only\n");
            only.AppendLine(foldOnly switch
            {
                "scrollup-slow" => await MeasureReplaySlowScrollUpAsync(),
                "scrollup" => Program.LoadSessionId is null
                    ? await MeasureScrollUpPersistAsync()
                    : await MeasureReplayScrollUpAsync(),
                _ => $"<unknown fold-only {foldOnly}>",
            });
            await Dispatcher.UIThread.InvokeAsync(() =>
                File.WriteAllText(Path.Combine(dir, "70-fold.probe.txt"), only.ToString()));
            return;
        }

        var report = new StringBuilder();
        report.AppendLine("# Coax 折叠 / 选区 / 粘性提示头取证");
        report.AppendLine($"dir={dir}");

        await CaptureAsync("70-fold-start", report);
        await ReportStickyAsync("70-fold-start", report);
        await ReportLayoutAsync("70-fold-start", report);
        report.AppendLine(await DescribeTranscriptPanelsAsync());

        // 截断组要在用户提问（输入会按 ChatACP 的窗口规则重算窗口头）之前读：12 / 30 两段 run
        // 由 mock 回合的生产扫描路径生成，这里只回读组头与保留条数。
        await RunTruncationProbeAsync(report);

        // ── 浏览态中段：单击展开视口内的工具行，被点的行顶边必须留在原位 ──
        // 会话流刚落地、只有视口内的行被实现：此时 extent 没有被未实现行的高估污染。
        await ScrollToAsync(0);
        await SettleAsync();
        ToolRow? midTool = null;
        var midCandidates = await Dispatcher.UIThread.InvokeAsync(() =>
            _vm!.DisplayRows.OfType<ToolRow>()
                .Where(t => t.IsFoldable && !ToolBatchRow.IsRunMember(t)).Take(4).ToList());
        foreach (var candidate in midCandidates)
        {
            await Dispatcher.UIThread.InvokeAsync(() => candidate.SetFoldMode(FoldMode.Collapsed));
            await SettleAsync();
            if (!await RealizeRowAsync(candidate, fromBottom: false)) continue;
            await CenterRowAsync(candidate);
            // 模板未应用时行在场但表头按钮不存在：换下一条候选，别报假的点击结果。
            if (await Dispatcher.UIThread.InvokeAsync(() => FindHeaderButton(candidate) is not null))
            {
                midTool = candidate;
                break;
            }
        }
        if (midTool is not null)
        {
            var browseRef = await FindVisibleAboveAsync(midTool);
            report.AppendLine(await ClickHeaderMeasuredAsync("anchor.browse expand", midTool, browseRef, pointer: true));
            report.AppendLine($"77b-anchor-browse state={await Dispatcher.UIThread.InvokeAsync(() =>
                midTool switch
                {
                    ToolRow tool => $"tool {tool.Name} fold={tool.FoldMode}",
                    _ => "-",
                })}");
            await CaptureAsync("77b-anchor-browse", report);
            if (await RealizeRowAsync(midTool, fromBottom: false)) await CenterRowAsync(midTool);
            var restoreRef = await FindVisibleAboveAsync(midTool);
            report.AppendLine(await ClickHeaderMeasuredAsync("anchor.browse restore", midTool, restoreRef, pointer: true));
            await SettleAsync();
        }
        else
        {
            report.AppendLine("anchor.browse=<no-foldable-row-in-view>");
        }

        await ScrollToAsync(0);
        await SettleAsync();

        // 折叠时序：工具 → 思考 → 工具按到达序号显示（三态行序核对）。
        await RunChronologyProbeAsync(report);

        // 子代理：spawned / progress / finished 走真实 ACP 通知建行，一个完成、一个仍在运行。
        await ReportSubagentAsync(report);

        // 「查看全文」浮层 + 全文复制 + 组摘要复制：真实浮层与剪贴板读回。
        await RunToolOutputProbeAsync(report);

        // ── 思考：双击表头 → Expanded → 再双击 → 尾部预览 ──
        var thought = await Dispatcher.UIThread.InvokeAsync(() =>
            _vm?.DisplayRows.OfType<ThoughtRow>().FirstOrDefault(t => t.Text.Length > 0));
        if (thought is not null)
        {
            await ScrollToAsync(0);
            var user = await Dispatcher.UIThread.InvokeAsync(() =>
                _vm?.DisplayRows.OfType<UserRow>().FirstOrDefault());
            if (user is not null)
            {
                await ReportUserPromptAsync("70b-user-prompt", user, report);
                await CaptureAsync("70b-user-prompt", report);
            }
            if (await RealizeRowAsync(thought, fromBottom: false))
            {
                report.AppendLine(await ClickHeaderMeasuredAsync("thought.singleclick expand", thought));
                await SettleAsync();
                AppendThought(report, "71-thought-expanded", thought);
                await CaptureAsync("71-thought-expanded", report);

                report.AppendLine(await ClickHeaderMeasuredAsync("thought.singleclick collapse", thought));
                await SettleAsync();
                AppendThought(report, "72-thought-preview", thought);
                await CaptureAsync("72-thought-preview", report);

                // Truncated（Grok 的尾部预览）只在流式期出现：这里直接置到该态，核对渲染预算。
                await Dispatcher.UIThread.InvokeAsync(() => thought.SetFoldMode(FoldMode.Preview));
                await SettleAsync();
                AppendThought(report, "72b-thought-truncated", thought);
                await ReportThoughtPreviewAsync("72b-thought-truncated", thought, report);
                await CaptureAsync("72b-thought-truncated", report);
            }
            else
            {
                report.AppendLine("thought=<not realized>");
            }
        }
        else
        {
            report.AppendLine("thought=<none with preview>");
        }

        // ── 工具行（Other 动词，两态 Collapsed ↔ Expanded）：双击展开 / 收起 ──
        // 落点取回合最后一条独立工具：它始终在末尾视口内，虚拟化必定已实现。
        var tool = await Dispatcher.UIThread.InvokeAsync(() =>
            _vm?.DisplayRows.OfType<ToolRow>().LastOrDefault(t => t.Name == "probe_tail"));
        if (tool is not null)
        {
            var toolRealized = await RealizeRowAsync(tool, fromBottom: true);
            if (!toolRealized)
            {
                // 长思考抬高会话后，虚拟化可能把末尾工具留在缓存区外：先让面板 BringIntoView 再复扫。
                var brought = await BringRowIntoViewAsync(tool);
                await SettleAsync();
                toolRealized = brought && await RealizeRowAsync(tool, fromBottom: true);
                report.AppendLine($"tool.realize.retry brought={brought} realized={toolRealized} " +
                                  $"onScreen={await RowOnScreenAsync(tool)}");
            }
            if (toolRealized)
            {
                report.AppendLine(await ClickHeaderMeasuredAsync("tool.click.collapse", tool));
                await SettleAsync();
                AppendTool(report, "73-tool-expanded", tool);
                await CaptureAsync("73-tool-expanded", report);

                // 展开后的行更高，虚拟化会把它推出视口：收回前重新滚到它，否则找不到已实现的表头，
                // 双击没收起（上一轮就是这样误报 collapse=False）。
                var reRealized = await RealizeRowAsync(tool, fromBottom: true);
                report.AppendLine($"tool.collapse.realized={reRealized} " +
                                  $"onScreen={await RowOnScreenAsync(tool)}");
                report.AppendLine(await ClickHeaderMeasuredAsync("tool.click.expand", tool));
                await SettleAsync();
                AppendTool(report, "74-tool-collapsed", tool);
                await CaptureAsync("74-tool-collapsed", report);

                // 选中反白 / 完成 flash：截图必须包含目标行，先滚回视口再取。
                var selectedInView = await RealizeRowAsync(tool, fromBottom: true);
                report.AppendLine($"tool.selected.inView={selectedInView} onScreen={await RowOnScreenAsync(tool)}");
                await Dispatcher.UIThread.InvokeAsync(() => tool.IsSelected = true);
                await SettleAsync();
                await CaptureAsync("75-row-selected", report);
                await Dispatcher.UIThread.InvokeAsync(() => tool.IsSelected = false);

                // 完成 flash：Grok 的 400 ms 强调底（样式类 finished）。直接置位取同一视觉态，
                // 并对照清位后的常态；置位 / 清位之间的像素差应只落在该行背景。
                await RealizeRowAsync(tool, fromBottom: true);
                await Dispatcher.UIThread.InvokeAsync(() => tool.JustFinished = true);
                await SettleAsync();
                await CaptureAsync("75b-finish-flash", report);
                report.AppendLine($"flash justFinished={await Dispatcher.UIThread.InvokeAsync(() => tool.JustFinished)} " +
                                  $"row={tool.Name} onScreen={await RowOnScreenAsync(tool)}");
                await Dispatcher.UIThread.InvokeAsync(() => tool.JustFinished = false);
                await SettleAsync();
                await CaptureAsync("75c-flash-off", report);
            }
            else
            {
                var onScreen = await RowOnScreenAsync(tool);
                var diag = await Dispatcher.UIThread.InvokeAsync(() =>
                    $"presenter={FindRowPresenter(tool) is not null} " +
                    $"header={FindHeaderButton(tool) is not null} top={PresenterTopAny(tool)?.ToString("0.0") ?? "null"} " +
                    $"offset={(_scroll?.Offset.Y ?? -1):0.0} extent={(_scroll?.Extent.Height ?? -1):0.0} " +
                    $"viewport={(_scroll?.Viewport.Height ?? -1):0.0} inDisplay={_vm?.DisplayRows.Contains(tool)}");
                report.AppendLine($"tool=<not realized> onScreen={onScreen} {diag}");
            }
        }
        else
        {
            report.AppendLine("tool=<none>");
        }

        // ── 组头：单击展开批行，再点批内单行（用户点「执行 N 条命令」/ 其成员的同一路径）──
        ToolBatchRow? FindRunBatch() => _vm?.DisplayRows.OfType<ToolBatchRow>()
            .FirstOrDefault(b => b.Items.Count >= 2 && b.Items.Any(i => ToolBatchRow.IsRunMember(i)));
        var batch = await Dispatcher.UIThread.InvokeAsync(FindRunBatch);
        if (batch is null)
        {
            // 全展开态里每条工具行都可折，归一规则会把成员已展开的组头解散（子代理行带正文后
            // 同样如此），这一段在展开态没有组头可点；先收起全部让 run 重新成组再走同一条路径。
            await Dispatcher.UIThread.InvokeAsync(() => _vm?.SetAllFolds(false));
            await SettleAsync();
            report.AppendLine("batch.recovered=CollapseAll");
            batch = await Dispatcher.UIThread.InvokeAsync(FindRunBatch);
        }
        if (batch is not null)
        {
            if (await RealizeRowAsync(batch, fromBottom: false))
            {
                var before = await Dispatcher.UIThread.InvokeAsync(() =>
                    $"open={batch.IsOpen} rows={_vm!.DisplayRows.Count} items={batch.Items.Count}");
                report.AppendLine("batch.before " + before);
                report.AppendLine(await ClickHeaderMeasuredAsync("batch.singleclick", batch));
                var after = await Dispatcher.UIThread.InvokeAsync(() =>
                    $"open={batch.IsOpen} rows={_vm!.DisplayRows.Count} " +
                    $"inDisplay={_vm.DisplayRows.Contains(batch)} items={batch.Items.Count}");
                report.AppendLine("batch.after " + after);
                var openBatch = await Dispatcher.UIThread.InvokeAsync(() =>
                    _vm?.DisplayRows.OfType<ToolBatchRow>()
                        .FirstOrDefault(b => b.Items.Count >= 2 && b.IsOpen));
                report.AppendLine($"batch.open={openBatch is not null}");
                if (openBatch is not null)
                {
                    // 展开后批行变高，虚拟化可能把它移出视口：重新滚回来，批内成员才有 presenter。
                    var batchBack = await RealizeRowAsync(openBatch, fromBottom: false);
                    report.AppendLine($"batch.open.realized={batchBack}");
                    await SettleAsync();
                    await CaptureAsync("76-batch-open", report);
                }

                // 批内 read 行：双击进 Truncated（尾部预览卡），核对 5+3 的视觉行预算与 MaxLines。
                var read = openBatch is null
                    ? null
                    : await Dispatcher.UIThread.InvokeAsync(() => openBatch.Items.FirstOrDefault());
                if (read is not null)
                {
                    report.AppendLine(await ClickHeaderMeasuredAsync("read.singleclick", read));
                    await SettleAsync();
                    AppendTool(report, "76b-read-preview", read);
                    // 预览卡把批行撑高，外层虚拟化可能连批行一起回收：先把批行滚回视口，
                    // 再把成员滚进可见区，几何与截图才有 presenter。
                    var batchAgain = await RealizeRowAsync(openBatch!, fromBottom: false);
                    var readRealized = batchAgain && await BringRowIntoViewAsync(read);
                    await SettleAsync();
                    report.AppendLine($"76b.read.batchRealized={batchAgain} broughtIntoView={readRealized} " +
                                      $"onScreen={await RowOnScreenAsync(read)}");
                    await ReportPreviewGeometryAsync("76b-read-preview", read, report);
                    await CaptureAsync("76b-read-preview", report);
                }

                // 再点同一条组头收起：收起后批行变矮，extent 收缩；浏览态的偏移必须留在原处，
                // 不能被夹到新的底部（用户「点了还在跳」的第二个常见来源）。
                if (openBatch is not null)
                {
                    await RealizeRowAsync(openBatch, fromBottom: false);
                    report.AppendLine(await ClickHeaderMeasuredAsync("batch.singleclick close", openBatch, pointer: true));
                    var closed = await Dispatcher.UIThread.InvokeAsync(() =>
                        $"open={openBatch.IsOpen} rows={_vm!.DisplayRows.Count} " +
                        $"inDisplay={_vm.DisplayRows.Contains(openBatch)} items={openBatch.Items.Count}");
                    report.AppendLine("batch.close.after " + closed);
                    await SettleAsync();
                }
            }
            else
            {
                report.AppendLine("batch=<not realized>");
            }
        }
        else
        {
            report.AppendLine("batch=<none>");
        }

        // ── 大输出展开 → 收起：虚拟化面板是否释放了它的高度 ──
        // 用一条合成的 execute 高行走真实展开 → 点表头收起。旧实现拿 write_file 直接 SetFoldMode，
        // 但 write_file 归 Edit 且没有 diff 时 IsFoldable=false，设置被忽略，读数其实是「本来就收起」。
        ToolRow? tall = null;
        var tallFillers = new List<TranscriptRow>();
        if (_vm?.ActiveSessionRuntime is not { } tallRuntime)
        {
            report.AppendLine("talltool=<none>");
        }
        else
        {
            tall = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var row = new ToolRow("probe_tall_release", "run_terminal_command", "execute", "Run: tall release");
                var body = string.Join("\n",
                    Enumerable.Range(0, 60).Select(i => $"line-{i:000} " + new string('x', 48)));
                var section = new ToolSection("输出", "output", body);
                row.Sections.Add(section);
                row.OutputSection = section;
                row.SetFullOutput(body);
                row.SetFoldMode(FoldMode.Expanded);
                tallRuntime.Rows.Add(row);
                for (var i = 0; i < 6; i++)
                {
                    var filler = new AssistantRow("释放见证填充 " + i + "：" + new string('y', 180));
                    tallFillers.Add(filler);
                    tallRuntime.Rows.Add(filler);
                }
                return row;
            });
            await Task.Delay(400);
            var realized = await RealizeRowAsync(tall, fromBottom: true);
            // 高行实现后要等这一拍布局把真实高度写进 extent，再取基线；
            // 否则 before 读到的是插入前的旧 extent，收起后反而「变大」。
            await SettleAsync();
            var before = await Dispatcher.UIThread.InvokeAsync(() => (
                Offset: _scroll?.Offset.Y ?? 0,
                Extent: _scroll?.Extent.Height ?? 0,
                Height: FindRowPresenter(tall)?.Bounds.Height ?? -1,
                Fold: tall.FoldMode,
                Panel: PanelSnapshot()));
            report.AppendLine($"talltool realized={realized} fold={before.Fold} " +
                              $"foldable={tall.IsFoldable} sections={tall.Sections.Count} " +
                              $"height={before.Height:0} panel={before.Panel}");
            if (before.Fold != FoldMode.Expanded)
            {
                report.AppendLine("talltool.extent skipped=<not-expanded> released=False");
            }
            else
            {
                var clicked = await ClickHeaderAsync(tall);
                var foldAfter = await Dispatcher.UIThread.InvokeAsync(() => tall.FoldMode);
                var samples = new List<(double Offset, double Extent)>();
                for (var tick = 0; tick < 30; tick++)
                {
                    await Task.Delay(30);
                    samples.Add(await Dispatcher.UIThread.InvokeAsync(() => (
                        Offset: _scroll?.Offset.Y ?? 0, Extent: _scroll?.Extent.Height ?? 0)));
                }
                var after = samples[^1];
                var afterState = await Dispatcher.UIThread.InvokeAsync(() => (
                    Height: FindRowPresenter(tall)?.Bounds.Height ?? -1,
                    Panel: PanelSnapshot()));
                // 收起 3195 px 的高行，extent 至少要少掉它的一半；留下半屏容差给同拍新实现的相邻行。
                var released = after.Extent < before.Extent - Math.Max(1, before.Height * 0.5);
                report.AppendLine($"talltool.collapse click={clicked} fold={before.Fold}→{foldAfter} " +
                                  $"height={before.Height:0}→{afterState.Height:0} " +
                                  $"extent={before.Extent:0}→{after.Extent:0} " +
                                  $"dropped={before.Extent - after.Extent:0} " +
                                  $"offset={before.Offset:0}→{after.Offset:0} " +
                                  $"released={released} panel={before.Panel}→{afterState.Panel}");
                // 行还在列表里时做一次失效重测：这才是「陈旧高度能否释放」的有效判据。
                await TryReleaseStaleExtentAsync(report);
            }
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                tallRuntime.Rows.Remove(tall);
                foreach (var filler in tallFillers) tallRuntime.Rows.Remove(filler);
            });
            await SettleAsync();
        }
        await ReportLayoutAsync("76b-after-tall-collapse", report);

        // ── 粘性提示头：上滚浏览（提示已滚出视口）应显示；回到提示本身 / 贴底时隐藏 ──
        await ScrollToAsync(420);
        await ReportStickyAsync("77-sticky-mid", report);
        await CaptureAsync("77-sticky-mid", report);

        await ScrollToTrueEndAsync();
        await ReportStickyAsync("78-sticky-bottom", report);

        // ── 追底态（Following）下单击展开：锚定必须压过自动追底，视口不得被拽到新底部 ──
        // 用户点的通常是贴近底部的最后一条工具 / 组头；mock 末尾是 probe_tail（other 动词）与
        // 「执行 N 条命令」组头，逐条走完整指针链，量被点行是否留在原位。
        await ScrollToBottomAsync();
        // 优先取当前视口里已实现的可折叠工具行：末尾高估区里全局扫描会让点击落在没有容器的位置。
        // 取最贴近视口下沿的一条（用户说的「底部的最后一条」）：行顶离上沿有足够余量，
        // 上方相邻行重测高带来的几十像素位移不会把表头推出视口；上沿已在视口外的行点不到，先过滤掉。
        var bottomTool = await Dispatcher.UIThread.InvokeAsync(() =>
            VisibleTopLevelRows(12).Select(x => x.Row).OfType<ToolRow>()
                .LastOrDefault(t => t.IsFoldable && (PresenterTop(t) ?? -1) >= 0));
        bottomTool ??= await FindFoldableToolAsync(fromBottom: true);
        if (bottomTool is not null)
        {
            var onScreen = await RowOnScreenAsync(bottomTool);
            var probeBefore = await Dispatcher.UIThread.InvokeAsync(() =>
                $"presenter={FindRowPresenter(bottomTool) is not null} top={PresenterTop(bottomTool)?.ToString("0.0") ?? "null"} " +
                $"effectivelyVisible={FindRowPresenter(bottomTool)?.IsEffectivelyVisible}");
            report.AppendLine($"anchor.following onScreen={onScreen} {probeBefore} " +
                              $"fold={await Dispatcher.UIThread.InvokeAsync(() => bottomTool.FoldMode.ToString())}");
            if (onScreen)
            {
                report.AppendLine(await ClickHeaderMeasuredAsync("anchor.following expand", bottomTool, pointer: true));
                AppendTool(report, "78b-anchor-following", bottomTool);
                await CaptureAsync("78b-anchor-following", report);
                await RealizeRowAsync(bottomTool, fromBottom: true);
                if (!await HeaderOnScreenAsync(bottomTool)) await CenterRowAsync(bottomTool);
                report.AppendLine(await ClickHeaderMeasuredAsync("anchor.following restore", bottomTool, pointer: true));
                await SettleAsync();
            }
        }
        else
        {
            report.AppendLine("anchor.following=<no-target>");
        }

        // ── 追底态下点「执行 N 条命令」组头（用户在底部最常点的条目）──
        var bottomBatch = await Dispatcher.UIThread.InvokeAsync(() =>
            _vm?.DisplayRows.OfType<ToolBatchRow>().LastOrDefault(b => b.Items.Count >= 2));
        if (bottomBatch is not null)
        {
            await ScrollToBottomAsync();
            var realized = await RealizeRowAsync(bottomBatch, fromBottom: true);
            var onScreen = realized && await RowOnScreenAsync(bottomBatch);
            report.AppendLine($"anchor.following.batch open={bottomBatch.IsOpen} realized={realized} onScreen={onScreen}");
            if (onScreen)
            {
                report.AppendLine(await ClickHeaderMeasuredAsync("anchor.following.batch open", bottomBatch, pointer: true));
                await CaptureAsync("78c-anchor-following-batch", report);
                await RealizeRowAsync(bottomBatch, fromBottom: true);
                // 展开后的组头可能被推到视口上方；表头不在视口内时锚定无从生效，
                // 先把它放回视口再点，量到的才是生产路径下的收起锚定。
                if (!await HeaderOnScreenAsync(bottomBatch)) await CenterRowAsync(bottomBatch);
                report.AppendLine(await ClickHeaderMeasuredAsync("anchor.following.batch close", bottomBatch, pointer: true));
                await SettleAsync();
            }
        }
        else
        {
            report.AppendLine("anchor.following.batch=<none>");
        }
        await RunScrollProbeAsync(report);

        await ScrollToAsync(0);
        await ReportStickyAsync("78-sticky-top", report);
        await CaptureAsync("78-sticky-top", report);

        // ── Ctrl+E 在输入框内让路：直接调窗口的按键处理器（合成 KeyEventArgs，未走真实键盘路由） ──
        var composer = this.FindControl<TextBox>("ComposerInput");
        if (composer is not null)
        {
            var beforeCtrl = await Dispatcher.UIThread.InvokeAsync(ThoughtFolds);
            var inBox = new KeyEventArgs
            {
                RoutedEvent = KeyDownEvent,
                Key = Key.E,
                KeyModifiers = KeyModifiers.Control,
                Source = composer,
            };
            await Dispatcher.UIThread.InvokeAsync(() => OnKeyDown(this, inBox));
            var afterBox = await Dispatcher.UIThread.InvokeAsync(ThoughtFolds);
            report.AppendLine($"ctrlE.textbox handled={inBox.Handled} before={beforeCtrl} after={afterBox}");

            var global = new KeyEventArgs
            {
                RoutedEvent = KeyDownEvent,
                Key = Key.E,
                KeyModifiers = KeyModifiers.Control,
                Source = this,
            };
            await Dispatcher.UIThread.InvokeAsync(() => OnKeyDown(this, global));
            var afterGlobal = await Dispatcher.UIThread.InvokeAsync(ThoughtFolds);
            report.AppendLine($"ctrlE.window handled={global.Handled} after={afterGlobal}");

            // 还原思考折叠态，后续隐藏 / 重建沿用同一初始条件。
            await Dispatcher.UIThread.InvokeAsync(() => OnKeyDown(this, new KeyEventArgs
            {
                RoutedEvent = KeyDownEvent,
                Key = Key.E,
                KeyModifiers = KeyModifiers.Control,
                Source = this,
            }));
            await SettleAsync();
            report.AppendLine($"ctrlE.afterRestore folds={await Dispatcher.UIThread.InvokeAsync(ThoughtFolds)}");
        }
        else
        {
            report.AppendLine("ctrlE.textbox=<no-composer>");
        }

        // ── e：最近一次点过的表头走一次折叠，与表头 Click 共用 ToggleRowFold ──
        var eTarget = await Dispatcher.UIThread.InvokeAsync(() => _foldTarget);
        if (eTarget is not null)
        {
            string EState() => eTarget switch
            {
                ThoughtRow t => t.FoldMode.ToString(),
                ToolRow t => t.FoldMode.ToString(),
                ToolBatchRow b => b.IsOpen ? "Open" : "Closed",
                TruncationRow g => g.IsOpen ? "Open" : "Closed",
                _ => "-",
            };
            var eBefore = await Dispatcher.UIThread.InvokeAsync(EState);
            await Dispatcher.UIThread.InvokeAsync(() => OnKeyDown(this, new KeyEventArgs
            {
                RoutedEvent = KeyDownEvent,
                Key = Key.E,
                KeyModifiers = KeyModifiers.None,
                Source = this,
            }));
            await Task.Delay(600);
            var eAfter = await Dispatcher.UIThread.InvokeAsync(EState);
            await Dispatcher.UIThread.InvokeAsync(() => OnKeyDown(this, new KeyEventArgs
            {
                RoutedEvent = KeyDownEvent,
                Key = Key.E,
                KeyModifiers = KeyModifiers.None,
                Source = this,
            }));
            await Task.Delay(600);
            var eRestored = await Dispatcher.UIThread.InvokeAsync(EState);
            report.AppendLine($"e.target before={eBefore} after={eAfter} restored={eRestored}");
        }
        else
        {
            report.AppendLine("e.target=<none>");
        }

        // ── 全局隐藏思考：写配置 + 立即重建渲染行 ──
        var visibleBefore = await Dispatcher.UIThread.InvokeAsync(() =>
            _vm?.DisplayRows.OfType<ThoughtRow>().Count() ?? 0);
        await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleThinkingVisibilityCommand.Execute(null));
        await SettleAsync();
        var visibleAfter = await Dispatcher.UIThread.InvokeAsync(() =>
            _vm?.DisplayRows.OfType<ThoughtRow>().Count() ?? 0);
        report.AppendLine($"thinking.visible before={visibleBefore} after={visibleAfter} " +
                          $"showThinking={await Dispatcher.UIThread.InvokeAsync(() => _vm?.ShowThinking)}");
        await CaptureAsync("79-thinking-hidden", report);

        // 隐藏思考的落盘分支：留着 false 退出，供下一次启动核对读路径。
        if (Environment.GetEnvironmentVariable("COAX_PROBE_FOLD_KEEP_HIDDEN") == "1")
        {
            report.AppendLine("thinking.keptHidden=true");
            await CaptureMarkdownAsync(report);
            await Dispatcher.UIThread.InvokeAsync(() =>
                File.WriteAllText(Path.Combine(dir, FoldProbeFile), report.ToString()));
            return;
        }

        await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleThinkingVisibilityCommand.Execute(null));
        await SettleAsync();
        report.AppendLine($"thinking.restored showThinking={await Dispatcher.UIThread.InvokeAsync(() => _vm?.ShowThinking)}");

        await CaptureMarkdownAsync(report);

        // 三处会话流（主会话 / worker 流 / 轨迹）都必须是逐行高度缓存面板：
        // 主会话在开头已报告；这里打开 worker 工作台页，把另外两处的运行时实例一并落报告。
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_vm is null) return;
            // 工作台页面按 ShowWorkbenchPanel = DetailsOpen && !DetailsPickerOpen && DetailsTab == 0 && WorkbenchTabOpen
            // 懒加载：只置 WorkbenchTabOpen 不会展开模板。
            _vm.DetailsOpen = true;
            _vm.DetailsPickerOpen = false;
            _vm.DetailsTab = 0;
            _vm.WorkbenchTabOpen = true;
        });
        await Task.Delay(700);
        report.AppendLine("panels.worker-view " + await DescribeTranscriptPanelsAsync());
        // 旁观会话视图：选中 mock-child-a 的条目，量只读主区并截图，再清掉选中态供后续阶段复用。
        await ReportSpectatorViewAsync(report);

        // 末尾追加的破坏性阶段：会往真实会话流插入 / 增长合成行，放在所有既有断言之后。
        // ── 思考结束的高度稳定性：贴底跟随时结束不得让行高 / extent 骤减 ──
        await ReportThoughtEndStabilityAsync(report);

        // ── 追帧未收敛时结束：逐帧核对已有行不被向下推，连续三轮 ──
        await ReportThoughtEndChaseAsync(report);

        // ── 新尾行平滑跟随：逐帧采样，偏移必须是多拍逼近而不是一次跳到底 ──
        await ReportSmoothFollowAsync(report);

        Console.WriteLine($"PROBE-STAGE fold.done appMs={Program.StartedAt.ElapsedMilliseconds}");
        await Dispatcher.UIThread.InvokeAsync(() =>
            File.WriteAllText(Path.Combine(dir, FoldProbeFile), report.ToString()));
    }

    /// <summary>
    /// 截断组：mock 回合里的 12 / 30 条连续 Other 工具已经过生产扫描路径收组；
    /// 这里只读回组头、隐藏条数与组外保留的 10 条，并双击其中一组核对展开态。
    /// </summary>
    private async Task RunTruncationProbeAsync(StringBuilder report)
    {
        var groups = await Dispatcher.UIThread.InvokeAsync(() =>
            _vm?.DisplayRows.OfType<TruncationRow>().ToList() ?? []);
        report.AppendLine($"truncation.groups count={groups.Count}");
        if (groups.Count == 0)
        {
            report.AppendLine("truncation=<none>");
            return;
        }

        for (var i = 0; i < groups.Count; i++)
        {
            var group = groups[i];
            var detail = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var index = _vm!.DisplayRows.IndexOf(group);
                var kept = 0;
                for (var j = index + 1;
                     j < _vm.DisplayRows.Count && _vm.DisplayRows[j] is ToolRow;
                     j++) kept++;
                return $"participants={group.Participants} hidden={group.Count} kept={kept} " +
                       $"open={group.IsOpen} label=\"{group.Label}\"";
            });
            report.AppendLine($"truncation.{i} {detail}");
        }

        // 单击第一组：展开态只改 IsOpen，不改成员与保留条数。组行会被重整替换成新实例，
        // 所以位置读数用组头上方那一行当见证行。
        var first = groups[0];
        var witness = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var index = _vm!.DisplayRows.IndexOf(first);
            return index > 0 ? _vm.DisplayRows[index - 1] : null;
        });
        await ScrollToAsync(0);
        if (await RealizeRowAsync(first, fromBottom: false))
        {
            report.AppendLine(await ClickHeaderMeasuredAsync("truncation.singleclick", first, witness));
            await SettleAsync();
            report.AppendLine($"truncation.open={await Dispatcher.UIThread.InvokeAsync(() => first.IsOpen)} " +
                              $"count={await Dispatcher.UIThread.InvokeAsync(() => first.Count)}");
            await CaptureAsync("81-truncation-open", report);
        }
        else
        {
            report.AppendLine("truncation.realized=false");
        }
    }

    /// <summary>
    /// 子代理行：spawned 建行、progress 推进活动词、finished 落终态。一条完成、一条保持运行，
    /// 组头应同时出现两种态（混合 lifecycle）。行可能已被吸收进动词组，所以从批成员里取。
    /// </summary>
    private async Task ReportSubagentAsync(StringBuilder report)
    {
        var snapshot = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_vm is null) return ("subagent=<no-vm>", "subagent.spectator ok=False reason=<no-vm>");
            var tools = _vm.DisplayRows.SelectMany(row => row switch
                {
                    ToolBatchRow batch => (IEnumerable<ToolRow>)batch.Items,
                    ToolRow tool => new[] { tool },
                    _ => Array.Empty<ToolRow>(),
                })
                .Where(t => t.Verb == ToolVerb.Subagent)
                .ToList();
            var batch = _vm.DisplayRows.OfType<ToolBatchRow>()
                .FirstOrDefault(b => b.Items.Any(i => i.Verb == ToolVerb.Subagent));
            var rows = string.Join(" | ",
                tools.Select(t => $"id={t.CallId} status={t.Status} running={t.IsRunning} title=\"{t.Title}\""));
            // attempt 归并读数：当前 attempt + 各 attempt 的阶段（完成先到 / 旧 attempt 迟到完成都看这里）。
            var tracker = _vm.ActiveSessionRuntime?.SubagentTracker;
            var attempts = string.Join(" ", new[] { "sub_parity_a", "sub_parity_b", "sub_parity_c" }
                .Select(id => $"{id}:current={tracker?.CurrentAttempt(id) ?? "-"} " +
                              $"c1={tracker?.PhaseOf(id, "att-c1")?.ToString() ?? "-"} " +
                              $"c2={tracker?.PhaseOf(id, "att-c2")?.ToString() ?? "-"}"));
            // 旧 attempt 在运行时被接管：d1 应停在 Finished（只记账），d2 为当前运行 attempt。
            var retired = $"sub_parity_d:current={tracker?.CurrentAttempt("sub_parity_d") ?? "-"} " +
                          $"d1={tracker?.PhaseOf("sub_parity_d", "att-d1")?.ToString() ?? "-"} " +
                          $"d2={tracker?.PhaseOf("sub_parity_d", "att-d2")?.ToString() ?? "-"}";
            return ($"subagent.rows count={tools.Count} " +
                    $"mixed={tools.Any(t => t.IsRunning) && tools.Any(t => t.IsCompleted)} {rows}\n" +
                    $"subagent.attempts {attempts}\n" +
                    $"subagent.retired {retired}\n" +
                    $"subagent.batch label=\"{batch?.Label ?? "<none>"}\" items={batch?.Items.Count ?? 0}",
                    DescribeSubagentSpectator(_vm));
        });
        report.AppendLine(snapshot.Item1);
        report.AppendLine(snapshot.Item2);
    }

    /// <summary>
    /// 子代理旁观会话（C1）：mock 在 <c>mock-child-a</c> 的子会话通道推了输入 / 思考 / 子工具 / 正文，
    /// 完成通知带结论。断言这些正文只出现在旁观会话的时间线里（主会话行一条都不带），
    /// 并且选中该条目后主区按只读会话渲染出同样的消息序列。
    /// </summary>
    private static string DescribeSubagentSpectator(MainWindowViewModel vm)
    {
        var runtime = vm.ActiveSessionRuntime;
        if (runtime is null) return "subagent.spectator ok=False reason=<no-runtime>";
        if (!runtime.SubagentSpectators.TryGetValue("mock-child-a", out var spectator))
        {
            return $"subagent.spectator ok=False reason=<no-entry> unrouted={runtime.SubagentFramesUnrouted}";
        }
        const string toolLineId = "subagent:sub_parity_a#att-a1";
        vm.RefreshWorkersCommand.Execute(null);
        var entry = vm.Spectators.FirstOrDefault(s =>
            string.Equals(s.ToolLineId, toolLineId, StringComparison.Ordinal));
        if (entry is null)
        {
            return $"subagent.spectator ok=False reason=<not-listed> entries={vm.Spectators.Count} " +
                   $"unrouted={runtime.SubagentFramesUnrouted}";
        }

        var messages = entry.Messages;
        var kinds = string.Join(",", messages.Select(m => m.Kind ?? ""));
        string TextAt(int index) => index < messages.Count ? messages[index].Text : "";
        // 到达顺序：输入 → 思考 → 子工具 → 正文，随后是进度行与结果。
        var ordered = messages.Count == 6
                      && messages[0].Kind == "message" && messages[0].Role == "user"
                      && messages[1].Kind == "thought"
                      && messages[2].Kind == "tool"
                      && messages[3].Kind == "message"
                      && messages[4].Kind == "message"
                      && messages[5].Kind == "message";
        // 隔离：子会话标记不得出现在旁观条目以外的任何主会话行（正文 / 标题 / 工具段）。
        var leaked = 0;
        foreach (var row in runtime.Rows)
        {
            if (row is ToolRow tool && ReferenceEquals(tool, spectator.Row)) continue;
            var text = row switch
            {
                AssistantRow assistant => assistant.Text,
                ThoughtRow thoughtRow => thoughtRow.Text,
                UserRow user => user.Text,
                ToolRow other => other.Title + "\n" +
                                 string.Join("\n", other.Sections.Select(s => s.Body)),
                _ => "",
            };
            if (text.Contains("CHILD-A-", StringComparison.Ordinal)) leaked++;
        }

        // 点选路径：主会话子代理行的点击落在同一条目上，主区按只读会话列出时间线。
        vm.SelectSpectatorCommand.Execute(entry);
        var selected = vm.SelectedSpectator is { } current
                       && string.Equals(current.Id, entry.Id, StringComparison.Ordinal);
        var transcript = vm.WorkerTranscript.Count;
        var readOnly = vm.SpectatorHeadVisible && !vm.WorkerComposerVisible;
        vm.SelectedSpectatorId = null;

        var ok = entry.Label.StartsWith("Subagent · 核对折叠预览", StringComparison.Ordinal)
                 && entry.Status == "completed"
                 && ordered
                 && TextAt(0).Contains("核对折叠预览", StringComparison.Ordinal)
                 && TextAt(1).Contains("CHILD-A-THOUGHT", StringComparison.Ordinal)
                 && messages[2].Label == "read_file"
                 && messages[2].Status == "completed"
                 && TextAt(3).Contains("CHILD-A-OUTPUT", StringComparison.Ordinal)
                 && TextAt(4).Contains("子工具 6 次", StringComparison.Ordinal)
                 && TextAt(5).Contains("已核对", StringComparison.Ordinal)
                 && leaked == 0
                 && runtime.SubagentFramesUnrouted == 0
                 && selected
                 && transcript == messages.Count
                 && readOnly;
        var progressBrief = TextAt(4).Length <= 60 ? TextAt(4) : TextAt(4)[..60] + "…";
        return $"subagent.spectator id={entry.Id} ok={ok} label=\"{entry.Label}\" status={entry.Status} " +
               $"kinds=[{kinds}] input={TextAt(0).Length} thought={TextAt(1).Length} " +
               $"tool=\"{messages[2].Label}/{messages[2].Status}\" output={TextAt(3).Length} " +
               $"result={TextAt(5).Length} progress=\"{progressBrief}\" " +
               $"selected={selected} transcript={transcript} readOnly={readOnly} " +
               $"leaked={leaked} unrouted={runtime.SubagentFramesUnrouted}";
    }

    /// <summary>
    /// 旁观会话视图（C1）：选中 mock-child-a 的条目，量只读主区的头部 / 会话流 / 几何并截图；
    /// 截图后清掉选中态，后续阶段仍从空的 worker 视图开始。
    /// </summary>
    private async Task ReportSpectatorViewAsync(StringBuilder report)
    {
        var entry = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            _vm?.RefreshWorkersCommand.Execute(null);
            return _vm?.Spectators.FirstOrDefault(s =>
                string.Equals(s.ToolLineId, "subagent:sub_parity_a#att-a1", StringComparison.Ordinal));
        });
        if (entry is null)
        {
            report.AppendLine("spectator.view=<no-entry>");
            return;
        }
        await Dispatcher.UIThread.InvokeAsync(() => _vm?.SelectSpectatorCommand.Execute(entry));
        await Task.Delay(600);
        var state = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_vm is null) return "spectator.view=<no-vm>";
            // 工作台内容在 ContentTemplate 的名字作用域里：FindControl 找不到，按可视树取。
            var scroll = this.GetVisualDescendants().OfType<ScrollViewer>()
                .FirstOrDefault(s => s.Name == "WorkerTranscriptScroll");
            return $"spectator.view selected={_vm.SelectedSpectator?.Id ?? "-"} " +
                   $"head={_vm.SpectatorHeadVisible} composer={_vm.WorkerComposerVisible} " +
                   $"rows={_vm.WorkerTranscript.Count} nav={_vm.Spectators.Count} " +
                   $"labels=[{string.Join(" | ", _vm.Spectators.Select(s => s.Label))}] " +
                   $"scroll={(scroll is null ? "<none>" : $"{scroll.Bounds.Width:0}x{scroll.Bounds.Height:0}")}";
        });
        report.AppendLine(state);
        report.AppendLine("spectator.panels " + await DescribeTranscriptPanelsAsync());
        await CaptureAsync("76c-spectator", report);
        await Dispatcher.UIThread.InvokeAsync(() => { if (_vm is not null) _vm.SelectedSpectatorId = null; });
        await Task.Delay(300);
        report.AppendLine("spectator.cleared " +
                          await Dispatcher.UIThread.InvokeAsync(() => _vm?.SelectedSpectatorId ?? "-"));
    }

    /// <summary>
    /// 「查看全文」浮层与两处复制：打开真实浮层读回标题 / 正文长度 / 卡片几何，
    /// 再走 CopyToolOutput / CopyToolBatch 命令并从剪贴板读回内容。
    /// </summary>
    private async Task RunToolOutputProbeAsync(StringBuilder report)
    {
        // 组内工具也要能取到：折叠后大输出工具常在批行条目里，不在 DisplayRows 顶层。
        var target = await Dispatcher.UIThread.InvokeAsync(() =>
            _vm?.Rows.OfType<ToolRow>().FirstOrDefault(t => t.HasMoreOutput));
        var batch = await Dispatcher.UIThread.InvokeAsync(() =>
            _vm?.DisplayRows.OfType<ToolBatchRow>().FirstOrDefault(b => b.Items.Count >= 2));
        if (target is null)
        {
            report.AppendLine("output.probe=<no-tool-with-more-output>");
            return;
        }

        await Dispatcher.UIThread.InvokeAsync(() => _vm?.ShowToolOutputCommand.Execute(target));
        await SettleAsync();
        var overlay = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_vm is null) return "output.overlay=<no-vm>";
            var card = this.GetVisualDescendants().OfType<Border>()
                .FirstOrDefault(b => b.Classes.Contains("overlayCard") && b.IsEffectivelyVisible);
            var text = this.GetVisualDescendants().OfType<SelectableTextBlock>()
                .FirstOrDefault(t => t.Classes.Contains("toolOutputText") && t.IsEffectivelyVisible);
            var cardSize = card is null ? "null" : $"{card.Bounds.Width:0}x{card.Bounds.Height:0}";
            return $"output.overlay open={_vm.ToolOutputOpen} title=\"{_vm.ToolOutputTitle}\" " +
                   $"chars={_vm.ToolOutputText.Length} card={cardSize} " +
                   $"textChars={text?.Text?.Length ?? -1} first={FirstLine(_vm.ToolOutputText)}";
        });
        report.AppendLine(overlay);
        await CaptureAsync("84-tool-output", report);

        var expected = await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToolOutputText ?? "");
        var copied = await CopyAndReadAsync(
            () => Dispatcher.UIThread.InvokeAsync(() => _vm?.CopyToolOutputCommand.Execute(null)),
            expected);
        report.AppendLine($"output.copy expected={expected.Length} clipboard={copied.Length} " +
                          $"match={copied == expected} clipErr=\"{LastClipboardError}\"");

        await Dispatcher.UIThread.InvokeAsync(() => _vm?.CloseOverlaysCommand.Execute(null));
        await SettleAsync();
        report.AppendLine($"output.closed open={await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToolOutputOpen)}");

        if (batch is not null)
        {
            var expectedBatch = await Dispatcher.UIThread.InvokeAsync(() => batch.CopyText);
            var batchCopy = await CopyAndReadAsync(
                () => Dispatcher.UIThread.InvokeAsync(() => _vm?.CopyToolBatchCommand.Execute(batch)),
                expectedBatch);
            report.AppendLine($"batch.copy label=\"{await Dispatcher.UIThread.InvokeAsync(() => batch.Label)}\" " +
                              $"expected={expectedBatch.Length} clipboard={batchCopy.Length} " +
                              $"match={batchCopy == expectedBatch} head={FirstLine(batchCopy)}");
        }
    }

    /// <summary>执行一次复制命令后从剪贴板读回（等到期望内容出现，超时返回最后读到的文本）。</summary>
    private async Task<string> CopyAndReadAsync(Action copy, string expected)
    {
        // 剪贴板 API 只能在 UI 线程调用：复制、等待、读回放进同一次调度里。
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            copy();
            var last = "";
            // 写剪贴板是异步投递的，OpenClipboard 还可能被别的进程占用：持续重试到期望值出现。
            for (var attempt = 0; attempt < 15; attempt++)
            {
                await Task.Delay(200);
                try
                {
                    var clip = TopLevel.GetTopLevel(this)?.Clipboard;
                    var data = clip is null ? null : await clip.TryGetDataAsync();
                    var text = data is null ? null : await data.TryGetTextAsync();
                    if (!string.IsNullOrEmpty(text))
                    {
                        last = text;
                        if (text == expected) return text;
                    }
                }
                catch
                {
                    // 继续重试。
                }
            }
            return last;
        });
    }

    /// <summary>
    /// 回放收尾：<c>--load-session</c> 走完 session/load 后，末条思考应已被
    /// <c>FinishReplayThought</c> 套成粘性结束态（不再转圈、折叠态为 Collapsed）。
    /// </summary>
    private async Task RunReplayProbeAsync(string dir)
    {
        var report = new StringBuilder();
        report.AppendLine("# Coax 回放收尾：末条思考的粘性态");
        report.AppendLine($"loadSession={Program.LoadSessionId}");

        for (var i = 0; i < 600; i++)
        {
            var done = await Dispatcher.UIThread.InvokeAsync(() =>
                _vm is { } vm && !vm.IsReplaying && vm.DisplayRows.Count > 0 &&
                vm.DisplayRows.OfType<ThoughtRow>().Any());
            if (done) break;
            await Task.Delay(100);
        }
        await Task.Delay(800);

        var line = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var vm = _vm!;
            var thoughts = vm.DisplayRows.OfType<ThoughtRow>().ToList();
            var last = thoughts.LastOrDefault();
            return $"replay.finished rows={vm.DisplayRows.Count} thoughts={thoughts.Count} " +
                   $"lastFold={(last is null ? "-" : last.FoldMode.ToString())} " +
                   $"lastRunning={last?.IsRunning} " +
                   $"collapsed={last?.FoldMode == FoldMode.Collapsed} " +
                   $"chars={last?.Text.Length ?? 0} " +
                   $"summary=\"{vm.CompactionText.Replace('\n', ' ')}\" " +
                   $"tail={LastLine(last?.Text ?? "")}";
        });
        report.AppendLine(line);
        await CaptureAsync("82-replay-tail", report);

        // 顶部现场：用户滚到顶后无法继续上翻（更早的行是否还在数据层），并量首屏行的容器间距。
        var top = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var scroll = this.FindControl<ScrollViewer>("TranscriptScroll");
            if (scroll is null) return "scroll=<null>";
            TranscriptAutoScroll.RestoreBrowsing(scroll, 0);
            scroll.UpdateLayout();
            return $"top offset={scroll.Offset.Y:0.#} extent={scroll.Extent.Height:0.#} " +
                   $"viewport={scroll.Viewport.Height:0.#} mode={TranscriptAutoScroll.Of(scroll)?.State}";
        });
        await Task.Delay(600);
        report.AppendLine(top);
        report.AppendLine(await Dispatcher.UIThread.InvokeAsync(() => _vm!.ProbeWindowState()));
        await CaptureAsync("83-replay-top", report);

        // 「显示更早」：数据层到顶后从 Grok 源文件翻回一页，再滚到新顶部确认更早的行真的可见。
        // 先走一次真实按钮点击：按下 / 松手之间不写偏移，翻页后原阅读行必须留在原位。
        var canLoadEarlier = await Dispatcher.UIThread.InvokeAsync(() => _vm?.HasEarlier ?? false);
        if (canLoadEarlier)
        {
            var historyBefore = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var scroll = this.FindControl<ScrollViewer>("TranscriptScroll");
                var panel = TranscriptList?.GetVisualDescendants().OfType<TranscriptVirtualizingPanel>().FirstOrDefault();
                return (Top: TopVisibleRowText(), Bottom: BottomVisibleRowText(),
                    Offset: scroll?.Offset.Y ?? -1, Extent: scroll?.Extent.Height ?? -1,
                    Panel: panel is null ? "<system>" : "cache-panel");
            });
            var clicked = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var button = this.GetVisualDescendants().OfType<Button>()
                    .FirstOrDefault(b => b.Classes.Contains("loadEarlier"));
                if (button is null) return false;
                var at = button.TranslatePoint(
                    new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), this) ?? default;
                var pointer = new Pointer(91, PointerType.Mouse, true);
                var ts = (ulong)Environment.TickCount64;
                button.RaiseEvent(new PointerPressedEventArgs(button, pointer, this, at, ts,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                    KeyModifiers.None));
                button.RaiseEvent(new PointerReleasedEventArgs(button, pointer, this, at, ts + 1,
                    new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
                    KeyModifiers.None, MouseButton.Left));
                return true;
            });
            await Task.Delay(900);
            var historyAfter = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var scroll = this.FindControl<ScrollViewer>("TranscriptScroll");
                var panel = TranscriptList?.GetVisualDescendants().OfType<TranscriptVirtualizingPanel>().FirstOrDefault();
                return (Top: TopVisibleRowText(), Bottom: BottomVisibleRowText(),
                    Offset: scroll?.Offset.Y ?? -1, Extent: scroll?.Extent.Height ?? -1,
                    Panel: panel is null ? "<system>" : "cache-panel");
            });
            report.AppendLine($"history.realClick clicked={clicked} " +
                              $"top={historyBefore.Top}→{historyAfter.Top} sameRow={historyBefore.Top == historyAfter.Top} " +
                              $"bottom={historyBefore.Bottom}→{historyAfter.Bottom} " +
                              $"sameBottom={historyBefore.Bottom == historyAfter.Bottom} " +
                              $"offset={historyBefore.Offset:0}→{historyAfter.Offset:0} " +
                              $"extent={historyBefore.Extent:0}→{historyAfter.Extent:0} " +
                              $"panel={historyBefore.Panel}→{historyAfter.Panel}");
        }
        else
        {
            report.AppendLine("history.realClick skipped=<no-earlier>");
        }

        for (var page = 1; page <= 3; page++)
        {
            var state = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var vm = _vm!;
                if (!vm.HasEarlier) return $"loadEarlier page={page} skipped (no earlier) {vm.ProbeWindowState()}";
                vm.LoadEarlierCommand.Execute(null);
                return $"loadEarlier page={page} {vm.ProbeWindowState()}";
            });
            await Task.Delay(500);
            report.AppendLine(state);
            // 先读不干预的滚动读数（用户点按钮后实际停在哪），再滚到顶截图。
            report.AppendLine(await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var scroll = this.FindControl<ScrollViewer>("TranscriptScroll");
                var panel = TranscriptList?.GetVisualDescendants().OfType<TranscriptVirtualizingPanel>().FirstOrDefault();
                return scroll is null
                    ? "pageAfter scroll=<null>"
                    : $"pageAfter offset={scroll.Offset.Y:0.#} extent={scroll.Extent.Height:0.#} " +
                      $"viewport={scroll.Viewport.Height:0.#} top={TopVisibleRowText()} " +
                      $"panel={(panel is null ? "<system>" : "cache-panel")}";
            }));
            var pageTop = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var scroll = this.FindControl<ScrollViewer>("TranscriptScroll");
                if (scroll is null) return "scroll=<null>";
                TranscriptAutoScroll.RestoreBrowsing(scroll, 0);
                scroll.UpdateLayout();
                return $"pageTop offset={scroll.Offset.Y:0.#} extent={scroll.Extent.Height:0.#} " +
                       $"viewport={scroll.Viewport.Height:0.#}";
            });
            await Task.Delay(400);
            report.AppendLine(pageTop);
            await CaptureAsync($"83{(char)('a' + page)}-load-earlier", report);

            // 翻页后 extent 是否被虚拟化面板的旧均值放大：滚 300px 再回顶，看估计值是否收敛。
            if (page == 1)
            {
                var converge = await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var scroll = this.FindControl<ScrollViewer>("TranscriptScroll");
                    if (scroll is null) return "extentProbe scroll=<null>";
                    var before = scroll.Extent.Height;
                    scroll.Offset = new Vector(0, 300);
                    scroll.UpdateLayout();
                    var afterScroll = scroll.Extent.Height;
                    scroll.Offset = new Vector(0, 0);
                    scroll.UpdateLayout();
                    return $"extentProbe before={before:0} afterScroll300={afterScroll:0} " +
                           $"back={scroll.Extent.Height:0}";
                });
                await Task.Delay(400);
                report.AppendLine(converge);
                report.AppendLine(await Dispatcher.UIThread.InvokeAsync(() =>
                    $"extentProbe.settled extent={this.FindControl<ScrollViewer>("TranscriptScroll")?.Extent.Height:0}"));
            }
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
            File.WriteAllText(Path.Combine(dir, "82-replay-tail.probe.txt"), report.ToString()));
    }

    /// <summary>
    /// 真实 OS 键盘路由：外部按 <c>keys.ready.txt</c> 的坐标点击表头与输入框，
    /// 再用 <c>win_send_keys</c> 发真实 WM_KEYDOWN。这里记录每次到达 OnKeyDown 的键、
    /// 焦点与折叠态变化；外部写完 <c>keys.done.txt</c> 后落报告。
    /// </summary>
    private async Task RunKeysProbeAsync(string dir)
    {
        var report = new StringBuilder();
        report.AppendLine("# Coax OS 键盘路由（WM_KEYDOWN → OnKeyDown）");

        ToolRow? target = null;
        // 等回合收尾（probe_tail 之后不再追加），否则流式追底会把目标行裁出渲染窗口，
        // 折叠态读数会被窗口搬动掩盖。等尾行落地后再停一拍。
        for (var i = 0; i < 300; i++)
        {
            target = await Dispatcher.UIThread.InvokeAsync(() =>
                _vm?.DisplayRows.OfType<ToolRow>().FirstOrDefault(t => t.Name == "probe_tail"));
            if (target is not null) break;
            await Task.Delay(200);
        }
        if (target is not null) await Task.Delay(2500);
        if (target is null)
        {
            report.AppendLine("keys.target=<none>");
            report.AppendLine("keys.target.assert.found fail");
            await Dispatcher.UIThread.InvokeAsync(() =>
                File.WriteAllText(Path.Combine(dir, "71-keys.probe.txt"), report.ToString()));
            return;
        }

        var realized = await Dispatcher.UIThread.InvokeAsync(() => FindHeaderButton(target) is not null);
        if (!realized)
        {
            await ScrollToBottomAsync();
            realized = await RealizeRowAsync(target, fromBottom: true);
        }
        report.AppendLine($"keys.realized={realized} target={target.Name} fold={target.FoldMode}");

        var geometry = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var button = FindHeaderButton(target);
            var header = button?.TranslatePoint(
                new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), this);
            var composer = this.FindControl<TextBox>("ComposerInput");
            var input = composer?.TranslatePoint(new Point(16, 12), this);
            return (Header: header, Input: input);
        });
        report.AppendLine($"keys.header={(geometry.Header is { } h ? $"{h.X:0},{h.Y:0}" : "null")} " +
                          $"composer={(geometry.Input is { } c ? $"{c.X:0},{c.Y:0}" : "null")}");

        // `r` 的落点由指针命中决定：探针先把最后一条助手行选成 raw 目标，
        // 外部随后发真实 WM_KEYDOWN（r）就能看到 RawMode 前后状态。
        var assistant = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var row = _vm?.DisplayRows.OfType<AssistantRow>().LastOrDefault(a => a.Text.Length > 0);
            if (row is not null) SelectPointerTarget(row);
            return row;
        });
        report.AppendLine($"keys.rawTarget={(assistant is null ? "<none>" : assistant.Text.Length.ToString())} " +
                          $"rawModeBefore={assistant?.RawMode}");

        var ready = Path.Combine(dir, "keys.ready.txt");
        await Dispatcher.UIThread.InvokeAsync(() => File.WriteAllText(ready,
            $"target_x={(geometry.Header is { } hx ? hx.X : 0):0}\n" +
            $"target_y={(geometry.Header is { } hy ? hy.Y : 0):0}\n" +
            $"composer_x={(geometry.Input is { } cx ? cx.X : 0):0}\n" +
            $"composer_y={(geometry.Input is { } cy ? cy.Y : 0):0}\n" +
            $"target={target.Name}\ninitial_fold={target.FoldMode}\n" +
            $"raw_target={(assistant is null ? "none" : "assistant")}\n" +
            $"raw_mode_before={assistant?.RawMode}\n"));

        // 无外部驱动（尤其快探针档位）也能给出可判定断言：合成 KeyEventArgs 走同一条窗口隧道处理器。
        bool SendKey(Key key, KeyModifiers modifiers)
        {
            var ev = new KeyEventArgs
            {
                RoutedEvent = KeyDownEvent,
                Key = key,
                KeyModifiers = modifiers,
                Source = this,
            };
            OnKeyDown(this, ev);
            return ev.Handled;
        }

        await Dispatcher.UIThread.InvokeAsync(() => SelectPointerTarget(target));
        var foldBefore = await Dispatcher.UIThread.InvokeAsync(() => target.FoldMode);
        var eHandled = await Dispatcher.UIThread.InvokeAsync(() => SendKey(Key.E, KeyModifiers.None));
        var foldAfterE = await Dispatcher.UIThread.InvokeAsync(() => target.FoldMode);
        report.AppendLine($"keys.fold.assert.cycle {(eHandled && foldAfterE != foldBefore ? "pass" : "fail")} " +
                          $"before={foldBefore} after={foldAfterE}");

        var lHandled = await Dispatcher.UIThread.InvokeAsync(() => SendKey(Key.L, KeyModifiers.None));
        var foldAfterL = await Dispatcher.UIThread.InvokeAsync(() => target.FoldMode);
        report.AppendLine($"keys.fold.assert.expand {(lHandled && foldAfterL == FoldMode.Expanded ? "pass" : "fail")} " +
                          $"after={foldAfterL}");

        var hHandled = await Dispatcher.UIThread.InvokeAsync(() => SendKey(Key.H, KeyModifiers.None));
        var foldAfterH = await Dispatcher.UIThread.InvokeAsync(() => target.FoldMode);
        report.AppendLine($"keys.fold.assert.collapse {(hHandled && foldAfterH != FoldMode.Expanded ? "pass" : "fail")} " +
                          $"after={foldAfterH}");
        await Dispatcher.UIThread.InvokeAsync(() => target.SetFoldMode(foldBefore));

        var rawBefore = assistant?.RawMode ?? false;
        var rHandled = await Dispatcher.UIThread.InvokeAsync(() => SendKey(Key.R, KeyModifiers.None));
        var rawAfter = assistant?.RawMode ?? false;
        report.AppendLine($"keys.raw.assert.toggle {(rHandled && rawAfter != rawBefore ? "pass" : "fail")} " +
                          $"before={rawBefore} after={rawAfter}");
        await Dispatcher.UIThread.InvokeAsync(() => SendKey(Key.R, KeyModifiers.None));

        var timeline = new StringBuilder();
        var last = "";
        var done = Path.Combine(dir, "keys.done.txt");
        var deadline = ProbeSummary.Fast ? DateTime.UtcNow : DateTime.UtcNow.AddSeconds(120);
        if (ProbeSummary.Fast) report.AppendLine("keys.external=skipped(fast)");
        while (DateTime.UtcNow < deadline)
        {
            var state = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_vm is null) return "vm=null";
                var folds = string.Join("/", _vm.DisplayRows.OfType<ThoughtRow>()
                    .Select(t => t.FoldMode.ToString()).Distinct());
                // `r` 只影响当前选中的助手行：把 RawMode 前后状态一并记进时间线。
                var raw = string.Join("/", _vm.DisplayRows.OfType<AssistantRow>()
                    .Select(a => a.RawMode ? "raw" : "md").Distinct());
                var composer = this.FindControl<TextBox>("ComposerInput")?.Text ?? "";
                var focus = FocusManager?.GetFocusedElement() as Control;
                return $"fold={target.FoldMode} thoughts={folds} raw={raw} composer=\"{composer}\" " +
                       $"focus={focus?.GetType().Name}{(focus?.Name is { Length: > 0 } n ? "#" + n : "")}";
            });
            if (state != last)
            {
                timeline.AppendLine($"{DateTime.Now:HH:mm:ss.fff} {state}");
                last = state;
            }
            if (File.Exists(done)) break;
            await Task.Delay(150);
        }

        var keys = await Dispatcher.UIThread.InvokeAsync(() => string.Join("\n", _keyProbeLog));
        report.AppendLine("## key events");
        report.AppendLine(keys);
        report.AppendLine("## state timeline");
        report.Append(timeline);
        await CaptureAsync("82-keys", report);
        await Dispatcher.UIThread.InvokeAsync(() =>
            File.WriteAllText(Path.Combine(dir, "71-keys.probe.txt"), report.ToString()));
    }

    /// <summary>OS 键盘取证：记录到达 OnKeyDown 的键、修饰键、来源与焦点（只在 COAX_PROBE_KEYS 下启用）。</summary>
    private readonly List<string> _keyProbeLog = [];

    // 每次按键都读环境变量会把取证开关带进常规输入路径；进程启动后只判定一次。
    private static readonly bool KeyProbeEnabled =
        Environment.GetEnvironmentVariable("COAX_PROBE_KEYS") == "1";

    private void ProbeKeyEvent(KeyEventArgs e)
    {
        if (!KeyProbeEnabled) return;
        var source = e.Source as Control;
        var focus = FocusManager?.GetFocusedElement() as Control;
        _keyProbeLog.Add($"{DateTime.Now:HH:mm:ss.fff} key={e.Key} mods={e.KeyModifiers} " +
                         $"src={e.Source?.GetType().Name}{(source?.Name is { Length: > 0 } n ? "#" + n : "")} " +
                         $"focus={focus?.GetType().Name}{(focus?.Name is { Length: > 0 } f ? "#" + f : "")}");
        if (_keyProbeLog.Count > 400) _keyProbeLog.RemoveRange(0, 200);
    }

    /// <summary>Markdown H4–H6 标题样本：打开查看器并落一张整窗图（路径由环境变量给定）。</summary>
    private async Task CaptureMarkdownAsync(StringBuilder report)
    {
        var path = Environment.GetEnvironmentVariable("COAX_PROBE_MARKDOWN");
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            report.AppendLine($"markdown=<missing:{path}>");
            return;
        }
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_vm is null) return;
            if (!_vm.ShowFilesPanel) _vm.ToggleSidePaneCommand.Execute(null);
            _vm.FileViewer.Open(path);
        });
        await Task.Delay(1200);
        report.AppendLine($"markdown={path} kind={await Dispatcher.UIThread.InvokeAsync(() => _vm?.FileViewer.Kind)}");

        // H4–H6 在文档下半部：整窗截图只覆盖到 H3。把最弱的六级标题滚进视口，
        // 四级 / 五级标题就在它上方 165px 内，三档同框。
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var scroll = this.GetVisualDescendants().OfType<ScrollViewer>()
                .FirstOrDefault(s => s.Name == "MarkdownScroll");
            var view = this.GetVisualDescendants().OfType<MarkdownView>()
                .FirstOrDefault(v => v.IsEffectivelyVisible);
            if (scroll is null || view is null) return;
            var target = view.ProbeHeadings.FirstOrDefault(h => h.Level == 6);
            if (target.Bounds.Height <= 0) target = view.ProbeHeadings.FirstOrDefault(h => h.Level == 4);
            if (target.Bounds.Height <= 0) return;
            var origin = view.TranslatePoint(target.Bounds.TopLeft, scroll);
            if (origin is not { } point) return;
            // 标题贴住视口下沿会被最后一行挤出画面：再往下一屏 60px，让 H4–H6 三档同框。
            scroll.Offset = new Vector(scroll.Offset.X,
                Math.Max(0, scroll.Offset.Y + point.Y - scroll.Viewport.Height * 0.75));
        });
        await Task.Delay(500);
        var headings = await Dispatcher.UIThread.InvokeAsync(() =>
            string.Join(" ", this.GetVisualDescendants().OfType<MarkdownView>()
                .Where(v => v.IsEffectivelyVisible)
                .SelectMany(v => v.ProbeHeadings)
                .Select(h => $"mdH{h.Level}={h.FontSize:0.#}px@({h.Bounds.X:0},{h.Bounds.Y:0})")));
        report.AppendLine($"markdown.headings {headings}");
        await CaptureAsync("80-markdown-h4h6", report);
    }

    /// <summary>落行清单（名称 / 折叠态 / 预览字符数与首行）与整窗图、布局树。</summary>
    private async Task CaptureAsync(string name, StringBuilder report)
    {
        var rows = await Dispatcher.UIThread.InvokeAsync(DescribeRows);
        report.AppendLine();
        report.AppendLine($"## {name}");
        report.Append(rows);
        // 快探针档位只留读数行：截图 / 布局树 / 样式转储占单次探针的大头（每张图约 1 s）。
        if (ProbeSummary.Fast)
        {
            Console.WriteLine($"PROBE-STAGE capture {name} appMs={Program.StartedAt.ElapsedMilliseconds}");
            return;
        }
        var dir = Program.ShotDirectory!;
        await ShotAsync(dir, name);
        await DumpTreeAsync(dir, name);
        await DumpStylesAsync(dir, name);
    }

    /// <summary>
    /// 折叠时序：mock 在 probe_tail 前构造 read→read→思考→read→思考→read。
    /// 分别读折叠 / 单组展开 / 全展开的可见行序，核对与到达序号一致。
    /// </summary>
    private async Task RunChronologyProbeAsync(StringBuilder report)
    {
        // 等回合彻底收尾：流式更新会触发自动跟随，把探针刚摆好的视口拉回队尾。
        for (var i = 0; i < 60; i++)
        {
            var busy = await Dispatcher.UIThread.InvokeAsync(() => _vm?.IsBusy == true);
            if (!busy) break;
            await Task.Delay(200);
        }
        await SettleAsync();
        report.AppendLine();
        report.AppendLine("## 70c-fold-chronology");
        var sample = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var tools = _vm?.Rows.OfType<ToolRow>()
                .Where(t => t.Title.Contains("时序样本", StringComparison.Ordinal))
                .OrderBy(t => t.Seq)
                .ToList() ?? new List<ToolRow>();
            return (First: tools.FirstOrDefault()?.Seq ?? 0,
                    Last: tools.LastOrDefault()?.Seq ?? 0,
                    Count: tools.Count,
                    Thoughts: _vm?.Rows.OfType<ThoughtRow>()
                        .Count(t => t.Text.Contains("折叠时序样本", StringComparison.Ordinal)) ?? 0);
        });
        report.AppendLine($"sample tools={sample.Count} thoughts={sample.Thoughts} " +
                          $"seq={sample.First}..{sample.Last}");
        if (sample.Count == 0) return;

        await Dispatcher.UIThread.InvokeAsync(() => _vm?.SetAllFolds(false));
        await SettleAsync();
        var collapsedBatch = await FindSampleBatchAsync();
        if (collapsedBatch is not null)
        {
            await RealizeRowAsync(collapsedBatch, fromBottom: true);
            await CenterRowAsync(collapsedBatch);
        }
        await ReportChronologyStateAsync("collapsed", sample, report);
        await ReportRenderedSampleOrderAsync("collapsed", sample, report);
        await CaptureAsync("70c-fold-chronology", report);

        var opened = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var batch = FindSampleBatch();
            if (batch is null) return "<no-batch>";
            batch.IsOpen = true;
            _vm!.NormalizeDisplayRuns();
            return $"batch seq={batch.Seq} tools=[{string.Join(',', batch.Items.Select(i => i.Seq))}] " +
                   $"entries=[{string.Join(',', batch.Entries.Select(i => i.Seq))}]";
        });
        await SettleAsync();
        report.AppendLine($"singlegroup {opened}");
        var openedBatch = await FindSampleBatchAsync();
        if (openedBatch is not null) await CenterRowAsync(openedBatch);
        await ReportChronologyStateAsync("single-group-open", sample, report);
        await ReportRenderedSampleOrderAsync("single-group-open", sample, report);
        await CaptureAsync("70c-fold-chronology-open", report);

        await Dispatcher.UIThread.InvokeAsync(() => _vm?.SetAllFolds(true));
        await SettleAsync();
        var firstSample = await Dispatcher.UIThread.InvokeAsync(() =>
            _vm?.Rows.OfType<ToolRow>().FirstOrDefault(t => t.Seq == sample.First));
        if (firstSample is not null)
        {
            // 全展开后滚动范围刚变化，先落到新底部再向上找，避免 extent 仍旧值时原地不动。
            await ScrollToAsync(double.MaxValue);
            await SettleAsync();
            await RealizeRowAsync(firstSample, fromBottom: true);
            await CenterRowAsync(firstSample);
        }
        await ReportChronologyStateAsync("all-expanded", sample, report);
        await ReportRenderedSampleOrderAsync("all-expanded", sample, report);
        await CaptureAsync("70c-fold-chronology-expanded", report);

        // 数据层合并自检：两段思考并入一行，正文按到达顺序拼接（T1 → Think1+Think2 → T2）。
        var mergeCheck = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var left = new ThoughtRow("折叠时序样本：第一段思考。", timed: false);
            left.MarkDone();
            var right = new ThoughtRow("折叠时序样本：第二段思考。", timed: false);
            right.MarkDone();
            left.Absorb(right);
            return $"mergecheck thoughtRows=1 text=\"{left.Text}\" head={left.HeadText}";
        });
        report.AppendLine(mergeCheck);

        // P1-1 回归：相邻思考被显示归一合并后，全量 Rows 里必须只剩一行；
        // 再从 Rows 全量重建窗口并再归一，正文保持 A+B，不会被二次吸收成 A+B+B。
        ThoughtRow? idempotentLeft = null;
        ThoughtRow? idempotentRight = null;
        string? idempotentFirst = null;
        var absorbSetup = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_vm is not { } vm || vm.ActiveSessionRuntime is not { } runtime)
                return "absorbcheck.setup runtime=<null>";
            if (!vm.ShowThinking) return "absorbcheck.setup showThinking=false";
            if (runtime.Replaying) return "absorbcheck.setup replaying=true";
            const string a = "折叠时序样本：幂等左段。";
            const string b = "折叠时序样本：幂等右段。";
            var left = new ThoughtRow(a, timed: false);
            var right = new ThoughtRow(b, timed: false);
            left.MarkDone();
            right.MarkDone();
            // 断行隔开：两行思考在窗口里顶层相邻，才会走相邻思考合并。
            runtime.Rows.Add(new AssistantRow("折叠时序样本：幂等断行。"));
            runtime.Rows.Add(left);
            runtime.Rows.Add(right);
            idempotentLeft = left;
            idempotentRight = right;
            idempotentFirst = left.Text;
            // 物理摘除还排在回调之后：先验证「已标记 + 立刻全量重建」不会再吸收一次。
            vm.SessionHost.RebuildDisplayWindow(runtime);
            vm.NormalizeDisplayRuns();
            var immediateOk = left.Text == a + b;
            return $"absorbcheck.setup first=\"{idempotentFirst}\" rightInRows={runtime.Rows.Contains(right)} " +
                   $"rightAbsorbed={right.IsAbsorbed} immediateOk={immediateOk}";
        });
        report.AppendLine(absorbSetup);
        // 被吸收行的摘除排在 CollectionChanged 回调之后：让出一拍再核对全量集合与重建幂等。
        await Task.Delay(150);
        var absorbCheck = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_vm is not { } vm || vm.ActiveSessionRuntime is not { } runtime
                || idempotentLeft is not { } left)
                return "absorbcheck.rebuild runtime=<null>";
            var a = "折叠时序样本：幂等左段。";
            var b = "折叠时序样本：幂等右段。";
            var rightInRows = idempotentRight is not null && runtime.Rows.Contains(idempotentRight);
            vm.SessionHost.RebuildDisplayWindow(runtime);
            vm.NormalizeDisplayRuns();
            var rebuilt = left.Text;
            var thoughtRows = vm.Rows.Count(t => ReferenceEquals(t, left) || ReferenceEquals(t, idempotentRight));
            return $"absorbcheck.rebuild rightInRows={rightInRows} rebuilt=\"{rebuilt}\" " +
                   $"once={idempotentFirst == a + b} idempotent={rebuilt == a + b} thoughtRows={thoughtRows}";
        });
        report.AppendLine(absorbCheck);

        // 数据源路径（不经 CollectionChanged 回调）：重建窗口当拍就要把被吸收行从全量集合摘掉。
        var sourceCheck = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_vm is not { } vm || vm.ActiveSessionRuntime is not { } runtime)
                return "absorbcheck.source runtime=<null>";
            const string a = "折叠时序样本：源路径左。";
            const string b = "折叠时序样本：源路径右。";
            var left = new ThoughtRow(a, timed: false) { Seq = runtime.NextRowSeq() };
            var right = new ThoughtRow(b, timed: false) { Seq = runtime.NextRowSeq() };
            var brk = new AssistantRow("折叠时序样本：源路径断行。") { Seq = runtime.NextRowSeq() };
            left.MarkDone();
            right.MarkDone();
            runtime.SuppressRowEvents = true;
            try
            {
                runtime.Rows.Add(brk);
                runtime.Rows.Add(left);
                runtime.Rows.Add(right);
            }
            finally
            {
                runtime.SuppressRowEvents = false;
            }
            vm.SessionHost.RebuildDisplayWindow(runtime);
            var first = left.Text;
            var rightInRows = runtime.Rows.Contains(right);
            vm.NormalizeDisplayRuns();
            vm.SessionHost.RebuildDisplayWindow(runtime);
            return $"absorbcheck.source rightInRows={rightInRows} firstOk={first == a + b} " +
                   $"rebuiltOk={left.Text == a + b} thoughtRows=" +
                   $"{vm.Rows.Count(t => ReferenceEquals(t, left) || ReferenceEquals(t, right))}";
        });
        report.AppendLine(sourceCheck);

        // P1-2 回归：思考已随工具组收起后，新分片复活必须在同一拍释放成独立行并回到预览，
        // 不能继续被收起组头盖住。
        var resumeCheck = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_vm is not { } vm || vm.ActiveSessionRuntime is not { } runtime)
                return "resumecheck runtime=<null>";
            if (!vm.ShowThinking) return "resumecheck showThinking=false";
            if (runtime.Replaying) return "resumecheck replaying=true";
            var brk = new AssistantRow("折叠时序样本：复活断行。");
            var tool = new ToolRow("probe-resume", "read", "read", "折叠时序样本：复活工具")
            {
                Status = "completed",
                FoldMode = FoldMode.Collapsed,
            };
            var thought = new ThoughtRow("折叠时序样本：复活前。", timed: false);
            runtime.Rows.Add(brk);
            runtime.Rows.Add(tool);
            runtime.Rows.Add(thought);
            thought.MarkDone();
            vm.NormalizeDisplayRuns();
            var grouped = vm.DisplayRows.OfType<ToolBatchRow>()
                .Any(batch => batch.Entries.Contains(thought));
            var hiddenTop = !vm.DisplayRows.Contains(thought);
            // 走真实更新入口：AppendThought 看见最后一行是已结束思考 → 复活 + 释放组内条目。
            vm.SessionHost.ApplyUpdate(runtime, new GrokUpdate(
                GrokUpdateKind.AgentThoughtChunk, "agent_thought_chunk", runtime.SessionId,
                "折叠时序样本：复活分片。", null, [], new JsonObject(), new JsonObject()));
            var standalone = vm.DisplayRows.Contains(thought);
            var inGroup = vm.DisplayRows.OfType<ToolBatchRow>()
                .Any(batch => batch.Entries.Contains(thought));
            return $"resumecheck grouped={grouped} hiddenTop={hiddenTop} running={thought.IsRunning} " +
                   $"fold={thought.FoldMode} head={thought.HeadText} standalone={standalone} " +
                   $"inGroup={inGroup} text=\"{thought.Text}\"";
        });
        report.AppendLine(resumeCheck);
    }

    private async Task<ToolBatchRow?> FindSampleBatchAsync() =>
        await Dispatcher.UIThread.InvokeAsync(FindSampleBatch);

    private ToolBatchRow? FindSampleBatch() =>
        _vm?.DisplayRows.OfType<ToolBatchRow>()
            .FirstOrDefault(b => b.Entries.OfType<ToolRow>()
                .Any(i => i.Title.Contains("时序样本", StringComparison.Ordinal)));

    /// <summary>按展开态展开可见行序（组展开时成员插在组头之后），只统计时序样本区间。</summary>
    private async Task ReportChronologyStateAsync(
        string stage, (int First, int Last, int Count, int Thoughts) sample, StringBuilder report)
    {
        var line = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_vm is not { } vm) return $"{stage} vm=<null>";
            var seqs = new List<int>();
            foreach (var row in vm.DisplayRows)
            {
                switch (row)
                {
                    case ToolBatchRow { IsOpen: true } batch:
                        seqs.Add(batch.Seq);
                        seqs.AddRange(batch.Entries.Select(i => i.Seq));
                        break;
                    case TruncationRow { IsOpen: true } truncation:
                        seqs.Add(row.Seq);
                        seqs.AddRange(truncation.Items.Select(i => i.Seq));
                        break;
                    default:
                        seqs.Add(row.Seq);
                        break;
                }
            }
            var sampleSeqs = seqs.Where(s => s >= sample.First && s <= sample.Last).ToList();
            var ascending = true;
            for (var i = 1; i < sampleSeqs.Count; i++)
                if (sampleSeqs[i] <= sampleSeqs[i - 1]) ascending = false;
            return $"{stage} order=[{string.Join(',', seqs)}] " +
                   $"sample=[{string.Join(',', sampleSeqs)}] ascending={ascending} " +
                   $"standaloneThoughts={vm.DisplayRows.OfType<ThoughtRow>().Count()} " +
                   $"groups={vm.DisplayRows.OfType<ToolBatchRow>().Count()} rows={vm.DisplayRows.Count}";
        });
        report.AppendLine(line);
    }

    /// <summary>把目标行放进视口中段（虚拟化只实例化视口内的行），供截图与布局树取证。</summary>
    private async Task CenterRowAsync(TranscriptRow row, double fraction = 0.35)
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (TranscriptList is null) return;
            TranscriptList.GetVisualDescendants().OfType<TranscriptRowHost>()
                .FirstOrDefault(p => ReferenceEquals(p.DataContext, row))?.BringIntoView();
        });
        await SettleAsync();
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (TranscriptList is null || _scroll is null) return;
            var presenter = TranscriptList.GetVisualDescendants().OfType<TranscriptRowHost>()
                .FirstOrDefault(p => ReferenceEquals(p.DataContext, row));
            if (presenter is null) return;
            var top = presenter.TranslatePoint(new Point(0, 0), _scroll);
            if (top is null) return;
            var max = Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height);
            var target = _scroll.Offset.Y + top.Value.Y - _scroll.Viewport.Height * fraction;
            _scroll.Offset = new Vector(_scroll.Offset.X, Math.Clamp(target, 0, max));
        });
        await SettleAsync();
    }

    /// <summary>按视觉树顺序读出样本区间实际渲染的行，核对组内交错顺序。</summary>
    private async Task ReportRenderedSampleOrderAsync(
        string stage, (int First, int Last, int Count, int Thoughts) sample, StringBuilder report)
    {
        var line = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (TranscriptList is null) return $"{stage} rendered=<no-list>";
            var seen = new HashSet<TranscriptRow>();
            var parts = new List<string>();
            foreach (var presenter in TranscriptList.GetVisualDescendants().OfType<TranscriptRowHost>())
            {
                if (presenter.DataContext is not TranscriptRow row) continue;
                if (row.Seq < sample.First || row.Seq > sample.Last) continue;
                if (!seen.Add(row)) continue;
                parts.Add(row is ThoughtRow ? $"Think{row.Seq}" : $"Tool{row.Seq}");
            }
            return $"{stage} rendered=[{string.Join(',', parts)}]";
        });
        report.AppendLine(line);
    }

    private string DescribeRows()
    {
        var sb = new StringBuilder();
        if (_vm is not { } vm) return "vm=<null>\n";
        var index = 0;
        foreach (var row in vm.DisplayRows)
        {
            var detail = row switch
            {
                ThoughtRow t => $"fold={t.FoldMode} chars={t.Text.Length} visible={t.IsVisibleInTranscript} " +
                                $"tail={LastLine(t.Text)}",
                ToolRow t => $"name={t.Name} kind={t.KindTag} verb={t.Verb} fold={t.FoldMode} " +
                             $"title=\"{t.Title}\" " +
                             $"maxLines={t.PreviewMaxLines} preview={t.PreviewText.Length} first={FirstLine(t.PreviewText)}",
                ToolBatchRow b => $"label=\"{b.Label}\" items={b.Items.Count} " +
                                  $"entries=[{string.Join(',', b.Entries.Select(i => i.Seq))}] " +
                                  $"open={b.IsOpen} failed={b.IsFailed}",
                TruncationRow tr => $"label=\"{tr.Label}\" count={tr.Count} open={tr.IsOpen}",
                UserRow u => $"noFold chars={u.Text.Length}",
                AssistantRow a => $"chars={a.Text.Length}",
                _ => "",
            };
            sb.Append($"{index:00} seq={row.Seq,4} {row.Role,-12} {detail}\n");
            index++;
        }
        sb.Append($"order={string.Join(',', vm.DisplayRows.Select(r => r.Seq))}\n");
        return sb.ToString();
    }

    private static void AppendThought(StringBuilder report, string stage, ThoughtRow thought)
    {
        report.AppendLine($"{stage} fold={thought.FoldMode} chars={thought.Text.Length} " +
                          $"visible={thought.IsVisibleInTranscript} tail={LastLine(thought.Text)}");
    }

    private static void AppendTool(StringBuilder report, string stage, ToolRow tool)
    {
        report.AppendLine($"{stage} fold={tool.FoldMode} preview={tool.PreviewText.Length} " +
                          $"maxLines={tool.PreviewMaxLines} first={FirstLine(tool.PreviewText)}");
    }

    /// <summary>用户气泡：始终完整渲染 Markdown（无折叠按钮），短消息气泡按内容收缩（不再撑满列宽）。</summary>
    private async Task ReportUserPromptAsync(string stage, UserRow user, StringBuilder report)
    {
        var line = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (TranscriptList is null) return $"{stage} prompt-geometry=<no-list>";
            var presenter = TranscriptList.GetVisualDescendants().OfType<TranscriptRowHost>()
                .FirstOrDefault(p => ReferenceEquals(p.DataContext, user));
            if (presenter is null) return $"{stage} prompt-geometry=<row-not-realized>";
            var bubble = presenter.GetVisualDescendants().OfType<Border>()
                .FirstOrDefault(b => b.Classes.Contains("bubble") && b.Classes.Contains("user"));
            var markdown = presenter.GetVisualDescendants().OfType<MarkdownView>().FirstOrDefault();
            var foldButtons = presenter.GetVisualDescendants().OfType<Button>()
                .Count(b => b.Classes.Contains("promptFold"));
            var bubbleText = bubble is null ? "<none>" : $"{bubble.Bounds.Width:0.#}x{bubble.Bounds.Height:0.#}";
            return $"{stage} bubble={bubbleText} markdownVisible={markdown?.IsEffectivelyVisible} " +
                   $"shrink={markdown?.ShrinkToContent} foldButtons={foldButtons} " +
                   $"chars={user.Text.Length} bytes={Encoding.UTF8.GetByteCount(user.Text)}";
        });
        report.AppendLine(line);
    }

    /// <summary>渲染窗口里思考行的折叠态集合（Ctrl+E 让路核对用）。</summary>
    private string ThoughtFolds()
    {
        if (_vm is null) return "<no-vm>";
        var folds = _vm.DisplayRows.OfType<ThoughtRow>()
            .Select(t => t.FoldMode.ToString())
            .Distinct();
        return string.Join("/", folds);
    }

    private static string FirstLine(string text)
    {        var line = text.Replace("\r", "").Split('\n').FirstOrDefault() ?? "";
        line = line.Replace("\n", "\\n");
        return line.Length > 40 ? line[..40] + "…" : line;
    }

    private static string LastLine(string text)
    {
        var line = text.Replace("\r", "").Split('\n').LastOrDefault(item => item.Length > 0) ?? "";
        return line.Length > 40 ? "…" + line[^40..] : line;
    }

    /// <summary>文本块的可读文本：带内联样式的 Markdown 段落正文在 <c>Inlines</c> 里，<c>Text</c> 为空。</summary>
    private static string PlainText(TextBlock block)
    {
        if (!string.IsNullOrEmpty(block.Text)) return block.Text;
        if (block.Inlines is null) return "";
        var sb = new StringBuilder();
        Walk(block.Inlines, sb);
        return sb.ToString();

        static void Walk(IEnumerable<Inline> inlines, StringBuilder target)
        {
            foreach (var inline in inlines)
            {
                switch (inline)
                {
                    case Run run: target.Append(run.Text); break;
                    case Span span: Walk(span.Inlines, target); break;
                }
            }
        }
    }

    /// <summary>单击表头一次（与用户单击同一条 Click 处理器），返回是否命中表头按钮。</summary>
    private async Task<bool> ClickHeaderAsync(TranscriptRow row)
    {
        return await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var button = FindHeaderButton(row);
            if (button is null) return false;
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            return true;
        });
    }

    /// <summary>
    /// 走完整指针链的单击：在表头按钮上抛 PointerPressed / PointerReleased。
    /// 与用户点击同一条路由（窗口隧道 → Button 类处理器 → Click），覆盖 ClickEvent 直抛漏掉的
    /// 按下 / 捕获 / 松手路径；不注入 OS 级鼠标，也不抢前台。
    /// </summary>
    private async Task<bool> ClickHeaderPointerAsync(TranscriptRow row)
    {
        return await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var button = FindHeaderButton(row);
            if (button is null) return false;
            var at = button.TranslatePoint(
                new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), this) ?? default;
            var pointer = new Pointer(76, PointerType.Mouse, true);
            var ts = (ulong)Environment.TickCount64;
            button.RaiseEvent(new PointerPressedEventArgs(
                button, pointer, this, at, ts,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                KeyModifiers.None));
            button.RaiseEvent(new PointerReleasedEventArgs(
                button, pointer, this, at, ts + 1,
                new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
                KeyModifiers.None, MouseButton.Left));
            return true;
        });
    }

    /// <summary>
    /// 单击表头并回读点击前后的视口几何：被点的行顶边是否留在原位、偏移是否被追底拽走。
    /// 展开改变内容高度，读数要等锚定窗口（40 帧 ≈ 640 ms）结束再取。
    /// </summary>
    private async Task<string> ClickHeaderMeasuredAsync(string stage, TranscriptRow row, TranscriptRow? topRef = null,
        bool pointer = false)
    {
        topRef ??= row;
        var anchors = new List<TranscriptRow>();
        var before = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            // 见证集合：被点的行、指定行，再加视口内顶层行。容器会在锚定窗口内被回收再实现，
            // 逐拍采样后挑一个「点击前在场、且存活拍数最多」的行量位移。
            var list = new List<TranscriptRow> { row };
            if (!ReferenceEquals(topRef, row)) list.Add(topRef);
            foreach (var (candidate, _, _) in VisibleTopLevelRows(6))
                if (!list.Any(a => ReferenceEquals(a, candidate))) list.Add(candidate);
            anchors.AddRange(list);
            return (
                Offset: _scroll?.Offset.Y ?? -1,
                Extent: _scroll?.Extent.Height ?? -1,
                Max: _scroll is null ? -1 : Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height),
                Tops: anchors.Select(r => PresenterTop(r)).ToArray(),
                Fold: FoldOf(row),
                Mode: TranscriptAutoScroll.Of(_scroll)?.State.ToString() ?? "<none>");
        });
        var headBefore = await Dispatcher.UIThread.InvokeAsync(() =>
            _vm?.DisplayRows.Count > 0 ? _vm.DisplayRows[0] : null);
        var clicked = pointer ? await ClickHeaderPointerAsync(row) : await ClickHeaderAsync(row);
        var offsets = new List<double>();
        var extents = new List<double>();
        var maxes = new List<double>();
        var modes = new List<string>();
        var tops = new List<double?>[anchors.Count];
        for (var i = 0; i < anchors.Count; i++) tops[i] = new List<double?>();
        for (var tick = 0; tick < 30; tick++)
        {
            await Task.Delay(30);
            var sample = await Dispatcher.UIThread.InvokeAsync(() => (
                Offset: _scroll?.Offset.Y ?? -1,
                Extent: _scroll?.Extent.Height ?? -1,
                Tops: anchors.Select(r => PresenterTop(r)).ToArray(),
                Max: _scroll is null ? -1 : Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height),
                Mode: TranscriptAutoScroll.Of(_scroll)?.State.ToString() ?? "<none>"));
            offsets.Add(sample.Offset);
            extents.Add(sample.Extent);
            maxes.Add(sample.Max);
            modes.Add(sample.Mode);
            for (var i = 0; i < anchors.Count; i++) tops[i].Add(sample.Tops[i]);
        }
        var pick = -1;
        var bestSeen = 0;
        for (var i = 0; i < anchors.Count; i++)
        {
            if (before.Tops[i] is null) continue;
            var seen = tops[i].Count(t => t is not null);
            if (seen > bestSeen) { bestSeen = seen; pick = i; }
        }
        var anchorTop = pick >= 0 ? before.Tops[pick] : null;
        var lastTop = pick >= 0 ? tops[pick].LastOrDefault(t => t is not null) : null;
        var earlyTop = pick >= 0 && tops[pick].Count > 4 ? tops[pick][4] : null;
        var topDelta = anchorTop is { } bt && lastTop is { } at ? at - bt : double.NaN;
        var earlyDelta = anchorTop is { } bt0 && earlyTop is { } et ? et - bt0 : double.NaN;
        var earlyOffset = offsets.Count > 4 ? offsets[4] : -1;
        var earlyExtent = extents.Count > 4 ? extents[4] : -1;
        var atBottom = maxes.Count > 0 && maxes[^1] >= 0 && Math.Abs(offsets[^1] - maxes[^1]) < 1;
        var refRow = pick >= 0 ? anchors[pick] : topRef;
        var refText = ReferenceEquals(refRow, row) ? "" : $" ref={refRow.GetType().Name}";
        var headSame = await Dispatcher.UIThread.InvokeAsync(() =>
            (_vm?.DisplayRows.Count > 0 ? _vm.DisplayRows[0] : null) is { } head &&
            ReferenceEquals(head, headBefore));
        // 贴底时内容收缩会被 ScrollViewer 夹到底，行顶位移等于夹取量而不是失锚；
        // 这种情况下判据改为「被点表头仍在视口内」，不再要求 rowTopΔ≈0。
        // 点击前离底部还有几十像素时，收缩同样可能把偏移夹到新底部（点击后才贴底），
        // 按同一判据处理：夹取量吃掉行顶位移，表头仍在视口内就不算失锚。
        var atBottomBefore = before.Max >= 0 && Math.Abs(before.Offset - before.Max) < 1;
        var foldAfter = await Dispatcher.UIThread.InvokeAsync(() => FoldOf(row));
        var headerOnScreen = await RowOnScreenAsync(row);
        var clamp = (atBottomBefore || atBottom) && Math.Abs(topDelta) > 2;
        var ok = double.IsNaN(topDelta) ? headerOnScreen : clamp ? headerOnScreen : Math.Abs(topDelta) <= 2;
        // 贴底夹取与正常锚定是两种预期：前者接受「表头仍在视口内」，后者要求行顶不位移。
        var expect = double.IsNaN(topDelta) ? "headerOnScreen(no-witness)"
            : clamp ? "headerOnScreen(clamped-at-bottom)" : "rowTopΔ<=2";
        return $"{stage} {(pointer ? "pointer" : "click")}={clicked}{refText} " +
               $"anchors={anchors.Count} seen={bestSeen}/30 headSame={headSame} " +
               $"fold={before.Fold}→{foldAfter} " +
               $"mode={before.Mode}→{modes[^1]} " +
               $"offset={before.Offset:0}→{earlyOffset:0}→{offsets[^1]:0} " +
               $"extent={before.Extent:0}→{earlyExtent:0}→{extents[^1]:0} " +
               $"rowTopΔ={topDelta:0.0} earlyΔ={earlyDelta:0.0} atBottom={atBottom} " +
               $"atBottomBefore={atBottomBefore} clamp={clamp} expect={expect} " +
               $"headerOnScreen={headerOnScreen} ok={ok}";
    }

    /// <summary>目标上方最近的可视顶层行：被点行被虚拟化回收时用它量视口几何。</summary>
    private async Task<TranscriptRow> FindVisibleAboveAsync(TranscriptRow row)
    {
        return await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var list = _vm?.DisplayRows;
            var scroll = _scroll;
            if (list is null || scroll is null) return row;
            var index = list.IndexOf(row);
            for (var i = index - 1; i >= 0; i--)
            {
                var candidate = list[i];
                if (FindRowPresenter(candidate) is not { } presenter || !presenter.IsEffectivelyVisible)
                    continue;
                var top = presenter.TranslatePoint(default, scroll);
                if (top is null || top.Value.Y >= scroll.Viewport.Height ||
                    top.Value.Y + presenter.Bounds.Height <= 0) continue;
                return candidate;
            }
            return row;
        });
    }

    /// <summary>行容器的顶边（不过滤 IsEffectivelyVisible）：高于视口的行也要能定位。</summary>
    private double? PresenterTopAny(TranscriptRow row)
    {
        if (TranscriptList is null || _scroll is null) return null;
        var presenter = TranscriptList.GetVisualDescendants().OfType<TranscriptRowHost>()
            .FirstOrDefault(p => ReferenceEquals(p.DataContext, row));
        return presenter?.TranslatePoint(default, _scroll)?.Y;
    }

    private Button? FindHeaderButton(TranscriptRow row)
    {
        if (TranscriptList is null) return null;
        foreach (var presenter in TranscriptList.GetVisualDescendants().OfType<TranscriptRowHost>())
        {
            if (!ReferenceEquals(presenter.DataContext, row)) continue;
            return presenter.GetVisualDescendants().OfType<Button>().FirstOrDefault(b =>
                b.Classes.Contains("thoughtToggle") || b.Classes.Contains("toolSummary"));
        }
        return null;
    }

    /// <summary>把目标行滚进视口（虚拟化只实例化视口内的行）。从底部或顶部逐屏逼近。</summary>
    /// <summary>逐步下滚到真实末尾：double.MaxValue 会落在未实现行的高估区，视口里没有容器。</summary>
    private async Task ScrollToTrueEndAsync()
    {
        if (_scroll is null) return;
        await ScrollToAsync(0);
        for (var step = 0; step < 80; step++)
        {
            if (await Dispatcher.UIThread.InvokeAsync(IsTranscriptAtTrueEnd)) break;
            var moved = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var max = Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height);
                var next = Math.Min(max, _scroll.Offset.Y + _scroll.Viewport.Height * 0.8);
                if (next - _scroll.Offset.Y < 1) return false;
                _scroll.Offset = new Vector(_scroll.Offset.X, next);
                return true;
            });
            if (!moved) break;
            await Task.Delay(90);
        }
        await SettleAsync();
    }

    private async Task<bool> RealizeRowAsync(TranscriptRow row, bool fromBottom)
    {
        if (_scroll is null) return false;
        await ScrollToAsync(fromBottom ? double.MaxValue : 0);
        // 长思考行会把会话高度抬到 20K+；末尾工具从底部向上扫时要留足够的 0.6 屏步数。
        for (var step = 0; step < 80; step++)
        {
            // 判据是「表头整枚在视口内」：仅实现但停在视口外时，点击后内容补偿会把视口上方的行推移，
            // 量到的 rowTopΔ 不是折叠行为而是补偿位移。
            if (await HeaderOnScreenAsync(row)) return true;
            var target = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_scroll is null) return (double?)null;
                var max = Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height);
                if (PresenterTopAny(row) is { } top)
                    return Math.Clamp(_scroll.Offset.Y + top - 24, 0, max);
                // 首拍 extent 可能还没把新行长算进来；停在 0 时先跳到当前 max，之后再向上扫。
                if (fromBottom)
                    return _scroll.Offset.Y <= 0 ? max : Math.Max(0, _scroll.Offset.Y - Math.Max(120, _scroll.Viewport.Height * 0.6));
                var delta = Math.Max(120, _scroll.Viewport.Height * 0.6);
                return Math.Min(max, _scroll.Offset.Y + delta);
            });
            if (target is not { } next) return false;
            var before = await Dispatcher.UIThread.InvokeAsync(() => _scroll?.Offset.Y ?? 0);
            if (Math.Abs(next - before) < 1) return await HeaderOnScreenAsync(row);
            await ScrollToAsync(next);
            await Task.Delay(140);
        }
        return await HeaderOnScreenAsync(row);
    }

    /// <summary>把行交给虚拟化面板滚进视口（批内成员也能命中）。</summary>
    private async Task<bool> BringRowIntoViewAsync(TranscriptRow row)
    {
        return await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (TranscriptList is null) return false;
            var presenter = TranscriptList.GetVisualDescendants().OfType<TranscriptRowHost>()
                .FirstOrDefault(p => ReferenceEquals(p.DataContext, row));
            if (presenter is null) return false;
            presenter.BringIntoView();
            return true;
        });
    }

    /// <summary>目标行的表头按钮是否整枚落在会话视口内（高行只看 presenter 会漏判表头被推走）。</summary>
    private async Task<bool> HeaderOnScreenAsync(TranscriptRow row)
    {
        return await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_scroll is null) return false;
            var button = FindHeaderButton(row);
            if (button is null) return false;
            var top = button.TranslatePoint(default, _scroll);
            return top is { } p && p.Y >= 0 && p.Y + button.Bounds.Height <= _scroll.Viewport.Height;
        });
    }

    /// <summary>目标行是否落在会话视口内（截图断言用）：presenter 与列表可见区的交集高度大于 0。</summary>
    private async Task<bool> RowOnScreenAsync(TranscriptRow row)
    {
        return await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (TranscriptList is null) return false;
            var presenter = TranscriptList.GetVisualDescendants().OfType<TranscriptRowHost>()
                .FirstOrDefault(p => ReferenceEquals(p.DataContext, row));
            if (presenter is null) return false;
            var origin = presenter.TranslatePoint(new Point(0, 0), this);
            var listTop = TranscriptList.TranslatePoint(new Point(0, 0), this);
            if (origin is not { } topLeft || listTop is not { } listOrigin) return false;
            var overlap = Math.Min(topLeft.Y + presenter.Bounds.Height, listOrigin.Y + TranscriptList.Bounds.Height)
                          - Math.Max(topLeft.Y, listOrigin.Y);
            return overlap > 1;
        });
    }

    private async Task ScrollToAsync(double y)
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_scroll is null) return;
            var max = Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height);
            var target = Math.Clamp(y, 0, max);
            // 自动跟随会每帧把偏移拉回底部：取证要停在指定位置，走同一套 browsing 恢复入口。
            if (TranscriptAutoScroll.Of(_scroll) is not null)
                TranscriptAutoScroll.RestoreBrowsing(_scroll, target);
            else
                _scroll.Offset = new Vector(_scroll.Offset.X, target);
        });
        await Task.Delay(220);
    }

    private async Task ScrollToBottomAsync()
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_scroll is null) return;
            TranscriptAutoScroll.Follow(_scroll, immediate: true);
            TranscriptAutoScroll.ScrollToEnd(_scroll, animate: false);
        });
        await Task.Delay(220);
    }

    /// <summary>
    /// 思考结束（<c>MarkDone</c> + 归一）前后的几何：会话流已填满并停在底部时，
    /// 若结束态把正文收起，行高骤减会让 ScrollViewer 把偏移夹到新底部，已读内容被向下拽。
    /// 除落定读数外还逐帧采样折叠前后的「思考之前的行顶」与偏移，三条判据各自独立给出结论：
    /// 偏移不得下移、思考之前的行不得下行、落定值必须与折叠前一致。
    /// </summary>
    private async Task ReportThoughtEndStabilityAsync(StringBuilder report)
    {
        const string text = "思考结束稳定性样本：第一行。\n第二行。\n第三行。\n第四行。\n第五行。\n第六行。";
        ThoughtRow? created = null;
        var setup = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_vm is not { } vm || vm.ActiveSessionRuntime is not { } runtime)
                return "thought.end.setup runtime=<null>";
            if (runtime.Replaying) return "thought.end.setup replaying=true";
            if (!vm.ShowThinking) return "thought.end.setup showThinking=false";
            var row = new ThoughtRow(text, timed: false)
            {
                Seq = runtime.NextRowSeq(),
                FoldMode = FoldMode.Preview,
            };
            created = row;
            runtime.SuppressRowEvents = true;
            try
            {
                // 前后各一条系统断行：避免与相邻思考合并 / 被工具组吞并，保证测量到纯折叠高度差。
                runtime.Rows.Add(new SystemRow("思考结束样本：前置断行"));
                runtime.Rows.Add(row);
                runtime.Rows.Add(new SystemRow("思考结束样本：后置断行"));
            }
            finally
            {
                runtime.SuppressRowEvents = false;
            }
            vm.SessionHost.RebuildDisplayWindow(runtime);
            vm.NormalizeDisplayRuns();
            return $"thought.end.setup fold={row.FoldMode} running={row.IsRunning} seq={row.Seq}";
        });
        report.AppendLine(setup);
        if (created is not { } row || _scroll is not { } scroll)
        {
            report.AppendLine("thought.end.skipped");
            return;
        }

        await ScrollToBottomAsync();
        await SettleAsync();
        var before = await ReadThoughtFoldSnapshotAsync(row);
        report.AppendLine(before is { } b ? b.Describe("thought.end.before") : "thought.end.before <no-span>");
        await CaptureAsync("72c-thought-end-before", report);

        // 逐动画帧采样：每帧绘制前取一次几何，读到的就是该帧交付给合成器的状态。
        var frames = new List<(double RowTop, double Offset)>();
        var layoutSamples = new List<(double Offset, int Frame)>();
        var frameNo = 0;
        var seenEvents = new List<string>();
        double RowTopOf(object target)
        {
            if (_scroll is null || TranscriptList is null) return double.NaN;
            var presenter = TranscriptList.GetVisualDescendants().OfType<TranscriptRowHost>()
                .FirstOrDefault(p => ReferenceEquals(p.DataContext, target));
            return presenter?.TranslatePoint(new Point(0, 0), _scroll)?.Y ?? double.NaN;
        }
        void SampleFrame()
        {
            frameNo++;
            if (_scroll is null) return;
            frames.Add((RowTopOf(row), _scroll.Offset.Y));
        }
        void OnEndLayout(object? sender, EventArgs e)
        {
            if (_scroll is not null) layoutSamples.Add((_scroll.Offset.Y, frameNo));
        }
        void OnEndScroll(object? sender, ScrollChangedEventArgs e)
        {
            seenEvents.Add($"d={e.OffsetDelta.Y:0.#}/{e.ExtentDelta.Y:0.#} " +
                           $"off={scroll.Offset.Y:0.#} ext={scroll.Extent.Height:0.#} " +
                           $"pad={scroll.Padding.Bottom:0.#} " +
                           $"res={TranscriptAutoScroll.Of(scroll)?.ShrinkReservePx:0.#} " +
                           $"hold={TranscriptAutoScroll.Of(scroll)?.LayoutHoldDepth ?? -1} " +
                           $"restore={TranscriptAutoScroll.Of(scroll)?.RestorePendingPasses ?? -1}");
        }

        scroll.ScrollChanged += OnEndScroll;
        scroll.LayoutUpdated += OnEndLayout;
        using var frameSampler = new AnimationFrameSampler(this, SampleFrame);
        try
        {
            frameSampler.Start();
            SampleFrame();
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_vm is not { } vm || vm.ActiveSessionRuntime is not { } runtime) return;
                row.MarkDone(runtime.ThinkingFoldMode);
                vm.NormalizeDisplayRuns();
            });
            await Task.Delay(520);
        }
        finally
        {
            frameSampler.Dispose();
            scroll.ScrollChanged -= OnEndScroll;
            scroll.LayoutUpdated -= OnEndLayout;
        }
        report.AppendLine($"thought.end.events=[{string.Join(" | ", seenEvents)}]");
        var after = await ReadThoughtFoldSnapshotAsync(row);
        report.AppendLine(after is { } a ? a.Describe("thought.end.after") : "thought.end.after <no-span>");
        await CaptureAsync("72c-thought-end-after", report);

        // 判据各自独立，互不抵消：任何一条不满足都算失败。
        var offsets = frames.Select(f => f.Offset).ToList();
        var minOffset = offsets.DefaultIfEmpty(double.NaN).Min();
        var maxStepDown = MaxTopIncrease(offsets);
        // 布局拍一帧内会连跑多趟；只统计每帧交付绘制的那一份，同帧中间态不算位移。
        var committedLayouts = CommittedPerFrame(layoutSamples);
        var layoutStepDown = MaxTopIncrease(committedLayouts);
        var head = frames.Take(6).Select(f => $"{f.Offset:0.#}");
        var tail = frames.Skip(Math.Max(0, frames.Count - 6)).Select(f => $"{f.Offset:0.#}");
        report.AppendLine($"thought.end.frames samples={frames.Count} minOffset={minOffset:0.#} " +
                          $"maxStep={maxStepDown:0.#} layoutSamples={layoutSamples.Count} " +
                          $"committedFrames={committedLayouts.Count} layoutMaxStep={layoutStepDown:0.#}");
        report.AppendLine($"thought.end.frames.offsets head=[{string.Join(',', head)}] tail=[{string.Join(',', tail)}]");

        var foldHappened = after is { Fold: FoldMode.Collapsed };
        report.AppendLine(foldHappened
            ? "thought.end.assert.fold pass（已折叠为单行）"
            : $"thought.end.assert.fold fail after.Fold={(after is { } f0 ? f0.Fold.ToString() : "<no-span>")}");
        report.AppendLine(foldHappened && double.IsFinite(minOffset)
                         && before is { } pf && minOffset >= pf.Offset - 1.5
            ? "thought.end.assert.offset pass（逐帧偏移未下移）"
            : $"thought.end.assert.offset fail minOffset={minOffset:0.#} " +
              $"before={(before is { } pb ? pb.Offset : double.NaN):0.#}");
        report.AppendLine(foldHappened && maxStepDown <= 1.5
            ? "thought.end.assert.step pass（逐帧无单步下移）"
            : $"thought.end.assert.step fail maxStep={maxStepDown:0.#}");
        report.AppendLine(foldHappened && (double.IsNaN(layoutStepDown) || layoutStepDown <= 1.5)
            ? $"thought.end.assert.layout pass（每帧交付的布局拍无下移，n={committedLayouts.Count}）"
            : $"thought.end.assert.layout fail layoutMaxStep={layoutStepDown:0.#}");
        var settledHeld = before is { } p1 && after is { } p2
                          && Math.Abs(p2.Offset - p1.Offset) <= 1;
        report.AppendLine(settledHeld
            ? "thought.end.assert.settled pass（落定偏移不变）"
            : $"thought.end.assert.settled fail offsetΔ={(before is { } s1 && after is { } s2 ? s2.Offset - s1.Offset : double.NaN):0.#}");
        var extentHeld = before is { } e1 && after is { } e2 && Math.Abs(e2.Extent - e1.Extent) <= 1.5;
        report.AppendLine(extentHeld
            ? "thought.end.assert.extent pass（折叠缩量被留白全额吸收）"
            : $"thought.end.assert.extent fail extentΔ={(before is { } x1 && after is { } x2 ? x2.Extent - x1.Extent : double.NaN):0.#}" +
              $" reserve={(after is { } x3 ? x3.Reserve : double.NaN):0.#}");

        // 新内容增长：留白应等价回吐，偏移保持不动；这一步模拟正文 / 工具输出继续追加。
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_vm is not { } vm || vm.ActiveSessionRuntime is not { } runtime) return;
            runtime.SuppressRowEvents = true;
            try
            {
                for (var i = 0; i < 8; i++) runtime.Rows.Add(new SystemRow($"思考结束样本：增长 {i}"));
            }
            finally
            {
                runtime.SuppressRowEvents = false;
            }
            vm.SessionHost.RebuildDisplayWindow(runtime);
        });
        await SettleAsync();
        var grown = await ReadThoughtFoldSnapshotAsync(row);
        report.AppendLine(grown is { } g ? g.Describe("thought.end.reserve-grown") : "thought.end.reserve-grown <no-span>");
        report.AppendLine(grown is { } reclaimed && reclaimed.Reserve <= 0.5
            ? "thought.end.reserve ok=True"
            : "thought.end.reserve ok=False（留白未被后续增长回吐）");
    }

    /// <summary>行顶序列的最大单步下移量（屏幕坐标增大）；样本不足返回 NaN。</summary>
    private static double MaxTopIncrease(IReadOnlyList<double> tops)
    {        var max = double.NaN;
        for (var i = 1; i < tops.Count; i++)
        {
            var step = tops[i] - tops[i - 1];
            if (double.IsNaN(max) || step > max) max = step;
        }
        return max;
    }

    /// <summary>
    /// 每帧取最后一次布局拍（该帧真正交付绘制的那一份），返回逐帧序列。
    /// 一帧之内「夹回 → 换留白 → 还原」的多趟布局中间态不会被合成器看到。
    /// </summary>
    private static List<double> CommittedPerFrame(IReadOnlyList<(double Value, int Frame)> samples)
    {
        var result = new List<double>();
        var lastFrame = int.MinValue;
        for (var i = samples.Count - 1; i >= 0; i--)
        {
            if (samples[i].Frame == lastFrame) continue;
            lastFrame = samples[i].Frame;
            result.Add(samples[i].Value);
        }
        result.Reverse();
        return result;
    }

    /// <summary>
    /// 追帧未收敛时思考结束：先追加内容把追底目标抬高，在追底仍未落定时 <c>MarkDone</c>，
    /// 通过 <c>ScrollViewer.LayoutUpdated</c> 逐帧记录被折叠行的行顶。
    /// 判据：行顶不得出现向上（屏幕坐标增大）的单帧位移；连续三轮，每轮独立给结论。
    /// </summary>
    private async Task ReportThoughtEndChaseAsync(StringBuilder report)
    {
        const string text = "追帧结束样本：第一行。\n第二行。\n第三行。\n第四行。\n第五行。\n第六行。";
        if (_scroll is null || _vm is not { } vm || vm.ActiveSessionRuntime is not { } runtime)
        {
            report.AppendLine("thought.end.chase <no-host>");
            return;
        }
        if (runtime.Replaying || !vm.ShowThinking)
        {
            report.AppendLine($"thought.end.chase skipped replaying={runtime.Replaying} showThinking={vm.ShowThinking}");
            return;
        }

        for (var round = 1; round <= 3; round++)
        {
            ThoughtRow? created = null;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                created = new ThoughtRow(text, timed: false)
                {
                    Seq = runtime.NextRowSeq(),
                    FoldMode = FoldMode.Preview,
                };
                runtime.SuppressRowEvents = true;
                try
                {
                    runtime.Rows.Add(new SystemRow($"追帧样本 {round}：前置断行"));
                    runtime.Rows.Add(created);
                    runtime.Rows.Add(new SystemRow($"追帧样本 {round}：后置断行"));
                }
                finally
                {
                    runtime.SuppressRowEvents = false;
                }
                vm.SessionHost.RebuildDisplayWindow(runtime);
                vm.NormalizeDisplayRuns();
            });
            if (created is not { } row)
            {
                report.AppendLine($"thought.end.chase round={round} <no-row>");
                return;
            }

            await SettleAsync();
            await ScrollToBottomAsync();
            await SettleAsync();
            var preGrowth = await ReadThoughtFoldSnapshotAsync(row);
            if (preGrowth is not { } pre)
            {
                report.AppendLine($"thought.end.chase round={round} <no-span>");
                continue;
            }

            // 增长量要明显大于折叠量：追底目标抬高后，偏移会经过「新旧底部之间」的夹回窗口。
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                runtime.SuppressRowEvents = true;
                try
                {
                    for (var i = 0; i < 12; i++) runtime.Rows.Add(new SystemRow($"追帧样本 {round}：增量 {i}"));
                }
                finally
                {
                    runtime.SuppressRowEvents = false;
                }
                vm.SessionHost.RebuildDisplayWindow(runtime);
            });

            var samples = new List<(double Top, double Offset, double Extent, int Frame)>();
            // 布局拍一帧内可能连跑多趟（夹回 → 换留白 → 还原偏移），其中的中间态不会交付绘制；
            // 交付给合成器的状态以动画帧采样为准（<see cref="AnimationFrameSampler"/>）。
            var frameSamples = new List<(double Top, double Offset, double Extent, double Reserve)>();
            var frameNo = 0;
            var scrollEvents = new List<string>();
            double SampleFrame()
            {
                frameNo++;
                if (_scroll is null) return double.NaN;
                var presenter = TranscriptList?.GetVisualDescendants().OfType<TranscriptRowHost>()
                    .FirstOrDefault(p => ReferenceEquals(p.DataContext, row));
                var top = presenter?.TranslatePoint(new Point(0, 0), _scroll);
                if (top is null) return double.NaN;
                frameSamples.Add((top.Value.Y, _scroll.Offset.Y, _scroll.Extent.Height,
                    TranscriptAutoScroll.Of(_scroll)?.ShrinkReservePx ?? 0));
                return top.Value.Y;
            }
            void OnLayout(object? sender, EventArgs e)
            {
                if (_scroll is null) return;
                var presenter = TranscriptList?.GetVisualDescendants().OfType<TranscriptRowHost>()
                    .FirstOrDefault(p => ReferenceEquals(p.DataContext, row));
                var top = presenter?.TranslatePoint(new Point(0, 0), _scroll);
                if (top is null) return;
                samples.Add((top.Value.Y, _scroll.Offset.Y, _scroll.Extent.Height, frameNo));
            }
            void OnScroll(object? sender, ScrollChangedEventArgs e)
            {
                if (_scroll is null) return;
                scrollEvents.Add($"d={e.OffsetDelta.Y:0.#}/{e.ExtentDelta.Y:0.#} " +
                                 $"off={_scroll.Offset.Y:0.#} ext={_scroll.Extent.Height:0.#} " +
                                 $"pad={_scroll.Padding.Bottom:0.#} " +
                                 $"res={TranscriptAutoScroll.Of(_scroll)?.ShrinkReservePx:0.#}");
            }

            _scroll.LayoutUpdated += OnLayout;
            _scroll.ScrollChanged += OnScroll;
            using var frameSampler = new AnimationFrameSampler(this, () => SampleFrame());
            var marked = false;
            var remainingAtMark = double.NaN;
            var shrink = Math.Max(0, pre.RowHeight - 15);
            var threshold = Math.Max(9, shrink * 0.6);
            try
            {
                frameSampler.Start();
                for (var i = 0; i < 90 && !marked; i++)
                {
                    await Task.Delay(8);
                    var now = await ReadThoughtFoldSnapshotAsync(row);
                    if (now is not { } s) break;
                    if (s.Extent - (s.Offset + s.Viewport) > threshold) continue;
                    remainingAtMark = s.Extent - (s.Offset + s.Viewport);
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        row.MarkDone(runtime.ThinkingFoldMode);
                        vm.NormalizeDisplayRuns();
                    });
                    marked = true;
                }
                await Task.Delay(420);
            }
            finally
            {
                frameSampler.Dispose();
                _scroll.LayoutUpdated -= OnLayout;
                _scroll.ScrollChanged -= OnScroll;
            }

            var falling = samples.Where(s => double.IsFinite(s.Top)).ToList();
            var layoutIncrease = MaxTopIncrease(falling.Select(s => s.Top).ToList());
            // 每帧交付绘制的布局拍：同帧内的多趟布局中间态不会上屏，单独统计以免把中间态当位移。
            var committedTops = CommittedPerFrame(falling.Select(s => (s.Top, s.Frame)).ToList());
            var layoutCrossFrameIncrease = MaxTopIncrease(committedTops);
            var frames = frameSamples.Where(s => double.IsFinite(s.Top)).ToList();
            var frameIncrease = MaxTopIncrease(frames.Select(s => s.Top).ToList());

            // 折叠后再追加一段：留白被增长吃掉，追底回到新底部。
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                runtime.SuppressRowEvents = true;
                try
                {
                    for (var i = 0; i < 6; i++) runtime.Rows.Add(new SystemRow($"追帧样本 {round}：收尾 {i}"));
                }
                finally
                {
                    runtime.SuppressRowEvents = false;
                }
                vm.SessionHost.RebuildDisplayWindow(runtime);
            });
            await SettleAsync();
            var settled = await ReadThoughtFoldSnapshotAsync(row);
            var landed = settled is { } f && f.Extent - (f.Offset + f.Viewport) < 1.5;
            var reclaimed = settled is { } r && r.Reserve <= 0.5;
            report.AppendLine($"thought.end.chase round={round} marked={marked} shrink={shrink:0.#} " +
                              $"remainingAtMark={remainingAtMark:0.#} layoutSamples={falling.Count} " +
                              $"layoutIncrease={layoutIncrease:0.#} layoutCrossFrameIncrease={layoutCrossFrameIncrease:0.#} " +
                              $"committedFrames={committedTops.Count}");
            report.AppendLine($"thought.end.chase.frames round={round} samples={frames.Count} " +
                              $"maxIncrease={frameIncrease:0.#} reserveFrames={frames.Count(s => s.Reserve > 0.5)} " +
                              $"tops=[{string.Join(',', frames.Select(s => $"{s.Top:0.#}"))}]");
            if (falling.Count > 0)
            {
                var head = falling.Take(6).Select(s => $"{s.Top:0.#}");
                var tail = falling.Skip(Math.Max(0, falling.Count - 6)).Select(s => $"{s.Top:0.#}");
                report.AppendLine($"thought.end.chase.tops round={round} head=[{string.Join(',', head)}] " +
                                  $"tail=[{string.Join(',', tail)}]");
            }
            var nearMark = scrollEvents.Skip(Math.Max(0, scrollEvents.Count - 8));
            report.AppendLine($"thought.end.chase.events round={round} count={scrollEvents.Count} " +
                              $"tail=[{string.Join(" | ", nearMark)}]");
            report.AppendLine(settled is { } s2 ? s2.Describe($"thought.end.chase.settled round={round}") : "thought.end.chase.settled <no-span>");
            report.AppendLine(marked && frames.Count >= 5 && frameIncrease <= 1.5
                              && (double.IsNaN(layoutCrossFrameIncrease) || layoutCrossFrameIncrease <= 1.5)
                              && landed && reclaimed
                ? $"thought.end.chase round={round} ok=True"
                : $"thought.end.chase round={round} ok=False（行顶下移 已渲染帧={frameIncrease:0.#}px " +
                  $"每帧布局={layoutCrossFrameIncrease:0.#}px / frames={frames.Count} landed={landed} reclaimed={reclaimed}）");
        }
    }

    private readonly record struct ThoughtFoldSnapshot(
        FoldMode Fold, bool Running, bool InDisplay, double RowHeight, double RowTop,
        double Offset, double Extent, double Viewport, string Mode, double Reserve)
    {
        public string Describe(string stage) =>
            $"{stage} fold={Fold} running={Running} inDisplay={InDisplay} rowH={RowHeight:0.#} " +
            $"rowTop={RowTop:0.#} offset={Offset:0.#} extent={Extent:0.#} viewport={Viewport:0.#} " +
            $"mode={Mode} reserve={Reserve:0.#}";
    }

    private async Task<ThoughtFoldSnapshot?> ReadThoughtFoldSnapshotAsync(ThoughtRow row)
    {
        return await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_scroll is null) return (ThoughtFoldSnapshot?)null;
            var presenter = TranscriptList?.GetVisualDescendants().OfType<TranscriptRowHost>()
                .FirstOrDefault(p => ReferenceEquals(p.DataContext, row));
            var top = presenter?.TranslatePoint(new Point(0, 0), _scroll);
            return new ThoughtFoldSnapshot(
                row.FoldMode, row.IsRunning, _vm?.DisplayRows.Contains(row) == true,
                presenter?.Bounds.Height ?? double.NaN, top?.Y ?? double.NaN,
                _scroll.Offset.Y, _scroll.Extent.Height, _scroll.Viewport.Height,
                TranscriptAutoScroll.Of(_scroll)?.State.ToString() ?? "?",
                TranscriptAutoScroll.Of(_scroll)?.ShrinkReservePx ?? 0);
        });
    }

    /// <summary>
    /// 新尾行平滑跟随（对齐 ChatACP <c>smoothFollowToBottom</c>）：贴底追加一行后逐帧采样偏移，
    /// 必须出现多个中间值并在若干帧内收敛到新底部；一次性跳到底会让首拍就等于终值。
    /// </summary>
    private async Task ReportSmoothFollowAsync(StringBuilder report)
    {
        if (_scroll is null || _vm is not { } vm)
        {
            report.AppendLine("follow.smooth <no-scroll>");
            return;
        }
        if (vm.ActiveSessionRuntime is not { Replaying: false } runtime)
        {
            report.AppendLine("follow.smooth <no-live-runtime>");
            return;
        }

        await ScrollToBottomAsync();
        await SettleAsync();
        var startOffset = await Dispatcher.UIThread.InvokeAsync(() => _scroll.Offset.Y);
        await Dispatcher.UIThread.InvokeAsync(() => runtime.Rows.Add(new SystemRow("平滑跟随探针：新尾行")));

        var offsets = new List<double>();
        for (var i = 0; i < 20; i++)
        {
            await Task.Delay(16);
            offsets.Add(await Dispatcher.UIThread.InvokeAsync(() => _scroll.Offset.Y));
        }
        await Task.Delay(260);
        var final = await Dispatcher.UIThread.InvokeAsync(() =>
            $"offset={_scroll.Offset.Y:0.#} extent={_scroll.Extent.Height:0.#} " +
            $"remaining={_scroll.Extent.Height - (_scroll.Offset.Y + _scroll.Viewport.Height):0.#} " +
            $"mode={TranscriptAutoScroll.Of(_scroll)?.State} chase={TranscriptAutoScroll.Of(_scroll)?.ChaseFrames}");
        var distinct = offsets.Distinct().Count();
        var monotonic = offsets.Zip(offsets.Skip(1), (a, b) => b >= a - 0.5).All(x => x);
        report.AppendLine($"follow.smooth start={startOffset:0.#} samples=[{string.Join(',', offsets.Select(o => $"{o:0.#}"))}]");
        report.AppendLine($"follow.smooth distinct={distinct} frames={offsets.Count} monotonic={monotonic} {final}");
        report.AppendLine(distinct >= 3 && monotonic
            ? "follow.smooth ok=True"
            : "follow.smooth ok=False（期望多拍逼近且不回退）");
    }

    /// <summary>思考尾部预览的几何：裁剪窗口、正文总高、Markdown 尾块与真实末尾文本。</summary>
    private async Task ReportThoughtPreviewAsync(string stage, ThoughtRow row, StringBuilder report)
    {
        var line = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (TranscriptList is null) return $"{stage} thought-geometry=<no-list>";
            var presenter = TranscriptList.GetVisualDescendants().OfType<TranscriptRowHost>()
                .FirstOrDefault(p => ReferenceEquals(p.DataContext, row));
            if (presenter is null) return $"{stage} thought-geometry=<row-not-realized>";
            var host = presenter.GetVisualDescendants().OfType<TailClipHost>().FirstOrDefault();
            if (host is null) return $"{stage} thought-geometry=<no-tail-host>";
            var markdown = host.GetVisualDescendants().OfType<MarkdownView>().FirstOrDefault();
            // 窗口内实际可见的块（按翻译到 host 的 Y 排序）：核对显示的是正文真实末尾。
            var visible = new List<string>();
            if (markdown is not null)
            {
                visible = markdown.ProbeBlocks
                    .Select(b => (Block: b, Origin: markdown.TranslatePoint(b.Bounds.TopLeft, host)))
                    .Where(x => x.Origin is { } origin &&
                                origin.Y < host.Bounds.Height && origin.Y + x.Block.Bounds.Height > 0)
                    .OrderBy(x => x.Origin!.Value.Y)
                    .Select(x => x.Block.Text.Replace("\n", " ").Trim())
                    .Where(text => text.Length > 0)
                    .ToList();
            }
            var visibleText = string.Join(" | ", visible);
            if (visibleText.Length > 160) visibleText = "…" + visibleText[^160..];
            var ellipsis = host.GetVisualDescendants().OfType<TextBlock>()
                .FirstOrDefault(t => t.Classes.Contains("thoughtTailEllipsis"));
            // 宿主侧尾部一致性：控件拿到的是切片，最后一块可见文本必须是完整正文的尾部。
            var normalizedTail = string.Join(" ", row.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim()).Where(s => s.Length > 0));
            // MarkdownBlock 的 TextBlock 是渲染后的纯文本：行内强调标记不在 PlainText 里。
            var plainTail = normalizedTail.Replace("**", "").Replace("__", "").Replace("`", "");
            var lastVisible = visible.Count > 0 ? visible[^1] : "";
            var sliced = row.PreviewMarkdown.Length < row.Text.Length;
            var ratio = row.Text.Length == 0 ? 0d : (double)row.PreviewMarkdown.Length / row.Text.Length;
            var tailOk = markdown is not null
                && markdown.Text == row.DisplayMarkdown
                && lastVisible.Length > 0
                && plainTail.EndsWith(lastVisible, StringComparison.Ordinal)
                && sliced
                && ratio <= 0.85;
            return $"{stage} tailClip visible={host.IsEffectivelyVisible} clip={host.IsClipped} " +
                   $"ellipsis={ellipsis?.IsEffectivelyVisible} " +
                   $"bounds={host.Bounds.Width:0}x{host.Bounds.Height:0} " +
                   $"tailHeight={host.TailHeight:0.#} lines={host.TailLines} " +
                   $"contentHeight={host.ContentHeight:0.#} markdownChars={markdown?.Text?.Length ?? -1} " +
                   $"visibleText=\"{visibleText}\"\n" +
                   $"{stage}.thought.preview.tail ok={tailOk} " +
                   $"textChars={row.Text.Length} previewChars={row.PreviewMarkdown.Length} " +
                   $"ratio={ratio:0.###} sliced={sliced} lastVisible=\"{lastVisible}\"";
        });
        report.AppendLine(line);
    }

    /// <summary>预览卡的几何：卡片可见性、文本行数（TextLayout）、MaxLines 与裁剪方式。</summary>
    private async Task ReportPreviewGeometryAsync(string stage, ToolRow row, StringBuilder report)
    {
        var line = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (TranscriptList is null) return $"{stage} geometry=<no-list>";
            var presenter = TranscriptList.GetVisualDescendants().OfType<TranscriptRowHost>()
                .FirstOrDefault(p => ReferenceEquals(p.DataContext, row));
            if (presenter is null) return $"{stage} geometry=<row-not-realized>";
            var card = presenter.GetVisualDescendants().OfType<Border>()
                .FirstOrDefault(b => b.Classes.Contains("toolPreviewCard"));
            var text = presenter.GetVisualDescendants().OfType<TextBlock>()
                .FirstOrDefault(t => t.Classes.Contains("toolPreviewText"));
            var lines = text?.TextLayout?.TextLines.Count ?? -1;
            return $"{stage} card={(card is null ? "null" : $"{card.IsVisible}/{card.Bounds.Width:0}x{card.Bounds.Height:0}")} " +
                   $"text={(text is null ? "null" : $"{text.Bounds.Width:0}x{text.Bounds.Height:0}")} " +
                   $"layoutLines={lines} maxLines={text?.MaxLines} chars={text?.Text?.Length ?? 0}";
        });
        report.AppendLine(line);
    }

    private async Task SettleAsync()
    {
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        await Task.Delay(350);
    }

    /// <summary>粘性提示头的可见性与文本：与滚动位置一起落报告。</summary>
    private async Task ReportStickyAsync(string stage, StringBuilder report)
    {
        var line = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var text = StickyPromptText?.Text ?? "";
            if (text.Length > 60) text = text[..60] + "…";
            return $"sticky {stage} visible={StickyPrompt?.IsVisible} " +
                   $"offset={_scroll?.Offset.Y:0} extent={_scroll?.Extent.Height:0} " +
                   $"viewport={_scroll?.Viewport.Height:0} text=\"{text}\"";
        });
        report.AppendLine(line);
    }

    /// <summary>
    /// 布局读数：会话流 extent、已实现行的数量与首个已实现行的类型。
    /// 大工具输出展开后再收起时，虚拟化面板是否释放了它的高度，看这一行即可判定。
    /// </summary>
    private async Task ReportLayoutAsync(string stage, StringBuilder report)
    {
        var line = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_scroll is null || TranscriptList is null) return $"layout {stage} scroll=<null>";
            var presenters = TranscriptList.GetVisualDescendants().OfType<TranscriptRowHost>()
                .Where(p => p.DataContext is TranscriptRow).ToList();
            var roles = string.Join(",", presenters.Select(p => p.DataContext is TranscriptRow r ? r.Role : "?")
                .Distinct());
            var panel = TranscriptList.GetVisualDescendants().OfType<TranscriptVirtualizingPanel>().FirstOrDefault();
            return $"layout {stage} extent={_scroll.Extent.Height:0} offset={_scroll.Offset.Y:0} " +
                   $"viewport={_scroll.Viewport.Height:0} rows={presenters.Count} roles={roles}" +
                   (panel is null ? "" : " " + panel.DescribeLayoutSnapshot());
        });
        report.AppendLine(line);
    }

    /// <summary>收起后重新失效测量：面板是否重建 extent（大输出行的陈旧高度能否被释放）。</summary>
    private async Task<bool> TryReleaseStaleExtentAsync(StringBuilder report)
    {
        var before = await Dispatcher.UIThread.InvokeAsync(() => _scroll?.Extent.Height ?? 0);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            TranscriptList?.InvalidateMeasure();
            _scroll?.InvalidateMeasure();
        });
        await SettleAsync();
        var after = await Dispatcher.UIThread.InvokeAsync(() => _scroll?.Extent.Height ?? 0);
        report.AppendLine($"layout.invalidate before={before:0} after={after:0} " +
                          $"released={after < before - 1} stable={Math.Abs(after - before) <= 1}");
        return after < before - 1;
    }

    // ── 滚轮 / 焦点：三态与阅读位置只能由用户输入改写 ──

    /// <summary>
    /// 复现「点工具条目 / 滑动滚轮就跳」：滚轮真实路由到 ScrollContentPresenter，
    /// 焦点走 FocusManager 在 PointerPressed 上交给按钮的同一路径（ScrollViewer.OnGotFocus → BringIntoView）。
    /// 每一步都回读 mode / offset / extent 与被见证行的顶边。
    /// </summary>
    private async Task RunScrollProbeAsync(StringBuilder report)
    {
        report.AppendLine();
        report.AppendLine("## 滚轮 / 焦点锚定");
        if (_scroll is null || TranscriptList is null || _vm is null)
        {
        report.AppendLine("scroll=<no-host>");
            return;
        }
        var focusScroll = await Dispatcher.UIThread.InvokeAsync(() =>
            ScrollViewer.GetBringIntoViewOnFocusChange(_scroll));
        report.AppendLine($"focus.production bringIntoViewOnFocusChange={focusScroll}");

        // 0) 点击折叠后立刻滚轮 / 拖动：布局锚定必须让路，不得把用户刚滚到的位置写回去。
        await ScrollToAsync(375);
        var clickable = await Dispatcher.UIThread.InvokeAsync(() =>
            VisibleTopLevelRows(10).Select(x => x.Row).FirstOrDefault(r => r switch
            {
                ToolBatchRow batch => batch.Items.Count > 0,
                ToolRow tool => tool.IsFoldable,
                ThoughtRow => true,
                TruncationRow => true,
                _ => false,
            }));
        if (clickable is null)
        {
            report.AppendLine("anchor.click.wheel=<no-foldable-row-in-view>");
            report.AppendLine("anchor.click.drag=<no-foldable-row-in-view>");
        }
        else
        {
            report.AppendLine(await ClickThenWheelAsync("anchor.click.wheel", clickable));
            await SettleAsync();
            await RealizeRowAsync(clickable, fromBottom: false);
            report.AppendLine(await ClickThenDragAsync("anchor.click.drag", clickable));
            await SettleAsync();
            // 截断组在场：先把全部行收起，长 run 重新成组，再点一条参与 run 的顶层工具行。
            await Dispatcher.UIThread.InvokeAsync(() => _vm?.SetAllFolds(false));
            await SettleAsync();
            var churnRow = await FindMemberToolAsync(fromBottom: true);
            report.AppendLine(await MeasureNormalizeChurnAsync(churnRow ?? clickable));
            // 高行收起：3195 px 行展开后点表头收起，见证行顶边必须留在原位。
            // 末尾高估区会让容器在两次读之间被回收：同一测量最多重试 3 次，取第一次完整读数。
        var tallLine = "";
        for (var tallAttempt = 1; tallAttempt <= 3; tallAttempt++)
        {
            tallLine = await MeasureTallCollapseAsync();
            if (tallLine.Contains("fold=Expanded→Collapsed") && !tallLine.Contains("witnessΔ=NaN") &&
                !tallLine.Contains("rowHeight=-1")) { tallLine += $" attempt={tallAttempt}"; break; }
        }
        report.AppendLine(tallLine);
            await SettleAsync();
            await SettleAsync();
            report.AppendLine(await MeasureThumbDragAsync());
            await SettleAsync();
            report.AppendLine(await MeasureHydratingInputAsync(wheel: true));
            await SettleAsync();
            report.AppendLine(await MeasureHydratingInputAsync(wheel: false));
            await SettleAsync();
            report.AppendLine(await MeasureScrollIntoViewAsync());
            await SettleAsync();
        }

        // 1) 中段上滚：估算几何会让 browsing 被误判成 following；这里读三态与见证行。
        await ScrollToAsync(900);
        var witness = await Dispatcher.UIThread.InvokeAsync(() =>
            VisibleTopLevelRows(4).Select(x => x.Row).FirstOrDefault());
        if (witness is null)
        {
            report.AppendLine("wheel.up=<no-visible-row>");
        }
        else
        {
            var before = await Dispatcher.UIThread.InvokeAsync(() => (
                Offset: _scroll.Offset.Y, Extent: _scroll.Extent.Height,
                Top: PresenterTop(witness), Mode: ModeOf()));
            await WheelAsync(+1, 3);
            var after = await Dispatcher.UIThread.InvokeAsync(() => (
                Offset: _scroll.Offset.Y, Extent: _scroll.Extent.Height,
                Top: PresenterTop(witness), Mode: ModeOf()));
            var delta = before.Top is { } bt && after.Top is { } at ? at - bt : double.NaN;
            var upExtents = await SampleExtentsAsync(600, 40);
            report.AppendLine($"wheel.up mode={before.Mode}→{after.Mode} " +
                              $"offset={before.Offset:0}→{after.Offset:0} extent={before.Extent:0}→{after.Extent:0} " +
                              $"witnessTop={before.Top:0.0}→{after.Top:0.0} witnessΔ={delta:0.0} " +
                              $"extentSeq={FormatSequence(upExtents)}");
        }

        // 2) 中段下滚后让下一片流式文本 / 新尾行到达：browsing 不得被拽到底部。
        await ScrollToAsync(900);
        var downBefore = await Dispatcher.UIThread.InvokeAsync(() => (
            Offset: _scroll.Offset.Y, Extent: _scroll.Extent.Height, Mode: ModeOf(),
            Top: witness is null ? (double?)null : PresenterTop(witness),
            EstimatedAtBottom: _scroll.Extent.Height - (_scroll.Offset.Y + _scroll.Viewport.Height) < 48,
            TrueEnd: IsTranscriptAtTrueEnd()));
        await WheelAsync(-1, 3);
        var downAfter = await Dispatcher.UIThread.InvokeAsync(() => (
            Offset: _scroll.Offset.Y, Extent: _scroll.Extent.Height, Mode: ModeOf(),
            Top: witness is null ? (double?)null : PresenterTop(witness),
            EstimatedAtBottom: _scroll.Extent.Height - (_scroll.Offset.Y + _scroll.Viewport.Height) < 48,
            TrueEnd: IsTranscriptAtTrueEnd()));
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            TranscriptAutoScroll.NotifyStreaming(_scroll);
            TranscriptAutoScroll.NotifyNewTail(_scroll);
        });
        await Task.Delay(700);
        var streamed = await Dispatcher.UIThread.InvokeAsync(() => (
            Offset: _scroll.Offset.Y, Extent: _scroll.Extent.Height, Mode: ModeOf(),
            Top: witness is null ? (double?)null : PresenterTop(witness),
            EstimatedAtBottom: _scroll.Extent.Height - (_scroll.Offset.Y + _scroll.Viewport.Height) < 48,
            TrueEnd: IsTranscriptAtTrueEnd()));
        var downExtents = await SampleExtentsAsync(600, 40);
        report.AppendLine($"wheel.down mode={downBefore.Mode}→{downAfter.Mode}→{streamed.Mode} " +
                          $"offset={downBefore.Offset:0}→{downAfter.Offset:0}→{streamed.Offset:0} " +
                          $"extent={downBefore.Extent:0}→{downAfter.Extent:0}→{streamed.Extent:0} " +
                          $"estAtBottom={downBefore.EstimatedAtBottom}/{downAfter.EstimatedAtBottom}/{streamed.EstimatedAtBottom} " +
                          $"trueEnd={downBefore.TrueEnd}/{downAfter.TrueEnd}/{streamed.TrueEnd} " +
                          $"witnessTop={downBefore.Top:0.0}→{downAfter.Top:0.0}→{streamed.Top:0.0} " +
                          $"followJump={streamed.Offset - downAfter.Offset:0.0} " +
                          $"extentSeq={FormatSequence(downExtents)}");

        // 2b) 高末行：浏览态下一条高于视口的展开工具结果落到末尾。
        //     先让面板按生产路径收下它，再核对末行几何与三态。
        await ScrollToBottomAsync();
        await WheelAsync(+1, 1);                 // 进入 Browsing 并清掉旧的下滚意图
        await ScrollToAsync(double.MaxValue);
        var tallRuntime = _vm.ActiveSessionRuntime;
        ToolRow? tallEnd = null;
        if (tallRuntime is null)
        {
            report.AppendLine("end.tall=<no-runtime>");
            report.AppendLine("estimate.edge=<no-runtime>");
        }
        else
        {
            var edgePre = await Dispatcher.UIThread.InvokeAsync(() => (
                Offset: _scroll.Offset.Y, Extent: _scroll.Extent.Height));
            tallEnd = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                // Execute 可展开输出；展开态是透明行，落在末尾时不并入 run。
                var row = new ToolRow("probe_tall_end", "run_terminal_command", "execute", "Run: probe tall end");
                var body = string.Join("\n",
                    Enumerable.Range(0, 60).Select(i => $"line-{i:000} " + new string('x', 48)));
                var section = new ToolSection("输出", "output", body);
                row.Sections.Add(section);
                row.OutputSection = section;
                row.SetFullOutput(body);
                row.SetFoldMode(FoldMode.Expanded);
                tallRuntime.Rows.Add(row);
                return row;
            });
            await Task.Delay(400);
            var rowDiag = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var presenters = TranscriptList!.GetVisualDescendants().OfType<TranscriptRowHost>()
                    .Where(p => ReferenceEquals(p.DataContext, tallEnd))
                    .Select(p => $"{p.Bounds.Height:0}").ToList();
                return $"fold={tallEnd!.FoldMode} foldable={tallEnd.IsFoldable} sections={tallEnd.Sections.Count} " +
                       $"last={_vm!.DisplayRows.LastOrDefault()?.GetType().Name} " +
                       $"idx={_vm.DisplayRows.IndexOf(tallEnd)} presenters=[{string.Join(',', presenters)}] " +
                       $"extent={edgePre.Extent:0}→{_scroll.Extent.Height:0} offsetPre={edgePre.Offset:0}";
            });
            report.AppendLine($"end.tall.diag {rowDiag}");

            // 2c) 滚到高末行的底边：末行底边进视口就算真实末尾，下滚一格恢复 Following。
            var tallViewport = await Dispatcher.UIThread.InvokeAsync(() => _scroll.Viewport.Height);
            (double Height, double Bottom, bool TrueEnd) tall = (-1, 0, false);
            for (var step = 0; step < 8; step++)
            {
                // 正文超过 DeferredRebuildChars 走异步重建：等行高真的超过视口、末行底边进视口再收口。
                await ScrollToAsync(double.MaxValue);
                tall = await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var presenter = FindRowPresenter(tallEnd!);
                    var bottom = presenter?.TranslatePoint(new Point(0, presenter.Bounds.Height), _scroll!);
                    return (presenter?.Bounds.Height ?? -1, bottom?.Y ?? 0, IsTranscriptAtTrueEnd());
                });
                if (tall.Height > tallViewport && tall.TrueEnd) break;
                await Task.Delay(220);
            }
            await CaptureAsync("78b-tall-end", report);
            var tallMax = await Dispatcher.UIThread.InvokeAsync(() =>
                Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height));
            var tallBefore = await Dispatcher.UIThread.InvokeAsync(() => (
                Offset: _scroll.Offset.Y, Mode: ModeOf(), Viewport: _scroll.Viewport.Height,
                TrueEnd: IsTranscriptAtTrueEnd()));
            await WheelAsync(-1, 1);
            var tallAfter = await Dispatcher.UIThread.InvokeAsync(() => (
                Offset: _scroll.Offset.Y, Mode: ModeOf(), TrueEnd: IsTranscriptAtTrueEnd()));
            var tallOk = tall.Height > tallBefore.Viewport && tallBefore.TrueEnd &&
                         tallBefore.Mode == "Browsing" && tallAfter.Mode == "Following";
            report.AppendLine($"end.tall scenario={(tallOk ? "ok" : "miss")} rowHeight={tall.Height:0} " +
                              $"bottom={tall.Bottom:0.0} viewport={tallBefore.Viewport:0} " +
                              $"mode={tallBefore.Mode}→{tallAfter.Mode} " +
                              $"offset={tallBefore.Offset:0}→{tallAfter.Offset:0} " +
                              $"trueEnd={tallBefore.TrueEnd}→{tallAfter.TrueEnd}");

            // 2d) 估算底距与真实末尾分离：从末尾回退 30–47px，估算底距 < 48（算在底部），
            //     末行底边仍在视口下方（真实末尾未到）。此时三态必须保持 Browsing。
            await WheelAsync(+1, 1);             // 清掉刚兑现的 follow 意图，回到 Browsing
            var shift = Math.Clamp(tallBefore.Viewport + 4 - tall.Bottom, 2, 47);
            await ScrollToAsync(Math.Max(0, tallMax - shift));
            var edgeBefore = await Dispatcher.UIThread.InvokeAsync(() => (
                Offset: _scroll.Offset.Y, Extent: _scroll.Extent.Height,
                Viewport: _scroll.Viewport.Height, Mode: ModeOf(),
                EstimatedAtBottom: _scroll.Extent.Height - (_scroll.Offset.Y + _scroll.Viewport.Height) < 48,
                TrueEnd: IsTranscriptAtTrueEnd()));
            var edgeOk = edgeBefore.EstimatedAtBottom && !edgeBefore.TrueEnd && edgeBefore.Mode == "Browsing";
            report.AppendLine($"estimate.edge scenario={(edgeOk ? "ok" : "miss")} shift={shift:0} " +
                              $"offset={edgeBefore.Offset:0} extent={edgeBefore.Extent:0} " +
                              $"viewport={edgeBefore.Viewport:0} mode={edgeBefore.Mode} " +
                              $"estAtBottom={edgeBefore.EstimatedAtBottom} trueEnd={edgeBefore.TrueEnd}");
            await Dispatcher.UIThread.InvokeAsync(() => tallRuntime.Rows.Remove(tallEnd!));
            await SettleAsync();
            await ScrollToBottomAsync();
        }
        // 2d) 自动交互卡：浏览态到达只累计未读，跟随态仍按新尾行追底。
        var cardRuntime = _vm.ActiveSessionRuntime;
        if (cardRuntime is null)
        {
            report.AppendLine("card.browse=<no-runtime>");
        }
        else
        {
            await ScrollToAsync(420);
            await Task.Delay(200);
            var browseBefore = await Dispatcher.UIThread.InvokeAsync(() => (
                Offset: _scroll.Offset.Y, Mode: ModeOf(), Unread: _vm.UnreadCount));
            PermissionCardRow? browseCard = null;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                browseCard = new PermissionCardRow("probe-card", "浏览态到达的自动卡片", null,
                    Array.Empty<PermissionOptionViewModel>(), static (_, _) => { });
                cardRuntime.Rows.Add(browseCard);
            });
            await Task.Delay(900);
            var browseAfter = await Dispatcher.UIThread.InvokeAsync(() => (
                Offset: _scroll.Offset.Y, Mode: ModeOf(), Unread: _vm.UnreadCount,
                Bottom: _vm.AtBottom));
            report.AppendLine($"card.browse offset={browseBefore.Offset:0}→{browseAfter.Offset:0} " +
                              $"mode={browseBefore.Mode}→{browseAfter.Mode} " +
                              $"unread={browseBefore.Unread}→{browseAfter.Unread} " +
                              $"atBottom={browseAfter.Bottom} " +
                              $"jump={browseAfter.Offset - browseBefore.Offset:0.0}");
            await Dispatcher.UIThread.InvokeAsync(() => cardRuntime.Rows.Remove(browseCard!));
            await SettleAsync();

            await ScrollToBottomAsync();
            var followBefore = await Dispatcher.UIThread.InvokeAsync(() => (
                Offset: _scroll.Offset.Y, Extent: _scroll.Extent.Height, Mode: ModeOf()));
            PermissionCardRow? followCard = null;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                followCard = new PermissionCardRow("probe-card-follow", "跟随态到达的自动卡片", null,
                    Array.Empty<PermissionOptionViewModel>(), static (_, _) => { });
                cardRuntime.Rows.Add(followCard);
            });
            await Task.Delay(900);
            var followAfter = await Dispatcher.UIThread.InvokeAsync(() => (
                Offset: _scroll.Offset.Y, Extent: _scroll.Extent.Height, Mode: ModeOf(),
                Max: Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height)));
            report.AppendLine($"card.follow offset={followBefore.Offset:0}→{followAfter.Offset:0} " +
                              $"extent={followBefore.Extent:0}→{followAfter.Extent:0} " +
                              $"mode={followBefore.Mode}→{followAfter.Mode} " +
                              $"atEnd={Math.Abs(followAfter.Offset - followAfter.Max) < 1}");
            await Dispatcher.UIThread.InvokeAsync(() => cardRuntime.Rows.Remove(followCard!));
            await SettleAsync();
            // 未读在贴底时清零，后续截图不额外出现回到底部浮标。
            await ScrollToBottomAsync();
        }

        // 4) 焦点 A/B：同一行摆在视口底边上，先开 BringIntoViewOnFocusChange 复现点击跳，再关掉复验。
        var focusTarget = await FindFoldableAsync(fromBottom: true);
        if (focusTarget is null || !await RealizeRowAsync(focusTarget, fromBottom: true))
        {
            report.AppendLine("focus.straddle=<no-foldable-row-in-view>");
            return;
        }
        var straddle = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (PresenterTop(focusTarget) is not { } top || _scroll is null) return (double?)null;
            var desired = _scroll.Viewport.Height - 10;
            var max = Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height);
            return Math.Clamp(_scroll.Offset.Y + top - desired, 0, max);
        });
        if (straddle is { } y)
        {
            await ScrollToAsync(y);
            await BlurTranscriptAsync();
            report.AppendLine(await FocusHeaderMeasuredAsync("focus.straddle.on", focusTarget, true));
            await ScrollToAsync(y);
            await BlurTranscriptAsync();
            report.AppendLine(await FocusHeaderMeasuredAsync("focus.straddle.off", focusTarget, false));
            report.AppendLine(await ClickHeaderMeasuredAsync("focus.straddle.click", focusTarget));
            // 完整指针链（按下 → 捕获 → 松手 → Click）：补上 ClickEvent 直抛漏掉的路径。
            await ScrollToAsync(y);
            report.AppendLine(await ClickHeaderMeasuredAsync("focus.straddle.pointer", focusTarget, pointer: true));
        }

        // 顶部可达性：长会话停在底部后真实上滚，视口必须停住、连续上滚必须能到顶。
        report.AppendLine(await MeasureScrollUpPersistAsync());

        await ScrollToAsync(0);
    }

    /// <summary>顶层行当前折叠态：各类行的状态属性不同，探针统一投影成三态。</summary>
    private static FoldMode FoldOf(TranscriptRow row) => row switch
    {
        ThoughtRow thought => thought.FoldMode,
        ToolRow tool => tool.FoldMode,
        ToolBatchRow batch => batch.IsOpen ? FoldMode.Expanded : FoldMode.Collapsed,
        TruncationRow truncation => truncation.IsOpen ? FoldMode.Expanded : FoldMode.Collapsed,
        _ => FoldMode.Collapsed,
    };

    private string ModeOf() => TranscriptAutoScroll.Of(_scroll)?.State.ToString() ?? "<none>";

    /// <summary>当前视口最上面的顶层行（类型 + Seq），用于翻页前后对比阅读位置。</summary>
    private string TopVisibleRowText()
    {
        var row = VisibleTopLevelRows(1).Select(x => x.Row).FirstOrDefault();
        return row is null ? "<none>" : $"{row.GetType().Name}#{row.Seq}";
    }

    /// <summary>当前视口最下面的顶层行：列表短于视口时顶行会随底部夹取变化，尾行才是阅读位置。</summary>
    private string BottomVisibleRowText()
    {
        var rows = VisibleTopLevelRows(int.MaxValue);
        return rows.Count == 0 ? "<none>" : $"{rows[^1].Row.GetType().Name}#{rows[^1].Row.Seq}";
    }

    /// <summary>把焦点移出会话流，保证下一次 Focus 真的触发 GotFocus。</summary>
    private async Task BlurTranscriptAsync()
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
            this.FindControl<TextBox>("ComposerInput")?.Focus());
        await Task.Delay(60);
    }

    /// <summary>一次折叠点击引发的 DisplayRows 增删量：局部重整的目标是只动受影响的 run。</summary>
    private async Task<string> MeasureNormalizeChurnAsync(TranscriptRow row)
    {
        if (_vm is null) return "anchor.normalize.churn <no-vm>";
        // 流式追加会在选目标与点击之间把行挪走：点击前重新确认目标仍在窗口内。
        row = await Dispatcher.UIThread.InvokeAsync(() =>
            _vm.DisplayRows.Contains(row)
                ? row
                : _vm.DisplayRows.FirstOrDefault(r => r is ToolRow t && t.IsFoldable &&
                      ToolBatchRow.IsRunMember(t) && t.FoldMode == FoldMode.Collapsed) ?? row);
        var inDisplay = await Dispatcher.UIThread.InvokeAsync(() => _vm.DisplayRows.Contains(row));
        var events = 0;
        var added = 0;
        var removed = 0;
        var reset = 0;
        void Handler(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            events++;
            added += e.NewItems?.Count ?? 0;
            removed += e.OldItems?.Count ?? 0;
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset) reset++;
        }
        var groupsBefore = await Dispatcher.UIThread.InvokeAsync(() =>
            _vm.DisplayRows.OfType<TruncationRow>().ToList());
        _vm.DisplayRows.CollectionChanged += Handler;
        var clicked = await ClickAnyHeaderAsync(row);
        var extents = await SampleExtentsAsync(900, 30);
        _vm.DisplayRows.CollectionChanged -= Handler;
        var groupsAfter = await Dispatcher.UIThread.InvokeAsync(() =>
            _vm.DisplayRows.OfType<TruncationRow>().ToList());
        var kept = groupsBefore.Count(g => groupsAfter.Any(a => ReferenceEquals(a, g)));
        var affected = groupsBefore.FirstOrDefault(g => g.Items.Contains(row));
        var unrelated = groupsBefore.Where(g => !ReferenceEquals(g, affected)).ToList();
        var unrelatedKept = unrelated.Count(g => groupsAfter.Any(a => ReferenceEquals(a, g)));
        var index = await Dispatcher.UIThread.InvokeAsync(() => _vm.DisplayRows.IndexOf(row));
        return $"anchor.normalize.churn click={clicked} target={row.GetType().Name}@{index} inDisplay={inDisplay} " +
               $"events={events} added={added} removed={removed} " +
               $"reset={reset} rows={_vm.DisplayRows.Count} groups={groupsBefore.Count}/{kept}/{groupsAfter.Count} " +
               $"unrelated={unrelated.Count}/{unrelatedKept} affected={affected is not null} " +
               $"dirty={_vm.LastTruncationDirty.Lo}..{_vm.LastTruncationDirty.Hi} " +
               $"span={_vm.LastTruncationSpan.Lo}..{_vm.LastTruncationSpan.Hi} " +
               $"extentSeq={FormatSequence(extents)}";
    }

    /// <summary>折叠点击后按拍采样 extent：局部重整不该看到整窗拆建造成的台阶。</summary>
    private async Task<List<double>> SampleExtentsAsync(int durationMs, int stepMs)
    {
        var values = new List<double>();
        for (var elapsed = 0; elapsed < durationMs; elapsed += stepMs)
        {
            await Task.Delay(stepMs);
            values.Add(await Dispatcher.UIThread.InvokeAsync(() => _scroll?.Extent.Height ?? -1));
        }
        return values;
    }

    /// <summary>逐拍序列压掉连续重复值："51844x3,52010x30"。</summary>
    private static string FormatSequence(IEnumerable<double> values)
    {
        var parts = new List<string>();
        double? last = null;
        var count = 0;
        foreach (var value in values)
        {
            var current = Math.Round(value);
            if (last is { } previous && Math.Abs(previous - current) < 0.5)
            {
                count++;
                continue;
            }
            if (last is not null) parts.Add(count == 1 ? $"{last:0}" : $"{last:0}x{count}");
            last = current;
            count = 1;
        }
        if (last is not null) parts.Add(count == 1 ? $"{last:0}" : $"{last:0}x{count}");
        return string.Join(",", parts);
    }

    /// <summary>先实现候选行再选目标：虚拟化面板只实例化视口内的行。</summary>
    private async Task<TranscriptRow?> FindFoldableAsync(bool fromBottom)
    {
        if (_vm is null) return null;
        var visible = await Dispatcher.UIThread.InvokeAsync(() =>
            VisibleTopLevelRows(40).Select(x => x.Row).Where(IsFoldableRow).ToList());
        if (visible.Count > 0) return fromBottom ? visible[^1] : visible[0];

        var candidates = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var rows = _vm.DisplayRows.Where(IsFoldableRow).ToList();
            if (rows.Count == 0) return new List<TranscriptRow>();
            if (fromBottom) return rows.Skip(Math.Max(0, rows.Count - 6)).Reverse().ToList();
            var offset = _scroll?.Offset.Y ?? 0;
            var extent = Math.Max(1, _scroll?.Extent.Height ?? 1);
            var center = (int)Math.Round(Math.Clamp(offset / extent, 0, 1) * (rows.Count - 1));
            return rows.Select((row, index) => (row, index))
                       .OrderBy(x => Math.Abs(x.index - center))
                       .Take(6)
                       .Select(x => x.row)
                       .ToList();
        });
        foreach (var candidate in candidates)
        {
            if (!await RealizeRowAsync(candidate, fromBottom)) continue;
            if (!fromBottom) await CenterRowAsync(candidate);
            if (await RowOnScreenAsync(candidate)) return candidate;
        }
        return null;
    }

    /// <summary>只选顶层工具行（churn 口径要求一次工具行折叠点击）。</summary>
    private async Task<ToolRow?> FindFoldableToolAsync(bool fromBottom)
    {
        if (_vm is null) return null;
        var candidates = await Dispatcher.UIThread.InvokeAsync(() =>
            (fromBottom
                ? _vm.DisplayRows.OfType<ToolRow>().Reverse()
                : _vm.DisplayRows.OfType<ToolRow>())
            .Where(t => t.IsFoldable)
            .Take(6)
            .ToList());
        foreach (var tool in candidates)
        {
            if (!await RealizeRowAsync(tool, fromBottom)) continue;
            await CenterRowAsync(tool);
            if (await RowOnScreenAsync(tool)) return tool;
        }
        return null;
    }


    /// <summary>顶层工具行且仍是收起态的 run 成员：点击会改变所在截断 run 的成员数。</summary>
    private async Task<ToolRow?> FindMemberToolAsync(bool fromBottom)
    {
        if (_vm is null) return null;
        var tool = await Dispatcher.UIThread.InvokeAsync(() =>
            (fromBottom
                ? _vm.DisplayRows.OfType<ToolRow>().Reverse()
                : _vm.DisplayRows.OfType<ToolRow>())
            .FirstOrDefault(t => t.IsFoldable && ToolBatchRow.IsRunMember(t) &&
                                 t.FoldMode == FoldMode.Collapsed));
        if (tool is null || !await RealizeRowAsync(tool, fromBottom)) return null;
        await CenterRowAsync(tool);
        return await RowOnScreenAsync(tool) ? tool : null;
    }

    private static bool IsFoldableRow(TranscriptRow row) => row switch
    {
        ToolBatchRow batch => batch.Items.Count > 0,
        ToolRow tool => tool.IsFoldable,
        ThoughtRow => true,
        TruncationRow => true,
        _ => false,
    };

    /// <summary>展开一条 3195 px 工具行再点表头收起：见证行顶边必须留在原位，记录三段偏移。</summary>
    private async Task<string> MeasureTallCollapseAsync()
    {
        if (_vm?.ActiveSessionRuntime is not { } runtime || _scroll is null || TranscriptList is null)
            return "anchor.collapse.tall <no-host>";
        var fillers = new List<TranscriptRow>();
        var tall = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var row = new ToolRow("probe_anchor_tall", "run_terminal_command", "execute", "Run: anchor tall");
            var body = string.Join("\n",
                Enumerable.Range(0, 60).Select(i => $"line-{i:000} " + new string('x', 48)));
            var section = new ToolSection("输出", "output", body);
            row.Sections.Add(section);
            row.OutputSection = section;
            row.SetFullOutput(body);
            row.SetFoldMode(FoldMode.Expanded);
            runtime.Rows.Add(row);
            // 行下方留出滚程：否则收起后 extent 低于当前偏移，偏移被夹到底，
            // 见证行必然位移，测不出锚定本身是否生效。
            for (var i = 0; i < 6; i++)
            {
                var filler = new AssistantRow("锚定见证填充 " + i + "：" + new string('y', 180));
                fillers.Add(filler);
                runtime.Rows.Add(filler);
            }
            return row;
        });
        await Task.Delay(400);
        var realized = false;
        var height = -1.0;
        // 表头与高度在同一拍读并就地摆位：高于视口的行在两次 Dispatcher 调用之间会被回收。
        var placed = false;
        for (var attempt = 0; attempt < 6 && (!placed || height <= 0); attempt++)
        {
            if (height <= 0) realized = await RealizeRowAsync(tall, fromBottom: true) || realized;
            var state = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (TranscriptList is null || _scroll is null) return (Header: false, Height: -1.0, Placed: false);
                var presenter = TranscriptList.GetVisualDescendants().OfType<TranscriptRowHost>()
                    .FirstOrDefault(p => ReferenceEquals(p.DataContext, tall));
                var header = FindHeaderButton(tall) is not null;
                if (presenter is null || presenter.Bounds.Height <= 0) return (Header: header, Height: -1.0, Placed: false);
                var vp = _scroll.Viewport.Height;
                var top = presenter.TranslatePoint(default, _scroll)?.Y ?? double.NaN;
                if (!double.IsNaN(top) && top >= 0 && top <= vp * 0.5)
                    return (Header: header, Height: presenter.Bounds.Height, Placed: true);
                if (!double.IsNaN(top))
                {
                    var max = Math.Max(0, _scroll.Extent.Height - vp);
                    _scroll.Offset = new Vector(_scroll.Offset.X,
                        Math.Clamp(_scroll.Offset.Y + top - vp * 0.35, 0, max));
                }
                return (Header: header, Height: presenter.Bounds.Height, Placed: false);
            });
            if (state.Header) realized = true;
            if (state.Height > 0) height = state.Height;
            placed = state.Placed;
            if (!placed) await Task.Delay(200);
        }        var presenters = await Dispatcher.UIThread.InvokeAsync(() =>
            TranscriptList!.GetVisualDescendants().OfType<TranscriptRowHost>()
                .Count(p => ReferenceEquals(p.DataContext, tall)));
        if (!realized || height <= 0)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                runtime.Rows.Remove(tall);
                foreach (var filler in fillers) runtime.Rows.Remove(filler);
            });
            await SettleAsync();
            return $"anchor.collapse.tall realized={realized} rowHeight={height:0} presenters={presenters}";
        }

        var witness = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var list = _vm.DisplayRows;
            var index = list.IndexOf(tall);
            // 优先断行见证：动词 run 成员可能在收起后并组，容器被回收。
            for (var pass = 0; pass < 2; pass++)
            {
                for (var i = index - 1; i >= 0; i--)
                {
                    var row = list[i];
                    if (pass == 0 && row is ToolRow member && ToolBatchRow.IsRunMember(member)) continue;
                    if (FindRowPresenter(row) is not { } presenter || !presenter.IsEffectivelyVisible) continue;
                    var top = presenter.TranslatePoint(default, _scroll);
                    if (top is null || top.Value.Y >= _scroll.Viewport.Height ||
                        top.Value.Y + presenter.Bounds.Height <= 0) continue;
                    return row;
                }
            }
            return null;
        });
        if (witness is null)
        {
            await ScrollToAsync(Math.Max(0, _scroll.Offset.Y - _scroll.Viewport.Height * 0.25));
            await Task.Delay(180);
            witness = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var list = _vm.DisplayRows;
                var index = list.IndexOf(tall);
                for (var i = index - 1; i >= 0; i--)
                {
                    var row = list[i];
                    if (FindRowPresenter(row) is not { } presenter || !presenter.IsEffectivelyVisible) continue;
                    var top = presenter.TranslatePoint(default, _scroll);
                    if (top is null || top.Value.Y >= _scroll.Viewport.Height ||
                        top.Value.Y + presenter.Bounds.Height <= 0) continue;
                    return row;
                }
                return null;
            });
        }
        var pre = await Dispatcher.UIThread.InvokeAsync(() => (
            Offset: _scroll.Offset.Y,
            Extent: _scroll.Extent.Height,
            Fold: tall.FoldMode,
            Foldable: tall.IsFoldable,
            Sections: tall.Sections.Count,
            HasSections: tall.HasSections,
            InDisplay: _vm.DisplayRows.Contains(tall),
            Index: _vm.DisplayRows.IndexOf(tall),
            WitnessTop: witness is null ? (double?)null : PresenterTop(witness)));
        // 直接走 ClickEvent（生产处理器 OnFoldHeaderClick）；指针链只用于判定按钮是否可达。
        var clicked = await ClickHeaderAsync(tall);
        var foldAfter = await Dispatcher.UIThread.InvokeAsync(() => tall.FoldMode);
        var samples = new List<(double Offset, double Extent, double? WitnessTop)>();
        for (var i = 0; i < 30; i++)
        {
            await Task.Delay(30);
            samples.Add(await Dispatcher.UIThread.InvokeAsync(() => (
                Offset: _scroll.Offset.Y,
                Extent: _scroll.Extent.Height,
                WitnessTop: witness is null ? (double?)null : PresenterTop(witness))));
        }
        var after = samples[^1];
        // 瞬时夹取值：点击后前 10 拍里 extent 变化最大的那一拍。
        var transient = samples.Take(10).OrderByDescending(x => Math.Abs(x.Extent - pre.Extent)).First();
        // 容器可能被虚拟化面板回收：取最后一次读到的见证行顶边。
        var seen = samples.Count(x => x.WitnessTop is not null);
        var witnessDelta = pre.WitnessTop is { } before && seen > 0
            ? samples.Last(x => x.WitnessTop is not null).WitnessTop - before
            : double.NaN;
        await Dispatcher.UIThread.InvokeAsync(EndTranscriptAnchor);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            runtime.Rows.Remove(tall);
            foreach (var filler in fillers) runtime.Rows.Remove(filler);
        });
        await SettleAsync();
        return $"anchor.collapse.tall rowHeight={height:0} click={clicked} fold={pre.Fold}→{foldAfter} " +
               $"foldable={pre.Foldable} sections={pre.Sections} hasSections={pre.HasSections} " +
               $"inDisplay={pre.InDisplay} idx={pre.Index} witness={witness?.GetType().Name ?? "null"} " +
               $"witnessΔ={witnessDelta:0.0} witnessSeen={seen}/30 " +
               $"offsetPre={pre.Offset:0} offsetTransient={transient.Offset:0} offsetFinal={after.Offset:0} " +
               $"settled={Math.Abs(after.Offset - transient.Offset) > 1} " +
               $"extent={pre.Extent:0}→{transient.Extent:0}→{after.Extent:0} " +
               $"sample0={samples[0].Offset:0}/{samples[0].Extent:0}";
    }

    /// <summary>点击任意可折叠表头：有按钮走完整指针链，截断组等无按钮行走窗口的 Click 入口。</summary>
    private async Task<bool> ClickAnyHeaderAsync(TranscriptRow row)
    {
        var button = FindHeaderButton(row);
        if (button is not null) return await ClickHeaderPointerAsync(row);
        return await Dispatcher.UIThread.InvokeAsync(() =>
        {
            ToggleRowFold(row);
            return true;
        });
    }

    /// <summary>
    /// 点击折叠后 120ms 内滚轮：锚点定时器此时正在写偏移，滚轮必须结束它。
    /// 判定：滚轮后偏移继续沿滚动方向变化，且锚点在滚轮后不再活着。
    /// </summary>
    private async Task<string> ClickThenWheelAsync(string stage, TranscriptRow row)
    {
        var scroll = _scroll;
        if (scroll is null) return $"{stage} <no-host>";
        var anchors = new List<TranscriptRow>();
        var before = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var list = new List<TranscriptRow> { row };
            foreach (var (candidate, _, _) in VisibleTopLevelRows(6))
                if (!list.Any(a => ReferenceEquals(a, candidate))) list.Add(candidate);
            anchors.AddRange(list);
            return (
                Offset: scroll.Offset.Y,
                Tops: anchors.Select(r => PresenterTop(r)).ToArray(),
                Mode: ModeOf(), Anchor: _anchorActive);
        });
        var clicked = await ClickAnyHeaderAsync(row);
        await Task.Delay(120);
        var during = await Dispatcher.UIThread.InvokeAsync(() => (
            Offset: scroll.Offset.Y, Anchor: _anchorActive));
        await WheelAsync(+1, 3);
        // 逐拍采样见证集合：被点行可能在上滚 150 px 后被虚拟化回收，换在场最久的行量几何。
        var tops = new List<double?>[anchors.Count];
        for (var i = 0; i < anchors.Count; i++) tops[i] = new List<double?>();
        double settledOffset = during.Offset;
        for (var tick = 0; tick < 30; tick++)
        {
            await Task.Delay(30);
            var sample = await Dispatcher.UIThread.InvokeAsync(() => (
                Offset: scroll.Offset.Y, Tops: anchors.Select(r => PresenterTop(r)).ToArray()));
            settledOffset = sample.Offset;
            for (var i = 0; i < anchors.Count; i++) tops[i].Add(sample.Tops[i]);
        }
        var pick = -1;
        var bestSeen = 0;
        for (var i = 0; i < anchors.Count; i++)
        {
            if (before.Tops[i] is null) continue;
            var seen = tops[i].Count(t => t is not null);
            if (seen > bestSeen) { bestSeen = seen; pick = i; }
        }
        var anchorTop = pick >= 0 ? before.Tops[pick] : null;
        var lastTop = pick >= 0 ? tops[pick].LastOrDefault(t => t is not null) : null;
        var topDelta = anchorTop is { } bt && lastTop is { } at ? at - bt : double.NaN;
        var after = await Dispatcher.UIThread.InvokeAsync(() => (
            Offset: scroll.Offset.Y, Mode: ModeOf(), Anchor: _anchorActive));
        var wheelMoved = during.Offset - after.Offset;
        var refRow = pick >= 0 ? anchors[pick] : row;
        var refText = ReferenceEquals(refRow, row) ? "" : $" ref={refRow.GetType().Name}";
        return $"{stage} click={clicked}{refText} anchorDuring={during.Anchor} anchorAfter={after.Anchor} " +
               $"offset={before.Offset:0}→{during.Offset:0}→{after.Offset:0} " +
               $"wheelMoved={wheelMoved:0} witnessSeen={bestSeen}/30 rowTopΔ={topDelta:0.0} " +
               $"expectedΔ={wheelMoved:0.0} mode={before.Mode}→{after.Mode}";
    }

    /// <summary>
    /// 点击折叠后立刻用真实纵向滚动条 Thumb 拖动：锚点必须结束，拖动写入的偏移不得被锚点写回。
    /// 拖动命中 <c>PART_VerticalScrollBar</c> 的 Thumb，不走直接写 Offset 的旁路。
    /// </summary>
    private async Task<string> ClickThenDragAsync(string stage, TranscriptRow row)
    {
        var scroll = _scroll;
        if (scroll is null || TranscriptList is null) return $"{stage} <no-host>";
        var before = await Dispatcher.UIThread.InvokeAsync(() => (
            Offset: scroll.Offset.Y, Mode: ModeOf(), Anchor: _anchorActive));
        var clicked = await ClickAnyHeaderAsync(row);
        await Task.Delay(120);
        var anchorDuring = await Dispatcher.UIThread.InvokeAsync(() => _anchorActive);
        var drag = await DragThumbAsync(600);
        var after = await Dispatcher.UIThread.InvokeAsync(() => (
            Offset: scroll.Offset.Y, Mode: ModeOf(), Anchor: _anchorActive));
        // 松手后再等一拍：锚点若还活着，会把拖动写入的落点写回去。
        await Task.Delay(400);
        var settled = await Dispatcher.UIThread.InvokeAsync(() => scroll.Offset.Y);
        var kept = Math.Abs(settled - drag.End) < 1;
        return $"{stage} click={clicked} dragOk={drag.Ok} anchorDuring={anchorDuring} " +
               $"anchorAfterDrag={after.Anchor} offset={before.Offset:0}→{drag.Start:0}→{drag.End:0}→{settled:0} " +
               $"kept={kept} mode={before.Mode}→{after.Mode} drag=\"{drag.Diag}\"";
    }

    /// <summary>
    /// 真实纵向 ScrollBar 的 Thumb 拖动：命中 ScrollViewer 自己模板里的 <c>PART_VerticalScrollBar</c>
    ///（不是行内嵌套 ScrollViewer 的滚动条），位移经 Track → ScrollBar.Value → Offset 的生产链路换算。
    /// <paramref name="contentPixels"/> 是期望带动的内容像素；按滚动条密度折成 Thumb 行程，
    /// 再逐拍采样，判据是方向单调、总位移足够、松手后不回弹。
    /// </summary>
    private async Task<(bool Ok, string Diag, double Start, double End)> DragThumbAsync(double contentPixels)
    {
        if (_scroll is null) return (false, "no-scroll", -1, -1);

        // 嵌套滚动条也有同名模板部件：bar 与 _scroll 之间若先遇到别的 ScrollViewer 就不是宿主自己的。
        bool OwnedByHost(Visual visual)
        {
            foreach (var ancestor in visual.GetVisualAncestors())
            {
                if (ReferenceEquals(ancestor, _scroll)) return true;
                if (ancestor is ScrollViewer) return false;
            }
            return false;
        }

        var picked = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var bar = _scroll.GetVisualDescendants().OfType<ScrollBar>()
                .FirstOrDefault(b => b.Orientation == Orientation.Vertical &&
                                     b.Name == "PART_VerticalScrollBar" && OwnedByHost(b));
            if (bar is null) return (Bar: (ScrollBar?)null, AutoHide: true);
            var wasAutoHide = bar.AllowAutoHide;
            bar.AllowAutoHide = false;
            bar.ApplyTemplate();
            return (Bar: bar, AutoHide: wasAutoHide);
        });
        if (picked.Bar is null) return (false, "no-bar", -1, -1);
        var barRef = picked.Bar;
        // 退出自动隐藏会切换成展开态模板：等一拍再取 Track/Thumb。
        await Task.Delay(80);
        var setup = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            barRef.UpdateLayout();
            var track = barRef.GetVisualDescendants().OfType<Track>().FirstOrDefault();
            var thumb = track?.Thumb ?? barRef.GetVisualDescendants().OfType<Thumb>().FirstOrDefault();
            if (thumb is null)
                return (Thumb: (Thumb?)null, Point: default(Point), Travel: 0.0, Density: 0.0,
                    Reason: $"no-thumb track={(track is null ? "null" : "ok")}");
            var origin = thumb.TranslatePoint(default, this);
            if (origin is null)
                return (Thumb: thumb, Point: default(Point), Travel: 0.0, Density: 0.0, Reason: "no-origin");
            var span = Math.Max(1, (track?.Bounds.Height ?? barRef.Bounds.Height) - thumb.Bounds.Height);
            var range = Math.Max(0, barRef.Maximum - barRef.Minimum);
            var density = range / span;                      // 每个 Thumb 像素对应的偏移像素
            // 至少 8 px 指针行程，行为层的拖动意图阈值是 4 px。
            var travel = Math.Clamp(contentPixels / Math.Max(0.01, density), 8, 160);
            var point = new Point(origin.Value.X + Math.Max(2, thumb.Bounds.Width / 2),
                origin.Value.Y + Math.Max(2, thumb.Bounds.Height / 2));
            return (Thumb: thumb, Point: point, Travel: travel, Density: density,
                Reason: $"bar={barRef.Name ?? "-"} barMax={barRef.Maximum:0} range={range:0} " +
                        $"thumbH={thumb.Bounds.Height:0} density={density:0.0} travel={travel:0.0}");
        });
        if (setup.Thumb is null)
        {
            await Dispatcher.UIThread.InvokeAsync(() => barRef.AllowAutoHide = picked.AutoHide);
            return (false, setup.Reason, -1, -1);
        }

        var thumbRef = setup.Thumb;
        var travelPx = setup.Travel;
        var start = await Dispatcher.UIThread.InvokeAsync(() => _scroll.Offset.Y);
        var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, isPrimary: true);
        var ts = (ulong)Environment.TickCount64;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            thumbRef.RaiseEvent(new PointerPressedEventArgs(thumbRef, pointer, this, setup.Point, ts,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                KeyModifiers.None));
        });

        const int steps = 8;
        var ramp = new List<double> { start };
        for (var i = 1; i <= steps; i++)
        {
            var at = new Point(setup.Point.X, setup.Point.Y - travelPx * i / steps);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                thumbRef.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, thumbRef, pointer, this, at,
                    ts + (ulong)i,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other),
                    KeyModifiers.None));
            });
            await Task.Delay(30);
            ramp.Add(await Dispatcher.UIThread.InvokeAsync(() => _scroll.Offset.Y));
        }

        var end = ramp[^1];
        var via = "pointer";
        if (Math.Abs(start - end) < 1)
        {
            // 合成 Pointer 的捕获 / 坐标换算在部分控件状态下不生效；退回 Thumb 自身的
            // DragDelta 路由，仍走 Track → ScrollBar.Value → ScrollViewer.Offset 生产链路。
            via = "dragdelta";
            await Dispatcher.UIThread.InvokeAsync(() =>
                thumbRef.RaiseEvent(new VectorEventArgs { RoutedEvent = Thumb.DragStartedEvent, Vector = default }));
            ramp.Clear();
            ramp.Add(start);
            for (var i = 1; i <= steps; i++)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                    thumbRef.RaiseEvent(new VectorEventArgs
                    {
                        RoutedEvent = Thumb.DragDeltaEvent,
                        Vector = new Vector(0, -travelPx / steps),
                    }));
                await Task.Delay(30);
                ramp.Add(await Dispatcher.UIThread.InvokeAsync(() => _scroll.Offset.Y));
            }
            end = ramp[^1];
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            thumbRef.RaiseEvent(new PointerReleasedEventArgs(thumbRef, pointer, this,
                new Point(setup.Point.X, setup.Point.Y - travelPx), ts + 100,
                new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
                KeyModifiers.None, MouseButton.Left));
            if (via == "dragdelta")
                thumbRef.RaiseEvent(new VectorEventArgs { RoutedEvent = Thumb.DragCompletedEvent, Vector = default });
        });
        var afterRelease = new List<double>();
        for (var tick = 0; tick < 10; tick++)
        {
            await Task.Delay(30);
            afterRelease.Add(await Dispatcher.UIThread.InvokeAsync(() => _scroll.Offset.Y));
        }
        await Dispatcher.UIThread.InvokeAsync(() => barRef.AllowAutoHide = picked.AutoHide);

        var moved = start - end;     // 向上拖：偏移减小
        var monotonic = true;
        for (var i = 0; i < ramp.Count - 1; i++)
            if (ramp[i + 1] > ramp[i] + 0.5) monotonic = false;
        var rebound = afterRelease.DefaultIfEmpty(end).Max() - end;
        var settled = Math.Abs(afterRelease[^1] - end);
        var diag = $"want={contentPixels:0} via={via} moved={moved:0} monotonic={monotonic} " +
                   $"rebound={rebound:0.0} settled={settled:0.0} " +
                   $"ramp=[{string.Join(",", ramp.Select(v => v.ToString("0")))}] " +
                   $"after=[{string.Join(",", afterRelease.Select(v => v.ToString("0")))}] {setup.Reason}";
        return (moved >= 100 && monotonic && rebound < 1 && settled < 1, diag, start, end);
    }

    private async Task<string> MeasureThumbDragAsync()
    {
        if (_scroll is null) return "anchor.thumb.drag <no-host>";
        // 起点留出上滚行程；请求带动 800 px 内容，按滚动条密度折成 Thumb 行程。
        // 前序整体折叠改变行高模型后，等待中的锚定补偿会把刚写入的偏移按内容坐标重新映射，
        // 落点可能被挪到 0；按当拍可达上限重新落点，读回不足 800 px 就重试。
        (double Offset, string Mode) pre = default;
        var tries = 0;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var max = await Dispatcher.UIThread.InvokeAsync(() =>
                Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height));
            await ScrollToAsync(Math.Min(1900, max));
            await SettleAsync();
            pre = await Dispatcher.UIThread.InvokeAsync(() => (Offset: _scroll.Offset.Y, Mode: ModeOf()));
            tries = attempt + 1;
            if (pre.Offset >= 800) break;
        }
        var drag = await DragThumbAsync(800);
        var post = await Dispatcher.UIThread.InvokeAsync(() => (Offset: _scroll.Offset.Y, Mode: ModeOf()));
        return $"anchor.thumb.drag ok={drag.Ok} {drag.Diag} " +
               $"offset={pre.Offset:0}→{drag.End:0}→{post.Offset:0} tries={tries} mode={pre.Mode}→{post.Mode}";
    }

    /// <summary>
    /// 首屏 Hydrating 保护窗内的用户输入：滚轮 / Thumb 拖动必须先结束保护窗，
    /// 随后的流式通知不得再执行 JumpToEnd。两种输入各测一次。
    /// </summary>
    private async Task<string> MeasureHydratingInputAsync(bool wheel)
    {
        var stage = wheel ? "anchor.hydrating.wheel" : "anchor.hydrating.drag";
        if (_scroll is null || _vm?.ActiveSessionRuntime is not { } runtime)
            return $"{stage} <no-host>";
        await ScrollToBottomAsync();
        var start = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            TranscriptAutoScroll.Of(_scroll)?.Hydrate();
            return (Offset: _scroll.Offset.Y, Mode: ModeOf());
        });
        await Task.Delay(60);
        var entered = await Dispatcher.UIThread.InvokeAsync(() => (Offset: _scroll.Offset.Y, Mode: ModeOf()));

        double moved;
        string dragText = "";
        if (wheel)
        {
            await WheelAsync(+1, 3);
            // 分格滚轮插值约 120 ms 收尾：等它落定后再量「输入后位置」，
            // 否则把插值尾帧记成「流式追加导致的跳动」。
            await Task.Delay(200);
            var afterWheel = await Dispatcher.UIThread.InvokeAsync(() => _scroll.Offset.Y);
            moved = entered.Offset - afterWheel;
        }
        else
        {
            var drag = await DragThumbAsync(300);
            moved = drag.Start - drag.End;
            dragText = $" dragOk={drag.Ok} {drag.Diag}";
        }

        var afterInput = await Dispatcher.UIThread.InvokeAsync(() => (Offset: _scroll.Offset.Y, Mode: ModeOf()));
        TranscriptRow? appended = null;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            appended = new AssistantRow("首屏保护窗内的流式追加：" + new string('z', 200));
            runtime.Rows.Add(appended);
            TranscriptAutoScroll.NotifyStreaming(_scroll);
            TranscriptAutoScroll.NotifyNewTail(_scroll);
        });
        await Task.Delay(700);
        var afterStream = await Dispatcher.UIThread.InvokeAsync(() =>
            (Offset: _scroll.Offset.Y, Mode: ModeOf(), AtBottom: _vm.AtBottom));
        var jump = afterStream.Offset - afterInput.Offset;
        if (appended is not null)
            await Dispatcher.UIThread.InvokeAsync(() => runtime.Rows.Remove(appended));
        await Dispatcher.UIThread.InvokeAsync(() => TranscriptAutoScroll.Follow(_scroll, immediate: true));
        var ok = Math.Abs(jump) < 2 && afterStream.Mode == "Browsing" && moved > 50;
        return $"{stage} start={start.Offset:0}/{start.Mode} entered={entered.Mode} moved={moved:0} " +
               $"afterInput={afterInput.Offset:0}/{afterInput.Mode} " +
               $"afterStream={afterStream.Offset:0}/{afterStream.Mode} atBottom={afterStream.AtBottom} " +
               $"jump={jump:0.0} ok={ok}{dragText}";
    }

    /// <summary>
    /// 未实现行的 ScrollIntoView：目标要被测量阶段接纳并真正进入视口，
    /// 延后的回收不得留下未索引的子元素（面板快照里的 pending 必须归零）。
    /// </summary>
    private async Task<string> MeasureScrollIntoViewAsync()
    {
        if (_scroll is null || TranscriptList is null || _vm is null)
            return "scrollIntoView.open <no-host>";
        await ScrollToBottomAsync();
        var target = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            foreach (var row in _vm.DisplayRows)
            {
                if (row is not ToolRow and not ToolBatchRow and not ThoughtRow and not TruncationRow) continue;
                if (FindRowPresenter(row) is null) return row;
            }
            return (TranscriptRow?)null;
        });
        if (target is null) return "scrollIntoView.open <no-unrealized-row>";

        var before = await Dispatcher.UIThread.InvokeAsync(() =>
            (Realized: FindRowPresenter(target) is not null, Panel: PanelSnapshot()));
        await Dispatcher.UIThread.InvokeAsync(() => TranscriptList.ScrollIntoView(target));
        var realized = false;
        for (var step = 0; step < 20; step++)
        {
            await Task.Delay(80);
            realized = await Dispatcher.UIThread.InvokeAsync(() => FindRowPresenter(target) is not null);
            if (realized) break;
        }
        var onScreen = await RowOnScreenAsync(target);
        await Task.Delay(400);
        var after = await Dispatcher.UIThread.InvokeAsync(() => (
            Realized: FindRowPresenter(target) is not null,
            Pending: TranscriptList.GetVisualDescendants().OfType<TranscriptVirtualizingPanel>()
                .FirstOrDefault()?.HasPendingScrollTarget ?? false,
            Panel: PanelSnapshot()));
        var ok = realized && onScreen && after.Realized && !after.Pending;
        return $"scrollIntoView.open beforeRealized={before.Realized} realized={realized} " +
               $"onScreen={onScreen} afterRealized={after.Realized} pending={after.Pending} ok={ok} " +
               $"panel={before.Panel}→{after.Panel}";
    }

    private string PanelSnapshot()
    {
        var panel = TranscriptList?.GetVisualDescendants().OfType<TranscriptVirtualizingPanel>().FirstOrDefault();
        return panel is null ? "<no-panel>" :
            $"children={panel.Children.Count} realized={panel.GetRealizedElements().Count} " +
            $"pending={panel.HasPendingScrollTarget} {panel.DescribeLayoutSnapshot()}";
    }

    /// <summary>
    /// 会话流 / worker 流 / 轨迹列表各自的实际 ItemsPanel 类型：三处都必须命中逐行高度缓存面板，
    /// 不再回落到按已实现行均值外推的系统 <see cref="VirtualizingStackPanel"/>。
    /// </summary>
    private async Task<string> DescribeTranscriptPanelsAsync()
    {
        return await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var parts = new List<string>();
            foreach (var list in this.GetVisualDescendants().OfType<ItemsControl>())
            {
                if (list.ItemsSource is not { } source) continue;
                var itemType = source.GetType().IsGenericType
                    ? source.GetType().GetGenericArguments()[0].Name
                    : source.GetType().Name;
                if (itemType is not ("TranscriptRow" or "TrajectoryRow")) continue;
                var count = source is System.Collections.ICollection collection ? collection.Count : -1;
                var presenter = list.GetVisualDescendants().OfType<ItemsPresenter>().FirstOrDefault();
                var panel = presenter?.GetVisualDescendants().OfType<Panel>()
                    .FirstOrDefault(p => p is TranscriptVirtualizingPanel or VirtualizingStackPanel);
                var scroll = list.GetVisualAncestors().OfType<ScrollViewer>().FirstOrDefault();
                parts.Add($"{scroll?.Name ?? "-"}/{itemType}/items={count}/panel={panel?.GetType().Name ?? "<none>"}");
            }
            return "panels " + (parts.Count == 0 ? "<none>" : string.Join(" ", parts.Distinct()));
        });
    }

    /// <summary>
    /// 顶部可达性（用户反馈：长会话里往上翻会被自动滚回底部，始终到不了上面）。
    /// mock 回合只有 40 余行、最长也就两三屏，够不到「停在底部向上翻」的条件，这里先补一段
    /// 远长于一屏的会话，再用真实滚轮（<see cref="WheelAsync"/>）上滚：
    /// <list type="number">
    /// <item>上滚后 1.2 s 内偏移不得回增（±2 px），三态必须是 Browsing；</item>
    /// <item>浏览态期间到达新行（模拟 agent 继续写）不得把视口拽到底部；</item>
    /// <item>连续上滚必须到 Offset.Y=0，并在顶部保持 1 s。</item>
    /// </list>
    /// </summary>
    private async Task<string> MeasureScrollUpPersistAsync()
    {
        if (_scroll is null || _vm?.ActiveSessionRuntime is not { } runtime)
            return "scroll.up.persist <no-host>";

        // 长会话样本：头部一批「估值远低于真实高度」的正文行。
        // 面板对未实现行按 EstimatedChars 折算高度（60 字符/行 × 20 px，上限 4000 px）
        // 并拿这个模型摆已实现行；真实 Markdown 的多段落行可以是几万像素。
        // 停在底部向上滚，每实现一条这样的行，视口上方的模型就长高一截：偏移不变而内容整体下移，
        // 读者看到的就是「往上翻又被滚下来」。真实会话里这类工具输出行实measured 到过 437,956 px。
        var planted = new List<TranscriptRow>();
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            for (var i = 0; i < 40; i++)
            {
                var text = string.Join("\n\n",
                    Enumerable.Range(0, 120).Select(k => $"探针长行 {i:00} 第 {k:000} 段"));
                var row = new AssistantRow(text);
                runtime.Rows.Insert(0, row);
                planted.Add(row);
            }

            // 底部再放一条已测量过的高工具行，保证起始位置确实在「长会话的底部」。
            var body = string.Join("\n", Enumerable.Range(0, 300).Select(k => $"底部工具行 输出第 {k:000} 行"));
            var tall = new ToolRow("probe_scrollup_tall", "run_terminal_command", "execute", "Run: probe scrollup tall");
            var section = new ToolSection("输出", "output", body);
            tall.Sections.Add(section);
            tall.OutputSection = section;
            tall.SetFullOutput(body);
            tall.SetFoldMode(FoldMode.Expanded);
            runtime.Rows.Add(tall);
            planted.Add(tall);
        });
        await Task.Delay(1500);
        await ScrollToBottomAsync();
        var extentStart = await Dispatcher.UIThread.InvokeAsync(() => _scroll.Extent.Height);

        var events = new List<string>();
        void Record(object? _, ScrollChangedEventArgs e) =>
            events.Add($"d={e.OffsetDelta.Y:0}/{e.ExtentDelta.Y:0}@off={_scroll!.Offset.Y:0}" +
                       (TranscriptAutoScroll.Of(_scroll!)?.State == TranscriptAutoScroll.Mode.Browsing ? "B" : "F"));
        _scroll.ScrollChanged += Record;

        // 见证行：视口最上面的两条顶层行。上滚后它们的屏幕位置只能上移；
        // 若在一次布局里整体下移，就是「被滚下来」的直接读数（与偏移是否回增无关）。
        var witnessRows = await Dispatcher.UIThread.InvokeAsync(() =>
            VisibleTopLevelRows(3).Select(x => x.Row).ToList());
        var preTops = await Dispatcher.UIThread.InvokeAsync(() =>
            witnessRows.Select(r => PresenterTop(r)).ToList());
        var panelStart = await TranscriptPanelSnapshotAsync();
        var start = await Dispatcher.UIThread.InvokeAsync(() => (
            Offset: _scroll.Offset.Y, Max: _scroll.Extent.Height, Mode: ModeOf(),
            Top: preTops.Count == 0 ? null : preTops[0]));
        events.Clear();

        // 1) 底部上滚 3 格（真实 PointerWheelChanged），随后 1.2 s 采样。
        await WheelAsync(+1, 3);
        await Task.Delay(160);
        var up = await Dispatcher.UIThread.InvokeAsync(() => (
            Offset: _scroll.Offset.Y, Mode: ModeOf(),
            Tops: witnessRows.Select(r => PresenterTop(r)).ToList()));
        var panelUp = await TranscriptPanelSnapshotAsync();
        var samples = new List<(double Offset, string Mode, double? Top, double? Top2, double Extent)>();
        for (var i = 0; i < 30; i++)
        {
            samples.Add(await Dispatcher.UIThread.InvokeAsync(() => (
                _scroll.Offset.Y, ModeOf(),
                witnessRows.Count == 0 ? null : PresenterTop(witnessRows[0]),
                witnessRows.Count < 2 ? null : PresenterTop(witnessRows[1]),
                _scroll.Extent.Height)));
            await Task.Delay(40);
        }
        var persisted = samples.All(s => s.Offset - up.Offset <= 2);
        var maxOffset = samples.Count == 0 ? up.Offset : samples.Max(s => s.Offset);
        var browsing = samples.All(s => s.Mode == "Browsing");

        // 内容位移：preTop 是滚轮之前见证行的位置，postTop 是滚完停下后的位置。
        // 上滚 150 px 内容应当整体下移 150 px（滚轮本身的效果）；多出来的部分就是被布局拽走的。
        // 空闲 1.2 s 内见证行继续下移同样算回滚（估值换实测的那次布局可能在滚轮之后才落）。
        var preTop = start.Top;
        var postTop = up.Tops.Count == 0 ? null : up.Tops[0];
        var scrolled = start.Offset - up.Offset;
        var jumpDown = preTop is { } bt && postTop is { } at ? at - bt : double.NaN;
        var idleTop = samples.Where(s => s.Top is not null).Select(s => s.Top!.Value).DefaultIfEmpty(double.NaN).Max();
        var idleDrift = postTop is { } p && !double.IsNaN(idleTop) ? idleTop - p : double.NaN;
        var witnessOk = !double.IsNaN(jumpDown) && jumpDown <= scrolled + 4
                        && !double.IsNaN(idleDrift) && idleDrift <= 4;
        var witnessLine =
            $"scroll.up.witness mode={start.Mode}→{up.Mode} offset={start.Offset:0}→{up.Offset:0} " +
            $"scrolled={scrolled:0} top={preTop:0.#}→{postTop:0.#} jumpDown={jumpDown:0.0} " +
            $"idleDrift={idleDrift:0.0} ok={witnessOk} before=[{panelStart}] after=[{panelUp}]";

        var persistOk = persisted && browsing && up.Offset < start.Offset - 20;
        var persistLine =
            $"scroll.up.persist mode={start.Mode}→{up.Mode} offset={start.Offset:0}→{up.Offset:0} " +
            $"samplesMax={maxOffset:0} increase={maxOffset - up.Offset:0.0} " +
            $"extent={extentStart:0}→{(samples.Count == 0 ? extentStart : samples[^1].Extent):0} " +
            $"extentSeq={FormatSequence(samples.Select(s => s.Extent))} " +
            $"browsing={browsing} ok={persistOk} events=[{string.Join(",", events.Take(14))}]";
        events.Clear();

        // 2) 浏览态期间继续到达新行 / 流式分片：视口必须留在用户滚到的位置。
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            for (var i = 0; i < 12; i++)
            {
                var row = new AssistantRow($"浏览态到达的新行 {i:00}：" + new string('新', 40));
                runtime.Rows.Add(row);
                planted.Add(row);
            }
            TranscriptAutoScroll.NotifyStreaming(_scroll);
            TranscriptAutoScroll.NotifyNewTail(_scroll);
        });
        var appendSamples = new List<double>();
        for (var i = 0; i < 25; i++)
        {
            appendSamples.Add(await Dispatcher.UIThread.InvokeAsync(() => _scroll.Offset.Y));
            await Task.Delay(40);
        }
        var afterAppend = await Dispatcher.UIThread.InvokeAsync(() => (Offset: _scroll.Offset.Y, Mode: ModeOf()));
        var appendIncrease = (appendSamples.Count == 0 ? afterAppend.Offset : appendSamples.Max()) - up.Offset;
        var appendOk = appendIncrease <= 2 && afterAppend.Mode == "Browsing";
        var appendLine = $"scroll.up.append mode={afterAppend.Mode} offset={up.Offset:0}→{afterAppend.Offset:0} " +
                          $"increase={appendIncrease:0.0} ok={appendOk} events=[{string.Join(",", events.Take(12))}]";
        events.Clear();

        // 3) 连续上滚到顶：每拍 12 格，到 0 后再采样 1 s 不得被拽回。
        // 未实现行按 720 px 估值、实测 3860 px：上滚途中每实现一行，锚定补偿要把偏移按差额
        // 往下挪（视口内容不动），因此到顶所需的格数由真实内容长度决定，估值给不出上界。
        // 40 条合成长行的真实高度合计约 154k px，加上起始偏移与沿途修正，留 420 拍上限。
        var bursts = 0;
        for (; bursts < 420; bursts++)
        {
            await WheelBurstAsync(+1, 12, 15);
            if (await Dispatcher.UIThread.InvokeAsync(() => _scroll.Offset.Y) <= 0.5) break;
        }
        var topSamples = new List<double>();
        for (var i = 0; i < 30; i++)
        {
            topSamples.Add(await Dispatcher.UIThread.InvokeAsync(() => _scroll.Offset.Y));
            await Task.Delay(40);
        }
        var top = await Dispatcher.UIThread.InvokeAsync(() => (
            Offset: _scroll.Offset.Y, Mode: ModeOf(), Max: Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height)));
        var topHeld = topSamples.All(s => s <= 0.5) && top.Offset <= 0.5;
        var topMode = ModeOf();
        var topOk = topHeld && topMode == "Browsing";
        var topMaxSample = topSamples.Count == 0 ? top.Offset : topSamples.Max();
        var topLine = $"scroll.up.top offset={top.Offset:0} bursts={bursts} samplesMax={topMaxSample:0.0} " +
                      $"mode={topMode} max={top.Max:0} held={topHeld} " +
                      $"events=[{string.Join(",", events.Take(12))}] ok={topOk}";

        _scroll.ScrollChanged -= Record;
        foreach (var row in planted)
            await Dispatcher.UIThread.InvokeAsync(() => runtime.Rows.Remove(row));
        await Task.Delay(400);
        await ScrollToBottomAsync();

        return persistLine + Environment.NewLine + witnessLine + Environment.NewLine +
               appendLine + Environment.NewLine + topLine;
    }

    /// <summary>
    /// 真实会话回放后的上滚可达性：<c>--load-session</c> 载入 Grok 档案，回放结束停在底部后
    /// 用真实滚轮上滚。走的是用户视频里同一条数据路径（真实长会话，含工具 / 思考 / 正文行），
    /// 用来核对「往上翻被自动滚下来」不是合成样本的产物。
    /// 断言：上滚后 1.2 s 偏移不回增且三态 Browsing；连续上滚每一拍偏移不自行回增。
    /// </summary>
    private async Task<string> MeasureReplayScrollUpAsync()
    {
        // 探针在窗口完全建好前就会进到这里：等 TranscriptScroll 与首个运行时落地。
        for (var i = 0; i < 300 && _scroll is null; i++) await Task.Delay(100);
        if (_scroll is null) return "scroll.up.replay <no-host>";
        var loaded = false;
        var rows = 0;
        for (var i = 0; i < 1200; i++)
        {
            (loaded, rows) = await Dispatcher.UIThread.InvokeAsync(() => (
                _vm is { } vm && !vm.IsReplaying && vm.DisplayRows.Count > 20,
                _vm?.DisplayRows.Count ?? 0));
            if (loaded) break;
            await Task.Delay(100);
        }
        await Task.Delay(1000);
        if (!loaded)
            return $"scroll.up.replay session={Program.LoadSessionId} <not-loaded> rows={rows}";

        var events = new List<string>();
        long lastWheel = Environment.TickCount64;
        // 浏览态中出现「偏移增大」的滚动写入：上滚只会让偏移减小，正向增量必然是自动写入。
        // 但夹回后会有一笔等量还原（AbsorbShrink → TryRestoreOffset）把视口放回原位，
        // 那不是「被拽下来」，按 TranscriptAutoScroll.RestoreAppliedPx 扣掉后再判。
        var pullbacks = 0;
        var positivePx = 0.0;
        double restoreStart = 0;
        void Record(object? _, ScrollChangedEventArgs e)
        {
            if (Math.Abs(e.OffsetDelta.Y) < 0.5 && Math.Abs(e.ExtentDelta.Y) < 0.5) return;
            var isBrowsing = TranscriptAutoScroll.Of(_scroll!)?.State == TranscriptAutoScroll.Mode.Browsing;
            if (e.OffsetDelta.Y > 0.5 && isBrowsing)
            {
                pullbacks++;
                positivePx += e.OffsetDelta.Y;
            }
            events.Add($"d={e.OffsetDelta.Y:0}/{e.ExtentDelta.Y:0}@off={_scroll!.Offset.Y:0}" +
                       (isBrowsing ? "B" : "F") + $"t={Environment.TickCount64 - lastWheel}");
        }
        _scroll.ScrollChanged += Record;
        double RestoreApplied() => TranscriptAutoScroll.Of(_scroll)?.RestoreAppliedPx ?? 0;
        // 还原量减去夹回还原后仍为正的像素，才是自动把读者往下拽的量。
        double PullbackPx(double restoreSince) => Math.Max(0, positivePx - (RestoreApplied() - restoreSince));


        var start = await Dispatcher.UIThread.InvokeAsync(() => (
            Offset: _scroll.Offset.Y, Extent: _scroll.Extent.Height, Mode: ModeOf(), Rows: rows));
        var panelStart = await TranscriptPanelSnapshotAsync();
        var witness = await Dispatcher.UIThread.InvokeAsync(() =>
            VisibleTopLevelRows(2).Select(x => x.Row).ToList());
        var preTop = await Dispatcher.UIThread.InvokeAsync(() =>
            witness.Count == 0 ? null : PresenterTop(witness[0]));
        events.Clear();
        restoreStart = RestoreApplied();
        positivePx = 0;

        // 1) 上滚 3 格，随后 1.2 s 采样：偏移不得回增，三态必须 Browsing。
        lastWheel = Environment.TickCount64;
        await WheelAsync(+1, 3);
        await Task.Delay(160);
        var up = await Dispatcher.UIThread.InvokeAsync(() => (Offset: _scroll.Offset.Y, Mode: ModeOf()));
        var samples = new List<(double Offset, string Mode, double? Top, double Extent)>();
        for (var i = 0; i < 30; i++)
        {
            samples.Add(await Dispatcher.UIThread.InvokeAsync(() => (
                _scroll.Offset.Y, ModeOf(),
                witness.Count == 0 ? null : PresenterTop(witness[0]),
                _scroll.Extent.Height)));
            await Task.Delay(40);
        }
        var maxSample = samples.Count == 0 ? up.Offset : samples.Max(s => s.Offset);
        var browsing = samples.All(s => s.Mode == "Browsing");
        var postTop = await Dispatcher.UIThread.InvokeAsync(() =>
            witness.Count == 0 ? null : PresenterTop(witness[0]));
        var scrolled = start.Offset - up.Offset;
        var jumpDown = preTop is { } bt && postTop is { } at ? at - bt : double.NaN;
        var persistPullbackPx = PullbackPx(restoreStart);
        var persistOk = samples.All(s => s.Offset - up.Offset <= 2) && browsing && persistPullbackPx <= 2 &&
                        up.Offset < start.Offset - 20;
        var persistLine =
            $"scroll.up.replay.persist session={Program.LoadSessionId} rows={start.Rows} " +
            $"mode={start.Mode}→{up.Mode} offset={start.Offset:0}→{up.Offset:0} scrolled={scrolled:0} " +
            $"increase={maxSample - up.Offset:0.0} browsing={browsing} pullbacks={pullbacks} " +
            $"pullbackPx={persistPullbackPx:0} restore={RestoreApplied() - restoreStart:0} " +
            $"top={preTop:0.#}→{postTop:0.#} jumpDown={jumpDown:0.0} ok={persistOk} " +
            $"extent={start.Extent:0}→{(samples.Count == 0 ? start.Extent : samples[^1].Extent):0} " +
            $"before=[{panelStart}] events=[{string.Join(",", events.Take(14))}]";
        events.Clear();
        pullbacks = 0;
        positivePx = 0;
        restoreStart = RestoreApplied();


        // 2) 连续上滚：每一拍偏移只能减少，不得自行回增；记录每拍进度。
        var previous = up.Offset;
        var increases = 0;
        var bursts = 0;
        var reachedTop = false;
        var progression = new List<double> { previous };
        for (; bursts < 200; bursts++)
        {
            lastWheel = Environment.TickCount64;
            await WheelBurstAsync(+1, 12, 30);
            await Task.Delay(120);
            var now = await Dispatcher.UIThread.InvokeAsync(() => _scroll.Offset.Y);
            if (now > previous + 2) increases++;
            previous = now;
            progression.Add(now);
            if (now <= 0.5) { reachedTop = true; break; }
        }
        var climbPullbackPx = PullbackPx(restoreStart);
        var climbOk = increases == 0 && climbPullbackPx <= 2;
        var climbLine =
            $"scroll.up.replay.climb session={Program.LoadSessionId} bursts={bursts} reachedTop={reachedTop} " +
            $"increases={increases} pullbacks={pullbacks} pullbackPx={climbPullbackPx:0} " +
            $"restore={RestoreApplied() - restoreStart:0} from={up.Offset:0} to={previous:0} ok={climbOk} " +
            $"progression=[{string.Join(",", progression.Take(24).Select(v => $"{v:0}"))}] " +
            $"events=[{string.Join(",", events.Take(12))}]";
        events.Clear();

        // 3) 到达顶部后保持 1 s 不被拽回。
        string topLine;
        if (reachedTop)
        {
            var held = new List<double>();
            for (var i = 0; i < 30; i++)
            {
                held.Add(await Dispatcher.UIThread.InvokeAsync(() => _scroll.Offset.Y));
                await Task.Delay(40);
            }
            var topMode = await Dispatcher.UIThread.InvokeAsync(ModeOf);
            var heldOk = held.All(v => v <= 0.5) && topMode == "Browsing";
            topLine = $"scroll.up.replay.top offset={held.DefaultIfEmpty(0).Max():0.0} mode={topMode} " +
                      $"held={held.All(v => v <= 0.5)} ok={heldOk}";
        }
        else
        {
            topLine = "scroll.up.replay.top skipped=<not-reached>";
        }

        _scroll.ScrollChanged -= Record;
        return persistLine + Environment.NewLine + climbLine + Environment.NewLine + topLine;
    }

    /// <summary>
    /// 慢速上滚诊断：单格滚轮间隔 90 ms，让每一格的布局跑完（视频里的真实节奏）。
    /// 快速 12 格连发会把「估值换实测」的中间布局全部跳过，复现不出用户看到的那次大位移。
    /// 判据：相邻两拍取共同可见的顶层行，逐行扣除滚轮本身造成的位移（offset 差），
    /// 余量为负即内容相对视口向上跳（逆向位移）；没有共同行的一拍记为覆盖缺口，不作通过。
    /// 不跟踪单一起始见证行：它滚出视口后后续拍就失去覆盖，起始行丢失也不再验证。
    /// </summary>
    private async Task<string> MeasureReplaySlowScrollUpAsync()
    {
        for (var i = 0; i < 300 && _scroll is null; i++) await Task.Delay(100);
        if (_scroll is null) return "scroll.up.slow <no-host>";
        var loaded = false;
        var rows = 0;
        for (var i = 0; i < 1200; i++)
        {
            (loaded, rows) = await Dispatcher.UIThread.InvokeAsync(() => (
                _vm is { } vm && !vm.IsReplaying && vm.DisplayRows.Count > 20,
                _vm?.DisplayRows.Count ?? 0));
            if (loaded) break;
            await Task.Delay(100);
        }
        if (!loaded) return $"scroll.up.slow session={Program.LoadSessionId} <not-loaded> rows={rows}";
        await Task.Delay(1000);

        var events = new List<string>();
        void Record(object? _, ScrollChangedEventArgs e)
        {
            if (Math.Abs(e.OffsetDelta.Y) < 0.5 && Math.Abs(e.ExtentDelta.Y) < 0.5) return;
            var mode = TranscriptAutoScroll.Of(_scroll!)?.State;
            events.Add($"d={e.OffsetDelta.Y:0}/ext={e.ExtentDelta.Y:0}@off={_scroll!.Offset.Y:0}" +
                       (mode == TranscriptAutoScroll.Mode.Browsing ? "B" : "F"));
        }
        _scroll.ScrollChanged += Record;

        var step = new List<string>();
        var gaps = new List<int>();
        // 同一行可能命中多个 ContentPresenter（模板内的嵌套 presenter / 待回收容器）：
        // 每行只取树序第一条，与 PresenterTop 的口径一致，避免把嵌套 presenter 的旧位置当位移。
        List<(TranscriptRow Row, double Top)> SampleRows()
        {
            var unique = new List<(TranscriptRow Row, double Top)>();
            foreach (var (row, top, _) in VisibleTopLevelRows(32))
            {
                if (unique.Any(x => ReferenceEquals(x.Row, row))) continue;
                unique.Add((row, top));
            }
            return unique;
        }
        var previous = await Dispatcher.UIThread.InvokeAsync(() => (
            Offset: _scroll.Offset.Y,
            Extent: _scroll.Extent.Height,
            Max: Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height),
            Mode: ModeOf(),
            Visible: SampleRows()));

        var worstReverse = 0.0;
        var worstStep = -1;
        var reverseSteps = 0;
        var matchedTotal = 0;
        var jumpAt = -1;
        var jumpDelta = 0.0;
        var notches = 0;
        var worstPairs = "<none>";
        var details = new List<string>();
        var notable = new List<string>();
        for (; notches < 240; notches++)
        {
            // 滚轮自身的位移在事件返回时就已确定；之后布局可能为了保持阅读位置再改偏移，
            // 那是应用行为，不能算进「滚轮让行下移」的期望值，否则补偿会被误判成逆向位移。
            var eventMark = events.Count;
            var wheel = await WheelOnceAsync(+1);
            var now = await Dispatcher.UIThread.InvokeAsync(() => (
                Offset: _scroll.Offset.Y,
                Extent: _scroll.Extent.Height,
                Max: Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height),
                Mode: ModeOf(),
                Visible: SampleRows()));

            // 上滚 d 像素时行顶边应下移同量；余量是布局抖动，负值就是内容被向上拽走。
            var matched = 0;
            var reverse = 0.0;
            var expected = wheel.Before - wheel.Applied;
            var pairs = new List<string>();
            var detail = new List<string>();
            foreach (var (row, top) in previous.Visible)
            {
                var index = now.Visible.FindIndex(x => ReferenceEquals(x.Row, row));
                if (index < 0) continue;
                matched++;
                var residual = (now.Visible[index].Top - top) - expected;
                if (-residual > reverse)
                {
                    reverse = -residual;
                    pairs.Add($"{row.GetType().Name}#{row.Seq}:{top:0}->{now.Visible[index].Top:0}Δ{-residual:0}");
                }
                if (notches < 4 || (notches >= 21 && notches <= 25) || (notches >= 36 && notches <= 41) ||
                    reverse > 2)
                    detail.Add($"{row.GetType().Name}#{row.Seq}({_vm?.DisplayRows.IndexOf(row) ?? -1})" +
                               $":{top:0}->{now.Visible[index].Top:0}r{residual:0}");
            }
            matchedTotal += matched;
            if (matched == 0) gaps.Add(notches);
            if (reverse > 2) reverseSteps++;
            if (reverse > worstReverse)
            {
                worstReverse = reverse;
                worstStep = notches;
                worstPairs = string.Join(",", pairs);
            }

            var head = now.Visible.Count == 0
                ? "<none>"
                : $"{now.Visible[0].Row.GetType().Name}#{now.Visible[0].Row.Seq}@{now.Visible[0].Top:0}";
            if (notches < 60 || jumpAt >= 0)
                step.Add($"{notches}:off={now.Offset:0} ext={now.Extent:0} max={now.Max:0} " +
                         $"{now.Mode[..1]} n={matched} rev={reverse:0} head={head}" +
                         (notches >= 36 && notches <= 41 ? $" panel={await TranscriptPanelSnapshotAsync()}" : ""));
            if (reverse > 2 || matched == 0 || (jumpAt >= 0 && notches <= jumpAt + 2))
                notable.Add($"{notches}:off={now.Offset:0} ext={now.Extent:0} max={now.Max:0} " +
                            $"{now.Mode[..1]} n={matched} rev={reverse:0} wheel={wheel.Applied - wheel.Before:0} " +
                            $"head={head} evs=[{string.Join(";", events.Skip(eventMark))}] " +
                            $"panel={await TranscriptPanelSnapshotAsync()}");
            if (detail.Count > 0)
                details.Add($"{notches}:[{string.Join(";", detail.Take(32))}]");
            if (jumpAt < 0 && now.Offset - previous.Offset > 50)
            {
                jumpAt = notches;
                jumpDelta = now.Offset - previous.Offset;
                events.Clear();
            }
            previous = now;
            if (now.Offset <= 0.5) break;
        }
        _scroll.ScrollChanged -= Record;

        var mode = await Dispatcher.UIThread.InvokeAsync(ModeOf);
        var finalOffset = await Dispatcher.UIThread.InvokeAsync(() => _scroll.Offset.Y);
        var shortfall = TranscriptAutoScroll.Of(_scroll)?.RestoreShortfallPx ?? -1;
        // 每格都没有逆向位移、没有覆盖缺口、没有自动回增。
        // 4 px 是布局取整的量化误差（一行滚轮 50 px 的 8%）：行内容在采样窗口内重测一次带来的
        // 亚像素差，下一拍会被补偿回 0；旧产物里 553 px 级的真实回跳会远超这个阈值。
        var ok = jumpAt < 0 && worstReverse <= 4 && gaps.Count == 0 && shortfall <= 2;
        return $"scroll.up.slow session={Program.LoadSessionId} rows={rows} notches={notches} " +
               $"jumpAt={jumpAt} jumpDelta={jumpDelta:0} reverseWorst={worstReverse:0.0} reverseAt={worstStep} " +
               $"reverseSteps={reverseSteps} gaps={gaps.Count} matched={matchedTotal} " +
               $"shortfall={shortfall:0.0} final={finalOffset:0} mode={mode} ok={ok}\n" +
               $"worstPairs=[{worstPairs}]\n" +
               $"details=[{string.Join("|", details)}]\n" +
               $"notable=[{string.Join("|", notable)}]\n" +
               $"steps=[{string.Join(",", step.Take(60))}]\n" +
               $"events=[{string.Join(",", events.Take(16))}]";
    }

    /// <summary>会话流虚拟化面板的只读布局快照（items / 实现区间 / 视口上方行高之和 / 模型总高）。</summary>
    private async Task<string> TranscriptPanelSnapshotAsync() => await Dispatcher.UIThread.InvokeAsync(() =>
    {
        if (TranscriptList is null) return "panel <none>";
        var presenter = TranscriptList.GetVisualDescendants().OfType<ItemsPresenter>().FirstOrDefault();
        var panel = presenter?.GetVisualDescendants().OfType<Control>()
            .FirstOrDefault(p => p is TranscriptVirtualizingPanel or VirtualizingStackPanel);
        return panel is TranscriptVirtualizingPanel transcript ? transcript.DescribeLayoutSnapshot()
            : $"panel {panel?.GetType().Name ?? "<none>"}";
    });

    /// <summary>不带采样等待的连续滚轮（长距离上翻用）。</summary>
    private async Task WheelBurstAsync(int direction, int notches, int delayMs)
    {
        for (var i = 0; i < notches; i++)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_scroll is null || TranscriptList is null) return;
                var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, isPrimary: true);
                var args = new PointerWheelEventArgs(
                    TranscriptList, pointer, this, new Point(120, 220), (ulong)Environment.TickCount64,
                    default(PointerPointProperties), KeyModifiers.None, new Vector(0, direction));
                TranscriptList.RaiseEvent(args);
            });
            await Task.Delay(delayMs);
        }
    }

    /// <summary>真实滚轮：从列表元素起抛 PointerWheelChanged，隧道到 ScrollViewer 的行为、冒泡到 ScrollContentPresenter。
    private async Task WheelAsync(int direction, int notches)
    {
        for (var i = 0; i < notches; i++)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_scroll is null || TranscriptList is null) return;
                var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, isPrimary: true);
                var args = new PointerWheelEventArgs(
                    TranscriptList, pointer, this, new Point(120, 220), (ulong)Environment.TickCount64,
                    default(PointerPointProperties), KeyModifiers.None, new Vector(0, direction));
                TranscriptList.RaiseEvent(args);
            });
            await Task.Delay(110);
        }
    }

    /// <summary>
    /// 单格真实滚轮，返回事件处理前后的偏移；随后等 90 ms 让布局与补偿跑完。
    /// 「事件处理前→事件处理后」的差值就是滚轮意图，与之后的自动补偿分开记账。
    /// </summary>
    private async Task<(double Before, double Applied)> WheelOnceAsync(int direction)
    {
        var result = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_scroll is null || TranscriptList is null) return (0.0, 0.0);
            var before = _scroll.Offset.Y;
            var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, isPrimary: true);
            var args = new PointerWheelEventArgs(
                TranscriptList, pointer, this, new Point(120, 220), (ulong)Environment.TickCount64,
                default(PointerPointProperties), KeyModifiers.None, new Vector(0, direction));
            TranscriptList.RaiseEvent(args);
            return (before, _scroll.Offset.Y);
        });
        await Task.Delay(90);
        return result;
    }

    /// <summary>焦点落在表头按钮上时，ScrollViewer 是否把整段内容 BringIntoView（点击跳的直接来源）。</summary>
    private async Task<string> FocusHeaderMeasuredAsync(string stage, TranscriptRow row, bool bringIntoView)
    {
        var before = await Dispatcher.UIThread.InvokeAsync(() => (
            Offset: _scroll?.Offset.Y ?? -1, Top: PresenterTop(row), Mode: ModeOf()));
        var focused = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_scroll is null) return false;
            ScrollViewer.SetBringIntoViewOnFocusChange(_scroll, bringIntoView);
            var button = FindHeaderButton(row);
            return button?.Focus(NavigationMethod.Pointer) == true;
        });
        await Task.Delay(320);
        var after = await Dispatcher.UIThread.InvokeAsync(() => (
            Offset: _scroll?.Offset.Y ?? -1, Top: PresenterTop(row), Mode: ModeOf()));
        // 生产态保持关闭：下一步的 Click 量测也在关闭态下进行。
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_scroll is not null) ScrollViewer.SetBringIntoViewOnFocusChange(_scroll, false);
        });
        var delta = before.Top is { } bt && after.Top is { } at ? at - bt : double.NaN;
        return $"{stage} focused={focused} offset={before.Offset:0}→{after.Offset:0} " +
               $"rowTopΔ={delta:0.0} mode={before.Mode}→{after.Mode}";
    }

    /// <summary>
    /// 会话内容列居中：宽栏 + 右栏关闭时，会话流 / 粘性提示 / 变更条与输入卡落在同一条列上，
    /// 列中线与中栏中线重合，右侧浮动件贴列右缘。
    /// 右栏打开时中栏 ≤ 909，这一列等价于铺满，所以必须在右栏关闭的宽栏状态下量。
    /// </summary>
    private async Task RunChatColumnProbeAsync(string dir)
    {
        var report = new StringBuilder();
        report.AppendLine("# 会话内容列居中（右栏关闭 / 1440 窗宽）");

        var wasOpen = _vm?.DetailsOpen ?? false;
        var wasWidth = Bounds.Width;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_vm is { DetailsOpen: true }) _vm.ToggleDetailsCommand.Execute(null);
            Width = Math.Max(wasWidth, 1440);
        });
        await Task.Delay(700);

        // 造一条足够长的用户消息：气泡只有内容超长时才会取到上限（短消息按内容收缩）。
        await Dispatcher.UIThread.InvokeAsync(() => _vm?.Rows.Add(new UserRow(
            "COAX 气泡宽度探针：这条消息用来测量用户气泡上限与「窄列铺满」行为，正文长度足以触发换行。" +
            " bubble width probe: this text is long enough to exceed every candidate cap, so the bubble " +
            "reports its maximum width instead of shrinking to the text. " +
            string.Concat(Enumerable.Repeat("填充填充 ", 10)))));
        await Task.Delay(500);

        report.AppendLine(await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var header = this.FindControl<Border>("ChatHeader");
            var column = FindNamed<DockPanel>("TranscriptColumn");
            var composer = this.FindControl<Border>("ComposerShell");
            var sticky = FindNamed<Border>("StickyPrompt");
            var changes = FindNamed<Border>("ChangesBar");
            var jump = FindNamed<Border>("ChatJumpWrap");
            var plan = FindNamed<Border>("ChatPlanPill");
            var headerAt = header?.TranslatePoint(new Point(0, 0), this);
            var columnAt = column?.TranslatePoint(new Point(0, 0), this);
            var composerAt = composer?.TranslatePoint(new Point(0, 0), this);
            var jumpAt = jump?.TranslatePoint(new Point(0, 0), this);
            var planAt = plan?.TranslatePoint(new Point(0, 0), this);
            var paneMid = header is null || headerAt is null ? -1 : headerAt.Value.X + header.Bounds.Width / 2;
            var columnMid = column is null || columnAt is null ? -1 : columnAt.Value.X + column.Bounds.Width / 2;
            // 用户气泡（规则：min(列宽, max(618, 0.75 × 列宽))）：回读实际 Border 宽度与绑定值。
            var bubble = this.GetVisualDescendants().OfType<Border>()
                .LastOrDefault(b => b.Classes.Contains("bubble") && b.Classes.Contains("user"));
            var userText = (bubble?.DataContext as UserRow)?.Text.Length ?? -1;
            return $"window={Bounds.Width:0.#} pane={(header?.Bounds.Width ?? -1):0.#} " +
                   $"column={(column?.Bounds.Width ?? -1):0.#} columnMid={columnMid:0.#} paneMid={paneMid:0.#} " +
                   $"composer={(composer?.Bounds.Width ?? -1):0.#} composerLeft={(composerAt?.X ?? -1):0.#} " +
                   $"columnLeft={(columnAt?.X ?? -1):0.#} stickyW={(sticky?.Width ?? -1):0.#} " +
                   $"changes={(changes?.Bounds.Width ?? -1):0.#} changesVisible={changes?.IsEffectivelyVisible} " +
                   $"jumpRight={(jump is null || jumpAt is null ? -1 : jumpAt.Value.X + jump.Bounds.Width):0.#} " +
                   $"planRight={(plan is null || planAt is null ? -1 : planAt.Value.X + plan.Bounds.Width):0.#} " +
                   $"planVisible={plan?.IsEffectivelyVisible} " +
                   $"bubble={(bubble?.Bounds.Width ?? -1):0.#} bubbleMax={_vm?.UserBubbleMaxWidth ?? -1:0.#} " +
                   $"bubbleExpected={(column is null ? -1 : UserBubbleWidthFor(column.Bounds.Width)):0.#} " +
                   $"userTextLen={userText} " +
                   $"expectedRightEdge={(paneMid < 0 || header is null ? -1 : paneMid + ChatColumnWidthFor(header.Bounds.Width) / 2 - 14):0.#}";
        }));

        await CaptureAsync("00s-chat-column-wide", report);

        // 窄窗：列宽 ≤ 618 时气泡应铺满整列（同一段用户消息，验证规则第二段）。
        await Dispatcher.UIThread.InvokeAsync(() => Width = 900);
        await Task.Delay(700);
        report.AppendLine(await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var header = this.FindControl<Border>("ChatHeader");
            var column = FindNamed<DockPanel>("TranscriptColumn");
            var bubble = this.GetVisualDescendants().OfType<Border>()
                .LastOrDefault(b => b.Classes.Contains("bubble") && b.Classes.Contains("user"));
            return $"narrow window={Bounds.Width:0.#} pane={(header?.Bounds.Width ?? -1):0.#} " +
                   $"column={(column?.Bounds.Width ?? -1):0.#} bubble={(bubble?.Bounds.Width ?? -1):0.#} " +
                   $"bubbleMax={_vm?.UserBubbleMaxWidth ?? -1:0.#} " +
                   $"bubbleExpected={(column is null ? -1 : UserBubbleWidthFor(column.Bounds.Width)):0.#}";
        }));
        await CaptureAsync("00s-chat-column-narrow", report);
        File.WriteAllText(Path.Combine(dir, "00s-chat-column.probe.txt"), report.ToString());

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (wasOpen && _vm is { DetailsOpen: false }) _vm.ToggleDetailsCommand.Execute(null);
            Width = wasWidth;
        });
        await Task.Delay(400);
    }
}
#endif
