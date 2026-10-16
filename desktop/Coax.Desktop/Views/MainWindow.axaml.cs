using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

public partial class MainWindow : Window
{
    private ScrollViewer? _scroll;
    private TabControl? _workbenchTabs;
    private MainWindowViewModel? _vm;
    private bool _shutdownStarted;

    public MainWindow()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        DataContextChanged += (_, _) => Hook();
        Opened += (_, _) => Hook();
        Opened += async (_, _) => await CaptureEvidenceAsync();
        Closing += OnClosing;
    }

    // ─────────────── 界面取证（--shot）：逐页签渲染 PNG ───────────────

    /// <summary>
    /// 取证模式：等待 <c>--shot-wait</c> 秒（外部探针可先经 MCP 造状态），
    /// 然后把会话主界面与工作台每个页签各渲染一张 PNG 落到 <c>--shot</c> 目录。
    /// </summary>
    private async Task CaptureEvidenceAsync()
    {
        if (Program.ShotDirectory is not { Length: > 0 } dir) return;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(0, Program.ShotWaitSeconds)));
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                Directory.CreateDirectory(dir);
                _vm?.NoteUi("界面取证开始：" + dir);
            });

            await ShotAsync(dir, "00-main");
            await DumpTreeAsync(dir, "00-main");
            await DumpStylesAsync(dir, "00-main");

            // 造态：复制首条助手消息（触发 .msg-copy.copied + toast），再截一张。
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var row = _vm?.DisplayRows.OfType<AssistantRow>().FirstOrDefault();
                if (row is not null && _vm is not null)
                {
                    _vm.CopyMessageCommand.Execute(row);
                    _vm.ReportAtBottom(false);
                }
            });
            await Task.Delay(300);
            await ShotAsync(dir, "00b-copy-toast");
            await DumpTreeAsync(dir, "00b-copy-toast");
            await DumpStylesAsync(dir, "00b-copy-toast");
            // 提问表单（nx `.card.elicitation-card`）：mock agent 的两字段 form 会停在第 5 步等作答
            // （取证跑用 `--auto-elicit` 把自动提交推迟到取证之后），逐题截图核对题号点 / 进度胶囊 / 选项态。
            await Dispatcher.UIThread.InvokeAsync(() => _vm?.ReportAtBottom(false));
            await Task.Delay(300);
            await ShotAsync(dir, "00c-elicit-q1");
            await DumpTreeAsync(dir, "00c-elicit-q1");
            await DumpStylesAsync(dir, "00c-elicit-q1");

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_vm?.DisplayRows.OfType<ElicitationCardRow>().LastOrDefault() is { } card)
                {
                    card.GoToCommand.Execute(1);
                }
            });
            await Task.Delay(300);
            await ShotAsync(dir, "00d-elicit-q2");
            await DumpTreeAsync(dir, "00d-elicit-q2");
            await DumpStylesAsync(dir, "00d-elicit-q2");

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_vm?.DisplayRows.OfType<ElicitationCardRow>().LastOrDefault() is not { } card) return;
                var field = card.Fields.ElementAtOrDefault(card.CurrentIndex);
                field?.ChooseCommand.Execute(field.Options.ElementAtOrDefault(1));
            });
            await Task.Delay(300);
            await ShotAsync(dir, "00e-elicit-option");
            await DumpTreeAsync(dir, "00e-elicit-option");
            await DumpStylesAsync(dir, "00e-elicit-option");

            await Dispatcher.UIThread.InvokeAsync(() =>
                _vm?.DisplayRows.OfType<ElicitationCardRow>().LastOrDefault()?.PrevCommand.Execute(null));
            await Task.Delay(300);
            await ShotAsync(dir, "00f-elicit-answered");
            await DumpTreeAsync(dir, "00f-elicit-answered");
            await DumpStylesAsync(dir, "00f-elicit-answered");

            // 工具批（nx `.tool-row--batch`）：连续同类工具合并成一行，折叠态与展开态各留一份证据。
            var batchRows = new List<ToolBatchRow>();
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_vm is not null) batchRows.AddRange(_vm.DisplayRows.OfType<ToolBatchRow>());
            });
            var batchShots = new[]
            {
                ("00g-tool-batch", 0, false), ("00h-tool-batch-open", 0, true),
                ("00i-exec-batch", 1, true),
            };
            foreach (var (shotName, index, open) in batchShots)
            {
                if (index >= batchRows.Count) continue;
                var target = batchRows[index];
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    target.IsOpen = open;
                    ScrollRowIntoView(target);
                });
                await Task.Delay(400);
                await ShotAsync(dir, shotName);
                await DumpTreeAsync(dir, shotName);
                await DumpStylesAsync(dir, shotName);
            }

            await Dispatcher.UIThread.InvokeAsync(() => _vm?.ReportAtBottom(true));
            if (_vm is not null)
            {
                await Dispatcher.UIThread.InvokeAsync(() => _vm.WorkbenchOpen = true);

                // 造态（仅 --shot 路径）：起两个 mock worker（designer / developer，零额度），
                // 让左栏的 duty 药丸 / 头像 / 状态珠 / duty 徽标 / 选中色轨都有真实数据。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _vm.WorkerLabel = "UI 取证";
                    _vm.WorkerPrompt = "UI 取证用提示";
                });
                await Dispatcher.UIThread.InvokeAsync(() => _vm.CreateWorkerCommand.Execute(null));
                await Task.Delay(2500);
                await Dispatcher.UIThread.InvokeAsync(() => _vm.PickDutyCommand.Execute("developer"));
                await Dispatcher.UIThread.InvokeAsync(() => _vm.CreateWorkerCommand.Execute(null));
                await Task.Delay(2500);
                await Dispatcher.UIThread.InvokeAsync(() => _vm.PickDutyCommand.Execute("designer"));

                // 造 workflow 运行态（引擎派发给 mock agent，零额度）：「运行中」与「已停止」两态各留一份证据。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _vm.RefreshWorkflowsCommand.Execute(null);
                    _vm.SelectedWorkflow = _vm.Workflows.FirstOrDefault();
                    _vm.WorkbenchTab = 0;
                    // 右栏主视图切到 workflow 编辑器（nx `setMainMode("editor")`）。
                    _vm.WorkflowMainMode = true;
                });
                await Task.Delay(400);
                await Dispatcher.UIThread.InvokeAsync(() => _vm.RunWorkflowCommand.Execute(null));
                await Task.Delay(4000);
                await ShotAsync(dir, "01b-wf-running");
                await DumpTreeAsync(dir, "01b-wf-running");
                await DumpStylesAsync(dir, "01b-wf-running");
                await Dispatcher.UIThread.InvokeAsync(() => _vm.StopWorkflowCommand.Execute(null));
                await Task.Delay(1500);
                await ShotAsync(dir, "01c-wf-stopped");
                await DumpTreeAsync(dir, "01c-wf-stopped");
                await DumpStylesAsync(dir, "01c-wf-stopped");

                var tabs = 0;
                await Dispatcher.UIThread.InvokeAsync(() => tabs = _workbenchTabs?.ItemCount ?? 0);
                for (var i = 0; i < tabs; i++)
                {
                    var index = i;
                    var name = "tab";
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        _vm.WorkbenchTab = index;
                        name = (_workbenchTabs?.ContainerFromIndex(index) as TabItem)?.Header?.ToString() ?? $"tab{index}";
                        // 取证前置：等价于手点该页签上的按钮，把内容造出来（仅 --shot 路径）。
                        switch (index)
                        {
                            case 0:
                                _vm.RefreshWorkersCommand.Execute(null);
                                _vm.RefreshWorkflowsCommand.Execute(null);
                                break;
                            case 1:
                                _vm.WciQuery = "GrokSession";
                                _vm.WciSearchCommand.Execute(null);
                                _vm.WciOutlineCommand.Execute(null);
                                break;
                            case 3:
                                _vm.VpnPanel.RefreshCommand.Execute(null);
                                break;
                            case 4:
                                _vm.AutomationPanel.RefreshAutoContinue();
                                _vm.AutomationPanel.ReloadTasksCommand.Execute(null);
                                _vm.AutomationPanel.GitSnapshotCommand.Execute(null);
                                break;
                        }
                    });
                    await Task.Delay(420);
                    var shotName = $"{index + 1:00}-{Sanitize(name)}";
                    await ShotAsync(dir, shotName);
                    await DumpTreeAsync(dir, shotName);
                    await DumpStylesAsync(dir, shotName);
                }
                // worker 会话标签页（nx `.ch-row2` / `.session-tabs` / `.session-tab`）：
                // 选中 worker → 列出它的 ACP 会话 → 新开一个会话 → 焦点切回第一个。
                // 选 worker 会把右栏切到会话视图，所以下面几拍同时取证会话流。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _vm.WorkbenchOpen = true;
                    _vm.WorkbenchTab = 0;
                    _vm.SelectWorkerCommand.Execute(_vm.Workers.FirstOrDefault());
                });
                await Task.Delay(700);
                await ShotAsync(dir, "00j-session-tabs");
                await DumpTreeAsync(dir, "00j-session-tabs");
                await DumpStylesAsync(dir, "00j-session-tabs");

                await Dispatcher.UIThread.InvokeAsync(() => _vm.NewWorkerSessionCommand.Execute(null));
                await Task.Delay(2000);
                await ShotAsync(dir, "00k-session-tabs-new");
                await DumpTreeAsync(dir, "00k-session-tabs-new");
                await DumpStylesAsync(dir, "00k-session-tabs-new");

                await Dispatcher.UIThread.InvokeAsync(() =>
                    _vm.FocusWorkerSessionCommand.Execute(_vm.WorkerSessionTabs.FirstOrDefault()));
                await Task.Delay(500);
                await ShotAsync(dir, "00l-session-tab-focus");
                await DumpTreeAsync(dir, "00l-session-tab-focus");
                await DumpStylesAsync(dir, "00l-session-tab-focus");

                // worker 会话流（nx `.worker-view`：头 → 标签 → transcript → composer）：
                // 给焦点会话发一条（mock，零额度）→ 让 transcript 长出思考/计划/工具/回复行；
                // 再切到空会话看 `.empty-state`，最后切回来确认真是按会话分流。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _vm.WorkerPrompt = "UI 取证：跑一个 mock 回合";
                    _vm.SendWorkerCommand.Execute(null);
                });
                await Task.Delay(4000);
                await ShotAsync(dir, "00m-worker-transcript");
                await DumpTreeAsync(dir, "00m-worker-transcript");
                await DumpStylesAsync(dir, "00m-worker-transcript");

                // 切到空会话看 `.empty-state`，再切回原会话确认真是按会话分流。
                // 注意：焦点切换会重建标签集合，所以要先把原标签对象留住。
                WorkerSessionTabRow? transcriptTab = null;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    transcriptTab = _vm.WorkerSessionTabs.FirstOrDefault(t => t.IsActive);
                    _vm.FocusWorkerSessionCommand.Execute(_vm.WorkerSessionTabs.FirstOrDefault(t => !t.IsActive));
                });
                await Task.Delay(700);
                await ShotAsync(dir, "00n-worker-session-empty");
                await DumpTreeAsync(dir, "00n-worker-session-empty");
                await DumpStylesAsync(dir, "00n-worker-session-empty");

                await Dispatcher.UIThread.InvokeAsync(() => _vm.FocusWorkerSessionCommand.Execute(transcriptTab));
                await Task.Delay(700);
                await ShotAsync(dir, "00o-worker-session-back");
                await DumpTreeAsync(dir, "00o-worker-session-back");
                await DumpStylesAsync(dir, "00o-worker-session-back");

                // 头部的模型下拉（nx `.worker-head .ch-select`）：切到最后一个候选，
                // 走 ACP `session/set_model`（mock 会回 `_x.ai/session_notification` + model_changed）。
                await Dispatcher.UIThread.InvokeAsync(() =>
                    _vm.SelectedWorkerModel = _vm.WorkerModelOptions.LastOrDefault());
                await Task.Delay(900);
                await ShotAsync(dir, "00p-worker-model-switch");
                await DumpTreeAsync(dir, "00p-worker-model-switch");
                await DumpStylesAsync(dir, "00p-worker-model-switch");

                // 清掉选中：`.worker-head` 整体不渲染（nx 没有选中会话就没有头）。
                await Dispatcher.UIThread.InvokeAsync(() => _vm.SelectedWorker = null);
                await Task.Delay(400);
                await ShotAsync(dir, "00q-worker-head-none");
                await DumpTreeAsync(dir, "00q-worker-head-none");
                await DumpStylesAsync(dir, "00q-worker-head-none");

                await Dispatcher.UIThread.InvokeAsync(() => _vm.WorkbenchOpen = false);

                // Inspector（nx `#ins-root` / `.ins-*`）：通道导航 + 详情卡 + 用量条 + 时间线 + 状态点。
                await Dispatcher.UIThread.InvokeAsync(() => _vm.InspectorOpen = true);
                await Task.Delay(600);
                await Task.Delay(350);
                await ShotAsync(dir, "06-ins-empty");
                await DumpTreeAsync(dir, "06-ins-empty");
                await DumpStylesAsync(dir, "06-ins-empty");

                // 造态：逐通道点火（mock worker 有真实报文流，主会话有 autorun 回合的报文）。
                var insPicks = new[]
                {
                    ("07-ins-worker", "worker"), ("08-ins-session", "session"), ("09-ins-log", "app"),
                };
                foreach (var (shotName, kind) in insPicks)
                {
                    await Dispatcher.UIThread.InvokeAsync(() => _vm.SelectInsChannelCommand.Execute(
                        _vm.InsChannels.FirstOrDefault(c => c.Kind == kind)));
                    await Task.Delay(350);
                    await ShotAsync(dir, shotName);
                    await DumpTreeAsync(dir, shotName);
                    await DumpStylesAsync(dir, shotName);
                }
                // 空通道：清掉当前通道的报文，让 `.ins-timeline-empty` 与底部反馈都可取证。
                await Dispatcher.UIThread.InvokeAsync(() => _vm.ClearInsChannelCommand.Execute(null));
                await Task.Delay(300);
                await ShotAsync(dir, "10-ins-cleared");
                await DumpTreeAsync(dir, "10-ins-cleared");
                await DumpStylesAsync(dir, "10-ins-cleared");
                await Dispatcher.UIThread.InvokeAsync(() => _vm.InspectorOpen = false);
            }

            await Dispatcher.UIThread.InvokeAsync(() => _vm?.NoteUi($"界面取证完成（{dir}）"));
        }
        catch (Exception ex)
        {
            try { _vm?.NoteUi("界面取证失败：" + ex.Message); } catch (Exception) { /* 退出期竞态 */ }
        }
        finally
        {
            if (Program.ShotExit) Dispatcher.UIThread.Post(Close);
        }
    }

    /// <summary>把某一行滚到视口上方（取证用：工具批落在回合中段，不滚动看不到）。</summary>
    private void ScrollRowIntoView(TranscriptRow row)
    {
        if (_scroll is null) return;
        if (FindPresenter(this, row) is not { } presenter) return;
        if (presenter.TranslatePoint(new Point(0, 0), _scroll) is not { } point) return;
        _scroll.Offset = new Vector(_scroll.Offset.X, Math.Max(0, _scroll.Offset.Y + point.Y - 40));
    }

    private static Visual? FindPresenter(Visual root, object dataContext)
    {
        foreach (var child in root.GetVisualChildren())
        {
            if (child is Avalonia.Controls.Presenters.ContentPresenter { DataContext: { } dc }
                && ReferenceEquals(dc, dataContext)) return child;
            if (FindPresenter(child, dataContext) is { } found) return found;
        }

        return null;
    }

    private async Task ShotAsync(string dir, string name)
    {
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        var width = (int)Math.Round(Bounds.Width);
        var height = (int)Math.Round(Bounds.Height);
        if (width <= 0 || height <= 0) return;
        using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(new Avalonia.PixelSize(width, height), new Avalonia.Vector(96, 96));
        bitmap.Render(this);
        var path = Path.Combine(dir, name + ".png");
        await Dispatcher.UIThread.InvokeAsync(() => bitmap.Save(path));
    }

    /// <summary>
    /// Geometry side-evidence for the screenshot: dump the visual tree with each node's arranged bounds.
    /// Readable numbers beat pixel guessing when checking whether a panel clips its content.
    /// </summary>
    private async Task DumpTreeAsync(string dir, string name)
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            Visual root = _workbenchTabs is not null && _vm?.WorkbenchOpen == true ? _workbenchTabs : this;
            var sb = new System.Text.StringBuilder();
            var lines = 0;
            void Walk(Visual v, int depth)
            {
                if (depth > 24 || lines > 12000) return;
                var b = v.Bounds;
                var kind = v.GetType().Name;
                var classes = (v as StyledElement)?.Classes is { Count: > 0 } c ? "." + string.Join('.', c) : "";
                var nm = (v as Control)?.Name is { Length: > 0 } n ? "#" + n : "";
                var visible = v is Visual && v is Control ctl2 && !ctl2.IsVisible ? " hidden" : "";
                sb.Append(' ', depth * 2)
                    .Append(kind).Append(nm).Append(classes)
                    .Append(" [").Append((int)b.X).Append(',').Append((int)b.Y).Append(' ')
                    .Append((int)b.Width).Append('x').Append((int)b.Height).Append(']')
                    .Append(visible)
                    .AppendLine();
                lines++;
                foreach (var child in v.GetVisualChildren()) Walk(child, depth + 1);
            }
            Walk(root, 0);
            File.WriteAllText(Path.Combine(dir, name + ".tree.txt"), sb.ToString());
        });
    }

    /// <summary>
    /// Style side-evidence: dump the effective (computed) background / foreground / font / radius /
    /// padding of the controls mirrored from nx. Readable style numbers beat pixel guessing when
    /// judging whether a mirrored rule actually reached the Fluent template.
    /// </summary>
    private static readonly System.Collections.Generic.HashSet<string> ProbedClasses =
    [
        "header", "brandTitle", "brandSubtitle", "agentLabel", "statusPill", "statusText", "iconBtn", "usageText",
        "bubble", "user", "assistant", "bubbleLabel", "body", "msgCopy", "copied",
        "loadEarlier", "emptyState", "emptyArt", "emptyMark", "emptyTitle", "emptyHint",
        "jumpWrap", "jumpBottom", "hasUnread", "toastItem",
        "usagePill", "usageDot", "composerShell", "composerToolbar", "headerSelect",
        "historyPopover", "historyRow", "historyDot",
        "configLabel", "configInput",
        "navTitle", "navRail", "navItem", "navRow", "rowBtn", "rowAvatar", "rowDot",
        "dutyRail", "dutyBadge", "dutyPill",
        "wfEditor", "wfGutter", "wfGutterText", "wfRunInput", "wfRunBtn", "wfRunWrap",
        "wfChip", "wfChipDot", "wfPhasePill", "wfStepBadge", "wfStepDot", "wfLog", "wfLogLine", "wfLogEmpty", "wfResult",
        "planTitle", "planBadge",
        "insApp", "insHeader", "insTitle", "insPill", "insDot", "insCounts",
        "insNav", "insNavSection", "insNavItem", "insNavItemMain", "insNavItemTitle", "insNavItemSub",
        "insBadge", "insStatusDot",
        "insEmpty", "insEmptyTitle", "insEmptyHint",
        "insRunView", "insRunHeader", "insRunName", "insRunMeta",
        "insCard", "insListTitle", "insKv", "insKvKey", "insKvVal",
        "insUsage", "insUsageBar", "insUsageFill", "insUsageUnknown",
        "insSteps", "insStepPill", "insStepDot", "insStepCount",
        "insTimeline", "insTimelineEmpty", "insTimelineMore", "insDashed",
        "insEventRow", "insEventTime", "insEventBadge", "insEventMsg",
        "insFooter", "insFooterBtn", "insFooterNote", "insFooterFileText",
        "elicitationCard", "elicProgress", "elicProgressText", "elicDots", "elicDotRing", "elicDot",
        "elicBody", "elicField", "elicLabel", "elicDesc", "elicInput", "elicCheck",
        "elicOptions", "elicOptionRing", "elicOption", "elicStrip", "elicMarker", "elicOptionBody",
        "elicOptionLabel", "elicOptionDesc", "elicNav", "elicNavBtn", "elicActions",
        "batchSummary", "batchChevron", "toolBatchList", "toolBatchItem", "batchBead", "batchLabel",
        "sessionTabs", "sessionTab", "sessionTabLabel", "tabBusyDot", "tabPermMark",
        "workerTranscript", "workerEmpty", "workerEmptyTitle", "workerView", "workflowView",
        "workerHead", "workerHeadBody", "chRow1", "chRow2", "runName", "runMeta", "chSelect",
        "sectionHead", "sectionHeadTitle", "sectionCount", "sectionHint", "navEmpty",
    ];

    /// <summary>dump 用的短文本（压掉换行、截断），让控件当前值可以直接读出来。</summary>
    private static string Quote(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "-";
        var flat = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return flat.Length <= 48 ? flat : flat[..48] + "…";
    }

    private static string BrushText(Avalonia.Media.IBrush? brush) => brush switch
    {
        null => "-",
        Avalonia.Media.SolidColorBrush s => "#" + s.Color.A.ToString("X2") + s.Color.R.ToString("X2") + s.Color.G.ToString("X2") + s.Color.B.ToString("X2"),
        Avalonia.Media.Immutable.ImmutableSolidColorBrush i => "#" + i.Color.A.ToString("X2") + i.Color.R.ToString("X2") + i.Color.G.ToString("X2") + i.Color.B.ToString("X2"),
        Avalonia.Media.LinearGradientBrush => "linear",
        _ => brush.GetType().Name,
    };

    private static string ThicknessText(Avalonia.Thickness t) =>
        t.Left == t.Right && t.Top == t.Bottom
            ? t.Left.ToString("0.##")
            : t.Left.ToString("0.##") + "," + t.Top.ToString("0.##") + "," + t.Right.ToString("0.##") + "," + t.Bottom.ToString("0.##");

    private async Task DumpStylesAsync(string dir, string name)
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var sb = new System.Text.StringBuilder();
            var lines = 0;
            void Walk(Visual v, bool underProbed)
            {
                if (lines > 1600) return;
                var hit = v is StyledElement s0 && s0.Classes.Count > 0 && s0.Classes.Any(ProbedClasses.Contains);
                if ((hit || (underProbed && v is TextBlock)) && v is StyledElement se)
                {
                    var b = v.Bounds;
                    var hidden = v is Control c2 && !c2.IsVisible ? " hidden" : "";
                    sb.Append(v.GetType().Name).Append('.').Append(string.Join('.', se.Classes))
                      .Append(" [").Append((int)b.X).Append(',').Append((int)b.Y).Append(' ')
                      .Append((int)b.Width).Append('x').Append((int)b.Height).Append(']').Append(hidden);
                    switch (v)
                    {
                        case Border bd:
                            sb.Append(" bg=").Append(BrushText(bd.Background))
                              .Append(" line=").Append(BrushText(bd.BorderBrush))
                              .Append(" lw=").Append(ThicknessText(bd.BorderThickness))
                              .Append(" r=").Append(bd.CornerRadius.ToString())
                              .Append(" pad=").Append(ThicknessText(bd.Padding));
                            break;
                        case Avalonia.Controls.Primitives.TemplatedControl tc:
                            sb.Append(" bg=").Append(BrushText(tc.Background))
                              .Append(" line=").Append(BrushText(tc.BorderBrush))
                              .Append(" lw=").Append(ThicknessText(tc.BorderThickness))
                              .Append(" r=").Append(tc.CornerRadius.ToString())
                              .Append(" pad=").Append(ThicknessText(tc.Padding))
                              .Append(" fs=").Append(tc.FontSize.ToString("0.##"))
                              .Append(" font=").Append(tc.FontFamily.Name);
                            break;
                        case Panel p:
                            sb.Append(" bg=").Append(BrushText(p.Background));
                            break;
                        case TextBlock tb:
                            sb.Append(" fg=").Append(BrushText(tb.Foreground))
                              .Append(" fs=").Append(tb.FontSize.ToString("0.##"))
                              .Append(" fw=").Append(tb.FontWeight.ToString())
                              .Append(" font=").Append(tb.FontFamily.Name)
                              .Append(" pad=").Append(ThicknessText(tb.Padding))
                              .Append(" text=\"").Append(Quote(tb.Text)).Append('"');
                            break;
                        case Avalonia.Controls.Shapes.Shape sh:
                            sb.Append(" fill=").Append(BrushText(sh.Fill))
                              .Append(" stroke=").Append(BrushText(sh.Stroke));
                            break;
                    }
                    // 下拉当前值 + 选项数：几何 dump 里补上“选中了哪个”（nx select 的 value）。
                    if (v is Avalonia.Controls.ComboBox combo)
                    {
                        sb.Append(" sel=").Append(Quote(combo.SelectedItem?.ToString()))
                          .Append(" items=").Append(combo.ItemCount);
                    }
                    sb.AppendLine();
                    lines++;
                }
                foreach (var child in v.GetVisualChildren()) Walk(child, underProbed || hit);
            }
            Walk(this, false);
            File.WriteAllText(Path.Combine(dir, name + ".style.txt"), sb.ToString());
        });
    }

    private static string Sanitize(string name)
    {
        var chars = name.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '-').ToArray();
        return new string(chars).Trim('-');
    }

    /// <summary>
    /// 关窗前先跑一次收尾（MCP 宿主 / worker 池 / workflow 引擎 / 浏览器 / 自动化 / 桥）。
    /// 先取消这次关闭，等收尾完成后再真正关，避免批次未落盘或清单文件残留。
    /// </summary>
    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_shutdownStarted || _vm is null) return;
        _shutdownStarted = true;
        e.Cancel = true;
        Dispatcher.UIThread.Post(async () =>
        {
            try { await _vm.ShutdownAsync(); } catch (Exception) { /* 退出期竞态 */ }
            Close();
        });
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    private void Hook()
    {
        if (DataContext is not MainWindowViewModel vm) return;
        _vm = vm;
        _scroll = this.FindControl<ScrollViewer>("TranscriptScroll");
        _workbenchTabs = this.FindControl<TabControl>("WorkbenchTabs");
        vm.ScrollRequested -= OnScrollRequested;
        vm.ScrollRequested += OnScrollRequested;
        vm.CopyRequested -= OnCopyRequested;
        vm.CopyRequested += OnCopyRequested;
        if (_scroll is not null)
        {
            _scroll.ScrollChanged -= OnTranscriptScrollChanged;
            _scroll.ScrollChanged += OnTranscriptScrollChanged;
        }
        // 用量条轨宽要回读给 VM：Avalonia 没有百分比宽度绑定（nx `.ins-usage-fill{width:pct}`）。
        if (this.FindControl<Border>("InsUsageBar") is { } insBar)
        {
            insBar.SizeChanged -= OnInsUsageBarSized;
            insBar.SizeChanged += OnInsUsageBarSized;
        }
    }

    private void OnInsUsageBarSized(object? sender, SizeChangedEventArgs e)
    {
        if (_vm is not null) _vm.InsUsageTrackWidth = e.NewSize.Width;
    }

    // 滚动位置回读给 VM：决定「滚动到底 / 未读」按钮是否出现（nx `.jump-bottom`）。
    // 只把「用户主动滚动」当作离开底部；内容变高触发的 ScrollChanged 不能算未读。
    private void OnTranscriptScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_vm is null || _scroll is null) return;
        var remaining = _scroll.Extent.Height - (_scroll.Offset.Y + _scroll.Viewport.Height);
        if (remaining < 12)
        {
            _vm.ReportAtBottom(true);
            return;
        }
        if (Math.Abs(e.OffsetDelta.Y) > 0.5) _vm.ReportAtBottom(false);
    }

    private void OnCopyRequested(string text) =>
        Dispatcher.UIThread.Post(() => _ = CopyToClipboardAsync(text));

    private async Task CopyToClipboardAsync(string text)
    {
        try
        {
            if (Clipboard is { } clipboard) await clipboard.SetTextAsync(text);
        }
        catch (Exception) { /* 剪贴板被其它进程占用时静默 */ }
    }

    // 事件可能从会话后台线程抛出，ScrollToEnd 必须回 UI 线程执行。
    private void OnScrollRequested() => Dispatcher.UIThread.Post(() => _scroll?.ScrollToEnd());

    /// <summary>点遮罩关掉全部覆盖层（与 ChatACP 的浮层行为一致）。</summary>
    private void OnScrimPressed(object? sender, PointerPressedEventArgs e)
    {
        _vm?.CloseOverlaysCommand.Execute(null);
        e.Handled = true;
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (_vm is null) return;
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);

        if (ctrl && e.Key == Key.Enter)
        {
            if (_vm.SendCommand.CanExecute(null)) _vm.SendCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (ctrl && e.Key == Key.K) { _vm.TogglePaletteCommand.Execute(null); e.Handled = true; return; }
        if (ctrl && e.Key == Key.H) { _vm.ToggleHistoryCommand.Execute(null); e.Handled = true; return; }
        if (ctrl && e.Key == Key.I) { _vm.ToggleInspectorCommand.Execute(null); e.Handled = true; return; }
        if (ctrl && e.Key == Key.W) { _vm.ToggleWorkbenchCommand.Execute(null); e.Handled = true; return; }
        if (ctrl && e.Key == Key.OemComma) { _vm.ToggleSettingsCommand.Execute(null); e.Handled = true; return; }
        if (ctrl && e.Key == Key.N) { _vm.NewSessionCommand.Execute(null); e.Handled = true; return; }
        if (ctrl && e.Key == Key.R) { _vm.RestartCommand.Execute(null); e.Handled = true; return; }

        if (e.Key == Key.Escape)
        {
            _vm.CloseOverlaysCommand.Execute(null);
            e.Handled = true;
        }
    }
}
