using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Coax.Acp;
using Coax.Desktop.Controls;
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

    private async Task RunFoldProbeAsync(string dir)
    {
        Directory.CreateDirectory(dir);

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
        // 之后的折叠不再受流式追加干扰。
        for (var i = 0; i < 300; i++)
        {
            var ready = await Dispatcher.UIThread.InvokeAsync(() =>
                _vm?.DisplayRows.OfType<ToolRow>().Any(t => t.Name == "probe_tail") == true);
            if (ready) break;
            await Task.Delay(200);
        }
        await Task.Delay(1200);

        var report = new StringBuilder();
        report.AppendLine("# Coax 折叠 / 选区 / 粘性提示头取证");
        report.AppendLine($"dir={dir}");

        await CaptureAsync("70-fold-start", report);
        await ReportStickyAsync("70-fold-start", report);
        await ReportLayoutAsync("70-fold-start", report);

        // 截断组要在用户提问（输入会按 ChatACP 的窗口规则重算窗口头）之前读：12 / 30 两段 run
        // 由 mock 回合的生产扫描路径生成，这里只回读组头与保留条数。
        await RunTruncationProbeAsync(report);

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
            if (await RealizeRowAsync(tool, fromBottom: true))
            {
                report.AppendLine(await ClickHeaderMeasuredAsync("tool.singleclick expand", tool));
                await SettleAsync();
                AppendTool(report, "73-tool-expanded", tool);
                await CaptureAsync("73-tool-expanded", report);

                // 展开后的行更高，虚拟化会把它推出视口：收回前重新滚到它，否则找不到已实现的表头，
                // 双击没收起（上一轮就是这样误报 collapse=False）。
                var reRealized = await RealizeRowAsync(tool, fromBottom: true);
                report.AppendLine($"tool.collapse.realized={reRealized} " +
                                  $"onScreen={await RowOnScreenAsync(tool)}");
                report.AppendLine(await ClickHeaderMeasuredAsync("tool.singleclick collapse", tool));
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
                report.AppendLine("tool=<not realized>");
            }
        }
        else
        {
            report.AppendLine("tool=<none>");
        }

        // ── 组头：单击展开批行，再点批内单行（用户点「执行 N 条命令」/ 其成员的同一路径）──
        var batch = await Dispatcher.UIThread.InvokeAsync(() =>
            _vm?.DisplayRows.OfType<ToolBatchRow>()
                .FirstOrDefault(b => b.Items.Count >= 2 && b.Items.Any(i => ToolBatchRow.IsRunMember(i))));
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
        var tall = await Dispatcher.UIThread.InvokeAsync(() =>
            _vm?.DisplayRows.OfType<ToolRow>().FirstOrDefault(t => t.Name == "write_file"));
        if (tall is null)
        {
            report.AppendLine("talltool=<none>");
        }
        else
        {
            // 先展开并滚到它：虚拟面板只对已实现的行按真实高度计 extent，远处的行仍是估算。
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (tall.FoldMode != FoldMode.Expanded) tall.SetFoldMode(FoldMode.Expanded);
            });
            await SettleAsync();
            var realized = await RealizeRowAsync(tall, fromBottom: false);
            var tallExtentBefore = await Dispatcher.UIThread.InvokeAsync(() => _scroll?.Extent.Height ?? 0);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                report.AppendLine($"talltool realized={realized} fold={tall.FoldMode} " +
                                  $"preview={tall.PreviewText.Length} hasSections={tall.HasSections}");
                tall.SetFoldMode(FoldMode.Collapsed);
                _vm!.NormalizeDisplayRuns();
            });
            await SettleAsync();
            var tallExtentAfter = await Dispatcher.UIThread.InvokeAsync(() => _scroll?.Extent.Height ?? 0);
            report.AppendLine($"talltool.extent before={tallExtentBefore:0} after={tallExtentAfter:0} " +
                              $"released={tallExtentAfter < tallExtentBefore - 1}");
        }
        await ReportLayoutAsync("76b-after-tall-collapse", report);
        await TryReleaseStaleExtentAsync(report);

        // ── 粘性提示头：上滚浏览（提示已滚出视口）应显示；回到提示本身 / 贴底时隐藏 ──
        await ScrollToAsync(420);
        await ReportStickyAsync("77-sticky-mid", report);
        await CaptureAsync("77-sticky-mid", report);

        // ── 浏览态中段：单击展开视口内的工具行，被点的行顶边必须留在原位 ──
        var midTool = await Dispatcher.UIThread.InvokeAsync(() =>
            VisibleTopLevelRows(8).Select(item => item.Row).FirstOrDefault(r => r switch
            {
                ToolBatchRow batch => !batch.IsOpen && batch.Items.Count > 0,
                ToolRow tool => tool.IsFoldable && tool.FoldMode == FoldMode.Collapsed,
                _ => false,
            }));
        if (midTool is not null)
        {
            report.AppendLine(await ClickHeaderMeasuredAsync("anchor.browse expand", midTool));
            report.AppendLine($"77b-anchor-browse state={await Dispatcher.UIThread.InvokeAsync(() =>
                midTool switch
                {
                    ToolBatchRow batch => $"batch open={batch.IsOpen} items={batch.Items.Count}",
                    ToolRow tool => $"tool {tool.Name} fold={tool.FoldMode}",
                    _ => "-",
                })}");
            await CaptureAsync("77b-anchor-browse", report);
            report.AppendLine(await ClickHeaderMeasuredAsync("anchor.browse restore", midTool));
            await SettleAsync();
        }
        else
        {
            report.AppendLine("anchor.browse=<no-foldable-row-in-view>");
        }

        await ScrollToBottomAsync();
        await ReportStickyAsync("78-sticky-bottom", report);

        // ── 追底态（Following）下单击展开：锚定必须压过自动追底，视口不得被拽到新底部 ──
        // 用户点的通常是贴近底部的最后一条工具 / 组头；mock 末尾是 probe_tail（other 动词）与
        // 「执行 N 条命令」组头，逐条走完整指针链，量被点行是否留在原位。
        var bottomTool = await Dispatcher.UIThread.InvokeAsync(() =>
            _vm?.DisplayRows.OfType<ToolRow>().LastOrDefault(t => t.FoldMode != FoldMode.Expanded));
        if (bottomTool is not null)
        {
            await ScrollToBottomAsync();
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
                UserRow u => u.IsExpanded ? "Expanded" : "Collapsed",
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
            if (_vm is null) return "subagent=<no-vm>";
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
            return $"subagent.rows count={tools.Count} " +
                   $"mixed={tools.Any(t => t.IsRunning) && tools.Any(t => t.IsCompleted)} {rows}\n" +
                   $"subagent.attempts {attempts}\n" +
                   $"subagent.retired {retired}\n" +
                   $"subagent.batch label=\"{batch?.Label ?? "<none>"}\" items={batch?.Items.Count ?? 0}";
        });
        report.AppendLine(snapshot);
    }

    /// <summary>
    /// 「查看全文」浮层与两处复制：打开真实浮层读回标题 / 正文长度 / 卡片几何，
    /// 再走 CopyToolOutput / CopyToolBatch 命令并从剪贴板读回内容。
    /// </summary>
    private async Task RunToolOutputProbeAsync(StringBuilder report)
    {
        var target = await Dispatcher.UIThread.InvokeAsync(() =>
            _vm?.DisplayRows.OfType<ToolRow>().FirstOrDefault(t => t.HasMoreOutput));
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

        // 「显示更早」：数据层到顶后从裁剪档案复活一页，再滚到新顶部确认更早的行真的可见。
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
                return scroll is null
                    ? "pageAfter scroll=<null>"
                    : $"pageAfter offset={scroll.Offset.Y:0.#} extent={scroll.Extent.Height:0.#} " +
                      $"viewport={scroll.Viewport.Height:0.#}";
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

        var timeline = new StringBuilder();
        var last = "";
        var done = Path.Combine(dir, "keys.done.txt");
        var deadline = DateTime.UtcNow.AddSeconds(120);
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
            var anchor = this.GetVisualDescendants().OfType<TextBlock>()
                .FirstOrDefault(t => t.Classes.Contains("mdH6"))
                ?? this.GetVisualDescendants().OfType<TextBlock>()
                    .FirstOrDefault(t => t.Classes.Contains("mdH4"));
            anchor?.BringIntoView();
            // BringIntoView 只保证六级标题贴住视口下沿，H6 会被最后一行挤出画面：再往下一屏 60px，
            // 让 H4–H6 三档同框。
            var scroll = this.GetVisualDescendants().OfType<ScrollViewer>()
                .FirstOrDefault(s => s.Name == "MarkdownScroll");
            if (scroll is not null)
                scroll.Offset = new Vector(scroll.Offset.X, scroll.Offset.Y + 60);
        });
        await Task.Delay(500);
        var headings = await Dispatcher.UIThread.InvokeAsync(() =>
            string.Join(" ", this.GetVisualDescendants().OfType<TextBlock>()
                .Where(t => t.Classes.Any(c => c is "mdH1" or "mdH2" or "mdH3" or "mdH4" or "mdH5" or "mdH6"))
                .Select(t => $"{t.Classes.First(c => c.StartsWith("mdH"))}={t.FontSize:0.#}px" +
                             $"@({t.Bounds.X:0},{t.Bounds.Y:0})")));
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
        var dir = Program.ShotDirectory!;
        await ShotAsync(dir, name);
        await DumpTreeAsync(dir, name);
        await DumpStylesAsync(dir, name);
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
                ToolBatchRow b => $"label=\"{b.Label}\" items={b.Items.Count} open={b.IsOpen} failed={b.IsFailed}",
                TruncationRow tr => $"label=\"{tr.Label}\" count={tr.Count} open={tr.IsOpen}",
                UserRow u => $"canFold={u.CanFold} expanded={u.IsExpanded} chars={u.Text.Length}",
                AssistantRow a => $"chars={a.Text.Length}",
                _ => "",
            };
            sb.Append($"{index:00} {row.Role,-12} {detail}\n");
            index++;
        }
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

    /// <summary>用户气泡折叠态的真实换行：CJK 按宽字符折行后是否只剩 3 个视觉行。</summary>
    private async Task ReportUserPromptAsync(string stage, UserRow user, StringBuilder report)
    {
        var line = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (TranscriptList is null) return $"{stage} prompt-geometry=<no-list>";
            var presenter = TranscriptList.GetVisualDescendants().OfType<ContentPresenter>()
                .FirstOrDefault(p => ReferenceEquals(p.DataContext, user));
            if (presenter is null) return $"{stage} prompt-geometry=<row-not-realized>";
            var text = presenter.GetVisualDescendants().OfType<TextBlock>()
                .FirstOrDefault(t => t.Classes.Contains("promptPreview"));
            var lines = text?.TextLayout?.TextLines.Count ?? -1;
            return $"{stage} canFold={user.CanFold} visible={text?.IsEffectivelyVisible} " +
                   $"layoutLines={lines} maxLines={text?.MaxLines} chars={user.Text.Length} " +
                   $"bytes={Encoding.UTF8.GetByteCount(user.Text)}";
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
        var before = await Dispatcher.UIThread.InvokeAsync(() => (
            Offset: _scroll?.Offset.Y ?? -1,
            Extent: _scroll?.Extent.Height ?? -1,
            Top: PresenterTop(topRef),
            Mode: TranscriptAutoScroll.Of(_scroll)?.State.ToString() ?? "<none>"));
        var clicked = pointer ? await ClickHeaderPointerAsync(row) : await ClickHeaderAsync(row);
        await Task.Delay(900);
        var after = await Dispatcher.UIThread.InvokeAsync(() => (
            Offset: _scroll?.Offset.Y ?? -1,
            Extent: _scroll?.Extent.Height ?? -1,
            Top: PresenterTop(topRef),
            Max: _scroll is null ? -1 : Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height),
            Mode: TranscriptAutoScroll.Of(_scroll)?.State.ToString() ?? "<none>"));
        var topDelta = before.Top is { } bt && after.Top is { } at ? at - bt : double.NaN;
        var atBottom = after.Max >= 0 && Math.Abs(after.Offset - after.Max) < 1;
        return $"{stage} {(pointer ? "pointer" : "click")}={clicked} mode={before.Mode}→{after.Mode} " +
               $"offset={before.Offset:0}→{after.Offset:0} extent={before.Extent:0}→{after.Extent:0} " +
               $"rowTopΔ={topDelta:0.0} atBottom={atBottom}";
    }

    private Button? FindHeaderButton(TranscriptRow row)
    {
        if (TranscriptList is null) return null;
        foreach (var presenter in TranscriptList.GetVisualDescendants().OfType<ContentPresenter>())
        {
            if (!ReferenceEquals(presenter.DataContext, row)) continue;
            return presenter.GetVisualDescendants().OfType<Button>().FirstOrDefault(b =>
                b.Classes.Contains("thoughtToggle") || b.Classes.Contains("toolSummary"));
        }
        return null;
    }

    /// <summary>把目标行滚进视口（虚拟化只实例化视口内的行）。从底部或顶部逐屏逼近。</summary>
    private async Task<bool> RealizeRowAsync(TranscriptRow row, bool fromBottom)
    {
        if (_scroll is null) return false;
        await ScrollToAsync(fromBottom ? double.MaxValue : 0);
        for (var step = 0; step < 40; step++)
        {
            if (await Dispatcher.UIThread.InvokeAsync(() => FindHeaderButton(row) is not null)) return true;
            var moved = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var max = Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height);
                var delta = Math.Max(120, _scroll.Viewport.Height * 0.6);
                var next = fromBottom ? Math.Max(0, _scroll.Offset.Y - delta) : Math.Min(max, _scroll.Offset.Y + delta);
                if (Math.Abs(next - _scroll.Offset.Y) < 1) return false;
                _scroll.Offset = new Vector(_scroll.Offset.X, next);
                return true;
            });
            if (!moved) return false;
            await Task.Delay(140);
        }
        return false;
    }

    /// <summary>把行交给虚拟化面板滚进视口（批内成员也能命中）。</summary>
    private async Task<bool> BringRowIntoViewAsync(TranscriptRow row)
    {
        return await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (TranscriptList is null) return false;
            var presenter = TranscriptList.GetVisualDescendants().OfType<ContentPresenter>()
                .FirstOrDefault(p => ReferenceEquals(p.DataContext, row));
            if (presenter is null) return false;
            presenter.BringIntoView();
            return true;
        });
    }

    /// <summary>目标行是否落在会话视口内（截图断言用）：presenter 与列表可见区的交集高度大于 0。</summary>
    private async Task<bool> RowOnScreenAsync(TranscriptRow row)
    {
        return await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (TranscriptList is null) return false;
            var presenter = TranscriptList.GetVisualDescendants().OfType<ContentPresenter>()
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

    /// <summary>思考尾部预览的几何：裁剪窗口、正文总高、Markdown 尾块与真实末尾文本。</summary>
    private async Task ReportThoughtPreviewAsync(string stage, ThoughtRow row, StringBuilder report)
    {
        var line = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (TranscriptList is null) return $"{stage} thought-geometry=<no-list>";
            var presenter = TranscriptList.GetVisualDescendants().OfType<ContentPresenter>()
                .FirstOrDefault(p => ReferenceEquals(p.DataContext, row));
            if (presenter is null) return $"{stage} thought-geometry=<row-not-realized>";
            var host = presenter.GetVisualDescendants().OfType<TailClipHost>().FirstOrDefault();
            if (host is null) return $"{stage} thought-geometry=<no-tail-host>";
            var markdown = host.GetVisualDescendants().OfType<MarkdownBlock>().FirstOrDefault();
            // 窗口内实际可见的文本块（按翻译到 host 的 Y 排序）：核对显示的是正文真实末尾。
            var visible = new List<string>();
            if (markdown is not null)
            {
                visible = markdown.GetVisualDescendants().OfType<TextBlock>()
                    .Select(t => (Block: t, Origin: t.TranslatePoint(new Point(0, 0), host)))
                    .Where(x => x.Origin is { } origin &&
                                origin.Y < host.Bounds.Height && origin.Y + x.Block.Bounds.Height > 0)
                    .OrderBy(x => x.Origin!.Value.Y)
                    .Select(x => PlainText(x.Block).Replace("\n", " ").Trim())
                    .Where(text => text.Length > 0)
                    .ToList();
            }
            var visibleText = string.Join(" | ", visible);
            if (visibleText.Length > 160) visibleText = "…" + visibleText[^160..];
            var ellipsis = host.GetVisualDescendants().OfType<TextBlock>()
                .FirstOrDefault(t => t.Classes.Contains("thoughtTailEllipsis"));
            return $"{stage} tailClip visible={host.IsEffectivelyVisible} clip={host.IsClipped} " +
                   $"ellipsis={ellipsis?.IsEffectivelyVisible} " +
                   $"bounds={host.Bounds.Width:0}x{host.Bounds.Height:0} " +
                   $"tailHeight={host.TailHeight:0.#} lines={host.TailLines} " +
                   $"contentHeight={host.ContentHeight:0.#} markdownChars={markdown?.Text?.Length ?? -1} " +
                   $"visibleText=\"{visibleText}\"";
        });
        report.AppendLine(line);
    }

    /// <summary>预览卡的几何：卡片可见性、文本行数（TextLayout）、MaxLines 与裁剪方式。</summary>
    private async Task ReportPreviewGeometryAsync(string stage, ToolRow row, StringBuilder report)
    {
        var line = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (TranscriptList is null) return $"{stage} geometry=<no-list>";
            var presenter = TranscriptList.GetVisualDescendants().OfType<ContentPresenter>()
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
            var presenters = TranscriptList.GetVisualDescendants().OfType<ContentPresenter>()
                .Where(p => p.DataContext is TranscriptRow).ToList();
            var roles = string.Join(",", presenters.Select(p => p.DataContext is TranscriptRow r ? r.Role : "?")
                .Distinct());
            return $"layout {stage} extent={_scroll.Extent.Height:0} offset={_scroll.Offset.Y:0} " +
                   $"viewport={_scroll.Viewport.Height:0} rows={presenters.Count} roles={roles}";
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
        report.AppendLine($"layout.invalidate before={before:0} after={after:0} released={after < before - 1}");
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
            report.AppendLine($"wheel.up mode={before.Mode}→{after.Mode} " +
                              $"offset={before.Offset:0}→{after.Offset:0} extent={before.Extent:0}→{after.Extent:0} " +
                              $"witnessTop={before.Top:0.0}→{after.Top:0.0} witnessΔ={delta:0.0}");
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
        report.AppendLine($"wheel.down mode={downBefore.Mode}→{downAfter.Mode}→{streamed.Mode} " +
                          $"offset={downBefore.Offset:0}→{downAfter.Offset:0}→{streamed.Offset:0} " +
                          $"extent={downBefore.Extent:0}→{downAfter.Extent:0}→{streamed.Extent:0} " +
                          $"estAtBottom={downBefore.EstimatedAtBottom}/{downAfter.EstimatedAtBottom}/{streamed.EstimatedAtBottom} " +
                          $"trueEnd={downBefore.TrueEnd}/{downAfter.TrueEnd}/{streamed.TrueEnd} " +
                          $"witnessTop={downBefore.Top:0.0}→{downAfter.Top:0.0}→{streamed.Top:0.0} " +
                          $"followJump={streamed.Offset - downAfter.Offset:0.0}");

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
                var presenters = TranscriptList!.GetVisualDescendants().OfType<ContentPresenter>()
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
        var focusTarget = await Dispatcher.UIThread.InvokeAsync(() =>
            VisibleTopLevelRows(8).Select(x => x.Row)
                .FirstOrDefault(r => r is ToolRow or ToolBatchRow or ThoughtRow));
        if (focusTarget is null)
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

        await ScrollToAsync(0);
    }

    private string ModeOf() => TranscriptAutoScroll.Of(_scroll)?.State.ToString() ?? "<none>";

    /// <summary>把焦点移出会话流，保证下一次 Focus 真的触发 GotFocus。</summary>
    private async Task BlurTranscriptAsync()
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
            this.FindControl<TextBox>("ComposerInput")?.Focus());
        await Task.Delay(60);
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
}
