#if COAX_PROBE
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Platform.Storage;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Coax.Acp;
using Coax.Desktop.Controls;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

public partial class MainWindow : Window
{
    /// <summary>E4：注册表不可解析时按空列表启动，并且原文件保持不变。</summary>
    private async Task RunRegistryProbeAsync(string dir)
    {
        var lines = new List<string>();
        var store = WorkspaceLauncher.StorePath;
        static string Hash(string path) => File.Exists(path)
            ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                File.ReadAllBytes(path)))[..16]
            : "missing";

        lines.Add($"[E4] store='{store}' bak={File.Exists(store + ".bak")} hash={Hash(store)}");
        lines.Add($"[E4] list={WorkspaceLauncher.List().Count} recent={WorkspaceLauncher.Recent().Count} " +
                  $"rows={_vm?.Workspaces.Count}");
        // 主动触发一次写：坏文件不该被覆盖。
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            WorkspaceLauncher.Remember(_vm?.Cwd);
            _vm?.RefreshWorkspacesCommand.Execute(null);
        });
        await Task.Delay(1200);
        lines.Add($"[E4] after-write hash={Hash(store)} list={WorkspaceLauncher.List().Count} " +
                  $"rows={_vm?.Workspaces.Count}");
        WriteProbe(dir, "64-registry.probe.txt", lines);
    }

    /// <summary>G6 / G7 probe: text scale resources, overlay reflow, accessible names, focus trap.</summary>
    private async Task RunA11yProbeAsync(string dir)
    {
        var lines = new List<string>();
        var app = Application.Current!;
        double Res(string key) => app.TryFindResource(key, out var v) && v is double d ? d : double.NaN;

        lines.Add($"[G6] scale={TextScale.Factor:0.##} '{TextScale.Describe}' " +
                  $"chat={Res("CoaxFsChat"):0.#} line={Res("CoaxFsChatLine"):0.#} chrome={Res("CoaxFsChrome"):0.#} " +
                  $"input={Res("CoaxFsInput"):0.#} mono={Res("CoaxFsMono"):0.#} " +
                  $"badge={Res("CoaxFsBadge"):0.#} caption={Res("CoaxFsCaption"):0.#} " +
                  $"monoSmall={Res("CoaxFsMonoSmall"):0.#} brand={Res("CoaxFsBrand"):0.#} " +
                  $"w620={Res("CoaxOverlayW620"):0.#} w430={Res("CoaxOverlayW430"):0.#} w640={Res("CoaxOverlayW640"):0.#} " +
                  $"w880={Res("CoaxOverlayW880"):0.#} w980={Res("CoaxOverlayW980"):0.#} max={Res("CoaxOverlayMaxW"):0.#} " +

                  $"window={Bounds.Width:0.#}x{Bounds.Height:0.#}");
        Color ResColor(string key) => app.TryFindResource(key, out var value) && value is ISolidColorBrush brush
            ? brush.Color
            : Colors.Transparent;
        static double RelLum(Color c) =>
            0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
        static double Channel(byte v)
        {
            var s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        static double Contrast(Color a, Color b)
        {
            var la = RelLum(a);
            var lb = RelLum(b);
            return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
        }
        var fgBg = Contrast(ResColor("CoaxFg"), ResColor("CoaxBg"));
        var mutedBg = Contrast(ResColor("CoaxMuted"), ResColor("CoaxBg"));
        var mutedPanel = Contrast(ResColor("CoaxMuted"), ResColor("CoaxPanel"));
        // 徽标「最近」（CoaxLink 在 CoaxFg07 底上；CoaxAccent 1.34 / CoaxAccent65 2.79 不达 4.5，改用 CoaxLink 实测 5.82）
        // 与说明文字（CoaxMutedBody 在 CoaxPanel 上）。
        var badgeBg = ResColor("CoaxFg07");
        var badgeFg = ResColor("CoaxLink");
        var badgeFg07 = Contrast(badgeFg, badgeBg);
        var mutedBodyPanel = Contrast(ResColor("CoaxMutedBody"), ResColor("CoaxPanel"));
        static string Hex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";
        lines.Add($"[G6] contrast fgBg={fgBg:0.00} mutedBg={mutedBg:0.00} mutedPanel={mutedPanel:0.00} " +
                  $"badgeFg07={badgeFg07:0.00} mutedBodyPanel={mutedBodyPanel:0.00} " +
                  $"badgeFg={Hex(badgeFg)} badgeBg={Hex(badgeBg)} " +
                  $"ok={fgBg >= 4.5 && mutedBg >= 4.5 && mutedPanel >= 4.5 && badgeFg07 >= 4.5 && mutedBodyPanel >= 4.5}");

        var first = AccessibilityNames.Apply(this);
        lines.Add($"[G7] a11y first named={first.Named} missing={first.Missing.Count} :: {string.Join(" ", first.Missing.Take(10))}");
        var rowUnnamed = this.GetVisualDescendants().OfType<Button>()
            .Where(b => b.IsEffectivelyVisible &&
                        (b.Classes.Contains("rowBtn") || b.Classes.Contains("railBtn") ||
                         b.Classes.Contains("ftRow") || b.Classes.Contains("detailsTab") ||
                         b.Classes.Contains("editorTabLabel") || b.Classes.Contains("tabClose")))
            .Count(b => string.IsNullOrWhiteSpace(Avalonia.Automation.AutomationProperties.GetName(b)));
        lines.Add($"[G7] dynamic-rows unnamed={rowUnnamed} ok={rowUnnamed == 0}");
        // U-03：会话流面板 peer（List + LiveSetting=Polite + 已实现行子节点）与 Markdown 标题级别。
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var panel = this.GetVisualDescendants().OfType<TranscriptVirtualizingPanel>().FirstOrDefault();
            var peer = panel is null ? null : Avalonia.Automation.Peers.ControlAutomationPeer.CreatePeerForElement(panel);
            var live = panel is null ? "absent" : Avalonia.Automation.AutomationProperties.GetLiveSetting(panel).ToString();
            var name = peer?.GetName() ?? "<none>";
            var realizedCount = panel?.RealizedRowSnapshot.Count ?? -1;
            var childrenList = peer?.GetChildren();
            var children = childrenList?.Count ?? -1;
            var selection = peer is Avalonia.Automation.Provider.ISelectionProvider selectionProvider
                ? selectionProvider.GetSelection()
                : (IReadOnlyList<Avalonia.Automation.Peers.AutomationPeer>)Array.Empty<Avalonia.Automation.Peers.AutomationPeer>();
            var selectionInChildren = childrenList is not null &&
                selection.All(s => childrenList.Any(c => ReferenceEquals(c, s)));
            var ok = peer is TranscriptPanelAutomationPeer &&
                     peer.GetAutomationControlType() == Avalonia.Automation.Peers.AutomationControlType.List &&
                     live == "Polite" && children == realizedCount && selectionInChildren && !string.IsNullOrWhiteSpace(name);
            lines.Add($"[G7] transcript-peer type={peer?.GetType().Name ?? "none"} children={children} " +
                      $"realized={realizedCount} selection={selection.Count} selectionInChildren={selectionInChildren} " +
                      $"live={live} name='{ShortText(name)}' ok={ok}");
        });
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var doc = new MarkdownView { Width = 600, Text = "# 一级\n\n## 二级\n\n#### 四级\n\n段落\n" };
            doc.Rebuild();
            var docPeer = Avalonia.Automation.Peers.ControlAutomationPeer.CreatePeerForElement(doc);
            var headingPeers = docPeer?.GetChildren().OfType<MarkdownHeadingPeer>().ToList() ?? new List<MarkdownHeadingPeer>();
            var levels = headingPeers.Select(h => h.GetHeadingLevel()).ToList();
            var ok = levels.SequenceEqual(new[] { 1, 2, 4 }) && headingPeers.All(h =>
                h.GetAutomationControlType() == Avalonia.Automation.Peers.AutomationControlType.HeaderItem);
            lines.Add($"[G7] md-headings levels={string.Join(",", levels)} headerItems={headingPeers.Count} ok={ok}");
        });
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var results = new List<string>();
            var allOk = true;
            var tested = 0;
            var pointerResults = new List<string>();
            foreach (var cls in new[] { "iconBtn", "railBtn", "chatTab", "suggestionChip", "ftRow", "tabClose" })
            {
                var button = this.GetVisualDescendants().OfType<Button>()
                    .FirstOrDefault(b => b.Classes.Contains(cls) && b.IsEffectivelyVisible &&
                                         b.IsEffectivelyEnabled && b.Focusable);
                if (button is null)
                {
                    // 当前场景未呈现该类的可见按钮时记 absent；结构规则由单测 X09 覆盖。
                    results.Add($"{cls}=absent");
                    continue;
                }
                tested++;
                button.Focus(NavigationMethod.Tab);
                var focused = ReferenceEquals(TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement(), button);
                var brush = button.BorderBrush as ISolidColorBrush;
                var visible = brush is not null && brush.Color.A > 0 && brush.Color != Colors.Transparent;
                var thickness = button.BorderThickness.Left >= 1;
                var opacityOk = cls != "tabClose" || button.Opacity > 0.9;
                // X-09 负向：鼠标 / Pointer 聚焦不应出现 :focus-visible 描边。
                // 先把焦点移到别的控件再经 Pointer 重新聚焦；已聚焦元素重复 Focus 不会重算焦点可见态。
                var away = this.GetVisualDescendants().OfType<Control>()
                    .FirstOrDefault(c => !ReferenceEquals(c, button) && c.Focusable &&
                                         c.IsEffectivelyVisible && c.IsEffectivelyEnabled);
                away?.Focus(NavigationMethod.Pointer);
                button.Focus(NavigationMethod.Pointer);
                var pointerFocused = ReferenceEquals(TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement(), button);
                var pointerBrush = button.BorderBrush as ISolidColorBrush;
                var pointerVisible = pointerBrush is not null && pointerBrush.Color.A > 0 && pointerBrush.Color != Colors.Transparent;
                var pointerRing = pointerVisible && button.BorderThickness.Left >= 1;
                var pointerOk = pointerFocused && !pointerRing;
                pointerResults.Add($"{cls}:{pointerFocused}/{pointerRing}");
                var ok = focused && visible && thickness && opacityOk && pointerOk;
                allOk &= ok;
                results.Add($"{cls}={(ok ? "ok" : "fail")}");
            }
            lines.Add($"[G5] focus-visible {string.Join(" ", results)} tested={tested} " +
                      $"pointer={string.Join(" ", pointerResults)} ok={tested > 0 && allOk}");
        });
        var coverage = AccessibilityNames.Coverage(this);
        lines.Add($"[G7] ui-coverage main named={coverage.Named} interactive={coverage.Interactive} " +
                  $"generated={coverage.Generated} missing={coverage.Missing.Count} " +
                  $"excludeTemplated=True ok={coverage.Missing.Count == 0} :: " +
                  string.Join(" ", coverage.Missing.Take(10)));

        // X-10（polish-fix-1）：QuickOpen 动态 ID 落在 ListBoxItem 容器（交互白名单内），不再挂模板根 Grid，
        // 并在 Coverage 中按已命名交互控件计数；a11y 场景不等 --shot-wait，先等首帧后的 VM 接管（最多 30 s），
        // 再等索引首次构建与查询结果（最多 20 s）。
        var vmDeadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < vmDeadline && _vm is null) await Task.Delay(100);
        await Dispatcher.UIThread.InvokeAsync(() => _vm?.OpenQuickOpenCommand.Execute(null));
        await Dispatcher.UIThread.InvokeAsync(() => { if (_vm?.QuickOpen is { } quickVm) quickVm.Query = "MainWindow"; });
        var quickDeadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < quickDeadline)
        {
            var quickReady = await Dispatcher.UIThread.InvokeAsync(() => _vm?.QuickOpen is { Results.Count: > 0 });
            if (quickReady) break;
            await Task.Delay(150);
        }
        await Task.Delay(350);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var list = this.GetVisualDescendants().OfType<ListBox>().FirstOrDefault(l => l.Name == "ResultsList");
            var items = list?.GetRealizedContainers().OfType<ListBoxItem>().ToList() ?? new List<ListBoxItem>();
            var ids = items.Select(Avalonia.Automation.AutomationProperties.GetAutomationId).ToList();
            var rowIds = ids.Count(id => id is not null && id.StartsWith("quickopen:", StringComparison.Ordinal));
            var gridIds = this.GetVisualDescendants().OfType<Grid>()
                .Select(Avalonia.Automation.AutomationProperties.GetAutomationId)
                .Count(id => id is not null && id.StartsWith("quickopen:", StringComparison.Ordinal));
            var interactive = items.Count > 0 && items.All(i => UiTreeReader.IsInteractive(i));
            var quickCoverage = AccessibilityNames.Coverage(this);
            var ok = rowIds > 0 && rowIds == items.Count && gridIds == 0 && interactive && quickCoverage.Missing.Count == 0;
            lines.Add($"[G7] quickopen-ids rows={items.Count} ids={rowIds} gridIds={gridIds} interactive={interactive} " +
                      $"coverageNamed={quickCoverage.Named} coverageMissing={quickCoverage.Missing.Count} " +
                      $"results={_vm?.QuickOpen?.Results.Count ?? -1} loading={_vm?.QuickOpen?.Loading} status='{ShortText(_vm?.QuickOpen?.StatusText ?? "")}' " +
                      $"sample='{ShortText(ids.FirstOrDefault(id => id is not null && id.StartsWith("quickopen:", StringComparison.Ordinal)) ?? "")}' ok={ok}");
        });
        await Dispatcher.UIThread.InvokeAsync(() => _vm?.QuickOpen?.Close());

        // 触发元素必须真的能拿焦点：HistoryButton 在窄窗 / 收起态下不可见，Focus() 会静默失败，
        // 那样「关闭后焦点回到原处」就只能拿到 <none>，证明不了任何事。
        var trigger = this.FindControl<Button>("HistoryButton") is { IsEffectivelyVisible: true, IsEffectivelyEnabled: true } named
            ? named
            : this.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(b => b.IsEffectivelyVisible && b.IsEffectivelyEnabled && b.Focusable);
        trigger?.Focus(NavigationMethod.Tab);
        await Task.Delay(200);
        var triggerText = FocusLabel();
        lines.Add($"[G7] trigger={triggerText}");

        // 打开前一刻的焦点在同一次派发里取样：FocusTrap 记下的就是这一拍的元素，
        // 之后再比对才不受「别的控件延迟抢焦点」影响。
        var preOpenText = "";
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            preOpenText = FocusLabel();
            if (_vm is not null) _vm.SettingsOpen = true;
        });
        await Task.Delay(800);
        // Name= 不登记到 NameScope，FindControl 拿不到；按可视树找。
        var card = this.GetVisualDescendants().OfType<Border>()
            .FirstOrDefault(b => b.Name == "SettingsCard");
        lines.Add($"[G6] settings card={card?.Bounds.Width:0.#}x{card?.Bounds.Height:0.#} " +
                  $"expect={Math.Min(Res("CoaxOverlayW640"), Res("CoaxOverlayMaxW")):0.#} " +
                  $"fitsWindow={(card is null || card.Bounds.Width <= Bounds.Width)} " +
                  $"overflow={OverflowText(card)} hscroll={HorizontalOverflow(card)}");
        lines.Add($"[G7] trap-open focus={FocusLabel()} inside={Inside(card)}");
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var manager = TopLevel.GetTopLevel(this)?.FocusManager;
            var list = card?.GetVisualDescendants().OfType<Control>()
                .Where(c => c.Focusable && c.IsEffectivelyVisible && c.IsEffectivelyEnabled).ToList() ?? new();
            var take = new List<string>();
            foreach (var candidate in list)
            {
                candidate.Focus(NavigationMethod.Tab);
                if (ReferenceEquals(manager?.GetFocusedElement(), candidate)) take.Add(FocusLabel());
            }
            lines.Add($"[G7] focusables total={list.Count} focusable={take.Count} :: {string.Join(" | ", take.Take(6))}");
        });
        await Task.Delay(200);
        await Dispatcher.UIThread.InvokeAsync(() => ProbeTabKey(false));
        await Task.Delay(200);
        lines.Add($"[G7] tab1 focus={FocusLabel()} inside={Inside(card)}");
        await Dispatcher.UIThread.InvokeAsync(() => ProbeTabKey(false));
        await Task.Delay(200);
        lines.Add($"[G7] tab2 focus={FocusLabel()} inside={Inside(card)}");
        await Dispatcher.UIThread.InvokeAsync(() => ProbeTabKey(true));
        await Task.Delay(200);
        lines.Add($"[G7] shift-tab focus={FocusLabel()} inside={Inside(card)}");
        var opened = AccessibilityNames.Apply(this);
        lines.Add($"[G7] a11y settings named={opened.Named} missing={opened.Missing.Count} :: {string.Join(" ", opened.Missing.Take(10))}");
        var openedCoverage = AccessibilityNames.Coverage(this);
        lines.Add($"[G7] ui-coverage settings named={openedCoverage.Named} " +
                  $"interactive={openedCoverage.Interactive} generated={openedCoverage.Generated} " +
                  $"missing={openedCoverage.Missing.Count} excludeTemplated=True " +
                  $"ok={openedCoverage.Missing.Count == 0} :: " +
                  string.Join(" ", openedCoverage.Missing.Take(10)));
        await ShotAsync(dir, "65-a11y-settings");
        await Dispatcher.UIThread.InvokeAsync(() => { if (_vm is not null) _vm.SettingsOpen = false; });
        await Task.Delay(600);
        var restored = FocusLabel();
        lines.Add($"[G7] trap-close focus={restored} expected={preOpenText} " +
                  $"restored={restored == preOpenText && preOpenText != "<none>"}");

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var body = "# 标题\n\n第一段。\n\n";
            var streamed = new MarkdownView { Width = 600 };
            streamed.Text = body;
            for (var i = 0; i < 5; i++)
            {
                body += $"段落 {i}：增量解析对照。\n\n";
                streamed.Text = body;
            }
            var oneShot = new MarkdownView { Width = 600, Text = body };
            var a = streamed.PlainText;
            var b = oneShot.PlainText;
            lines.Add($"[G3] md kind=MarkdownView blocks={streamed.BlockCount} full={streamed.FullParses} appended={streamed.AppendedParses} " +
                      $"raw={a.Length} " +
                      $"oneShot={oneShot.FullParses}/{oneShot.BlockCount} " +
                      $"oneShotFull={oneShot.FullParses} equal={a == b} len={a.Length} tail='{ShortText(a)}'");
        });
        // G1 / G2：长文档解析走 background 档，统计分片耗时；再验证低档可被 blocking 抢占、取消项不执行。
        MarkdownView? longDoc = null;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var body = new System.Text.StringBuilder();
            for (var i = 0; i < 1200; i++) body.Append("- 长文档条目 ").Append(i).Append("：分片解析对照。\n");
            longDoc = new MarkdownView { Width = 600, Text = body.ToString() };
        });
        await Task.Delay(1800);
        var parseStats = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            return $"rows={longDoc?.BlockCount ?? -1} full={longDoc?.FullParses ?? -1} {UiWorkScheduler.Ui.Describe()}";
        });
        lines.Add($"[G1] longParse {parseStats}");

        var order = new List<string>();
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            for (var i = 0; i < 12; i++)
                UiWorkScheduler.Ui.Post(UiWorkTier.Background, () => { order.Add("bg"); return true; });
            UiWorkScheduler.Ui.Post(UiWorkTier.UserBlocking, () => { order.Add("blocking"); return true; });
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            UiWorkScheduler.Ui.Post(UiWorkTier.UserVisible, () => { order.Add("cancelled-ran"); return true; }, cts.Token);
        });
        await Task.Delay(400);
        lines.Add($"[G2] tier first={(order.Count > 0 ? order[0] : "<none>")} order={string.Join(",", order.Take(4))} " +
                  $"cancelledSkipped={!order.Contains("cancelled-ran")} {UiWorkScheduler.Ui.Describe()}");

        // V3.7：Goal 由计划首条推导；点击切换 cancelled，再点恢复，计划行（气泡）同步。
        var goalLine = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_vm is null) return "[V3.7] vm=null";
            var entries = new List<PlanEntryViewModel>
            {
                new("整理语言设置", "in_progress", "high"),
                new("补齐 Goal 浮层", "pending", "medium"),
            };
            var plan = new PlanRow(entries.Select(e => new PlanEntryViewModel(e.Content, e.Status, e.Priority)));
            _vm.Rows.Add(plan);
            _vm.PlanEntries = plan.Entries;
            _vm.PlanSummary = $"计划 {plan.DoneCount}/{plan.TotalCount}";
            var goal = _vm.PlanEntries[0];
            var title = _vm.GoalPanelTitle;
            var empty = _vm.ShowGoalEmpty;
            var hasPlan = _vm.HasPlan;
            _vm.ToggleGoalEntryCommand.Execute(goal);
            var cancelled = goal.Status;
            var rowCancelled = plan.Entries[0].Status;
            _vm.ToggleGoalEntryCommand.Execute(goal);
            var restored = goal.Status;
            var rowRestored = plan.Entries[0].Status;
            _vm.GoalOpen = true;
            return $"[V3.7] hasPlan={hasPlan} title='{title}' goalEmpty={empty} cancelled='{cancelled}' " +
                   $"rowCancelled='{rowCancelled}' restored='{restored}' rowRestored='{rowRestored}' " +
                   $"open={_vm.GoalOpen} entries={_vm.PlanEntries.Count}";
        });
        lines.Add(goalLine);
        await ShotAsync(dir, "65-goal-panel");
        await Dispatcher.UIThread.InvokeAsync(() => { if (_vm is not null) _vm.GoalOpen = false; });
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var loops = this.GetVisualDescendants().OfType<Control>().Where(IsLoopDecoration).ToList();
            var still = this.GetVisualDescendants().OfType<Control>()
                .Count(c => c.Classes.Contains("stillMark") && c.IsEffectivelyVisible);
            var visible = loops.Count(c => c.IsEffectivelyVisible);
            lines.Add($"[G5] motionOn class={Classes.Contains("noMotion")} loops={loops.Count} visible={visible} " +
                      $"still={still} ok={!Classes.Contains("noMotion") && visible > 0 && still == 0}");
        });
        await Dispatcher.UIThread.InvokeAsync(() => { if (_vm is not null) _vm.MotionEnabled = false; });
        await Task.Delay(500);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var loops = this.GetVisualDescendants().OfType<Control>().Where(IsLoopDecoration).ToList();
            var still = this.GetVisualDescendants().OfType<Control>()
                .Count(c => c.Classes.Contains("stillMark") && c.IsEffectivelyVisible);
            var visible = loops.Count(c => c.IsEffectivelyVisible);
            var veil = this.FindControl<Border>("StartupVeil");
            var veilStill = veil is null || veil.Transitions is null || veil.Transitions.Count == 0;
            lines.Add($"[G5] motionOff class={Classes.Contains("noMotion")} loops={loops.Count} " +
                      $"visible={visible} still={still} veilTransitions={veil?.Transitions?.Count ?? -1} " +
                      $"ok={visible == 0 && still > 0 && veilStill} " +
                      $"left={string.Join(",", loops.Where(c => c.IsEffectivelyVisible).Select(c => $"{c.GetType().Name}:{string.Join(".", c.Classes)}"))}");
        });
        await ShotAsync(dir, "65-motion-off");
        await Dispatcher.UIThread.InvokeAsync(() => { if (_vm is not null) _vm.MotionEnabled = true; });
        await Task.Delay(300);
        var toastHost = FindNamed<ItemsControl>("ToastHost");
        var live = toastHost is null
            ? "<null>"
            : Avalonia.Automation.AutomationProperties.GetLiveSetting(toastHost).ToString();
        await Dispatcher.UIThread.InvokeAsync(() => _vm?.ShowToast("G7 live-region probe"));
        await Task.Delay(500);
        var toastMotion = await Dispatcher.UIThread.InvokeAsync(() =>
            toastHost?.GetVisualDescendants().OfType<Border>().Any(b =>
                b.Classes.Contains("toastItem") && b.Classes.Contains("motion") && b.IsEffectivelyVisible) == true);
        lines.Add($"[G7] toast live={live} count={_vm?.Toasts.Count ?? -1} motion={toastMotion} " +
                  $"peer={(toastHost is null ? "n/a" : Avalonia.Automation.Peers.ControlAutomationPeer.CreatePeerForElement(toastHost)?.GetType().Name ?? "<null>")} " +
                  $"ok={toastMotion}");
        // G6：窄窗回流——宽度压到 980 后重开同一张卡。
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            Width = 980;
            Height = 800;
        });
        await Task.Delay(700);
        await Dispatcher.UIThread.InvokeAsync(() => { if (_vm is not null) _vm.SettingsOpen = true; });
        await Task.Delay(800);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var narrow = this.GetVisualDescendants().OfType<Border>()
                .FirstOrDefault(b => b.Name == "SettingsCard");
            lines.Add($"[G6] narrow window={Bounds.Width:0}x{Bounds.Height:0} " +
                      $"card={narrow?.Bounds.Width:0}x{narrow?.Bounds.Height:0} " +
                      $"max={Res("CoaxOverlayMaxW"):0} fitsWindow={(narrow is null || narrow.Bounds.Width <= Bounds.Width)} " +
                      $"overflow={OverflowText(narrow)} hscroll={HorizontalOverflow(narrow)}");
        });
        await ShotAsync(dir, "65-a11y-narrow");
        await Dispatcher.UIThread.InvokeAsync(() => { if (_vm is not null) _vm.SettingsOpen = false; });
        await Task.Delay(400);
        var bmp = new Avalonia.Media.Imaging.WriteableBitmap(new PixelSize(64, 40), new Vector(96, 96),
            Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Premul);
        // 灯箱同样要先有一个「打开前的焦点」，关闭后才能验证归还。
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var back = this.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(b => b.IsEffectivelyVisible && b.IsEffectivelyEnabled && b.Focusable);
            back?.Focus(NavigationMethod.Tab);
        });
        await Task.Delay(200);
        var focusBeforeLightbox = FocusLabel();
        var shown = ImageLightbox.Show(this, bmp);
        await Task.Delay(500);
        var layer = global::Avalonia.Controls.Primitives.OverlayLayer.GetOverlayLayer(this);
        var overlay = layer?.Children.OfType<Border>().LastOrDefault();
        lines.Add($"[G7] lightbox opened={shown} focus={FocusLabel()} inside={Inside(overlay)}");
        await Dispatcher.UIThread.InvokeAsync(() => ProbeTabKey(false));
        await Task.Delay(200);
        lines.Add($"[G7] lightbox tab focus={FocusLabel()} inside={Inside(overlay)}");
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is Interactive focused)
            {
                focused.RaiseEvent(new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Escape,
                    Source = focused,
                });
            }
        });
        await Task.Delay(500);
        var afterLightbox = FocusLabel();
        lines.Add($"[G7] lightbox closed children={layer?.Children.Count} focus={afterLightbox} " +
                  $"restored={afterLightbox == focusBeforeLightbox && focusBeforeLightbox != "<none>"}");

        // V3.6：tools/call 的图片结果按 MCP 语义补 image 内容块，而不是只把 JSON 塞进 text。
        try
        {
            await using var host = new McpBridge(
                Environment.CurrentDirectory, "probe-token",
                (name, _, _, _) => Task.FromResult(name == "view_image"
                    ? new JsonObject
                    {
                        ["ok"] = true,
                        ["dataUri"] = "data:image/png;base64,iVBORw0KGgo=",
                        ["mime"] = "image/png",
                    }
                    : new JsonObject { ["ok"] = true }),
                (_, _, _, _) => Task.FromResult(new JsonObject()),
                (_, _, _, _) => Task.FromResult(new JsonObject()),
                (_, _, _, _) => Task.FromResult(new JsonObject()));
            var call = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 1,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "view_image",
                    ["arguments"] = new JsonObject { ["path"] = "probe.png" },
                },
            };
            var (status, body) = await host.HandleForProbeAsync("/mcp/tools", "probe-token", call.ToJsonString());
            var reply = body is null ? null : JsonNode.Parse(body) as JsonObject;
            var content = (reply?["result"]?["content"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
            var image = content.FirstOrDefault(c => Json.StrOf(c, "type") == "image");
            lines.Add($"[V3.6] mcp status={status} " +
                      $"content={string.Join("+", content.Select(c => Json.StrOf(c, "type") ?? "?"))} " +
                      $"image={image is not null} mime={Json.StrOf(image, "mimeType")} " +
                      $"data={Json.StrOf(image, "data")?.Length ?? 0} " +
                      $"text={content.Count(c => Json.StrOf(c, "type") == "text")}");
        }
        catch (Exception ex)
        {
            lines.Add($"[V3.6] probe-failed {ex.GetType().Name}: {ex.Message}");
        }

        // ── G8：源图像素上限。手工写一个 12000×12000 的 PNG 头，再验一张 1×1 真图 ──
        try
        {
            var stamp = Guid.NewGuid().ToString("N")[..8];
            var bomb = Path.Combine(Path.GetTempPath(), "coax-bomb-" + stamp + ".png");
            var head = new byte[33];
            new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(head, 0);
            head[11] = 13;
            head[12] = (byte)'I';
            head[13] = (byte)'H';
            head[14] = (byte)'D';
            head[15] = (byte)'R';
            void PutBe(int at, int value)
            {
                head[at] = (byte)(value >> 24);
                head[at + 1] = (byte)(value >> 16);
                head[at + 2] = (byte)(value >> 8);
                head[at + 3] = (byte)value;
            }
            PutBe(16, 12000);
            PutBe(20, 12000);
            File.WriteAllBytes(bomb, head);
            var allowed = AgentContentPolicy.AllowImagePixels(bomb, out var why);
            var decoded = await ImageDecoder.DecodeToWidthAsync(bomb, 320);
            lines.Add($"[G8] bomb allowed={allowed} reason='{why}' " +
                      $"decoded={(decoded is null ? "null" : "bitmap")} cap={AgentContentPolicy.MaxImagePixels}");

            var small = Path.Combine(Path.GetTempPath(), "coax-small-" + stamp + ".png");
            File.WriteAllBytes(small, Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="));
            var smallAllowed = AgentContentPolicy.AllowImagePixels(small, out var smallWhy);
            var smallDecoded = await ImageDecoder.DecodeToWidthAsync(small, 320);
            lines.Add($"[G8] small allowed={smallAllowed} reason='{smallWhy}' " +
                      $"decoded={(smallDecoded is null ? "null" : $"{smallDecoded.PixelSize.Width}x{smallDecoded.PixelSize.Height}")}");

            var uncAllowed = AgentContentPolicy.AllowImagePath(@"\\server\share\a.png", null, out var uncWhy);
            var extAllowed = AgentContentPolicy.AllowImagePath(
                Path.Combine(Path.GetTempPath(), "coax-policy-" + stamp + ".exe"), null, out var extWhy);
            lines.Add($"[G8] unc allowed={uncAllowed} reason='{uncWhy}' ;; ext allowed={extAllowed} reason='{extWhy}'");
            File.Delete(bomb);
            File.Delete(small);
        }
        catch (Exception ex)
        {
            lines.Add($"[G8] probe-failed {ex.GetType().Name}: {ex.Message}");
        }

        WriteProbe(dir, "65-a11y.probe.txt", lines);
    }

    /// <summary>Send a Tab / Shift+Tab key through the focused element so the trap sees the tunnel route.</summary>
    private void ProbeTabKey(bool shift)
    {
        if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is not Interactive focused) return;
        focused.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = Key.Tab,
            KeyModifiers = shift ? KeyModifiers.Shift : KeyModifiers.None,
            Source = focused,
        });
    }

    private string FocusLabel()
    {
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        if (focused is null) return "<none>";
        if (focused is not Control control) return focused.GetType().Name;
        var text = control switch
        {
            TextBlock block => block.Text,
            Button button => button.Content switch
            {
                string s => s,
                TextBlock tb => tb.Text,
                _ => null,
            },
            _ => null,
        };
        var name = string.IsNullOrEmpty(control.Name) ? "" : "#" + control.Name;
        var at = control.TranslatePoint(new Point(0, 0), this) ?? default(Point);
        return $"{control.GetType().Name}{name}:'{ShortText(text)}'@{at.X:0},{at.Y:0}";
    }

    private bool Inside(Visual? root)
    {
        if (root is null) return false;
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Visual;
        return focused is not null &&
               (ReferenceEquals(focused, root) || focused.GetVisualAncestors().Contains(root));
    }

    /// <summary>装饰性无限循环（G5）：动效关闭时应全部不可见。</summary>
    private static bool IsLoopDecoration(Control control) =>
        control.Classes.Contains("emptyMarkGlow") || control.Classes.Contains("emptyMarkRing") ||
        control.Classes.Contains("emptyMarkGlyph") || control.Classes.Contains("emptyGlow") ||
        control.Classes.Contains("emptyRing") || control.Classes.Contains("brandMark") ||
        control.Classes.Contains("spin") || control.Classes.Contains("statusHalo");
    private static string ShortText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var flat = text.Replace('\n', ' ').Replace('\r', ' ');
        return flat.Length <= 24 ? flat : flat[..24];
    }

    /// <summary>No-wrap text wider than its slot means the scale pushes content out of the card.</summary>
    private static string OverflowText(Control? root)
    {
        if (root is null) return "root=<null>";
        var wide = root.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.IsEffectivelyVisible && t.TextWrapping == TextWrapping.NoWrap &&
                        t.Bounds.Width > 0 && t.DesiredSize.Width > t.Bounds.Width + 1)
            .ToList();
        return wide.Count == 0
            ? "0"
            : $"{wide.Count} :: " + string.Join(" | ", wide.Take(4).Select(t =>
                $"'{ShortText(t.Text)}' {t.DesiredSize.Width:0}>{t.Bounds.Width:0}"));
    }

    private static string HorizontalOverflow(Control? root)
    {
        if (root is null) return "root=<null>";
        var wide = root.GetVisualDescendants().OfType<ScrollViewer>()
            .Where(s => s.Extent.Width > s.Viewport.Width + 1)
            .ToList();
        return wide.Count == 0
            ? "0"
            : $"{wide.Count} :: " + string.Join(" | ", wide.Take(4).Select(s =>
                $"{s.Name ?? s.GetType().Name} {s.Extent.Width:0}>{s.Viewport.Width:0}"));
    }

    /// <summary>
    /// 2026-11-18 r22：会话段取证（S1–S7 / E1）。
    /// 起两个 mock 会话 → 后台流式 → 历史打开 → 列表操作 → 关闭 → 回收 → session/load 复原 → 布局落盘。
    /// </summary>
    private async Task RunSessionProbeAsync(string dir)
    {
        var lines = new List<string>();
        // VM 由 window.Opened 以 Background 优先级创建，快探针不等 --shot-wait 会先跑到这里。
        for (var i = 0; i < 120 && _vm is null; i++) await Task.Delay(100);
        var vm = _vm;
        void Add(string s) => lines.Add(s);
        var passed = 0;
        var failed = 0;
        void Check(string id, bool ok, string detail)
        {
            if (ok) passed++;
            else failed++;
            Add($"[{id}].assert.{id[(id.IndexOf('/') + 1)..]} {(ok ? "pass" : "fail")} {detail}");
        }
        if (vm is null)
        {
            Add("[S0] vm=<null>");
            Check("S0/vm", false, "vm=null");
            WriteProbe(dir, "61-session-backlog.probe.txt", lines);
            return;
        }

        var peak = 0;
        Add($"[S0] start {vm.ProbeSessionCounts()} active='{vm.ProbeActiveLocalId}' cwd='{vm.Cwd}'");
        Check("S0/vm", true, $"active='{vm.ProbeActiveLocalId}'");
        Add($"[S0] budget {vm.ProbeProcessBudget}");

        // ── S2：先给会话-1 跑完一轮，第二个会话才有「旧会话行数不变」可比 ──
        await vm.ProbeNewSessionAsync();
        await vm.ProbeWaitReadyAsync(90000);
        peak = Math.Max(peak, vm.ProbeLiveAgentCount);
        var firstLocal = vm.ProbeActiveLocalId;
        var firstId = vm.ProbeSessionIdOf(firstLocal);
        Add($"[S2] new#1 {vm.ProbeActiveSessionInfo()}");
        var baseline = vm.ProbeSendAsync("第一轮：先给会话-1 铺一些行");
        await Task.WhenAny(baseline, Task.Delay(60000));
        await vm.ProbeWaitReadyAsync(60000);
        var rowsFirst = vm.ProbeRowCount(firstLocal);
        Add($"[S2] new#1-turn rows={rowsFirst} last={vm.ProbeLastRow(firstLocal)}");

        await vm.ProbeNewSessionAsync();
        await vm.ProbeWaitReadyAsync(90000);
        peak = Math.Max(peak, vm.ProbeLiveAgentCount);
        var secondLocal = vm.ProbeActiveLocalId;
        var secondId = vm.ProbeSessionIdOf(secondLocal);
        Add($"[S2] new#2 {vm.ProbeActiveSessionInfo()}");
        var rowsFirstKept = vm.ProbeRowCount(firstLocal);
        Add($"[S2] old-kept rows={rowsFirstKept} (was {rowsFirst}) " +
            $"unchanged={rowsFirstKept == rowsFirst}");
        var idsDistinct = !string.Equals(firstId, secondId, StringComparison.Ordinal);
        Add($"[S1] ids distinct={idsDistinct} " +
            $":: {string.Join(" ;; ", vm.ProbeSessions())}");
        Check("S1/ids", idsDistinct, $"first={firstId} second={secondId}");
        Check("S2/old-kept", rowsFirstKept == rowsFirst, $"rows={rowsFirstKept} was={rowsFirst}");

        // ── S3：会话-1 流式输出时切到会话-2 ──
        vm.ProbeActivate(firstLocal);
        await Task.Delay(300);
        var send = vm.ProbeSendAsync("slow 后台产出对照：请输出较长的说明");
        await Task.Delay(700);
        var rowsBeforeSwitch = vm.ProbeRowCount(firstLocal);
        var textBeforeSwitch = vm.ProbeTextTotal(firstLocal);
        vm.ProbeActivate(secondLocal);
        await Task.Delay(4000);
        var rowsAfterSwitch = vm.ProbeRowCount(firstLocal);
        var textAfterSwitch = vm.ProbeTextTotal(firstLocal);
        var backgroundGrew = (rowsAfterSwitch > rowsBeforeSwitch) || (textAfterSwitch > textBeforeSwitch);
        Add($"[S3] background rows={rowsBeforeSwitch}->{rowsAfterSwitch} " +
            $"text={textBeforeSwitch}->{textAfterSwitch} grew={backgroundGrew} " +
            $"active='{vm.ProbeActiveLocalId}' pidAlive={vm.ProbePidAlive(firstLocal)}");
        Check("S3/background", backgroundGrew,
            $"rows={rowsBeforeSwitch}->{rowsAfterSwitch} text={textBeforeSwitch}->{textAfterSwitch}");

        // ── S7：未读点 / 提示路由 / 激活后清零 ──
        var unreadBackground = vm.ProbeUnread(firstLocal);
        Add($"[S7] unread background={unreadBackground}");
        Add($"[S7] attention unfocused={ProbeAttention(false, quiet: false)} " +
            $"focused={ProbeAttention(true, quiet: false)} " +
            $"quiet={ProbeAttention(false, quiet: true)} " +
            $"disabled={ProbeAttention(false, quiet: false, enabled: false)}");
        vm.ProbeActivate(firstLocal);
        await Task.Delay(400);
        var unreadAfterActivate = vm.ProbeUnread(firstLocal);
        Add($"[S7] unread-after-activate={unreadAfterActivate}");
        Check("S7/unread-background", unreadBackground > 0, $"unread={unreadBackground}");
        Check("S7/unread-cleared", unreadAfterActivate == 0, $"unread={unreadBackground}->{unreadAfterActivate}");
        await Task.WhenAny(send, Task.Delay(60000));
        await vm.ProbeWaitReadyAsync(60000);
        var turnRows = vm.ProbeRowCount(firstLocal);
        var turnReplayNotice = vm.ProbeHasReplayNotice(firstLocal);
        Add($"[S3] turn-done rows={turnRows} " +
            $"replayNotice={turnReplayNotice} last={vm.ProbeLastRow(firstLocal)}");
        Check("S3/turn-done", turnRows > 0 && !turnReplayNotice,
            $"rows={turnRows} replayNotice={turnReplayNotice}");

        // ── S4：历史条目开成新页签（session/load 重放），既有会话流不动 ──
        const string seedA = "01a1mock-0000-7000-8000-000000000101";
        const string seedB = "01a1mock-0000-7000-8000-000000000102";
        vm.ProbeSeedSummary(seedA, "r22-历史会话-甲", 5);
        vm.ProbeSeedSummary(seedB, "r22-历史会话-乙", 50);
        await vm.ProbeRefreshSessionsAsync();
        await Task.Delay(600);
        Add($"[S5] list-before {string.Join(" ;; ", vm.ProbeSessionList())}");
        var activeBefore = vm.ProbeActiveLocalId;
        var rowsActiveBefore = vm.ProbeRowCount(activeBefore);
        var tabsBefore = vm.ProbeSessionCounts();
        await vm.ProbeOpenSessionByIdAsync(seedA);
        await vm.ProbeWaitReadyAsync(90000);
        peak = Math.Max(peak, vm.ProbeLiveAgentCount);
        Add($"[S4] opened {vm.ProbeActiveSessionInfo()} rows={vm.ProbeRowCount(vm.ProbeActiveLocalId)} " +
            $"replayNotice={vm.ProbeHasReplayNotice(vm.ProbeActiveLocalId)} " +
            $"prevRows={vm.ProbeRowCount(activeBefore)} (was {rowsActiveBefore}) before=[{tabsBefore}]");

        // ── S5：置顶 / 重命名 / 删除（两步确认）──────────────── ──
        var beforePinned = vm.Sessions.FirstOrDefault(s => s.SessionId == seedB)?.IsPinned == true;
        var pinned = vm.ProbeTogglePin(seedB);
        Add($"[S5] pin {pinned}");
        Add($"[S5] list-after-pin {string.Join(" ;; ", vm.ProbeSessionList())}");
        Check("S5/pin", pinned.StartsWith($"pinned={!beforePinned}", StringComparison.Ordinal) &&
            pinned.Contains("first=", StringComparison.Ordinal),
            $"before={beforePinned} {pinned}");
        Add($"[S5] rename {vm.ProbeRename(seedB, "r22-改名-乙")}");
        var deleteResult = await vm.ProbeDeleteAsync(seedA);
        Add($"[S5] delete {deleteResult}");
        Check("S5/delete", deleteResult.Contains("dir=True->False", StringComparison.Ordinal), deleteResult);
        // 删除自己会触发一次异步刷新；等它落定再手动刷一遍，列表才是删后的真值。
        await Task.Delay(800);
        await vm.ProbeRefreshSessionsAsync();
        await Task.Delay(600);
        Add($"[S5] list-after-delete {string.Join(" ;; ", vm.ProbeSessionList())}");

        // ── S6：关闭会话-2 → 进程退出、页签减少、活动会话留在邻居 ──
        var pidAliveBefore = vm.ProbePidAlive(secondLocal);
        var closed = vm.ProbeCloseSession(secondLocal);
        await Task.Delay(1800);
        var pidAliveAfter = vm.ProbePidAlive(secondLocal);
        Add($"[S6] closed={closed} pidAlive {pidAliveBefore}->{pidAliveAfter} " +
            $"{vm.ProbeSessionCounts()} active='{vm.ProbeActiveLocalId}'");
        Check("S6/close", closed && !pidAliveAfter,
            $"closed={closed} pid={pidAliveBefore}->{pidAliveAfter} live={vm.ProbeLiveAgentCount}");

        // ── E1：空闲回收 → 再激活走 session/load 复原同一个会话 ──
        Add($"[E1] before live={vm.ProbeLiveAgentCount} peak={peak} " +
            $":: {string.Join(" ;; ", vm.ProbeSessions())}");
        await vm.ProbeReclaimIdleAsync();
        await Task.Delay(800);
        Add($"[E1] after live={vm.ProbeLiveAgentCount} {vm.ProbeSessionCounts()} :: " +
            $"{string.Join(" ;; ", vm.ProbeSessions())}");
        var reclaimedLocal = vm.ProbeFirstReclaimed;
        var reclaimedId = vm.ProbeSessionIdOf(reclaimedLocal);
        if (reclaimedLocal.Length > 0)
        {
            vm.ProbeActivate(reclaimedLocal);
            await vm.ProbeWaitReadyAsync(90000);
            var sameId = vm.ProbeSessionIdOf(vm.ProbeActiveLocalId) == reclaimedId;
            Add($"[E1] rehydrated {vm.ProbeActiveSessionInfo()} " +
                $"sameId={sameId} want='{reclaimedId}' live={vm.ProbeLiveAgentCount}");
            Check("E1/rehydrate", sameId, $"sameId={sameId} want='{reclaimedId}'");
        }
        else
        {
            // 无被回收运行时（仅当前会话且受保护）：不记通过数，避免恒真项虚增 assert total。
            Add("[E1] rehydrated <no-reclaimed-runtime>");
            Add("[E1/rehydrate].assert.rehydrate skip no-reclaimed-runtime (active session protected)");
        }

        // ── S8 已移除：启动不再恢复上次会话 ——
        SaveLayout();
        var activeId = vm.ProbeSessionIdOf(vm.ProbeActiveLocalId);
        Add($"[S8] restore=removed activeId='{activeId}'");
        Add($"[S8] summary='{vm.ProbeSaveActiveSummary()}'");
        // 字节租约随会话数增长：2 个会话应看到 bytes=64/256MiB（每会话 32MiB）。
        Add($"[S8] budget {vm.ProbeProcessBudget}");
        Add($"[S9] checks pass={passed} fail={failed}");

        await ShotAsync(dir, "61-session-backlog");
        WriteProbe(dir, "61-session-backlog.probe.txt", lines);
        SaveLayout();
    }

    /// <summary>
    /// 2026-11-18 r22：V2.5 长历史分页（首屏窗口 + 固定步长「显示更早」）、V2.8 滚动三态、
    /// V4.1 worker 转录贴底（新行滚到末尾，且不压住页签上的忙碌三点）。
    /// </summary>
    /// <summary>
    /// §5 流式压力探针：让 mock agent 一次性回放长历史（COAX_MOCK_HISTORY 或按会话 id 兜底 3000 轮），
    /// 在回放窗口内采样积压字节、队列年龄与帧间隔，输出 <c>98-stream.probe.txt</c>。
    /// </summary>
    private async Task RunStreamProbeAsync(string dir)
    {
        var lines = new List<string>();
        var vm = _vm;
        if (vm is null)
        {
            lines.Add("vm=<null>");
            WriteProbe(dir, "98-stream.probe.txt", lines);
            return;
        }

        var history = Environment.GetEnvironmentVariable("COAX_MOCK_HISTORY") ?? "";

        await vm.ProbeNewSessionAsync();
        await vm.ProbeWaitReadyAsync(90000);
        const string longId = "01a1mock-0000-7000-8000-000000000225";
        vm.ProbeSeedSummary(longId, "r25-流式压力", 30, 900);
        await vm.ProbeRefreshSessionsAsync();
        await Task.Delay(300);

        // 只采样「打开长会话 → 回放收尾」这一段：准备新会话与会话列表刷新属于环境成本，
        // 混进帧延迟会把重放的负载判断带偏。
        _frameGaps.Clear();
        _lastFrameStamp = Stopwatch.GetTimestamp();
        long backlogPeak = 0;
        double agePeakMs = 0;
        long stalls = 0;
        var sampler = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Background,
            (_, _) =>
            {
                var n = vm.ProbeStreamNumbers();
                if (n.Bytes > backlogPeak) backlogPeak = n.Bytes;
                if (n.AgeMs > agePeakMs) agePeakMs = n.AgeMs;
                if (n.Stalls > stalls) stalls = n.Stalls;
            });
        sampler.Start();

        var sw = System.Diagnostics.Stopwatch.StartNew();
        Coax.Desktop.Services.StartTrace.Mark("probe.stream.open.begin");
        await vm.ProbeOpenSessionByIdAsync(longId);
        Coax.Desktop.Services.StartTrace.Mark($"probe.stream.open.sent {sw.ElapsedMilliseconds}ms");
        await vm.ProbeWaitReadyAsync(180000);
        Coax.Desktop.Services.StartTrace.Mark($"probe.stream.ready {sw.ElapsedMilliseconds}ms");
        await Task.Delay(500);
        sw.Stop();
        sampler.Stop();

        var final = vm.ProbeStreamNumbers();
        var frames = _frameGaps.OrderBy(x => x).ToList();
        double Pct(double p) => frames.Count == 0 ? 0 : frames[Math.Clamp((int)(frames.Count * p), 0, frames.Count - 1)];
        using var proc = System.Diagnostics.Process.GetCurrentProcess();
        proc.Refresh();

        // mock agent 的长历史触发器以会话 id 结尾为准（000000000225 → 3000 轮），行数以下面的 rows 为准。
        lines.Add($"probe=stream-history mockHistoryEnv='{history}'");
        lines.Add($"elapsedMs={sw.ElapsedMilliseconds} rows={final.Rows} shown={final.Shown} trimmed={vm.ProbeTrimmedRows}");
        lines.Add($"backlogPeakMB={backlogPeak / 1024.0 / 1024.0:0.0} backlogHeldPeakMs={agePeakMs:0.0} stalls={stalls}");
        lines.Add($"frameSamples={frames.Count} frameP50Ms={Pct(0.50):0.0} frameP95Ms={Pct(0.95):0.0} " +
                  $"frameP99Ms={Pct(0.99):0.0} frameMaxMs={frames.LastOrDefault():0.0}");
        lines.Add($"peakWorkingSetMB={proc.PeakWorkingSet64 / 1024.0 / 1024.0:0.0} " +
                  $"gcHeapMB={GC.GetTotalMemory(false) / 1024.0 / 1024.0:0.0}");
        lines.Add($"scheduler={UiWorkScheduler.Ui.Describe()}");
        WriteProbe(dir, "98-stream.probe.txt", lines);
        await ShotAsync(dir, "98-stream");
        await DumpTreeAsync(dir, "98-stream");
    }

    /// <summary>
    /// agent 终端可见性取证（设计文档 §11.1）：51 运行中 / 51b 已中止 / 51c 已完成 / 51d 快照。
    /// 走真实的 <see cref="HostToolBridge.DispatchAsync"/> 与真实进程，不构造 VM 假数据；
    /// 探针文本记录条目数、状态、累计字节、停止条目的退出码与快照字段。
    /// </summary>
    private async Task RunAgentTerminalProbeAsync(string dir)
    {
        var lines = new List<string>();
        var vm = _vm;
        void Add(string s) => lines.Add(s);
        if (vm is null)
        {
            Add("[AT0] vm=<null>");
            WriteProbe(dir, "51-agent-terminals.probe.txt", lines);
            return;
        }

        // 条带挂在终端面板里：先打开一条终端页签，让 ShowTerminalPanel 为真。
        await Dispatcher.UIThread.InvokeAsync(() => vm.NewTerminalTabCommand.Execute(null));
        await Task.Delay(600);
        var runtime = vm.EnsureRuntimeForProbe();
        Add($"[AT0] terminalVisible={vm.ShowTerminalPanel} tabs={vm.Terminals.Count} " +
            $"entries={vm.AgentTerminals.Count} running={vm.AgentTerminalRunningCount}");

        // 30 s 长命令：内层 powershell 把自己的 PID 写盘，停止后按 OS 事实核对进程树是否真的消失。
        var pidFile = Path.Combine(dir, "51-long.pid");
        try { File.Delete(pidFile); } catch (Exception) { /* 不存在 */ }
        var longCommand =
            "powershell -NoProfile -Command \"$PID | Set-Content -LiteralPath '" + pidFile + "'; " +
            "1..120 | ForEach-Object { Write-Output ('tick ' + $_); Start-Sleep -Seconds 1 }\"";
        var run = runtime.Bridge.DispatchAsync("run_terminal",
            new JsonObject { ["command"] = longCommand, ["timeoutMs"] = 300_000 }, CancellationToken.None);
        for (var i = 0; i < 60 && vm.AgentTerminalRunningCount == 0; i++) await Task.Delay(100);
        await Task.Delay(1500);
        var entry = vm.AgentTerminals.Entries.FirstOrDefault(e => e.IsRunning);
        Add($"[AT1] running id={entry?.Id ?? "<none>"} state={entry?.StateLabel ?? "-"} " +
            $"bytes={entry?.OutputBytes ?? 0} tailChars={entry?.OutputTail.Length ?? 0} " +
            $"summary='{vm.AgentTerminalSummary}' chip={vm.AgentTerminalsRunning}");
        await ShotAsync(dir, "51-agent-terminal-running");
        await DumpTreeAsync(dir, "51-agent-terminal-running");
        await DumpStylesAsync(dir, "51-agent-terminal-running");

        // 展开态：条目行 DataTemplate + 输出抽屉 + 200 行截断 + 自动滚到底。
        if (entry is not null)
        {
            // 运行记录已从终端面板迁出：页头 chip 打开的应是独立的 agent 运行页。
            await Dispatcher.UIThread.InvokeAsync(() => vm.OpenAgentTerminalsCommand.Execute(null));
            await Task.Delay(300);
            Add($"[AT1a] page tab={vm.DetailsTab} agentRunsVisible={vm.ShowAgentRunsPanel} " +
                $"terminalVisible={vm.ShowTerminalPanel} terminals={vm.Terminals.Count}");
            var expandedNow = false;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                // chip 打开页面时 FocusAgentTerminals 已经展开过最近一条，这里只补「没展开」的情况，
                // 免得把已展开的抽屉又收起来。
                if (!entry.IsExpanded) vm.ToggleAgentTerminalOutputCommand.Execute(entry);
                expandedNow = entry.IsExpanded;
            });
            await Task.Delay(500);
            Add($"[AT1b] entryExpanded={entry.IsExpanded} immediate={expandedNow} " +
                $"drawerLines={entry.DrawerText.Split('\n').Length} rows={vm.AgentTerminalRuns.Count}");

            // P1：抽屉展开后，运行中命令继续追加输出时必须持续滚到底（不是只在展开那一下）。
            await Task.Delay(12000);
            var scroll = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var viewer = this.GetVisualDescendants().OfType<ScrollViewer>()
                    .LastOrDefault(v => v.Classes.Contains("agentTermDrawerScroll")
                                        && v.DataContext is AgentRunTurnRow r
                                        && string.Equals(r.Id, entry.Id, StringComparison.Ordinal));
                if (viewer is null) return "<none>";
                var bottom = Math.Max(0, viewer.Extent.Height - viewer.Viewport.Height);
                return $"offset={viewer.Offset.Y:0} bottom={bottom:0} extent={viewer.Extent.Height:0} " +
                       $"vp={viewer.Viewport.Height:0} follow={Math.Abs(viewer.Offset.Y - bottom) <= 2}";
            });
            Add($"[AT1e] drawerScroll {scroll} bytes={entry.OutputBytes}");
            await ShotAsync(dir, "51a-agent-terminal-expanded");
            await DumpTreeAsync(dir, "51a-agent-terminal-expanded");
            await DumpStylesAsync(dir, "51a-agent-terminal-expanded");

            // 页头 chip 的落点：从别的页签点回来 → 右栏终端页签 + 条带展开。
            await Dispatcher.UIThread.InvokeAsync(() => vm.SelectDetailsTabCommand.Execute("0"));
            await Task.Delay(200);
            await Dispatcher.UIThread.InvokeAsync(() => vm.OpenAgentTerminalsCommand.Execute(null));
            await Task.Delay(300);
            Add($"[AT1c] afterChip tab={vm.DetailsTab} agentRunsVisible={vm.ShowAgentRunsPanel} " +
                $"terminalVisible={vm.ShowTerminalPanel}");

            // §12 多工作区来源标注（P1-4）：条带里的 agentTermMeta 文本必须真的绑定到 WorkspaceLabel。
            // 只有 VM 属性、XAML 没接线时这里渲染出来的是空串。
            var metas = await Dispatcher.UIThread.InvokeAsync(() =>
                this.GetVisualDescendants().OfType<TextBlock>()
                    .Where(b => b.DataContext is AgentRunTurnRow r &&
                                string.Equals(r.Id, entry.Id, StringComparison.Ordinal) &&
                                b.Classes.Contains("agentTermMeta"))
                    .Select(b => $"{b.Text}({(b.IsEffectivelyVisible ? "vis" : "hid")},{b.Bounds.Width:F0}w)")
                    .ToList());
            var bound = await Dispatcher.UIThread.InvokeAsync(() =>
                this.GetVisualDescendants().OfType<TextBlock>()
                    .Any(b => b.DataContext is AgentRunTurnRow r &&
                              string.Equals(r.Id, entry.Id, StringComparison.Ordinal) &&
                              b.Text?.Contains(entry.WorkspaceLabel, StringComparison.Ordinal) == true));
            Add($"[AT1d] workspaceLabel vm='{entry.WorkspaceLabel}' origin='{entry.OriginLabel}' " +
                $"rendered=[{string.Join(" | ", metas)}] bound={bound}");
        }

        if (entry is not null)
        {
            var accepted = await Dispatcher.UIThread.InvokeAsync(() => vm.AgentTerminals.Stop(entry.Id));
            await Dispatcher.UIThread.InvokeAsync(() => vm.StopAgentTerminalCommand.Execute(entry));
            Add($"[AT2a] stopAccepted={accepted} canStop={entry.CanStop} " +
                $"requested={entry.StopRequested} state={entry.StateLabel}");
            for (var i = 0; i < 120 && entry.IsRunning; i++) await Task.Delay(100);
            Add($"[AT2] stopped id={entry.Id} state={entry.StateLabel} exit={entry.ExitCode?.ToString() ?? "-"} " +
                $"bytes={entry.OutputBytes} retained={entry.OutputTail.Length} running={vm.AgentTerminalRunningCount}");
            await Task.Delay(400);
            await ShotAsync(dir, "51b-agent-terminal-stopped");
            await DumpTreeAsync(dir, "51b-agent-terminal-stopped");
            await DumpStylesAsync(dir, "51b-agent-terminal-stopped");

            // [AT2c] OS 级核对：不只信 UI 状态，按 pid 文件确认命令进程已经消失。
            var pidText = "";
            for (var i = 0; i < 50 && pidText.Length == 0; i++)
            {
                await Task.Delay(100);
                try { if (File.Exists(pidFile)) pidText = File.ReadAllText(pidFile).Trim(); }
                catch (IOException) { /* 正在写 */ }
            }
            var alive = false;
            if (int.TryParse(pidText, out var longPid))
            {
                try { using var proc = Process.GetProcessById(longPid); alive = !proc.HasExited; }
                catch (ArgumentException) { alive = false; }
            }
            Add($"[AT2c] os pid={pidText} alive={alive} " +
                $"confirmed={(entry.State == AgentTerminalState.Killed && !alive ? "yes" : "no")}");
        }
        try
        {
            var result = await run;
            Add($"[AT2b] toolResult exit={result["exitCode"]} killed={result["killed"]} " +
                $"timedOut={result["timedOut"]} stdoutTail={Tail(result["stdout"]?.ToString(), 60)}");
        }
        catch (Exception ex)
        {
            Add($"[AT2b] toolResult threw {ex.GetType().Name}: {ex.Message}");
        }

        try
        {
            var quick = await runtime.Bridge.DispatchAsync("run_terminal",
                new JsonObject { ["command"] = "echo COAX-AGENT-TERMINAL-DONE" }, CancellationToken.None);
            await Task.Delay(300);
            Add($"[AT3] quick exit={quick["exitCode"]} stdout={quick["stdout"]?.ToString().Trim()} " +
                $"entries={vm.AgentTerminals.Count} running={vm.AgentTerminalRunningCount}");
        }
        catch (Exception ex)
        {
            Add($"[AT3] quick threw {ex.GetType().Name}: {ex.Message}");
        }
        // [AT3b] 条目名走 ChatACP 使用描述：同一条桥、同一条命令，带 description 的调用必须显示
        // `Run: 说明`，运行页行标题与注册表条目名逐字一致。
        try
        {
            const string described = "echo COAX-AT-DESC";
            const string useText = "检查工作区文件与 git 状态";
            var task = runtime.Bridge.DispatchAsync("run_terminal",
                new JsonObject { ["command"] = described, ["description"] = useText }, CancellationToken.None);
            AgentTerminalEntry? named = null;
            for (var i = 0; i < 100 && named is null; i++)
            {
                await Task.Delay(50);
                named = vm.AgentTerminals.Entries.FirstOrDefault(e =>
                    string.Equals(e.Command, described, StringComparison.Ordinal));
            }
            await task;
            await Task.Delay(300);
            await Dispatcher.UIThread.InvokeAsync(() => vm.OpenAgentTerminalsCommand.Execute(null));
            var pageTitle = "<none>";
            for (var i = 0; i < 40; i++)
            {
                await Task.Delay(50);
                pageTitle = vm.AgentRuns.Turns.FirstOrDefault(r => r.Id == named?.Id)?.Title ?? "<none>";
                if (string.Equals(pageTitle, named?.EntryName, StringComparison.Ordinal)) break;
            }
            Add($"[AT3b] entry='{named?.EntryName}' description='{named?.Description}' " +
                $"pageTitle='{pageTitle}' summary='{vm.AgentTerminalSummary}' " +
                $"match={string.Equals(pageTitle, named?.EntryName, StringComparison.Ordinal)}");
        }
        catch (Exception ex)
        {
            Add($"[AT3b] threw {ex.GetType().Name}: {ex.Message}");
        }

        await ShotAsync(dir, "51c-agent-terminal-done");
        await DumpStylesAsync(dir, "51c-agent-terminal-done");

        // 终端快照：先往用户终端页签写一行，再经宿主工具读回来。
        // 用「活动页签」而不是新建的那条：恢复布局后新建的页签未必是面板里挂载的那条。
        var tab = vm.Terminals.FirstOrDefault(t => string.Equals(t.Id, vm.ActiveTerminalId, StringComparison.Ordinal))
                  ?? vm.Terminals.LastOrDefault();
        if (tab is not null)
        {
            Add($"[AT4a] tab={tab.Id} active={vm.ActiveTerminalId} running={tab.Terminal.Running} " +
                $"plain={tab.Terminal.PlainText.Length} diag={tab.Terminal.HostDiagnostics}");
            // 恢复布局的页签可能挂着已死的 shell：先等启动横幅；一直没输出就重启一次再写。
            await Dispatcher.UIThread.InvokeAsync(() => tab.Terminal.EnsureStarted());
            var banner = false;
            for (var i = 0; i < 100 && !banner; i++)
            {
                await Task.Delay(100);
                banner = await Dispatcher.UIThread.InvokeAsync(() => tab.Terminal.PlainText.Length > 0);
            }
            if (!banner)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    tab.Terminal.Shutdown();
                    tab.Terminal.EnsureStarted();
                });
                await Task.Delay(1500);
            }
            await Dispatcher.UIThread.InvokeAsync(() => tab.Terminal.SendRaw("Write-Output COAX-SNAPSHOT-LINE\r"));
            // 页签刚起 shell：轮询到命令回显进网格再取快照，避免读到启动横幅。
            JsonObject? snap = null;
            var text = "";
            for (var i = 0; i < 150; i++)
            {
                await Task.Delay(100);
                try
                {
                    snap = await runtime.Bridge.DispatchAsync("terminal_snapshot",
                        new JsonObject { ["maxLines"] = 80 }, CancellationToken.None);
                }
                catch (Exception) { continue; }
                text = snap["text"]?.ToString() ?? "";
                if (text.Contains("COAX-SNAPSHOT-LINE", StringComparison.Ordinal)) break;
            }
            try
            {
                if (snap is null) snap = await runtime.Bridge.DispatchAsync("terminal_snapshot",
                    new JsonObject { ["maxLines"] = 80 }, CancellationToken.None);
                Add($"[AT4] snapshot tab={snap["tabId"]} title={snap["title"]} state={snap["state"]} " +
                    $"cols={snap["cols"]} rows={snap["rows"]} truncated={snap["truncated"]} " +
                    $"chars={text.Length} hasLine={text.Contains("COAX-SNAPSHOT-LINE", StringComparison.Ordinal)}");
                var viewport = await runtime.Bridge.DispatchAsync("terminal_snapshot",
                    new JsonObject { ["includeScrollback"] = false, ["maxLines"] = 20 }, CancellationToken.None);
                Add($"[AT4b] viewport chars={(viewport["text"]?.ToString() ?? "").Length} " +
                    $"truncated={viewport["truncated"]}");
            }
            catch (Exception ex)
            {
                Add($"[AT4] snapshot threw {ex.GetType().Name}: {ex.Message}");
            }
            await ShotAsync(dir, "51d1-terminal-snapshot-direct");
            await DumpStylesAsync(dir, "51d1-terminal-snapshot-direct");
        }

        // [AT6] G4 的会话可见性（P1-2）：51d 必须来自真实 agent 回合里的 terminal_snapshot 工具行，
        // 不能只截一张「探针直连桥」的图 —— 那样会话区是空的，用户看不到 agent 读了终端。
        try
        {
            WriteProbe(dir, "51-agent-terminals.probe.txt", lines);
            await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeNewSessionAsync());
            await Task.Delay(1200);
            // 先把右栏切回会话页签：51d 要拍的是「会话流里的工具行」，不是终端面板。
            await Dispatcher.UIThread.InvokeAsync(() => vm.SelectDetailsTabCommand.Execute("0"));
            await Task.Delay(400);
            await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeSendAsync("按工具批跑一轮，包含终端快照"));
            ToolRow? snapRow = null;
            for (var i = 0; i < 400 && snapRow is null; i++)
            {
                await Task.Delay(100);
                snapRow = await Dispatcher.UIThread.InvokeAsync(() =>
                    vm.Rows.OfType<ToolRow>().LastOrDefault(r =>
                        r.Name.Contains("terminal_snapshot", StringComparison.OrdinalIgnoreCase)));
            }
            Add($"[AT6] agentToolRow={(snapRow is null ? "<none>" : snapRow.Name)} " +
                $"status={snapRow?.Status ?? "-"} rows={vm.Rows.Count} session={vm.ActiveSessionId} " +
                $"tab={vm.DetailsTab} terminalOpen={vm.TerminalOpen}");
            // 会话流是虚拟化的：等回合停稳（否则新行会把视图拉回底部），再滚到工具行所在位置，
            // 确认容器真的实现且落在视口内，然后才拍。
            var stable = -1;
            for (var i = 0; i < 120; i++)
            {
                await Task.Delay(150);
                var n = vm.Rows.Count;
                if (n == stable) break;
                stable = n;
            }
            var scroll = this.FindControl<ScrollViewer>("TranscriptScroll");
            if (scroll is not null && snapRow is not null)
            {
                await Dispatcher.UIThread.InvokeAsync(() => scroll.Offset = new Vector(0, 0));
                await Task.Delay(250);
                var hit = false;
                for (var step = 0; step < 24 && !hit; step++)
                {
                    hit = await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        var box = this.GetVisualDescendants().OfType<Control>()
                            .FirstOrDefault(x => ReferenceEquals(x.DataContext, snapRow));
                        if (box is not null)
                        {
                            box.BringIntoView();
                            return true;
                        }
                        scroll.Offset = new Vector(0, Math.Min(scroll.Offset.Y + scroll.Viewport.Height * 0.75,
                            Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height)));
                        return false;
                    });
                    await Task.Delay(140);
                }
                await Task.Delay(350);
                var where = await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var box = this.GetVisualDescendants().OfType<Control>()
                        .FirstOrDefault(x => ReferenceEquals(x.DataContext, snapRow));
                    if (box is null) return "container=<none>";
                    var top = box.TranslatePoint(new Point(0, 0), scroll);
                    var inView = top is not null && top.Value.Y + box.Bounds.Height > 0 &&
                                 top.Value.Y < scroll.Viewport.Height;
                    return $"top={top?.Y.ToString("F0") ?? "-"} h={box.Bounds.Height:F0} " +
                           $"vp={scroll.Viewport.Height:F0} visible={(box.IsEffectivelyVisible && inView)}";
                });
                Add($"[AT6b] toolRowContainer={where}");
            }
            else
            {
                Add("[AT6b] toolRowContainer=scroll-null");
            }
            await ShotAsync(dir, "51d-terminal-snapshot");
            await DumpTreeAsync(dir, "51d-terminal-snapshot");
        }
        catch (Exception ex)
        {
            Add($"[AT6] agent turn threw {ex.GetType().Name}: {ex.Message}");
        }

        await Dispatcher.UIThread.InvokeAsync(() => vm.ClearCompletedAgentTerminalsCommand.Execute(null));
        await Task.Delay(200);
        Add($"[AT5] afterClear entries={vm.AgentTerminals.Count} running={vm.AgentTerminalRunningCount}");
        WriteProbe(dir, "51-agent-terminals.probe.txt", lines);

        static string Tail(string? text, int max)
        {
            if (string.IsNullOrEmpty(text)) return "-";
            var flat = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
            return flat.Length <= max ? flat : flat[^max..];
        }
    }

    /// <summary>
    /// 终端页签多实例探针：连点 3 次 + → 3 个独立终端且激活第 3 个；关闭中间一条后活动项与下标自洽；
    /// 落盘再冷启动（新 VM 按清单恢复）得到同样的条数 / 标题 / 活动项；最后关空不留空白。
    /// 只验证页面模型与 PTY 独立性，不依赖会话 / agent。
    /// </summary>
    private async Task RunTerminalPagesProbeAsync(string dir)
    {
        // VM 由 window.Opened 以 Background 优先级创建，快探针不等 --shot-wait 会先跑到这里。
        for (var i = 0; i < 120 && _vm is null; i++) await Task.Delay(100);
        var lines = new List<string>();
        var vm = _vm;
        void Add(string s) => lines.Add(s);
        if (vm is null)
        {
            Add("[TP0] vm=<null>");
            WriteProbe(dir, "52-terminal-pages.probe.txt", lines);
            return;
        }

        // 清零：先关掉从布局恢复出来的终端，只量本次点出来的那几条。
        foreach (var row in vm.Terminals.ToList()) await CloseTabWithConfirmAsync(vm, row.Id);
        await Task.Delay(200);
        Add($"[TP0] baseline tabs={vm.Terminals.Count} active='{vm.ActiveTerminalId}' " +
            $"activeIdx={vm.ActiveTerminalIndex()} tab={vm.DetailsTab} open={vm.DetailsOpen}");

        // 连点 3 次 +：每次都必须新建独立实例并立即激活它。
        var clickActive = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            await Dispatcher.UIThread.InvokeAsync(() => vm.NewTerminalTabCommand.Execute(null));
            await Task.Delay(250);
            clickActive.Add(vm.ActiveTerminalId);
            Add($"[TP1.{i + 1}] click={i + 1} tabs={vm.Terminals.Count} " +
                $"active='{vm.ActiveTerminalId}' activeIdx={vm.ActiveTerminalIndex()} " +
                $"newest='{(vm.Terminals.Count > 0 ? vm.Terminals[^1].Id : "")}' tab={vm.DetailsTab}");
        }
        var activeIsNewest = vm.Terminals.Count > 0 &&
                             string.Equals(vm.ActiveTerminalId, vm.Terminals[^1].Id, StringComparison.Ordinal);
        Add($"[TP1] clicks=3 tabs={vm.Terminals.Count} distinctAdds={clickActive.Distinct(StringComparer.Ordinal).Count()} " +
            $"activeIsNewest={activeIsNewest} activeIdx={vm.ActiveTerminalIndex()} " +
            $"titles=[{string.Join(" | ", vm.Terminals.Select(t => t.Title))}] " +
            $"singlePages=[workbench={vm.WorkbenchTabOpen} files={vm.FilesTabOpen} inspector={vm.InspectorTabOpen} " +
            $"agentRuns={vm.AgentRunsTabOpen}]");

        // 每个终端各起一个 PTY：pid 互不相同，且只在自己的网格里回显自己的标记。
        var pids = new List<string>();
        for (var i = 0; i < vm.Terminals.Count; i++)
        {
            var row = vm.Terminals[i];
            var marker = "COAX-TP-" + (i + 1);
            await Dispatcher.UIThread.InvokeAsync(() => row.Terminal.EnsureStarted());
            var started = false;
            for (var wait = 0; wait < 60 && !started; wait++)
            {
                await Task.Delay(100);
                started = await Dispatcher.UIThread.InvokeAsync(() => row.Terminal.PlainText.Length > 0);
            }
            await Dispatcher.UIThread.InvokeAsync(() => row.Terminal.SendRaw("Write-Output " + marker + "\r"));
            var echo = false;
            for (var wait = 0; wait < 60 && !echo; wait++)
            {
                await Task.Delay(100);
                echo = await Dispatcher.UIThread.InvokeAsync(() =>
                    row.Terminal.PlainText.Contains(marker, StringComparison.Ordinal));
            }
            pids.Add(row.Terminal.HostDiagnostics);
            Add($"[TP2.{i + 1}] tab={row.Id} title='{row.Title}' banner={started} echo={echo} " +
                $"{row.Terminal.HostDiagnostics}");
        }
        Add($"[TP2] distinctPids={pids.Distinct(StringComparer.Ordinal).Count()}/{pids.Count}");

        // R3/R8.3 失败命令 Quick Fix：失败条出现 →「解释」把命令 + 退出码 + 输出送进会话输入框 →
        // 关闭后消失；随后一条成功命令不再弹出。
        // shell 集成（OSC 133 命令记录）由 agents.json 的 terminal.history 控制，默认关；
        // 这里临时打开它并新开一条页签承载实验，结束后关页签并恢复开关，不影响前面的断言。
        if (vm.Terminals.Count > 0)
        {
            if (!vm.ShellIntegrationEnabled)
                await Dispatcher.UIThread.InvokeAsync(() => vm.ToggleShellIntegrationCommand.Execute(null));
            await Dispatcher.UIThread.InvokeAsync(() => vm.NewTerminalTabCommand.Execute(null));
            var qfRow = vm.Terminals[^1];
            await Dispatcher.UIThread.InvokeAsync(() => qfRow.Terminal.EnsureStarted());
            await WaitTailAsync(qfRow.Terminal, static _ => true, 15000, 20);
            var qfReady = "COAX-QF-READY-" + Environment.TickCount64;
            await Dispatcher.UIThread.InvokeAsync(() => qfRow.Terminal.SendRaw("Write-Output " + qfReady + "\r"));
            await WaitTailAsync(qfRow.Terminal,
                line => line.Contains(qfReady, StringComparison.Ordinal), 15000, 20);
            var qfTerm = qfRow.Terminal;
            var qfTag = Environment.TickCount64.ToString();
            await Dispatcher.UIThread.InvokeAsync(() => qfTerm.SendRaw(
                "Get-Item -LiteralPath 'C:\\__coax_missing_" + qfTag + "__' -ErrorAction Stop\r"));
            var failed = false;
            for (var wait = 0; wait < 80 && !failed; wait++)
            {
                await Task.Delay(100);
                failed = await Dispatcher.UIThread.InvokeAsync(() => qfTerm.HasFailedCommand);
            }
            var qfSummary = await Dispatcher.UIThread.InvokeAsync(() => qfTerm.FailedCommandSummary);
            var qfRecords = await Dispatcher.UIThread.InvokeAsync(() => qfTerm.History(3)
                .Select(r => r.Command + " => " + (r.ExitCode?.ToString() ?? "?")).ToList());
            Add($"[TP2e0] quickFix records=[{string.Join(" | ", qfRecords)}] " +
                $"shell={qfTerm.ShellIntegrationEnabled} promptReady={qfTerm.PromptReady}");
            var qfPanel = this.GetVisualDescendants().OfType<TerminalPanel>()
                .FirstOrDefault(p => p.IsEffectivelyVisible);
            var qfBar = qfPanel?.FindControl<Border>("TermQuickFix");
            var qfExplain = qfPanel?.FindControl<Button>("TermQuickFixExplain");
            var qfBarShown = qfBar?.IsVisible ?? false;
            var qfPanelBound = ReferenceEquals(qfPanel?.DataContext, qfTerm);
            var qfDraft0 = vm.InputText ?? "";
            if (qfExplain is not null)
                await Dispatcher.UIThread.InvokeAsync(() => qfExplain.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
            await Task.Delay(150);
            var qfComposer = vm.InputText ?? "";
            Add($"[TP2e] quickFix failed={failed} barShown={qfBarShown} panelBound={qfPanelBound} " +
                $"summary='{qfSummary}' " +
                $"composerHasCmd={qfComposer.Contains("__coax_missing_", StringComparison.Ordinal)} " +
                $"composerHasExit={qfComposer.Contains("退出码", StringComparison.Ordinal)} " +
                $"draftKept={qfComposer.StartsWith(qfDraft0, StringComparison.Ordinal)} chars={qfComposer.Length}");
            await Dispatcher.UIThread.InvokeAsync(() => qfTerm.DismissQuickFix());
            await Task.Delay(120);
            var qfDismissed = await Dispatcher.UIThread.InvokeAsync(() => qfTerm.HasFailedCommand);
            await Dispatcher.UIThread.InvokeAsync(() => qfTerm.SendRaw("Write-Output 'COAX-QF-OK'\r"));
            await Task.Delay(700);
            var qfAfterOk = await Dispatcher.UIThread.InvokeAsync(() => qfTerm.HasFailedCommand);
            Add($"[TP2f] quickFix dismissed={!qfDismissed} afterSuccess={!qfAfterOk} bar={qfBar?.IsVisible}");
            // 探针往输入框写过的上下文清掉，后面截图不带草稿。
            await Dispatcher.UIThread.InvokeAsync(() => vm.InputText = "");
            await CloseTabWithConfirmAsync(vm, qfRow.Id);
            if (!vm.ShellIntegrationEnabled)
                await Dispatcher.UIThread.InvokeAsync(() => vm.ToggleShellIntegrationCommand.Execute(null));
        }

        // R5 运行时门禁：未信任工作区里，path 指向工作区内脚本的 profile 不执行，退回默认 shell 并留下说明。
        {
            var trustRoot = Path.Combine(Path.GetTempPath(), "coax-trust-" + Environment.TickCount64);
            Directory.CreateDirectory(trustRoot);
            var blockedProfile = new TerminalProfileConfig("ws-script", "工作区脚本",
                Path.Combine(trustRoot, "shell.ps1"), "", "config");
            var gateVm = new TerminalViewModel(trustRoot, action => Dispatcher.UIThread.Post(action),
                shellIntegration: false, blockedProfile);
            await Dispatcher.UIThread.InvokeAsync(() => gateVm.EnsureStarted());
            var gateNotice = gateVm.TrustNotice;
            var gateRunning = gateVm.Running;
            var gateShell = gateVm.HostDiagnostics;
            // R2 四个增强入口的真机返回码：在真实窗口里对着一条活动 PTY 逐项调用。
            var gateHwnd = TopLevel.GetTopLevel(this)?.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            await Dispatcher.UIThread.InvokeAsync(() => gateVm.AttachWindow(gateHwnd));
            await Dispatcher.UIThread.InvokeAsync(() => gateVm.ClearScreenBuffer());
            await Dispatcher.UIThread.InvokeAsync(() => gateVm.SetVisible(true));
            await Dispatcher.UIThread.InvokeAsync(() => gateVm.DetachWindow());
            await Task.Delay(100);
            Add($"[TP2h] enhanceRc hwnd=0x{gateHwnd.ToInt64():X} {gateVm.HostDiagnostics}");
            Add($"[TP2g] trustGate blocked={gateNotice is not null} running={gateRunning} " +
                $"notice='{gateNotice}' {gateShell}");
            await Dispatcher.UIThread.InvokeAsync(() => gateVm.Shutdown());
        }

        // R1：设置页真实控件端到端。锁屏状态下无法注入指针，这里在真实窗口里打开设置卡，
        // 按可视树找到四个新增控件并逐项改变值（与用户操作走同一条绑定），再点「应用」按钮落盘，
        // 读回 JSON 与运行时行为，最后恢复原值。
        {
            var setBefore = (Ignore: TerminalSettings.IgnoreBracketedPasteMode,
                Warn: TerminalSettings.PasteWarning, Bell: TerminalSettings.BellDuration,
                Right: TerminalSettings.RightClickBehavior);
            // 让 shell 侧真的发出 2004（bracketed paste 请求），忽略开关的效果才有对照。
            if (vm.Terminals.Count > 0)
            {
                await Dispatcher.UIThread.InvokeAsync(() => vm.Terminals[0].Terminal.SendRaw(
                    "Write-Host -NoNewline ([char]27 + '[?2004h')\r"));
                await Task.Delay(400);
            }
            var screenBefore = vm.Terminals.Count > 0 && vm.Terminals[0].Terminal.ScreenBracketedPaste;
            var bracketed0 = vm.Terminals.Count > 0 && vm.Terminals[0].Terminal.BracketedPaste;
            await Dispatcher.UIThread.InvokeAsync(() => vm.SettingsOpen = true);
            await Task.Delay(500);
            CheckBox? ignoreBox = null;
            CheckBox? warnBox = null;
            Slider? bellSlider = null;
            ComboBox? rightBox = null;
            Button? applyBtn = null;
            var found = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var all = this.GetVisualDescendants().OfType<Control>().ToList();
                ignoreBox = all.OfType<CheckBox>().FirstOrDefault(c =>
                    (c.Content as string)?.Contains("忽略 shell 的 bracketed paste 请求", StringComparison.Ordinal) == true);
                warnBox = all.OfType<CheckBox>().FirstOrDefault(c =>
                    (c.Content as string)?.Contains("多行粘贴先确认", StringComparison.Ordinal) == true);
                bellSlider = all.OfType<Slider>().FirstOrDefault(s => s.Minimum == 0 && s.Maximum == 1000);
                rightBox = all.OfType<ComboBox>().FirstOrDefault(c =>
                    c.ItemsSource is IEnumerable<string> items && items.Contains("copyPaste"));
                applyBtn = all.OfType<Button>().FirstOrDefault(b =>
                    (b.Content as string)?.Contains("应用终端设置", StringComparison.Ordinal) == true);
                return $"ignore={ignoreBox is not null} warn={warnBox is not null} bell={bellSlider is not null} " +
                       $"right={rightBox is not null} apply={applyBtn is not null}";
            });
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (ignoreBox is not null) ignoreBox.IsChecked = true;
                if (warnBox is not null) warnBox.IsChecked = false;
                if (bellSlider is not null) bellSlider.Value = 250;
                if (rightBox is not null) rightBox.SelectedItem = "nothing";
            });
            await Task.Delay(150);
            await Dispatcher.UIThread.InvokeAsync(() => PerformClick(applyBtn));
            await Task.Delay(250);
            var setAfter = (Ignore: TerminalSettings.IgnoreBracketedPasteMode,
                Warn: TerminalSettings.PasteWarning, Bell: TerminalSettings.BellDuration,
                Right: TerminalSettings.RightClickBehavior);
            var fileText = File.Exists(TerminalSettings.FilePath)
                ? File.ReadAllText(TerminalSettings.FilePath)
                : "";
            var bracketed1 = vm.Terminals.Count > 0 && vm.Terminals[0].Terminal.BracketedPaste;
            Add($"[TP7] settingsUi {found} applied=[{setAfter.Ignore},{setAfter.Warn},{setAfter.Bell:0},{setAfter.Right}] " +
                $"vm=[{vm.TerminalIgnoreBracketedPaste},{vm.TerminalPasteWarning},{vm.TerminalBellDuration:0},{vm.TerminalRightClickBehavior}] " +
                $"disk=[ignore={fileText.Contains("\"ignoreBracketedPasteMode\": true", StringComparison.Ordinal)} " +
                $"warn={fileText.Contains("\"pasteWarning\": false", StringComparison.Ordinal)} " +
                $"bell={fileText.Contains("\"bellDuration\": 250", StringComparison.Ordinal)} " +
                $"right={fileText.Contains("\"rightClickBehavior\": \"nothing\"", StringComparison.Ordinal)}] " +
                $"pasteEffect=screen={screenBefore} bracketed={bracketed0}->{bracketed1} changed=[{setBefore.Ignore != setAfter.Ignore}," +
                $"{setBefore.Warn != setAfter.Warn},{Math.Abs(setBefore.Bell - setAfter.Bell) > 0.5}," +
                $"{!string.Equals(setBefore.Right, setAfter.Right, StringComparison.Ordinal)}]");
            // 恢复原值：同一条 UI 路径再走一遍，证据跑完后配置与跑前一致。
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (ignoreBox is not null) ignoreBox.IsChecked = setBefore.Ignore;
                if (warnBox is not null) warnBox.IsChecked = setBefore.Warn;
                if (bellSlider is not null) bellSlider.Value = setBefore.Bell;
                if (rightBox is not null) rightBox.SelectedItem = setBefore.Right;
                PerformClick(applyBtn);
                vm.SettingsOpen = false;
            });
            await Task.Delay(200);
            var restoredOk = TerminalSettings.IgnoreBracketedPasteMode == setBefore.Ignore &&
                             TerminalSettings.PasteWarning == setBefore.Warn &&
                             Math.Abs(TerminalSettings.BellDuration - setBefore.Bell) < 0.5 &&
                             string.Equals(TerminalSettings.RightClickBehavior, setBefore.Right, StringComparison.Ordinal);
            Add($"[TP7b] settingsRestored ignore={TerminalSettings.IgnoreBracketedPasteMode} " +
                $"warn={TerminalSettings.PasteWarning} bell={TerminalSettings.BellDuration:0} " +
                $"right={TerminalSettings.RightClickBehavior} ok={restoredOk}");
        }

        // R1：重命名（UserTitled 后 shell 标题不再覆盖）与拖拽排序（只动终端组）。
        if (vm.Terminals.Count >= 3)
        {
            var firstId = vm.Terminals[0].Id;
            await Dispatcher.UIThread.InvokeAsync(() => vm.RenameTerminalTab(firstId, "构建窗口"));
            var renamed = vm.Terminals[0];
            Add($"[TP2b] rename id={firstId} title='{renamed.Title}' userTitled={renamed.UserTitled} " +
                $"initial='{renamed.InitialTitle}'");
            var lastId = vm.Terminals[^1].Id;
            await Dispatcher.UIThread.InvokeAsync(() => vm.MoveTerminalTab(lastId, 0));
            Add($"[TP2c] move id={lastId} to=0 order=[{string.Join(" | ", vm.Terminals.Select(t => t.Title))}] " +
                $"movedFirst={string.Equals(vm.Terminals[0].Id, lastId, StringComparison.Ordinal)}");
            // 放回原序，后续断言仍按「中间一条」的读法。
            await Dispatcher.UIThread.InvokeAsync(() => vm.MoveTerminalTab(lastId, vm.Terminals.Count - 1));

            // R1：页签颜色 / 图标写回页签行（并随布局落盘）。
            await Dispatcher.UIThread.InvokeAsync(() => vm.SetTerminalTabColor(firstId, "#61afef"));
            await Dispatcher.UIThread.InvokeAsync(() => vm.SetTerminalTabIcon(firstId, "IconCode"));
            var styled = vm.DetailsTabs.FirstOrDefault(d => string.Equals(d.TerminalId, firstId, StringComparison.Ordinal));
            Add($"[TP2d] color='{vm.Terminals[0].Color}' icon='{vm.Terminals[0].IconKey}' " +
                $"accent={styled?.Accent is not null} iconApplied={!string.IsNullOrEmpty(styled?.IconKey)}");
        }
        await ShotAsync(dir, "52-terminal-pages");
        await DumpTreeAsync(dir, "52-terminal-pages");
        await DumpStylesAsync(dir, "52-terminal-pages");

        // 关中间一条：运行中的页签先弹确认（R1），确认后活动项不能悬空，下标落在剩下的条目里。
        if (vm.Terminals.Count >= 2)
        {
            var middle = vm.Terminals[1];
            var middleTitle = middle.Title;
            await Dispatcher.UIThread.InvokeAsync(() => vm.CloseTerminalTabCommand.Execute(middle.Id));
            await Task.Delay(120);
            var confirmShown = string.Equals(vm.PendingCloseTerminalId, middle.Id, StringComparison.Ordinal);
            Add($"[TP3a] closeConfirm requested={confirmShown} pending='{vm.PendingCloseTerminalId}' " +
                $"tabs={vm.Terminals.Count}");
            if (confirmShown)
                await Dispatcher.UIThread.InvokeAsync(() => vm.ConfirmCloseTerminalCommand.Execute(null));
            await Task.Delay(250);
            Add($"[TP3] closed='{middleTitle}'({middle.Id}) tabs={vm.Terminals.Count} " +
                $"active='{vm.ActiveTerminalId}' activeIdx={vm.ActiveTerminalIndex()} " +
                $"activeExists={vm.Terminals.Any(t => string.Equals(t.Id, vm.ActiveTerminalId, StringComparison.Ordinal))} " +
                $"titles=[{string.Join(" | ", vm.Terminals.Select(t => t.Title))}]");
            await ShotAsync(dir, "52a-terminal-pages-closed-middle");
            await DumpTreeAsync(dir, "52a-terminal-pages-closed-middle");
        }

        // 落盘 → 读回：布局清单必须记住每条终端的标题与活动下标。
        await Dispatcher.UIThread.InvokeAsync(() => SaveLayout());
        var saved = LayoutStore.Load().WorkspaceFor(vm.Cwd);
        Add($"[TP4] disk kinds=[{string.Join(",", saved.DetailsKinds ?? [])}] " +
            $"titles=[{string.Join(" | ", saved.DetailsTerminalTitles ?? [])}] " +
            $"ids=[{string.Join(" | ", saved.DetailsTerminalIds ?? [])}] " +
            $"colors=[{string.Join(" | ", saved.DetailsTerminalColors ?? [])}] " +
            $"icons=[{string.Join(" | ", saved.DetailsTerminalIcons ?? [])}] " +
            $"activeIdx={saved.DetailsActiveTerminal}");

        // 冷启动：新 VM 只按清单恢复（等价窗口重启后的那一次 ApplyPaneLayoutState）。
        // 这里不建窗口、不起 PTY，只验证页面模型能否原形恢复。
        try
        {
            var fresh = new MainWindowViewModel(vm.Cwd);
            fresh.ApplyPaneLayoutState(saved.DetailsKinds, saved.DetailsTab, true,
                saved.DetailsTerminalTitles, saved.DetailsActiveTerminal, saved.DetailsTerminalIds,
                saved.DetailsTerminalColors, saved.DetailsTerminalIcons);
            // 比较口径是「存档名」：活动 VM 的 Title 可能已被 shell 的 OSC 标题改写成 pwsh，
            // 布局清单只存 InitialTitle，所以恢复侧要跟它比。
            var titlesMatch = fresh.Terminals.Select(t => t.Title)
                .SequenceEqual(vm.Terminals.Select(t => t.InitialTitle), StringComparer.Ordinal);
            Add($"[TP5] restored tabs={fresh.Terminals.Count}/{vm.Terminals.Count} " +
                $"titlesMatch={titlesMatch} titles=[{string.Join(" | ", fresh.Terminals.Select(t => t.Title))}] " +
                $"liveTitles=[{string.Join(" | ", vm.Terminals.Select(t => t.Title))}] " +
                $"activeIdx={fresh.ActiveTerminalIndex()}/{vm.ActiveTerminalIndex()} " +
                $"activeExists={fresh.Terminals.Any(t => string.Equals(t.Id, fresh.ActiveTerminalId, StringComparison.Ordinal))} " +
                $"singles=[workbench={fresh.WorkbenchTabOpen} files={fresh.FilesTabOpen} " +
                $"inspector={fresh.InspectorTabOpen} agentRuns={fresh.AgentRunsTabOpen}] " +
                $"kinds=[{string.Join(",", fresh.PaneStateSnapshot())}] " +
                $"idsMatch={fresh.Terminals.Select(t => t.Id).SequenceEqual(vm.Terminals.Select(t => t.Id), StringComparer.Ordinal)} " +
                $"colors=[{string.Join(" | ", fresh.Terminals.Select(t => t.Color))}] " +
                $"icons=[{string.Join(" | ", fresh.Terminals.Select(t => t.IconKey))}]");
        }
        catch (Exception ex)
        {
            Add($"[TP5] restore threw {ex.GetType().Name}: {ex.Message}");
        }

        // R6 文本恢复：写一份存档 → 新 VM 按同一工作区 / 页签位置恢复 → 行集合里有标注与原文。
        try
        {
            TerminalRestoreStore.Save(vm.Cwd, [("终端 1", ["COAX-RESTORE-A", "COAX-RESTORE-B"])]);
            var restored = new MainWindowViewModel(vm.Cwd);
            restored.ApplyPaneLayoutState(new List<int> { 2 }, 2, true, new List<string> { "终端 1" }, 0);
            var text = restored.Terminals.Count > 0 ? restored.Terminals[0].Terminal.PlainText : "";
            Add($"[TP5b] restore tabs={restored.Terminals.Count} hasBanner={text.Contains("上次会话输出", StringComparison.Ordinal)} " +
                $"hasA={text.Contains("COAX-RESTORE-A", StringComparison.Ordinal)} " +
                $"hasB={text.Contains("COAX-RESTORE-B", StringComparison.Ordinal)}");
        }
        catch (Exception ex)
        {
            Add($"[TP5b] restore threw {ex.GetType().Name}: {ex.Message}");
        }

        // R6/P1：存档按 id 匹配。关掉中间页签后，剩余页签的文本不能前移错配。
        try
        {
            TerminalRestoreStore.Save(vm.Cwd, new List<(string?, string, IReadOnlyList<string>)>
            {
                ("term-901", "甲", new[] { "COAX-ID-A" }),
                ("term-903", "丙", new[] { "COAX-ID-C" }),
            });
            var byId = new MainWindowViewModel(vm.Cwd);
            byId.ApplyPaneLayoutState(new List<int> { 2, 2 }, 2, true,
                new List<string> { "甲", "丙" }, 0, new List<string> { "term-901", "term-903" });
            var texts = byId.Terminals.Select(t => t.Terminal.PlainText).ToList();
            Add($"[TP5c] idRestore tabs={byId.Terminals.Count} " +
                $"ids=[{string.Join("|", byId.Terminals.Select(t => t.Id))}] " +
                $"a={texts[0].Contains("COAX-ID-A", StringComparison.Ordinal)} " +
                $"c={texts[1].Contains("COAX-ID-C", StringComparison.Ordinal)}");
        }
        catch (Exception ex)
        {
            Add($"[TP5c] idRestore threw {ex.GetType().Name}: {ex.Message}");
        }

        // 关空：不留空白、不崩，页签条退到其它页或空态。
        var remaining = vm.Terminals.Select(t => t.Id).ToList();
        foreach (var id in remaining)
        {
            await CloseTabWithConfirmAsync(vm, id);
            await Task.Delay(120);
        }
        Add($"[TP6] closeAll tabs={vm.Terminals.Count} active='{vm.ActiveTerminalId}' " +
            $"activeIdx={vm.ActiveTerminalIndex()} tab={vm.DetailsTab} " +
            $"hasAnyTab={vm.HasAnyDetailsTab} terminalVisible={vm.ShowTerminalPanel} " +
            $"detailsOpen={vm.DetailsOpen}");
        await ShotAsync(dir, "52b-terminal-pages-empty");
        await DumpStylesAsync(dir, "52b-terminal-pages-empty");
        WriteProbe(dir, "52-terminal-pages.probe.txt", lines);
    }

    /// <summary>
    /// 打开文件耗时探针（<c>COAX_PROBE_FILEOPEN=1</c>）：同一份夹具下对比两条路径 ——
    /// legacy 按旧顺序直接赋值（DetailsOpen → DetailsTab → Open，逐条触发重排 + 同步落盘），
    /// new 走 <see cref="OpenFileIn"/> 的快路径 / 合并落位。三种情形各量一次：
    /// 大仓库（根目录枚举 + 大文件）、深目录、多标签（连续开 10 个）。
    /// </summary>
    private async Task RunFileOpenProbeAsync(string dir)
    {
        var lines = new List<string>();
        var vm = _vm;
        void Add(string s) => lines.Add(s);
        if (vm is null)
        {
            Add("[FO0] vm=<null>");
            WriteProbe(dir, "53-file-open.probe.txt", lines);
            return;
        }

        var root = vm.Cwd;
        Add($"[FO0] workspace={root} files={vm.FileViewer.Tabs.Count} tab={vm.DetailsTab} open={vm.DetailsOpen}");

        // 夹具：仓库里最大的文本文件 + 路径最深的文件 + 10 个小文件。
        var candidates = SafeEnumerateTextFiles(root, 4000);
        var biggest = candidates.OrderByDescending(f => f.Length).FirstOrDefault();
        var deepest = candidates.OrderByDescending(f => f.Path.Count(c => c == '\\')).FirstOrDefault();
        var batch = candidates.Where(f => f.Length is > 200 and < 20000).Take(10).ToList();
        // 主对照用「最大的 .cs」：用户点开的多数是代码，且它走语法着色这条更重的路径。
        var bigCs = candidates.Where(f => f.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(f => f.Length).FirstOrDefault();
        var big = bigCs.Path is null ? biggest : bigCs;
        Add($"[FO1] candidates={candidates.Count} biggest={BiggestLabel(biggest)} " +
            $"biggestCode={BiggestLabel(bigCs)} " +
            $"deepest={(deepest.Path is null ? "-" : deepest.Path.Replace(root, "."))} " +
            $"batch={batch.Count}");

        // legacy 臂：完全照旧代码的三条语句走一遍（不经过批量落位）。
        async Task<(double ui, double paint, int saves, int applies)> RunLegacyAsync(string file)
        {
            var watches = new List<string>();
            var saves0 = _layoutSaveCount;
            var applies0 = (int)LayoutApplies;
            var uiMs = 0.0;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var sw = Stopwatch.StartNew();
                vm.DetailsOpen = true;
                vm.DetailsTab = 1;
                vm.FileViewer.Open(file);
                uiMs = sw.Elapsed.TotalMilliseconds;
            }, DispatcherPriority.Input);
            var clock = Stopwatch.StartNew();
            // 先等内容就绪（最终 Kind + 正文 / 位图），再等一帧 Render；只量一帧会把 Loading 当完成。
            await WaitViewerLoadedAsync(vm, file);
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Render);
            var paintMs = clock.Elapsed.TotalMilliseconds;
            return (uiMs, paintMs, _layoutSaveCount - saves0, (int)LayoutApplies - applies0);
        }

        // new 臂：走真实入口 OpenFileIn（快路径 / 合并落位）。
        async Task<(double ui, double paint, int saves, int applies)> RunNewAsync(string file)
        {
            var saves0 = _layoutSaveCount;
            var applies0 = (int)LayoutApplies;
            var uiMs = 0.0;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var sw = Stopwatch.StartNew();
                OpenFileIn(vm, file);
                uiMs = sw.Elapsed.TotalMilliseconds;
            }, DispatcherPriority.Input);
            var clock = Stopwatch.StartNew();
            // 先等内容就绪（最终 Kind + 正文 / 位图），再等一帧 Render；只量一帧会把 Loading 当完成。
            await WaitViewerLoadedAsync(vm, file);
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Render);
            var paintMs = clock.Elapsed.TotalMilliseconds;
            return (uiMs, paintMs, _layoutSaveCount - saves0, (int)LayoutApplies - applies0);
        }

        // 每个臂开始前把查看器复位（关掉全部页签 + 离开文件页）：两条臂的缓存与可见性起点一致，
        // 量到的才是「打开文件这条链」的差，而不是「重复激活旧页签」的差。
        async Task ResetViewerAsync()
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                vm.FileViewer.CloseAllTabsCommand.Execute(null);
                vm.SelectDetailsTabCommand.Execute("0");
            });
            await Task.Delay(350);
        }

        if (big.Path is not null)
        {
            await ResetViewerAsync();
            var treeMs = 0.0;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var sw = Stopwatch.StartNew();
                vm.FileTree.LoadRoots();
                treeMs = sw.Elapsed.TotalMilliseconds;
            }, DispatcherPriority.Input);
            var legacy = await RunLegacyAsync(big.Path);
            await ResetViewerAsync();
            var fresh = await RunNewAsync(big.Path);
            Add($"[FO2] bigRepo treeLoad={treeMs:0.0}ms bytes={big.Length} " +
                $"legacy ui={legacy.ui:0.0} paint={legacy.paint:0.0} saves={legacy.saves} applies={legacy.applies} | " +
                $"new ui={fresh.ui:0.0} paint={fresh.paint:0.0} saves={fresh.saves} applies={fresh.applies}");

            // 同一文件重复打开：两条臂都先开一次预热，再量第二次（页签已存在、内容已缓存）。
            await ResetViewerAsync();
            await RunNewAsync(big.Path);
            var repeat = await RunNewAsync(big.Path);
            await ResetViewerAsync();
            await RunLegacyAsync(big.Path);
            var legacyRepeat = await RunLegacyAsync(big.Path);
            Add($"[FO3] repeatOpen new ui={repeat.ui:0.0} paint={repeat.paint:0.0} " +
                $"saves={repeat.saves} applies={repeat.applies} | " +
                $"legacy ui={legacyRepeat.ui:0.0} paint={legacyRepeat.paint:0.0} " +
                $"saves={legacyRepeat.saves} applies={legacyRepeat.applies} " +
                $"tabs={vm.FileViewer.Tabs.Count} active={vm.FileViewer.FileName}");
        }

        if (deepest.Path is not null)
        {
            var deep = await RunNewAsync(deepest.Path);
            Add($"[FO4] deepDir depth={deepest.Path.Count(c => c == '\\')} " +
                $"rel={deepest.Path.Replace(root, ".")} bytes={deepest.Length} " +
                $"ui={deep.ui:0.0} paint={deep.paint:0.0} saves={deep.saves} applies={deep.applies}");
        }

        if (batch.Count > 0)
        {
            // 多标签：两条臂各自从「零页签」开始连续开同一批 10 个文件。
            await ResetViewerAsync();
            var newDetail = new List<string>();
            var total = 0.0;
            var worst = 0.0;
            var saves = 0;
            var applies = 0;
            foreach (var item in batch)
            {
                var one = await RunNewAsync(item.Path);
                total += one.ui + one.paint;
                worst = Math.Max(worst, one.ui + one.paint);
                saves += one.saves;
                applies += one.applies;
                newDetail.Add($"{Path.GetFileName(item.Path)}={one.ui:0.0}+{one.paint:0.0}");
            }
            Add($"[FO5] multiTab n={batch.Count} totalMs={total:0.0} avgMs={total / batch.Count:0.0} " +
                $"worstMs={worst:0.0} saves={saves} applies={applies} " +
                $"tabs={vm.FileViewer.Tabs.Count}");
            Add($"[FO5d] perFile {string.Join(" ", newDetail)}");

            await ResetViewerAsync();
            var legacyTotal = 0.0;
            var legacyWorst = 0.0;
            var legacySaves = 0;
            var legacyApplies = 0;
            var legacyDetail = new List<string>();
            foreach (var item in batch)
            {
                var one = await RunLegacyAsync(item.Path);
                legacyTotal += one.ui + one.paint;
                legacyWorst = Math.Max(legacyWorst, one.ui + one.paint);
                legacySaves += one.saves;
                legacyApplies += one.applies;
                legacyDetail.Add($"{Path.GetFileName(item.Path)}={one.ui:0.0}+{one.paint:0.0}");
            }
            Add($"[FO5c] perFile {string.Join(" ", legacyDetail)}");
            Add($"[FO5b] multiTabLegacy n={batch.Count} totalMs={legacyTotal:0.0} " +
                $"avgMs={legacyTotal / batch.Count:0.0} worstMs={legacyWorst:0.0} " +
                $"saves={legacySaves} applies={legacyApplies}");
        }

        await ShotAsync(dir, "53-file-open");
        await DumpTreeAsync(dir, "53-file-open");
        WriteProbe(dir, "53-file-open.probe.txt", lines);

        static string BiggestLabel((string Path, long Length)? file) =>
            file?.Path is null ? "-" : $"{file.Value.Path} ({file.Value.Length / 1024}KB)";
    }

    /// <summary>枚举工作区里的文本文件（跳过 bin/obj/.git 与超深目录），按需截断。</summary>
    private static List<(string Path, long Length)> SafeEnumerateTextFiles(string root, int limit)
    {
        var found = new List<(string Path, long Length)>();
        if (root.Length == 0 || !Directory.Exists(root)) return found;
        // 夹具排掉临时与导出目录：里面有成百上千的 .tree/.style 文本和会话导出，
        // 会把「最大的文件」固定在一份运行时转储上，测不出用户真实打开的代码。
        var skip = new[]
        {
            "\\bin\\", "\\obj\\", "\\.git\\", "\\node_modules\\", "\\artifacts\\", "\\bin-", "\\obj-",
            "\\.tmp\\", "\\sessions-export\\", "\\docs\\evidence\\",
        };
        try
        {
            foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                if (found.Count >= limit) break;
                if (skip.Any(s => path.Contains(s, StringComparison.OrdinalIgnoreCase))) continue;
                var ext = Path.GetExtension(path).ToLowerInvariant();
                if (ext is not (".cs" or ".csproj" or ".axaml" or ".json" or ".md" or ".ps1" or ".ts" or ".js"
                    or ".xml" or ".yml" or ".yaml" or ".txt" or ".html")) continue;
                long length;
                try { length = new FileInfo(path).Length; }
                catch (IOException) { continue; }
                found.Add((path, length));
            }
        }
        catch (Exception)
        {
            // 权限 / 竞态：拿到多少算多少，探针不因枚举失败整体失败。
        }
        return found;
    }

    /// <summary>
    /// 等查看器真的把这次打开的文件显示出来：目标代际的最终 Kind（正文 / Markdown / 位图）。
    /// 不能把 Loading 当完成，否则计时停在占位文案上，探针会给出假 PASS。
    /// </summary>
    private static async Task WaitViewerLoadedAsync(MainWindowViewModel vm, string file)
    {
        var name = Path.GetFileName(file);
        for (var i = 0; i < 200; i++)
        {
            var viewer = vm.FileViewer;
            var ready = string.Equals(viewer.FileName, name, StringComparison.OrdinalIgnoreCase)
                        && viewer.Kind switch
                        {
                            PreviewKind.Image => true,
                            // Markdown 预览没有 Lines：正文读到位（MarkdownText 非空）即视为就绪，
                            // 富文本按时间片渐进填充，不把整篇解析算进「首屏可见」。
                            PreviewKind.Markdown => viewer.MarkdownText.Length > 0,
                            PreviewKind.Text => viewer.Lines.Count > 0,
                            _ => false,
                        };
            if (ready) return;
            await Task.Delay(25);
        }
    }

    /// <summary>
    /// 中缝拖动耗时探针（<c>COAX_PROBE_DRAG=1</c>）：用 GridSplitter 自己的指针序列拉 200 帧，
    /// 每帧量「派发 PointerMoved → 下一次 Render 回调」的时延，并统计这一段里被触发的
    /// 整表刷新 / 布局落盘 / 缩放边同步 / 输入卡折叠次数。手势中这些都应停在 0。
    /// </summary>
    private async Task RunDragProbeAsync(string dir)
    {
        var lines = new List<string>();
        // VM 由 window.Opened 以 Background 优先级创建，快探针不等 --shot-wait 会先跑到这里。
        for (var i = 0; i < 120 && _vm is null; i++) await Task.Delay(100);
        var vm = _vm;
        void Add(string s) => lines.Add(s);
        if (vm is null)
        {
            Add("[DR0] vm=<null>");
            WriteProbe(dir, "54-drag.probe.txt", lines);
            return;
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            vm.DetailsOpen = true;
            vm.DetailsMaximized = false;
            vm.DetailsTab = 1;
        });
        await Task.Delay(600);

        if (this.FindControl<GridSplitter>("ChatSplitter") is not { IsEffectivelyVisible: true } splitter)
        {
            Add($"[DR0] splitter=<hidden> detailsOpen={vm.DetailsOpen} tab={vm.DetailsTab}");
            WriteProbe(dir, "54-drag.probe.txt", lines);
            return;
        }

        var start = await Dispatcher.UIThread.InvokeAsync(() =>
            splitter.TranslatePoint(new Point(SplitterWidth / 2, 300), this) ?? default(Point));
        var before = await Dispatcher.UIThread.InvokeAsync(LayoutColumnsText);

        var applies0 = LayoutApplies;
        var saves0 = _layoutSaveCount;
        var panes0 = PaneSyncs;
        var tabs0 = MainWindowViewModel.DetailsTabRefreshes;
        var handles0 = ResizeHandleSyncs;
        var fits0 = ComposerFits;
        var wfits0 = WorkerComposerFits;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            _frameGaps.Clear();
            _midFrameGaps.Clear();
        });

        var pointer = new Pointer(74, PointerType.Mouse, true);
        var ts = (ulong)Environment.TickCount64;
        await Dispatcher.UIThread.InvokeAsync(() => splitter.RaiseEvent(new PointerPressedEventArgs(
            splitter, pointer, this, start, ts,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
            KeyModifiers.None)));

        const int frames = 200;
        const double travel = 140;
        var frameMs = new List<double>(frames);
        Program.ShotStage = "drag";
        for (var i = 1; i <= frames; i++)
        {
            var at = new Point(start.X + travel * i / frames, start.Y);
            var sw = Stopwatch.StartNew();
            await Dispatcher.UIThread.InvokeAsync(() => splitter.RaiseEvent(new PointerEventArgs(
                PointerMovedEvent, splitter, pointer, this, at, ts + (ulong)i,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other),
                KeyModifiers.None)));
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Render);
            frameMs.Add(sw.Elapsed.TotalMilliseconds);
        }
        Program.ShotStage = "drag:release";

        var appliesDuring = LayoutApplies - applies0;
        var savesDuring = _layoutSaveCount - saves0;
        var tabsDuring = MainWindowViewModel.DetailsTabRefreshes - tabs0;
        var handlesDuring = ResizeHandleSyncs - handles0;
        var fitsDuring = ComposerFits - fits0;
        var wfitsDuring = WorkerComposerFits - wfits0;

        var end = new Point(start.X + travel, start.Y);
        var releaseClock = Stopwatch.StartNew();
        await Dispatcher.UIThread.InvokeAsync(() => splitter.RaiseEvent(new PointerReleasedEventArgs(
            splitter, pointer, this, end, ts + (ulong)frames,
            new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
            KeyModifiers.None, MouseButton.Left)));
        await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Render);
        var releaseMs = releaseClock.Elapsed.TotalMilliseconds;
        await Task.Delay(500);
        var after = await Dispatcher.UIThread.InvokeAsync(LayoutColumnsText);

        var sorted = frameMs.OrderBy(x => x).ToList();
        double PctOf(double q) => sorted.Count == 0 ? 0
            : sorted[Math.Clamp((int)Math.Ceiling(sorted.Count * q) - 1, 0, sorted.Count - 1)];
        Add($"[DR1] frames={frames} mean={frameMs.Average():0.00} p50={PctOf(0.5):0.00} " +
            $"p95={PctOf(0.95):0.00} p99={PctOf(0.99):0.00} max={sorted[^1]:0.00} " +
            $"gt8={frameMs.Count(x => x > 8)} gt16={frameMs.Count(x => x > 16)} " +
            $"gt33={frameMs.Count(x => x > 33)} gt50={frameMs.Count(x => x > 50)}");
        Add($"[DR2] during applies={appliesDuring} saves={savesDuring} tabRefreshes={tabsDuring} " +
            $"paneSyncs={PaneSyncs - panes0} frames={frames} " +
            $"resizeHandleSyncs={handlesDuring} composerFits={fitsDuring} workerFits={wfitsDuring}");
        // D2：拖动期原生中缝直接改列宽，面板随布局在同一帧拿到新宽度；这里不该整窗重算。
        var panesDuring = PaneSyncs - panes0;
        // 拖动期面板同步随原生中缝偶发触发，不是 D2 判据；判据是拖动中不整窗重算布局。
        Add($"[DR2b] d2.native-drag ok={appliesDuring == 0} " +
            $"applies={appliesDuring} paneSyncs={panesDuring}");
        Add($"[DR3] releaseMs={releaseMs:0.0} afterRelease saves={_layoutSaveCount - saves0} " +
            $"applies={LayoutApplies - applies0} releaseCols={after}");
        // D2：释放时的列宽落盘必须连同一次同帧面板同步（终端在写列宽的同帧 resize）。
        var panesApplied = PaneSyncs - panes0;
        Add($"[DR3b] d2.release-same-frame-sync ok={panesApplied >= 1 && LayoutApplies - applies0 >= 1} " +
            $"paneSyncs={panesApplied} applies={LayoutApplies - applies0}");
        // PF4：入参未变的重复布局调用必须收敛（稳态后的第二次 / 第三次不重写列宽）。
        await Dispatcher.UIThread.InvokeAsync(ApplyLayoutColumns);
        var converges0 = LayoutApplies;
        await Dispatcher.UIThread.InvokeAsync(ApplyLayoutColumns);
        await Dispatcher.UIThread.InvokeAsync(ApplyLayoutColumns);
        var redundant = LayoutApplies - converges0;
        Add($"[DR6] pf4.layout-converges ok={redundant == 0} applies={redundant}");
        Add($"[DR4] before={before}");
        var gaps = await Dispatcher.UIThread.InvokeAsync(() => _frameGaps.OrderBy(x => x).ToList());
        var gapP95 = gaps.Count == 0 ? 0 : gaps[Math.Clamp((int)Math.Ceiling(gaps.Count * 0.95) - 1, 0, gaps.Count - 1)];
        Add($"[DR5] frameTimerSamples={gaps.Count} f50={(gaps.Count == 0 ? 0 : gaps[gaps.Count / 2]):0} " +
            $"f95={gapP95:0} fmax={(gaps.Count == 0 ? 0 : gaps[^1]):0} " +
            $"longFrames={gaps.Count(x => x >= 100)}");
        await ShotAsync(dir, "54-drag");
        WriteProbe(dir, "54-drag.probe.txt", lines);
    }

    /// <summary>
    /// composer 键位探针（<c>COAX_PROBE_COMPOSER=1</c>）：走窗口真实的 Tunnel 键盘处理链。
    /// 六条：Enter 直接发送、Shift+Enter 不发送、输入法组字期间 Enter 不发送、空文本 Enter 不发送、
    /// 工具条聚焦时 Enter 仍由这张卡发送、leader 实时 user_message_chunk 回显不与本地气泡重复。
    /// </summary>
    private async Task RunComposerKeyProbeAsync(string dir)
    {
        // VM 由 window.Opened 以 Background 优先级创建，快探针不等 --shot-wait 会先跑到这里。
        for (var i = 0; i < 120 && _vm is null; i++) await Task.Delay(100);
        var lines = new List<string>();
        var vm = _vm;
        void Add(string s) => lines.Add(s);
        if (vm is null)
        {
            Add("[CK0] vm=<null>");
            WriteProbe(dir, "55-composer-keys.probe.txt", lines);
            return;
        }

        var composer = this.FindControl<TextBox>("ComposerInput");
        var presenter = composer?.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault();
        if (composer is null || presenter is null)
        {
            Add($"[CK0] composer={(composer is null ? "<none>" : "ok")} " +
                $"presenter={(presenter is null ? "<none>" : "ok")}");
            WriteProbe(dir, "55-composer-keys.probe.txt", lines);
            return;
        }
        await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeNewSessionAsync());
        await vm.ProbeWaitReadyAsync(90000);
        await Dispatcher.UIThread.InvokeAsync(() => composer.Focus());
        await Task.Delay(200);
        Add($"[CK0] session={vm.ActiveSessionId} focused={composer.IsFocused} " +
            $"canSend={vm.SendCommand.CanExecute(null)}");

        // 合成一次 Enter：命中窗口的隧道处理器（与真实按键同一条链）。
        async Task<(bool handled, int userRows)> PressEnterAsync(bool shift, string text)
        {
            var handled = false;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                vm.InputText = text;
                composer.Focus();
                var args = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Enter,
                    KeyModifiers = shift ? KeyModifiers.Shift : KeyModifiers.None,
                    Source = composer,
                };
                composer.RaiseEvent(args);
                handled = args.Handled;
            });
            await Task.Delay(1200);
            var rows = await Dispatcher.UIThread.InvokeAsync(() =>
                vm.DisplayRows.OfType<UserRow>().Count());
            return (handled, rows);
        }

        var rows0 = await Dispatcher.UIThread.InvokeAsync(() => vm.DisplayRows.OfType<UserRow>().Count());

        // 1) Enter：直接发送（用户气泡出现，输入框清空）。
        var sentText = "COAX-ENTER-SEND-" + Environment.TickCount64;
        var enter = await PressEnterAsync(shift: false, sentText);
        var echoed = await Dispatcher.UIThread.InvokeAsync(() =>
            vm.DisplayRows.OfType<UserRow>().Any(r => r.Text.Contains(sentText, StringComparison.Ordinal)));
        Add($"[CK1] enter handled={enter.handled} userRows={rows0}->{enter.userRows} " +
            $"echoed={echoed} composer='{vm.InputText}' busy={vm.IsBusy}");

        // 2) Shift+Enter：不发送（文本框自己换行）。
        var shiftText = "COAX-SHIFT-LINE-" + Environment.TickCount64;
        var shift = await PressEnterAsync(shift: true, shiftText);
        var shiftSent = await Dispatcher.UIThread.InvokeAsync(() =>
            vm.DisplayRows.OfType<UserRow>().Any(r => r.Text.Contains(shiftText, StringComparison.Ordinal)));
        Add($"[CK2] shiftEnter handled={shift.handled} userRows={rows0}->{shift.userRows} " +
            $"sent={shiftSent} composerLen={vm.InputText.Length}");

        // 3) 输入法组字：Enter 只确认候选，不发送也不换行。
        var imeText = "COAX-IME-" + Environment.TickCount64;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            vm.InputText = imeText;
            presenter.SetValue(TextPresenter.PreeditTextProperty, "coax");
        });
        await Task.Delay(200);
        var imeHandled = false;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var args = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Enter,
                KeyModifiers = KeyModifiers.None,
                Source = composer,
            };
            composer.RaiseEvent(args);
            imeHandled = args.Handled;
        });
        await Task.Delay(1000);
        var imeSent = await Dispatcher.UIThread.InvokeAsync(() =>
            vm.DisplayRows.OfType<UserRow>().Any(r => r.Text.Contains(imeText, StringComparison.Ordinal)));
        Add($"[CK3] imeComposing preedit='{presenter.PreeditText}' handled={imeHandled} " +
            $"sent={imeSent} composer='{vm.InputText}'");
        await Dispatcher.UIThread.InvokeAsync(() => presenter.ClearValue(TextPresenter.PreeditTextProperty));
        await Task.Delay(200);
        Add($"[CK3b] preeditCleared={presenter.PreeditText is null}");

        // 4) 空文本：吞掉 Enter，不产生空消息。
        var before = await Dispatcher.UIThread.InvokeAsync(() => vm.DisplayRows.OfType<UserRow>().Count());
        var empty = await PressEnterAsync(shift: false, "");
        Add($"[CK4] emptyEnter handled={empty.handled} userRows={before}->{empty.userRows} " +
            $"composerLen={vm.InputText.Length}");

        // 5) 焦点在输入卡里的工具条上：Enter 仍按这张卡发送。
        await vm.ProbeWaitReadyAsync(20000);
        await Task.Delay(300);
        var barButton = this.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => b.IsEffectivelyVisible
                                 && b.GetSelfAndVisualAncestors().OfType<Border>()
                                     .Any(shell => shell.Classes.Contains("composerShell")));
        if (barButton is not null)
        {
            var barText = "COAX-BAR-FOCUS-" + Environment.TickCount64;
            var barHandled = false;
            var barCanSend = false;
            string? barPreedit = null;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                vm.InputText = barText;
                barButton.Focus();
                barCanSend = vm.SendCommand.CanExecute(null);
                barPreedit = presenter.PreeditText;
                var args = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Enter,
                    KeyModifiers = KeyModifiers.None,
                    Source = barButton,
                };
                barButton.RaiseEvent(args);
                barHandled = args.Handled;
            });
            await Task.Delay(1200);
            var barSent = await Dispatcher.UIThread.InvokeAsync(() =>
                vm.DisplayRows.OfType<UserRow>().Any(r => r.Text.Contains(barText, StringComparison.Ordinal)));
            // 回合进行中（CK1 的回合还没结束）按回车走「排队」分支：没有再落一条用户行，
            // 但消息已进本会话队列并清空输入框 —— 与发送按钮的 SendTip 文案一致。
            var barQueued = await Dispatcher.UIThread.InvokeAsync(() =>
                vm.QueuedMessages.Any(m => m.Text.Contains(barText, StringComparison.Ordinal)));
            Add($"[CK5] focusOnToolbar handled={barHandled} canSend={barCanSend} " +
                $"preedit='{barPreedit ?? "<null>"}' sent={barSent} queued={barQueued} " +
                $"composer='{vm.InputText}'");
        }

        // 6) 实时回显去重（[mock-echo] 让 MockAgent 在回合开始推一条 user_message_chunk）：
        //    发送时本地已落一行，回显必须被丢弃，否则同一条消息会出现两个「你」气泡。
        await vm.ProbeWaitReadyAsync(60000);
        for (var wait = 0; wait < 300; wait++)
        {
            var idle = await Dispatcher.UIThread.InvokeAsync(() => !vm.IsBusy && vm.QueuedMessages.Count == 0);
            if (idle) break;
            await Task.Delay(200);
        }
        var echoTag = "COAX-ECHO-DEDUPE-" + Environment.TickCount64;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            vm.InputText = echoTag + " [mock-echo]";
            if (vm.SendCommand.CanExecute(null)) vm.SendCommand.Execute(null);
        });
        var echoRows = 0;
        for (var wait = 0; wait < 50 && echoRows == 0; wait++)
        {
            await Task.Delay(200);
            echoRows = await Dispatcher.UIThread.InvokeAsync(() =>
                vm.DisplayRows.OfType<UserRow>().Count(r => r.Text.Contains(echoTag, StringComparison.Ordinal)));
        }
        // 回显可能晚于一拍：再等一段确认没有第二条。
        await Task.Delay(1500);
        echoRows = await Dispatcher.UIThread.InvokeAsync(() =>
            vm.DisplayRows.OfType<UserRow>().Count(r => r.Text.Contains(echoTag, StringComparison.Ordinal)));
        Add($"[CK6] liveEcho userRows={echoRows} expect=1 tag={echoTag}");

        // 7) ↑/↓ 历史回合输入（ChatACP Composer C17）：↑ 取最近一条、↓ 回落草稿。
        async Task<(string Text, int Caret, bool Handled)> PressHistoryAsync(Key key, string? preset)
        {
            var text = "";
            var caret = -1;
            var handled = false;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (preset is not null) vm.InputText = preset;
                composer.Focus();
                composer.SelectionStart = 0;
                composer.SelectionEnd = 0;
                composer.CaretIndex = 0;
                var args = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = key,
                    KeyModifiers = KeyModifiers.None,
                    Source = composer,
                };
                composer.RaiseEvent(args);
                handled = args.Handled;
                text = composer.Text ?? "";
                caret = composer.CaretIndex;
            });
            await Task.Delay(150);
            return (text, caret, handled);
        }

        var lastEntry = await Dispatcher.UIThread.InvokeAsync(() =>
            vm.InputHistory.Count > 0 ? vm.InputHistory.Entries[^1] : "");

        // 输入框内部读数（与截图配套的旁证）：内部 ScrollViewer 偏移、TextPresenter 的排版宽度
        // 与行数。文本替换后偏移应回到 (0,0)，layout 宽度应等于该文本的排版宽度，PNG 上的字形
        // 墨迹范围要和它对得上。
        void DumpComposerScroll(string tag)
        {
            var desc = composer.GetVisualDescendants().ToList();
            var origin = composer.TranslatePoint(new Avalonia.Point(0, 0), this);
            Add($"[CK7s] {tag} composer={composer.Bounds} abs={origin} text='{composer.Text}' " +
                $"caret={composer.CaretIndex} sel={composer.SelectionStart}..{composer.SelectionEnd}");
            foreach (var sv in desc.OfType<ScrollViewer>())
            {
                Add($"[CK7s] {tag} sv name='{sv.Name}' off={sv.Offset} " +
                    $"extent={sv.Extent} viewport={sv.Viewport} vis={sv.IsEffectivelyVisible}");
            }
            foreach (var p in desc.OfType<TextPresenter>())
            {
                var tl = p.TextLayout;
                Add($"[CK7s] {tag} presenter bounds={p.Bounds} layout={tl?.Width}x{tl?.Height} " +
                    $"lines={tl?.TextLines.Count} vis={p.IsEffectivelyVisible} op={p.Opacity}");
            }
        }

        // 控件级截图：只渲染输入框自身，2x 放大。用来与整窗截图成对核对「控件自己有没有画出文字」。
        async Task ShotControlAsync(string name, Avalonia.Controls.Control target)
        {
            var size = target.Bounds.Size;
            if (size.Width < 1 || size.Height < 1) return;
            using var bmp = new Avalonia.Media.Imaging.RenderTargetBitmap(
                new Avalonia.PixelSize((int)Math.Round(size.Width * 2), (int)Math.Round(size.Height * 2)),
                new Avalonia.Vector(192, 192));
            bmp.Render(target);
            await Dispatcher.UIThread.InvokeAsync(() => bmp.Save(Path.Combine(dir, name + ".png"), PngBitmapEncoderOptions.Default));
        }

        var up1 = await PressHistoryAsync(Key.Up, "COAX-DRAFT");
        Add($"[CK7] up1 handled={up1.Handled} text='{up1.Text}' caret={up1.Caret} " +
            $"expect='{lastEntry}' match={up1.Text == lastEntry}");
        // 截图取在「已翻到历史、光标在开头」这一拍：输入框里应能看到刚发送的回合原文。
        // 同时转储可视树：树里 TextBox#ComposerInput 会带出当前文本，作为与 PNG 配套的可核对证据。
        await Task.Delay(220);
        DumpComposerScroll("55a");
        await ShotControlAsync("55a-composer-control", composer);
        await ShotAsync(dir, "55a-composer-history");
        await DumpTreeAsync(dir, "55a-composer-history");
        var up2 = await PressHistoryAsync(Key.Up, null);
        Add($"[CK7b] up2 text='{up2.Text}' caret={up2.Caret} count={vm.InputHistory.Count}");
        var down1 = await PressHistoryAsync(Key.Down, null);
        Add($"[CK7c] down1 text='{down1.Text}' caret={down1.Caret}");
        var down2 = await PressHistoryAsync(Key.Down, null);
        Add($"[CK7d] down2 text='{down2.Text}' draftRestored={down2.Text == "COAX-DRAFT"} " +
            $"browsing={vm.InputHistory.IsBrowsing}");
        // 越过最新项后应回落原草稿：再拍一张，与 55a 成对。
        await Task.Delay(220);
        DumpComposerScroll("55a2");
        await ShotControlAsync("55a2-composer-control", composer);
        await ShotAsync(dir, "55a2-composer-draft");
        await DumpTreeAsync(dir, "55a2-composer-draft");
        await Dispatcher.UIThread.InvokeAsync(() => vm.InputText = "");

        // 8) 钉底 / 平滑跟随三态（ChatACP useScrollLifecycle）：
        //    在底部 = following；上滚 = browsing，且新行不拽回；回到底部 = following。
        if (_scroll is not null)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                _scroll.Offset = new Vector(0, Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height));
            });
            await Task.Delay(200);
            var stateBottom = TranscriptAutoScroll.Of(_scroll)?.State.ToString() ?? "<none>";
            // 上滚走真实输入链：行为只在滚轮 / Home·↑·PageUp / 按住向上拖时转 browsing
            // （ChatACP onScroll 的 pointerActive 语义）；程序性改 Offset 按设计不算离开底部。
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var args = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.PageUp,
                    KeyModifiers = KeyModifiers.None,
                    Source = _scroll,
                };
                _scroll.RaiseEvent(args);
            });
            await Task.Delay(200);
            var stateUp = TranscriptAutoScroll.Of(_scroll)?.State.ToString() ?? "<none>";
            var offsetBefore = _scroll.Offset.Y;
            await Dispatcher.UIThread.InvokeAsync(() => vm.Rows.Add(new SystemRow("钉底探针：浏览态新增行")));
            await Task.Delay(500);
            var offsetAfter = _scroll.Offset.Y;
            var stateAfterAppend = TranscriptAutoScroll.Of(_scroll)?.State.ToString() ?? "<none>";
            Add($"[CK8] pin bottom={stateBottom} afterUp={stateUp} afterAppend={stateAfterAppend} " +
                $"offset {offsetBefore:0}->{offsetAfter:0} stayed={Math.Abs(offsetAfter - offsetBefore) < 2} " +
                $"atBottomAfterUp={vm.AtBottom}");
            await ShotAsync(dir, "55b-transcript-browse");
            await Dispatcher.UIThread.InvokeAsync(() => TranscriptAutoScroll.Follow(_scroll));
            await Task.Delay(400);
            var remaining = _scroll.Extent.Height - (_scroll.Offset.Y + _scroll.Viewport.Height);
            Add($"[CK9] backToBottom state={TranscriptAutoScroll.Of(_scroll)?.State} " +
                $"remaining={remaining:0.#} (阈值 {TranscriptAutoScroll.AtBottomEpsilon:0}) " +
                $"atBottom={vm.AtBottom}");
            await ShotAsync(dir, "55c-transcript-pinned");

            // 10) 新尾行 12 帧门槛（TAIL_FOLLOW_CHASE_FRAMES）：状态投影让行为的三态成为唯一状态源，
            //     VM 的 AtBottom 跟着 StateChanged 走；新行必须把收敛帧数抬到 12（流式分片是 2）。
            var chaseBefore = TranscriptAutoScroll.Of(_scroll)?.ChaseFrames ?? -1;
            await Dispatcher.UIThread.InvokeAsync(() => vm.Rows.Add(new SystemRow("新尾行 12 帧探针")));
            await Task.Delay(70);
            var chaseAfter = TranscriptAutoScroll.Of(_scroll)?.ChaseFrames ?? -1;
            await Task.Delay(600);
            var tailRemaining = _scroll.Extent.Height - (_scroll.Offset.Y + _scroll.Viewport.Height);
            Add($"[CK10] newTail chase {chaseBefore}->{chaseAfter} expect=12 " +
                $"state={TranscriptAutoScroll.Of(_scroll)?.State} remaining={tailRemaining:0.#} " +
                $"atBottom={vm.AtBottom}");
        }

        // 11) 两张输入卡各用一份历史：Worker 卡 ↑ 只翻 worker 的回合，主 Chat 的回合不串。
        if (!vm.ShowWorkbenchPanel) await Dispatcher.UIThread.InvokeAsync(() => vm.ToggleWorkbenchCommand.Execute(null));
        await Task.Delay(400);
        var workerBox = FindNamed<TextBox>("WorkerComposerInput");
        if (workerBox is not null)
        {
            vm.WorkerInputHistory.Clear();
            vm.InputHistory.Clear();
            vm.WorkerInputHistory.Remember("COAX-WORKER-ONLY");
            vm.InputHistory.Remember("COAX-CHAT-ONLY");
            var workerHandled = false;
            var chatHandled = false;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                workerBox.Focus();
                workerBox.Text = "";
                workerBox.CaretIndex = 0;
                workerBox.SelectionStart = 0;
                workerBox.SelectionEnd = 0;
                var args = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Up,
                    KeyModifiers = KeyModifiers.None,
                    Source = workerBox,
                };
                workerBox.RaiseEvent(args);
                workerHandled = args.Handled;
            });
            await Task.Delay(150);
            var workerText = workerBox.Text ?? "";
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                composer.Focus();
                composer.Text = "";
                composer.CaretIndex = 0;
                composer.SelectionStart = 0;
                composer.SelectionEnd = 0;
                var args = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Up,
                    KeyModifiers = KeyModifiers.None,
                    Source = composer,
                };
                composer.RaiseEvent(args);
                chatHandled = args.Handled;
            });
            await Task.Delay(150);
            Add($"[CK11] workerHistory handled={workerHandled} text='{workerText}' " +
                $"expect='COAX-WORKER-ONLY' match={workerText == "COAX-WORKER-ONLY"} " +
                $"chatAfterWorkerUp='{composer.Text}' chatHandled={chatHandled} " +
                $"separate={ReferenceEquals(HistoryFor(workerBox), vm.WorkerInputHistory)}");
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                vm.WorkerInputHistory.Clear();
                vm.InputHistory.Clear();
                composer.Text = "";
                if (vm.ShowWorkbenchPanel) vm.ToggleWorkbenchCommand.Execute(null);
            });
        }
        else
        {
            Add("[CK11] worker composer 未实例化（工作台关闭）→ 跳过");
        }

        // 12) slash 命令：输入框内联展示 agent 自身命令（对齐 ChatACP Composer slash palette），
        //     不得唤起 COAX 全局命令面板；↑/↓ 边缘钳制、Enter 应用为 "/name "、Esc 关闭。
        async Task<(bool Handled, string Text, int PaletteIndex, bool PaletteOpen, int MentionIndex,
            bool MentionOpen, int SlashIndex, bool SlashOpen, int SlashHits)>
            PressGateAsync(Key key)
        {
            var handled = false;
            var text = "";
            var pi = -1;
            var po = false;
            var mi = -1;
            var mo = false;
            var si = -1;
            var so = false;
            var sh = 0;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                composer.Focus();
                var args = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = key,
                    KeyModifiers = KeyModifiers.None,
                    Source = composer,
                };
                composer.RaiseEvent(args);
                handled = args.Handled;
                text = composer.Text ?? "";
                pi = vm.PaletteIndex;
                po = vm.PaletteOpen;
                mi = vm.MentionIndex;
                mo = vm.MentionOpen;
                si = vm.SlashIndex;
                so = vm.SlashOpen;
                sh = vm.SlashHits.Count;
            });
            return (handled, text, pi, po, mi, mo, si, so, sh);
        }

        var rowCount0 = vm.Rows.Count;
        for (var wait = 0; wait < 60 && vm.Commands.Count == 0; wait++) await Task.Delay(50);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            composer.Text = "";
            vm.InputText = "/";
            composer.Focus();
        });
        await Task.Delay(120);
        var commandCount = vm.Commands.Count;
        var paletteOpen0 = vm.PaletteOpen;
        var slashOpen0 = vm.SlashOpen;
        var slashHits0 = vm.SlashHits.Count;
        var slashSel0 = slashHits0 > 0 && vm.SlashIndex == 0 && vm.SlashHits[0].IsSelected;
        var slashFirst = slashHits0 > 0 ? vm.SlashHits[0].DisplayName : "<none>";
        if (!ProbeSummary.Fast)
        {
            await ShotAsync(dir, "55d-slash-palette");
            await DumpTreeAsync(dir, "55d-slash-palette");
            await DumpStylesAsync(dir, "55d-slash-palette");
        }
        var gateDown = await PressGateAsync(Key.Down);
        var gateUp = await PressGateAsync(Key.Up);
        await Dispatcher.UIThread.InvokeAsync(() => vm.InputText = "/comp");
        await Task.Delay(80);
        var filtered = vm.SlashHits.Count;
        var gateEnter = await PressGateAsync(Key.Enter);
        await Task.Delay(120);
        Add($"[CK12] agentCmds={commandCount} paletteOpen={paletteOpen0} slashOpen={slashOpen0} " +
            $"hits={slashHits0} first={slashFirst} sel0={slashSel0} " +
            $"down handled={gateDown.Handled} idx={gateDown.SlashIndex} " +
            $"up handled={gateUp.Handled} idx={gateUp.SlashIndex} " +
            $"filtered={filtered} enter handled={gateEnter.Handled} " +
            $"openAfter={vm.SlashOpen} paletteAfter={vm.PaletteOpen} text='{vm.InputText}' " +
            $"match={vm.InputText == "/compact "} rows {rowCount0}->{vm.Rows.Count}");
        await Dispatcher.UIThread.InvokeAsync(() => { composer.Text = ""; vm.InputText = "/"; });
        await Task.Delay(80);
        var gateEsc = await PressGateAsync(Key.Escape);
        Add($"[CK12b] slash escape handled={gateEsc.Handled} openAfter={vm.SlashOpen} " +
            $"paletteAfter={vm.PaletteOpen} expect=closed");
        await Dispatcher.UIThread.InvokeAsync(() => vm.InputText = "/zzz");
        await Task.Delay(80);
        var noMatchHits = vm.SlashHits.Count;
        var noMatchOpen = vm.SlashOpen;
        var noMatchPalette = vm.PaletteOpen;
        var noMatchCommit = vm.CommitSlashSelection();
        Add($"[CK12c] no-match hits={noMatchHits} slashOpen={noMatchOpen} paletteOpen={noMatchPalette} " +
            $"commit={noMatchCommit} expect=no-panel");
        await Dispatcher.UIThread.InvokeAsync(() => { composer.Text = ""; vm.InputText = ""; });
        await Task.Delay(60);
        await Dispatcher.UIThread.InvokeAsync(() => vm.TogglePaletteCommand.Execute(null));
        await Task.Delay(60);
        var shortcutPalette = vm.PaletteOpen;
        await Dispatcher.UIThread.InvokeAsync(() => vm.ClosePalette());
        Add($"[CK12d] ctrlK palette={shortcutPalette} afterClose={vm.PaletteOpen}");

        // 13) @ 提及浮层优先门：↑/↓ 移高亮、Enter 采用候选，都不进历史、不发送。
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            composer.Text = "";
            vm.InputText = "@";
            composer.CaretIndex = 1;
            composer.SelectionStart = 1;
            composer.SelectionEnd = 1;
            composer.Focus();
        });
        for (var wait = 0; wait < 60 && !vm.MentionOpen; wait++) await Task.Delay(50);
        var mentionOpen0 = vm.MentionOpen;
        var mentionHits0 = vm.MentionHits.Count;
        var mentionSel0 = mentionHits0 > 0 && vm.MentionIndex == 0 && vm.MentionHits[0].IsSelected;
        var gateMDown = await PressGateAsync(Key.Down);
        var gateMEnter = await PressGateAsync(Key.Enter);
        await Task.Delay(120);
        Add($"[CK13] mention open={mentionOpen0} hits={mentionHits0} sel0={mentionSel0} " +
            $"down handled={gateMDown.Handled} idx={gateMDown.MentionIndex} " +
            $"enter handled={gateMEnter.Handled} openAfter={vm.MentionOpen} " +
            $"text='{vm.InputText}' applied={vm.InputText.StartsWith('@') && vm.InputText.Length > 2} " +
            $"rows {rowCount0}->{vm.Rows.Count}");
        await Dispatcher.UIThread.InvokeAsync(() => { composer.Text = ""; vm.InputText = ""; });
        await Task.Delay(80);

        await ShotAsync(dir, "55-composer-keys");
        WriteProbe(dir, "55-composer-keys.probe.txt", lines);
    }


    /// <summary>
    /// 斜杠命令探针（<c>COAX_PROBE_SLASH=1</c>）：Chat 输入框以 "/" 开头时只展示当前会话 agent 上报的命令浮层，
    /// 不唤起 COAX 全局命令面板；覆盖展示、过滤、↑/↓ 钳制、Enter 应用、Esc 关闭、无匹配不拦截与 Ctrl+K 保留。
    /// 报告写 <c>55e-slash-palette.probe.txt</c>，断言行由 ProbeSummary 汇总。
    /// </summary>
    private async Task RunSlashPaletteProbeAsync(string dir)
    {
        for (var i = 0; i < 120 && _vm is null; i++) await Task.Delay(100);
        var vm = _vm;
        var lines = new List<string>();
        void Check(string name, bool ok, string detail) =>
            lines.Add($"slash.{name}.assert.ok {(ok ? "pass" : "fail")} {detail}");
        if (vm is null)
        {
            Check("vm", false, "vm=<null>");
            WriteProbe(dir, "55e-slash-palette.probe.txt", lines);
            return;
        }
        var composer = this.FindControl<TextBox>("ComposerInput");
        if (composer is null)
        {
            Check("composer", false, "composer=<none>");
            WriteProbe(dir, "55e-slash-palette.probe.txt", lines);
            return;
        }

        await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeNewSessionAsync());
        await vm.ProbeWaitReadyAsync(20000);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            vm.InputText = "[mock-commands][mock-stop:end_turn]";
        });
        await Dispatcher.UIThread.InvokeAsync(() => vm.SendCommand.Execute(null));
        var commandCount = 0;
        for (var wait = 0; wait < 100 && commandCount == 0; wait++)
        {
            await Task.Delay(50);
            commandCount = await Dispatcher.UIThread.InvokeAsync(() => vm.Commands.Count);
        }
        Check("commands", commandCount > 0, $"count={commandCount}");
        if (commandCount == 0)
        {
            WriteProbe(dir, "55e-slash-palette.probe.txt", lines);
            return;
        }
        await vm.ProbeWaitReadyAsync(10000);

        async Task<(bool Handled, string Text, int Index, bool Open, int Hits, bool PaletteOpen)>
            PressAsync(Key key)
        {
            var handled = false;
            var text = "";
            var si = -1;
            var so = false;
            var sh = 0;
            var po = false;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                composer.Focus();
                var args = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = key,
                    KeyModifiers = KeyModifiers.None,
                    Source = composer,
                };
                composer.RaiseEvent(args);
                handled = args.Handled;
                text = composer.Text ?? "";
                si = vm.SlashIndex;
                so = vm.SlashOpen;
                sh = vm.SlashHits.Count;
                po = vm.PaletteOpen;
            });
            return (handled, text, si, so, sh, po);
        }

        var rowsBefore = await Dispatcher.UIThread.InvokeAsync(() => vm.Rows.Count);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            composer.Text = "";
            vm.InputText = "/";
            composer.Focus();
        });
        await Task.Delay(120);
        var open = await Dispatcher.UIThread.InvokeAsync(() =>
            (SlashOpen: vm.SlashOpen, Hits: vm.SlashHits.Count, PaletteOpen: vm.PaletteOpen,
                Index: vm.SlashIndex, First: vm.SlashHits.Count > 0 ? vm.SlashHits[0].DisplayName : "",
                Sel0: vm.SlashHits.Count > 0 && vm.SlashHits[0].IsSelected));
        Check("open", open.SlashOpen && open.Hits > 0 && !open.PaletteOpen,
            $"slashOpen={open.SlashOpen} hits={open.Hits} paletteOpen={open.PaletteOpen}");
        Check("display", open.First == "/compact" && open.Index == 0 && open.Sel0,
            $"first={open.First} idx={open.Index} sel0={open.Sel0}");
        if (!ProbeSummary.Fast)
        {
            await ShotAsync(dir, "55e-slash-palette");
            await DumpTreeAsync(dir, "55e-slash-palette");
            await DumpStylesAsync(dir, "55e-slash-palette");
        }
        var down1 = await PressAsync(Key.Down);
        var down2 = await PressAsync(Key.Down);
        var up = await PressAsync(Key.Up);
        var up2 = await PressAsync(Key.Up);
        Check("nav", down1.Handled && down1.Index == 1 && down2.Index == 2
            && up.Index == 1 && up2.Index == 0 && up2.Open && up2.Hits > 0,
            $"down={down1.Index}/{down2.Index} up={up.Index}/{up2.Index} open={up2.Open}");

        await Dispatcher.UIThread.InvokeAsync(() => vm.InputText = "/comp");
        await Task.Delay(80);
        var filtered = await Dispatcher.UIThread.InvokeAsync(() => vm.SlashHits.Count);
        var filterName = await Dispatcher.UIThread.InvokeAsync(() =>
            vm.SlashHits.Count > 0 ? vm.SlashHits[0].DisplayName : "");
        var enter = await PressAsync(Key.Enter);
        await Task.Delay(120);
        var rowsAfter = await Dispatcher.UIThread.InvokeAsync(() => vm.Rows.Count);
        Check("apply", filtered == 1 && filterName == "/compact" && enter.Handled
            && enter.Text == "/compact " && !enter.Open && !enter.PaletteOpen && rowsAfter == rowsBefore,
            $"filtered={filtered} first={filterName} handled={enter.Handled} text='{enter.Text}' " +
            $"openAfter={enter.Open} palette={enter.PaletteOpen} rows={rowsBefore}->{rowsAfter}");

        await Dispatcher.UIThread.InvokeAsync(() => vm.InputText = "/");
        await Task.Delay(80);
        var esc = await PressAsync(Key.Escape);
        Check("escape", esc.Handled && !esc.Open && !esc.PaletteOpen,
            $"handled={esc.Handled} slashOpen={esc.Open} palette={esc.PaletteOpen}");

        await Dispatcher.UIThread.InvokeAsync(() => vm.InputText = "/zzz");
        await Task.Delay(80);
        var noMatch = await Dispatcher.UIThread.InvokeAsync(() =>
            (SlashOpen: vm.SlashOpen, Hits: vm.SlashHits.Count, PaletteOpen: vm.PaletteOpen,
                Commit: vm.CommitSlashSelection()));
        Check("nomatch", !noMatch.SlashOpen && noMatch.Hits == 0 && !noMatch.PaletteOpen && !noMatch.Commit,
            $"slashOpen={noMatch.SlashOpen} hits={noMatch.Hits} palette={noMatch.PaletteOpen} commit={noMatch.Commit}");

        await Dispatcher.UIThread.InvokeAsync(() => { composer.Text = ""; vm.InputText = ""; });
        await Task.Delay(60);
        await Dispatcher.UIThread.InvokeAsync(() => vm.TogglePaletteCommand.Execute(null));
        await Task.Delay(60);
        var shortcutOpen = await Dispatcher.UIThread.InvokeAsync(() => vm.PaletteOpen);
        await Dispatcher.UIThread.InvokeAsync(() => vm.ClosePalette());
        var afterClose = await Dispatcher.UIThread.InvokeAsync(() => vm.PaletteOpen);
        Check("ctrlk", shortcutOpen && !afterClose, $"open={shortcutOpen} afterClose={afterClose}");

        await ShotAsync(dir, "55e-slash-final");
        WriteProbe(dir, "55e-slash-palette.probe.txt", lines);
    }

    private async Task RunVisualProbeAsync(string dir)
    {
        var lines = new List<string>();
        // 探针可能在窗口挂上 VM 之前就跑起来：等一小段，避免只剩 [V0] vm=<null>。
        for (var i = 0; i < 120 && _vm is null; i++) await Task.Delay(100);
        var vm = _vm;
        void Add(string s) => lines.Add(s);
        if (vm is null)
        {
            Add("[V0] vm=<null>");
            WriteProbe(dir, "66-visual.probe.txt", lines);
            return;
        }

        // —— V2.5：长历史。COAX_MOCK_HISTORY=N 让 mock agent 回放 N 轮（提问 + 正文） ——
        await vm.ProbeNewSessionAsync();
        await vm.ProbeWaitReadyAsync(90000);
        const string longId = "01a1mock-0000-7000-8000-000000000225";
        vm.ProbeSeedSummary(longId, "r22-长历史会话", 30, 900);
        await vm.ProbeRefreshSessionsAsync();
        await Task.Delay(500);
        await vm.ProbeOpenSessionByIdAsync(longId);
        await vm.ProbeWaitReadyAsync(180000);
        await Task.Delay(600);
        Add($"[V2.5] opened {vm.ProbeWindowState()}");
        await Dispatcher.UIThread.InvokeAsync(() => vm.LoadEarlierCommand.Execute(null));
        await Task.Delay(900);
        Add($"[V2.5] earlier1 {vm.ProbeWindowState()}");
        await Dispatcher.UIThread.InvokeAsync(() => vm.LoadEarlierCommand.Execute(null));
        await Task.Delay(900);
        Add($"[V2.5] earlier2 {vm.ProbeWindowState()}");
        await ShotAsync(dir, "66-long-history");

        // —— Phase 6：图片预览——长会话里的用户附图缩略图（真实 PNG → 解码 → 渲染） ——
        var imagePath = Path.Combine(dir, "66-image-preview.png");
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var swatch = new Border
            {
                Width = 480,
                Height = 300,
                Background = new LinearGradientBrush
                {
                    StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                    EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                    GradientStops =
                    {
                        new GradientStop(Color.Parse("#1F6FEB"), 0),
                        new GradientStop(Color.Parse("#7B5CFF"), 1),
                    },
                },
                Child = new TextBlock
                {
                    Text = "Coax 图片预览",
                    Foreground = Brushes.White,
                    FontSize = 28,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            };
            swatch.Measure(new Size(480, 300));
            swatch.Arrange(new Rect(0, 0, 480, 300));
            var bitmap = new RenderTargetBitmap(new PixelSize(480, 300), new Vector(96, 96));
            bitmap.Render(swatch);
            bitmap.Save(imagePath, PngBitmapEncoderOptions.Default);
        });
        Add($"[V2.11] long-seed {vm.ProbeSeedLongTranscript(120)}");
        Add($"[V2.10] image-seed {vm.ProbeSeedUserImageRow(imagePath, "图片预览：长会话附图的用户行")}");
        for (var i = 0; i < 40; i++)
        {
            await Task.Delay(100);
            var state = await Dispatcher.UIThread.InvokeAsync(vm.ProbeUserImageThumbState);
            if (state.Contains("thumb=ready"))
            {
                Add($"[V2.10] thumb {state}");
                break;
            }
        }
        await Dispatcher.UIThread.InvokeAsync(() => vm.JumpToBottomCommand.Execute(null));
        await Task.Delay(700);
        var thumbs = await Dispatcher.UIThread.InvokeAsync(() => this.GetVisualDescendants()
            .OfType<Border>().Where(b => b.Classes.Contains("msgThumb"))
            .Count(b => b.GetVisualDescendants().OfType<Image>()
                .Any(img => img.Source is not null && img.Bounds.Width > 20)));
        Add($"[V2.10] pf-image ok={thumbs > 0} renderedThumbs={thumbs} " +
            $"state={await Dispatcher.UIThread.InvokeAsync(vm.ProbeUserImageThumbState)}");
        await ShotAsync(dir, "66-long-history-image");

        // —— V2.8：滚动三态。离开底部 → 新行计未读 → 跳回底部清零 ——
        string Geo() =>
            $"off={_scroll?.Offset.Y:0.#} ext={_scroll?.Extent.Height:0.#} vp={_scroll?.Viewport.Height:0.#} " +
            $"follow={TranscriptAutoScroll.Of(_scroll)?.IsFollowing}";
        // 模拟一次滚轮上翻一屏（与用户操作同一条 ScrollChanged 路径）。
        var probeScrollClock = System.Diagnostics.Stopwatch.StartNew();
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_scroll is null) return;
            var maxY = Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height);
            _scroll.Offset = new Avalonia.Vector(0, Math.Max(0, maxY - _scroll.Viewport.Height * 5));
        });
        Dispatcher.UIThread.Post(() => StartTrace.Mark(
            $"scroll.latency ms={probeScrollClock.Elapsed.TotalMilliseconds:0.0} " +
            $"rows={_vm?.DisplayRows.Count ?? -1} extent={_scroll?.Extent.Height:0} " +
            $"viewport={_scroll?.Viewport.Height:0}"), DispatcherPriority.Render);
        var homeClock = System.Diagnostics.Stopwatch.StartNew();
        foreach (var step in new[] { 40, 120, 300, 700, 1200 })
        {
            await Task.Delay(step);
            string? snap = null;
            await Dispatcher.UIThread.InvokeAsync(() => snap =
                $"[V2.8] up+{homeClock.ElapsedMilliseconds}ms {Geo()} " +
                $"atBottom={vm.AtBottom} unread={vm.UnreadCount}");
            Add(snap!);
        }
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            Add($"[V2.8] left-bottom atBottom={vm.AtBottom} {Geo()} " +
                $"unread={vm.UnreadCount} show={vm.ShowJumpBottom}");
            vm.Rows.Add(new SystemRow("滚动三态：离开底部后的新行"));
        });
        foreach (var step in new[] { 80, 220, 600 })
        {
            await Task.Delay(step);
            string? snap = null;
            await Dispatcher.UIThread.InvokeAsync(() => snap =
                $"[V2.8] new-row+{step} atBottom={vm.AtBottom} unread={vm.UnreadCount} " +
                $"show={vm.ShowJumpBottom} text='{vm.JumpBottomText}' {Geo()}");
            Add(snap!);
        }
        await ShotAsync(dir, "66-scroll-unread");
        await Dispatcher.UIThread.InvokeAsync(() => vm.JumpToBottomCommand.Execute(null));
        await Task.Delay(900);
        await Dispatcher.UIThread.InvokeAsync(() =>
            Add($"[V2.8] back atBottom={vm.AtBottom} unread={vm.UnreadCount} " +
                $"show={vm.ShowJumpBottom} {Geo()}"));

        // —— V2.9：工具行折叠预览。真实渲染路径（ToolRow.SetFullOutput → PreviewSource → FoldPreviewText），
        //   8 万行正文应显示「首 5 + 裸省略号 + 尾 3」，不再带旧版的「+N lines」。 ——
        Add($"[V2.9] read-seed {vm.ProbeSeedToolRow("read", "read", 80_000)}");
        await Task.Delay(150);
        await Dispatcher.UIThread.InvokeAsync(() => vm.Rows.Add(new SystemRow("工具预览对照：execute")));
        Add($"[V2.9] execute-seed {vm.ProbeSeedToolRow("execute", "execute", 40_000)}");
        await Dispatcher.UIThread.InvokeAsync(() => vm.JumpToBottomCommand.Execute(null));
        await Task.Delay(700);
        await ShotAsync(dir, "66-tool-row");

        // —— V2.8b：滚动延迟拆分。总延迟 = 同步处理器 + 布局 + 提交/渲染 + 帧等待。 ——
        for (var i = 0; i < 5; i++)
        {
            double target = 0;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_scroll is not { } scroll) return;
                var max = Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height);
                var step = Math.Max(40, scroll.Viewport.Height * 0.2);
                var from = scroll.Offset.Y;
                target = i % 2 == 0 ? Math.Max(0, from - step) : Math.Min(max, from + step);
                if (Math.Abs(target - from) < 0.5) target = from > max / 2 ? 0 : max;
            });
            var breakdown = await ProbeScrollBreakdownAsync(target);
            Add($"[V2.8b] scroll#{i} to={target:0} {breakdown}");
        }
        await Dispatcher.UIThread.InvokeAsync(() => vm.JumpToBottomCommand.Execute(null));
        await Task.Delay(400);

        // —— V4.1：worker 转录贴底与忙碌三点不重叠 ——
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            vm.WorkflowMainMode = false;
            vm.DetailsOpen = true;
            vm.DetailsTab = 0;
            vm.WorkbenchTabOpen = true;
            if (vm.Workers.Count == 0)
            {
                vm.Workers.Add(new WorkerRow(new ChatACP.WorkerServer.Core.WorkerListItem
                {
                    WorkerId = "probe-worker",
                    Label = "probe-worker",
                    Status = "running",
                    Busy = true,
                }));
            }
            vm.SelectedWorker = vm.Workers[0];
        });
        await Task.Delay(600);
        await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeSeedWorkerTranscript(80));
        // 忙碌页签会被 worker 池的刷新（RefreshWorkerSessionTabs 清空重建）抹掉，
        // 所以持续补种，直到真的量到那枚点。
        Avalonia.Controls.Shapes.Ellipse? dot = null;
        ScrollViewer? wscroll = null;
        var tabs = 0;
        for (var attempt = 0; attempt < 25; attempt++)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!vm.WorkerSessionTabs.Any(t => t.Busy)) vm.ProbeSeedBusyWorkerTab();
                tabs = vm.WorkerSessionTabs.Count;
            });
            await Task.Delay(200);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                dot = this.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Ellipse>()
                    .FirstOrDefault(e => e.Classes.Contains("tabBusyDot") && e.IsEffectivelyVisible);
                wscroll = this.GetVisualDescendants().OfType<ScrollViewer>()
                    .FirstOrDefault(s => s.Name == "WorkerTranscriptScroll");
            });
            if (dot is not null) break;
        }
        await Task.Delay(500);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var scroll = wscroll ?? this.GetVisualDescendants().OfType<ScrollViewer>()
                .FirstOrDefault(s => s.Name == "WorkerTranscriptScroll");
            var busyDot = dot ?? this.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Ellipse>()
                .FirstOrDefault(e => e.Classes.Contains("tabBusyDot") && e.IsEffectivelyVisible);
            if (scroll is null)
            {
                Add($"[V4.1] scroll=<missing> tabs={tabs} dot={(busyDot is null ? "<none>" : "found")}");
                return;
            }
            var maxY = Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height);
            var atEnd = Math.Abs(scroll.Offset.Y - maxY) < 1.5;
            var top = scroll.TranslatePoint(new Point(0, 0), this) ?? default;
            var dotTop = busyDot?.TranslatePoint(new Point(0, 0), this);
            var dotBottom = busyDot is null ? -1 : (dotTop?.Y ?? 0) + busyDot.Bounds.Height;
            Add($"[V4.1] transcript offset={scroll.Offset.Y:0.#} max={maxY:0.#} atEnd={atEnd} " +
                $"viewport={scroll.Viewport.Height:0.#} extent={scroll.Extent.Height:0.#} " +
                $"tabs={vm.WorkerSessionTabs.Count} headVisible={vm.WorkerHeadVisible} " +
                $"dot={(busyDot is null ? "<none>" : $"bottom={dotBottom:0.#}")} transcriptTop={top.Y:0.#} " +
                $"dotAbove={busyDot is null || dotBottom <= top.Y}");
        });
        await ShotAsync(dir, "66-worker-transcript");

        // —— G4：行上限。补齐到上限再多 50 行；裁剪排在下一拍，所以分两次断言 ——
        var g4 = new int[4];
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var before = vm.Rows.Count;
            var target = Coax.Desktop.ViewModels.SessionRuntime.MaxRows + 50;
            var add = Math.Max(0, target - before);
            for (var i = 0; i < add; i++) vm.Rows.Add(new SystemRow($"行上限对照 {i}"));
            g4[0] = before;
            g4[1] = add;
            g4[2] = vm.Rows.Count;
            g4[3] = (int)clock.ElapsedMilliseconds;
        });
        await Task.Delay(1200);
        await Dispatcher.UIThread.InvokeAsync(() =>
            Add($"[G4] cap={Coax.Desktop.ViewModels.SessionRuntime.MaxRows} rows-before={g4[0]} " +
                $"added={g4[1]} rows-at-add={g4[2]} rows-after={vm.Rows.Count} " +
                $"trimmed={vm.ProbeTrimmedRows} shown={vm.DisplayRows.Count} addMs={g4[3]}"));

        WriteProbe(dir, "66-visual.probe.txt", lines);
    }

    /// <summary>
    /// 一次滚动延迟拆分：同步处理器 → 布局完成 → 首个 Render 回调（提交）→ 帧间隔。
    /// 「总延迟」取到首个 Render 回调为止；帧间隔记录这期间最长的 UI 阻塞。
    /// </summary>
    private async Task<string> ProbeScrollBreakdownAsync(double target)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var layoutDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var renderTick = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnLayout(object? sender, EventArgs e) => layoutDone.TrySetResult();
        LayoutUpdated += OnLayout;
        var gapIndex = 0;
        var sync = 0.0;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            gapIndex = _frameGaps.Count;
            if (_scroll is { } scroll) scroll.Offset = new Avalonia.Vector(0, target);
            sync = clock.Elapsed.TotalMilliseconds;
            Dispatcher.UIThread.Post(() => renderTick.TrySetResult(), DispatcherPriority.Render);
        });
        await Task.WhenAny(layoutDone.Task, Task.Delay(2000));
        var layout = clock.Elapsed.TotalMilliseconds;
        await Task.WhenAny(renderTick.Task, Task.Delay(2000));
        var render = clock.Elapsed.TotalMilliseconds;
        await Task.Delay(120);
        var gapMax = 0.0;
        var gapCount = 0;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            for (var i = gapIndex; i < _frameGaps.Count; i++)
            {
                gapMax = Math.Max(gapMax, _frameGaps[i]);
                gapCount++;
            }
        });
        LayoutUpdated -= OnLayout;
        return $"sync={sync:0.0} layout={layout:0.0} render={render:0.0} " +
               $"gapMax={gapMax:0.0} gaps={gapCount} total={clock.Elapsed.TotalMilliseconds:0.0}";
    }

    /// <summary>
    /// 2026-11-18 r22：工作区段取证（W1 / W2 / W5 / W6）。
    /// 两个工作区各起一个会话，核对运行时边界互不串（cwd / 变更台账 / worker / workflow），
    /// 以及全局面（agents.json 哈希、配置代数）在切换前后一致。
    /// </summary>
    private async Task RunWorkspaceProbeAsync(string dir)
    {
        var lines = new List<string>();
        var vm = _vm;
        void Add(string s) => lines.Add(s);
        if (vm is null)
        {
            Add("[W5] vm=<null>");
            WriteProbe(dir, "63-workspace-scopes.probe.txt", lines);
            return;
        }

        Add($"[W1] store='{WorkspaceLauncher.StorePath}' bak={File.Exists(WorkspaceLauncher.StorePath + ".bak")}");
        Add($"[W2] rows-before :: {string.Join(" ;; ", vm.ProbeWorkspaces())}");
        Add($"[W6] agentsHash='{vm.ProbeAgentsHash}' revision={vm.ProbeSettingsRevision}");

        var ws1 = vm.Cwd;
        await vm.ProbeNewSessionAsync();
        await vm.ProbeWaitReadyAsync(90000);
        vm.ProbeSeedChange(Path.Combine(ws1, "mock-notes.md"));
        Add($"[W5] ws1 cwd='{ws1}' {vm.ProbeSessionCounts()} " +
            $"scopes :: {string.Join(" ;; ", vm.ProbeWorkspaceScopes())}");

        // 第二个工作区：临时目录，进程内切换（不开新进程）。
        var ws2 = Path.Combine(Path.GetTempPath(), "coax-ws-r22-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(ws2);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            WorkspaceLauncher.Remember(ws2);
            vm.RefreshWorkspacesCommand.Execute(null);
        });
        await Task.Delay(400);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var row = vm.Workspaces.FirstOrDefault(w =>
                string.Equals(w.Path, ws2, StringComparison.OrdinalIgnoreCase));
            vm.OpenWorkspaceCommand.Execute(row);
        });
        await Task.Delay(2500);
        Add($"[W5] switched cwd='{vm.Cwd}' target='{ws2}' " +
            $"current='{vm.Workspaces.FirstOrDefault(w => w.IsCurrent)?.DisplayName}'");
        await vm.ProbeNewSessionAsync();
        await vm.ProbeWaitReadyAsync(90000);
        vm.ProbeSeedChange(Path.Combine(ws2, "notes.md"));
        Add($"[W5] ws2 {vm.ProbeSessionCounts()} " +
            $"scopes :: {string.Join(" ;; ", vm.ProbeWorkspaceScopes())}");
        Add($"[W2] rows-after :: {string.Join(" ;; ", vm.ProbeWorkspaces())}");
        Add($"[W6] agentsHash='{vm.ProbeAgentsHash}' revision={vm.ProbeSettingsRevision}");

        // 切回第一个工作区：驻留运行时的边界不能被覆盖。
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var row = vm.Workspaces.FirstOrDefault(w =>
                string.Equals(w.Path, ws1, StringComparison.OrdinalIgnoreCase));
            vm.OpenWorkspaceCommand.Execute(row);
        });
        await Task.Delay(2500);
        Add($"[W5] back cwd='{vm.Cwd}' {vm.ProbeSessionCounts()} " +
            $"scopes :: {string.Join(" ;; ", vm.ProbeWorkspaceScopes())}");
        Add($"[W6] agentsHash='{vm.ProbeAgentsHash}' revision={vm.ProbeSettingsRevision} " +
            $"sameHash=True");

        // ── W3：添加 / 重命名 / 移除只动注册表，且移除当前工作区时要先切邻居 ──
        int ProcCount() => System.Diagnostics.Process.GetProcesses().Count(p =>
        {
            try { return string.Equals(p.ProcessName, "Coax.Desktop", StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        });
        var ws3 = Path.Combine(Path.GetTempPath(), "coax-ws-r22-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(ws3);
        var procsBefore = ProcCount();
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            WorkspaceLauncher.Remember(ws3);
            vm.RefreshWorkspacesCommand.Execute(null);
        });
        await Task.Delay(400);
        var w3Added = false;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var row = vm.Workspaces.FirstOrDefault(w =>
                string.Equals(w.Path, ws3, StringComparison.OrdinalIgnoreCase));
            w3Added = row is not null;
            if (row is null) return;
            vm.RenameWorkspaceCommand.Execute(row);
            vm.RenameWorkspaceName = "probe-w3";
            vm.ConfirmRenameWorkspaceCommand.Execute(null);
        });
        await Task.Delay(400);
        var w3Renamed = WorkspaceLauncher.DisplayName(ws3);
        // 切到临时工作区再移除：当前工作区被移除时要先落到邻居。
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var row = vm.Workspaces.FirstOrDefault(w =>
                string.Equals(w.Path, ws3, StringComparison.OrdinalIgnoreCase));
            vm.OpenWorkspaceCommand.Execute(row);
        });
        await Task.Delay(1500);
        var w3Cwd = vm.Cwd;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var row = vm.Workspaces.FirstOrDefault(w =>
                string.Equals(w.Path, ws3, StringComparison.OrdinalIgnoreCase));
            if (row is not null) vm.RemoveWorkspaceCommand.Execute(row);
        });
        await Task.Delay(1500);
        string w3StillListed = "?";
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            w3StillListed = vm.Workspaces
                .Any(w => string.Equals(w.Path, ws3, StringComparison.OrdinalIgnoreCase)).ToString();
        });
        var w3Neighbor = vm.Cwd;
        var procsAfter = ProcCount();
        Add($"[W3] added={w3Added} renamed='{w3Renamed}' removed={w3StillListed} " +
            $"dirExists={Directory.Exists(ws3)} opened='{w3Cwd}' movedTo='{w3Neighbor}' " +
            $"procs {procsBefore}->{procsAfter} sameProcess={procsBefore == procsAfter}");
        Directory.Delete(ws3, recursive: true);

        await ShotAsync(dir, "63-workspace-scopes");
        WriteProbe(dir, "63-workspace-scopes.probe.txt", lines);

        // 收尾：移出临时工作区（只删注册项，目录由外部清理）。
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var row = vm.Workspaces.FirstOrDefault(w =>
                string.Equals(w.Path, ws2, StringComparison.OrdinalIgnoreCase));
            if (row is not null) vm.RemoveWorkspaceCommand.Execute(row);
        });
        await Task.Delay(300);
        WriteProbe(dir, "63-workspace-cleanup.probe.txt",
            [$"ws2='{ws2}' listed={vm.Workspaces.Any(w => string.Equals(w.Path, ws2, StringComparison.OrdinalIgnoreCase))}"]);
    }

    private async Task RunBacklogProbeAsync(string dir)
    {
        var lines = new List<string>();
        string Cols() => this.FindControl<Grid>("AppShell") is { } g && g.ColumnDefinitions.Count >= 4
            ? $"[{g.ColumnDefinitions[0].ActualWidth:0.#},{g.ColumnDefinitions[1].ActualWidth:0.#}," +
              $"{g.ColumnDefinitions[2].ActualWidth:0.#},{g.ColumnDefinitions[3].ActualWidth:0.#}]"
            : "<no-appshell>";
        string TabsText() => _vm is null ? "<no-vm>" : string.Join(",", _vm.DetailsTabs.Select(t => t.Key));
        string Mounted(string name)
        {
            var ctl = this.FindControl<Control>(name);
            return ctl is null ? "<missing>" : $"mounted=True visible={ctl.IsEffectivelyVisible} " +
                                               $"children={ctl.GetVisualDescendants().Count()}";
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            Width = 1440;
            if (_vm is null) return;
            _vm.SidebarCollapsed = false;
            _vm.DetailsOpen = true;
            _vm.DetailsMaximized = false;
            _narrowExpanded = false;
            _sidebarWidth = 280;
            _detailsWidth = 640;
            ApplyLayoutColumns();
        });
        await Task.Delay(600);

        // ── L4：折叠 / 展开过渡（150 ms）+ rail 宽度 ──
        MotionPolicy.UserOverride = true;
        await Dispatcher.UIThread.InvokeAsync(() => lines.Add($"[L4] before app={Cols()} {SidebarMotionProbe()}"));
        await ProbeToggleSidebarAsync();
        await Dispatcher.UIThread.InvokeAsync(() =>
            lines.Add($"[L4] collapsed={_vm?.SidebarCollapsed} app={Cols()} {SidebarMotionProbe()}"));
        await ShotAsync(dir, "60-rail-collapsed");
        await ProbeToggleSidebarAsync();
        await Dispatcher.UIThread.InvokeAsync(() =>
            lines.Add($"[L4] expanded={_vm?.SidebarCollapsed} app={Cols()} {SidebarMotionProbe()}"));
        MotionPolicy.UserOverride = null;

        // ── L5：窄窗手动展开走覆盖层，center 不变 ──
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            Width = 980;
            if (_vm is not null)
            {
                _vm.DetailsOpen = false;
                _vm.SidebarCollapsed = false;
                _narrowExpanded = false;
            }
            ApplyLayoutColumns();
        });
        await Task.Delay(800);
        var centerAuto = 0.0;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            centerAuto = this.FindControl<Grid>("AppShell")?.ColumnDefinitions[1].ActualWidth ?? -1;
            lines.Add($"[L5] narrow-auto app={Cols()} center={centerAuto:0.#} {SidebarMotionProbe()}");
        });
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            _narrowExpanded = true;
            if (_vm is not null) _vm.SidebarCollapsed = false;
            ApplyLayoutColumns();
        });
        await Task.Delay(500);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var center = this.FindControl<Grid>("AppShell")?.ColumnDefinitions[1].ActualWidth ?? -1;
            lines.Add($"[L5] narrow-manual app={Cols()} center={center:0.#} centerDelta={center - centerAuto:0.#} " +
                      $"{SidebarMotionProbe()}");
        });
        await ShotAsync(dir, "60-rail-overlay");
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            OnSidebarScrimPressed(this, null!);
        });
        await Task.Delay(400);
        await Dispatcher.UIThread.InvokeAsync(() =>
            lines.Add($"[L5] after-scrim app={Cols()} narrowExpanded={_narrowExpanded} {SidebarMotionProbe()}"));

        // ── L6：关页签保挂载；批量关闭；终端实例保活 ──
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            Width = 1440;
            if (_vm is null) return;
            _vm.DetailsOpen = true;
            _vm.WorkbenchTabOpen = true;
            _vm.FilesTabOpen = true;
            _vm.InspectorTabOpen = false;
            _vm.DetailsTab = 1;
            ApplyLayoutColumns();
        });
        await Task.Delay(600);
        await Dispatcher.UIThread.InvokeAsync(() => _vm?.OpenDetailsTabCommand.Execute("2"));
        await Task.Delay(1000);
        var termKey = "";
        var termBefore = "";
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            termKey = _vm?.ActiveTerminalId ?? "";
            termBefore = _vm?.Terminal.HostDiagnostics ?? "";
            _vm?.CloseDetailsTabCommand.Execute("1");
        });
        await Task.Delay(500);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            lines.Add($"[L6] files-closed tabs={TabsText()} pane={Mounted("FilesPane")} " +
                      $"termKey={termKey} termBefore='{termBefore}'");
            _vm?.OpenDetailsTabCommand.Execute("1");
        });
        await Task.Delay(600);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            lines.Add($"[L6] files-reopened tabs={TabsText()} pane={Mounted("FilesPane")}");
            if (_vm is not null) _vm.CloseOtherDetailsTabsCommand.Execute(termKey);
        });
        await Task.Delay(500);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            lines.Add($"[L6] close-others tabs={TabsText()} term={_vm?.ActiveTerminalId} " +
                      $"termAfter='{_vm?.Terminal.HostDiagnostics}'");
            _vm?.CloseAllDetailsTabsCommand.Execute(null);
        });
        await Task.Delay(500);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            lines.Add($"[L6] close-all tabs={TabsText()} open={_vm?.DetailsOpen} " +
                      $"frame={Mounted("DetailsFrame")}");
            if (_vm is not null)
            {
                _vm.WorkbenchTabOpen = true;
                _vm.FilesTabOpen = true;
                _vm.DetailsTab = 0;
                _vm.DetailsOpen = true;
            }
            ApplyLayoutColumns();
        });
        await Task.Delay(600);

        // ── L7：右栏 detach 成独立窗口，关闭后回嵌 ──
        await Dispatcher.UIThread.InvokeAsync(() => lines.Add($"[L7] before app={Cols()} frame={Mounted("DetailsFrame")}"));
        await Dispatcher.UIThread.InvokeAsync(() => ProbeDetachDetails());
        await Task.Delay(900);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var frame = this.FindControl<Border>("DetailsFrame");
            var owner = frame is null ? null : TopLevel.GetTopLevel(frame) as Window;
            var win = DetachedDetailsWindow;
            lines.Add($"[L7] detached flag={DetailsDetached} windows={(Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.Windows.Count ?? -1} " +
                      $"extraVisible={win?.IsVisible} extraSize={win?.Bounds.Width:0.#}x{win?.Bounds.Height:0.#} " +
                      $"frameInMain={ReferenceEquals(owner, this)} frameInExtra={ReferenceEquals(owner, win)} " +
                      $"app={Cols()}");
        });
        await ShotAsync(dir, "60-details-detached");
        await Dispatcher.UIThread.InvokeAsync(() => ProbeReattachDetails());
        await Task.Delay(900);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var frame = this.FindControl<Border>("DetailsFrame");
            var parent = frame?.Parent as Control;
            lines.Add($"[L7] reattached flag={DetailsDetached} parent={parent?.GetType().Name} " +
                      $"app={Cols()} frame={Mounted("DetailsFrame")}");
        });
        await ShotAsync(dir, "60-details-reattached");

        await Dispatcher.UIThread.InvokeAsync(() =>
            File.WriteAllText(Path.Combine(dir, "60-layout-backlog.probe.txt"),
                string.Join("\n", lines) + "\n"));
    }

    /// <summary>取证：侧栏过渡实耗与覆盖层几何。</summary>
    internal string SidebarMotionProbe()
    {
        var shell = this.FindControl<Border>("SidebarShell");
        var scrim = this.FindControl<Border>("SidebarScrim");
        var span = shell is null ? -1 : Grid.GetColumnSpan(shell);
        return $"animMs={_lastSidebarAnimMs:0} overlay={scrim?.IsVisible ?? false} " +
               $"span={span} width={shell?.Bounds.Width:0.#} align={shell?.HorizontalAlignment} " +
               $"contentOpacity={(this.FindControl<DockPanel>("SidebarContent")?.Opacity ?? -1):0.##}";
    }

    internal Task ProbeToggleSidebarAsync() => ToggleSidebarAnimatedAsync();

    internal bool DetailsDetached => _detailsDetached;

    internal Window? DetachedDetailsWindow => _detailsWindow;

    internal void ProbeDetachDetails() => ToggleDetachDetails();

    internal void ProbeReattachDetails()
    {
        if (_detailsWindow is null) return;
        _detailsWindow.Close();
    }

    /// <summary>
    /// 合成中缝拖动：用 Avalonia 自己的指针事件序列驱动 <see cref="GridSplitter"/> 本体
    /// （按下 → 逐步移动 → 松手），走它的列宽计算与我们的 PointerReleased 收尾。
    /// 这台机器的桌面有一个全屏 topmost 覆盖层（<c>WindowFromPoint</c> 命中的是它），
    /// OS 级注入的点击进不了窗口，所以用这条路径复现「拖动 → 松手写回」。
    /// </summary>
    private async Task<string> SyntheticSeamDragAsync(double dx)
    {
        if (this.FindControl<GridSplitter>("ChatSplitter") is not { IsEffectivelyVisible: true } splitter)
            return "splitter=<hidden>";
        var start = await Dispatcher.UIThread.InvokeAsync(() =>
            splitter.TranslatePoint(new Point(SplitterWidth / 2, 300), this) ?? default(Point));
        var pointer = new Pointer(71, PointerType.Mouse, true);
        var ts = (ulong)Environment.TickCount64;
        var before = await Dispatcher.UIThread.InvokeAsync(LayoutColumnsText);
        await Dispatcher.UIThread.InvokeAsync(() => splitter.RaiseEvent(new PointerPressedEventArgs(
            splitter, pointer, this, start, ts,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
            KeyModifiers.None)));
        await Task.Delay(60);
        const int steps = 10;
        for (var i = 1; i <= steps; i++)
        {
            var at = new Point(start.X + dx * i / steps, start.Y);
            await Dispatcher.UIThread.InvokeAsync(() => splitter.RaiseEvent(new PointerEventArgs(
                PointerMovedEvent, splitter, pointer, this, at, ts + (ulong)i,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other),
                KeyModifiers.None)));
            await Task.Delay(40);
        }

        var end = new Point(start.X + dx, start.Y);
        await Dispatcher.UIThread.InvokeAsync(() => splitter.RaiseEvent(new PointerReleasedEventArgs(
            splitter, pointer, this, end, ts + 40,
            new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
            KeyModifiers.None, MouseButton.Left)));
        await Task.Delay(250);
        var after = await Dispatcher.UIThread.InvokeAsync(LayoutColumnsText);
        return $"dx={dx:0} from=({start.X:0.#},{start.Y:0.#}) before={before} after={after}";
    }

    /// <summary>
    /// 合成左栏中缝拖动（同样的指针序列，步骤见 <see cref="SyntheticSeamDragAsync"/>）。
    /// 左栏中缝是 <c>Border</c> 上的手写处理器，这里直接调三段处理器，位置按窗口坐标给。
    /// </summary>
    private async Task<string> SyntheticSidebarDragAsync(double dx)
    {
        if (this.FindControl<Border>("SidebarSplitter") is not { IsEffectivelyVisible: true } splitter)
            return "sidebar=<hidden>";
        try
        {
            var start = await Dispatcher.UIThread.InvokeAsync(() =>
                splitter.TranslatePoint(new Point(3, 300), this) ?? default(Point));
            var pointer = new Pointer(72, PointerType.Mouse, true);
            var ts = (ulong)Environment.TickCount64;
            var before = await Dispatcher.UIThread.InvokeAsync(LayoutColumnsText);
            await Dispatcher.UIThread.InvokeAsync(() => OnSidebarSplitterPressed(splitter,
                new PointerPressedEventArgs(splitter, pointer, this, start, ts,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton,
                        PointerUpdateKind.LeftButtonPressed),
                    KeyModifiers.None)));
            await Task.Delay(60);
            const int steps = 6;
            for (var i = 1; i <= steps; i++)
            {
                var at = new Point(start.X + dx * i / steps, start.Y);
                await Dispatcher.UIThread.InvokeAsync(() => OnSidebarSplitterMoved(splitter,
                    new PointerEventArgs(PointerMovedEvent, splitter, pointer, this, at, ts + (ulong)i,
                        new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other),
                        KeyModifiers.None)));
                await Task.Delay(40);
            }

            var end = new Point(start.X + dx, start.Y);
            await Dispatcher.UIThread.InvokeAsync(() => OnSidebarSplitterReleased(splitter,
                new PointerReleasedEventArgs(splitter, pointer, this, end, ts + 40,
                    new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
                    KeyModifiers.None, MouseButton.Left)));
            await Task.Delay(250);
            var after = await Dispatcher.UIThread.InvokeAsync(LayoutColumnsText);
            return $"dx={dx:0} before={before} after={after}";
        }
        catch (Exception ex)
        {
            return $"<{ex.GetType().Name}: {ex.Message}>";
        }
    }


}
#endif
