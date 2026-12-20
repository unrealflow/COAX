#if COAX_PROBE
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

/// <summary>
/// D1 右栏主 / 副组分屏取证（<c>COAX_PROBE_PANES=1</c>）：开右栏并起一条终端 →
/// 把该终端页签拆到副组 → 断言视图实例与 PTY 不变、副组列宽与比例生效 → 并回主组 →
/// 落盘读回 pane 树（第二叶含该终端）。
/// </summary>
public partial class MainWindow
{
    private async Task RunPanesProbeAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        var lines = new List<string>();

        void Add(string text) => lines.Add(text);

        // VM 由 window.Opened 以 Background 优先级创建，快探针不等 --shot-wait 会先跑到这里。
        for (var i = 0; i < 120 && _vm is null; i++) await Task.Delay(100);
        var vm = _vm;
        if (vm is null)
        {
            Add("[PD0] vm=<null>");
            WriteProbe(dir, "80-panes.probe.txt", lines);
            return;
        }

        // 布局按工作区落盘：上一轮探针可能留下分屏，先归零再量本轮。
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            vm.MergeDetailsGroupsCommand.Execute(null);
            vm.Details.SetGroupRatio(0.5);
            SaveLayout();
        });
        await Task.Delay(200);

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            vm.DetailsOpen = true;
            vm.DetailsMaximized = false;
            vm.Details.SetPaneTabOpen(1, true);
            vm.NewTerminalTabCommand.Execute(null);
        });
        for (var i = 0; i < 50 && vm.Terminals.Count == 0; i++) await Task.Delay(100);

        var termId = vm.Terminals.Count > 0 ? vm.Terminals[^1].Id : "";
        var termRow = vm.Terminals.FirstOrDefault(t => string.Equals(t.Id, termId, StringComparison.Ordinal));
        var pidBefore = 0;
        if (termRow is not null)
        {
            await Dispatcher.UIThread.InvokeAsync(() => termRow.Terminal.EnsureStarted());
            for (var i = 0; i < 80; i++)
            {
                await Task.Delay(100);
                if (await Dispatcher.UIThread.InvokeAsync(() => termRow.Terminal.ChildPid) > 0) break;
            }
            pidBefore = await Dispatcher.UIThread.InvokeAsync(() => termRow.Terminal.ChildPid);
        }

        var viewBefore = await Dispatcher.UIThread.InvokeAsync(() => TerminalViewFor(termId));
        var widthBefore = await WaitColumnWidthAsync(2, min: 0);
        Add($"[PD0] before split={vm.Details.GroupSplit} terminals={vm.Terminals.Count} " +
            $"termId='{termId}' pid={pidBefore} view={(viewBefore is null ? "null" : "ok")} " +
            $"secondaryW={widthBefore:0.0}");

        // 拆出终端页签到副组。
        await Dispatcher.UIThread.InvokeAsync(() => vm.SplitDetailsTabCommand.Execute(termId));
        var splitSeen = false;
        for (var i = 0; i < 50 && !splitSeen; i++)
        {
            await Task.Delay(100);
            splitSeen = await Dispatcher.UIThread.InvokeAsync(() =>
                vm.Details.GroupSplit &&
                vm.SecondaryTabs.Any(t => string.Equals(t.Key, termId, StringComparison.Ordinal)));
        }

        var widthSplit = await WaitColumnWidthAsync(2, min: 20);
        var afterSplit = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var view = TerminalViewFor(termId);
            var host = FindNamed<Panel>("SecondaryPaneHost");
            return (vm.Details.GroupSplit,
                vm.Terminals.Count,
                string.Join(",", vm.SecondaryTabs.Select(t => t.Key)),
                termRow?.Terminal.ChildPid ?? -1,
                ReferenceEquals(view, viewBefore),
                (view?.Parent as Control)?.Name ?? "",
                host?.Children.Count ?? -1);
        });
        var splitOk = splitSeen && afterSplit.Item1 && afterSplit.Item4 == pidBefore &&
                      afterSplit.Item5 && afterSplit.Item6 == "SecondaryPaneHost" &&
                      afterSplit.Item7 > 0 && widthSplit > 20;
        Add($"[PD1] split ok={splitOk} groupSplit={afterSplit.Item1} terminals={afterSplit.Item2} " +
            $"secondaryTabs='{afterSplit.Item3}' pid={afterSplit.Item4} sameView={afterSplit.Item5} " +
            $"viewParent='{afterSplit.Item6}' hostChildren={afterSplit.Item7} secondaryW={widthSplit:0.0}");

        // 组间比例 0.4：宽度按比例收窄（同一列的两个星号值）。
        await Dispatcher.UIThread.InvokeAsync(() => { vm.Details.SetGroupRatio(0.4); ApplyDetailsGroupColumns(); });
        var widthRatio = await WaitColumnWidthAsync(2, min: 20);
        var ratioOk = widthSplit > 20 && widthRatio > 20 && widthRatio < widthSplit;
        Add($"[PD2] ratio0.4 ok={ratioOk} secondaryW={widthRatio:0.0} before={widthSplit:0.0}");

        if (!Services.ProbeSummary.Fast)
        {
            await ShotAsync(dir, "80-panes-split");
            await DumpTreeAsync(dir, "80-panes-split");
        }

        // 并回主组：终端视图回到主组宿主，PTY 仍是同一个。
        await Dispatcher.UIThread.InvokeAsync(() => vm.MergeDetailsGroupsCommand.Execute(null));
        var mergeSeen = false;
        for (var i = 0; i < 50 && !mergeSeen; i++)
        {
            await Task.Delay(100);
            mergeSeen = await Dispatcher.UIThread.InvokeAsync(() => !vm.Details.GroupSplit);
        }
        var afterMerge = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var view = TerminalViewFor(termId);
            return (vm.Details.GroupSplit,
                vm.SecondaryTabs.Count,
                termRow?.Terminal.ChildPid ?? -1,
                ReferenceEquals(view, viewBefore),
                (view?.Parent as Control)?.Name ?? "");
        });
        var mergeOk = mergeSeen && !afterMerge.Item1 && afterMerge.Item2 == 0 &&
                      afterMerge.Item3 == pidBefore && afterMerge.Item4 &&
                      afterMerge.Item5 == "TerminalPaneHosts";
        Add($"[PD3] merge ok={mergeOk} groupSplit={afterMerge.Item1} secondaryTabs={afterMerge.Item2} " +
            $"pid={afterMerge.Item3} sameView={afterMerge.Item4} viewParent='{afterMerge.Item5}'");

        // D1 原生拖放：单组时把页签拖到本组条右侧 25%（与真实 PointerReleased 同一条路径）。
        var dropIntoSecondary = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (FindNamed<Control>("DetailsContent") is not { } content ||
                content.TranslatePoint(new Point(content.Bounds.Width * 0.9, content.Bounds.Height * 0.5), this)
                    is not { } point) return (default(Point), false);
            return (point, true);
        });
        if (!dropIntoSecondary.Item2)
        {
            Add("[PD3b] native-drag ok=False drop-point=<null>");
        }
        else
        {
            await Dispatcher.UIThread.InvokeAsync(() => ReleaseDetailsTabDrag(termId, dropIntoSecondary.Item1));
            var dragSplit = false;
            for (var i = 0; i < 50 && !dragSplit; i++)
            {
                await Task.Delay(100);
                dragSplit = await Dispatcher.UIThread.InvokeAsync(() =>
                    vm.Details.GroupSplit &&
                    vm.SecondaryTabs.Any(t => string.Equals(t.Key, termId, StringComparison.Ordinal)));
            }
            var dragState = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var view = TerminalViewFor(termId);
                var host = FindNamed<Panel>("SecondaryPaneHost");
                return (ReferenceEquals(view, viewBefore), (view?.Parent as Control)?.Name ?? "",
                    host?.Children.Count ?? -1, termRow?.Terminal.ChildPid ?? -1);
            });
            var dragOk = dragSplit && dragState.Item1 && dragState.Item4 == pidBefore &&
                         dragState.Item2 == "SecondaryPaneHost" && dragState.Item3 == 1;
            Add($"[PD3b] native-drag ok={dragOk} split={dragSplit} sameView={dragState.Item1} " +
                $"pid={dragState.Item4} viewParent='{dragState.Item2}' hostChildren={dragState.Item3}");

            // 再拖回主组：落在本组内容区，仍走同一条释放路径。
            var dropIntoPrimary = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (FindNamed<Control>("DetailsContent") is not { } content ||
                    content.TranslatePoint(new Point(content.Bounds.Width * 0.5, content.Bounds.Height * 0.5), this)
                        is not { } point) return (default(Point), false);
                return (point, true);
            });
            await Dispatcher.UIThread.InvokeAsync(() => ReleaseDetailsTabDrag(termId, dropIntoPrimary.Item1));
            var dragMerge = false;
            for (var i = 0; i < 50 && !dragMerge; i++)
            {
                await Task.Delay(100);
                dragMerge = await Dispatcher.UIThread.InvokeAsync(() => !vm.Details.GroupSplit);
            }
            var dragBack = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var view = TerminalViewFor(termId);
                return (ReferenceEquals(view, viewBefore), (view?.Parent as Control)?.Name ?? "",
                    termRow?.Terminal.ChildPid ?? -1);
            });
            Add($"[PD3c] native-drag-back ok={dragMerge && dragBack.Item1 && dragBack.Item3 == pidBefore} " +
                $"merged={dragMerge} sameView={dragBack.Item1} pid={dragBack.Item3} viewParent='{dragBack.Item2}'");
        }

        // 落盘 → 读回：pane 树第二叶挂该终端，比例随树保存；活主机按树恢复出同样的副组。
        await Dispatcher.UIThread.InvokeAsync(() => vm.SplitDetailsTabCommand.Execute(termId));
        await Task.Delay(300);
        await Dispatcher.UIThread.InvokeAsync(() => SaveLayout());
        var saved = Services.LayoutStore.Load().WorkspaceFor(vm.Cwd);
        var tree = saved.PaneTree;
        var leaves = tree?.Leaves().ToList() ?? [];
        var treeTerminals = leaves.SelectMany(l => l.Tabs ?? [])
            .Where(r => r.Kind == 2)
            .Select(r => r.TerminalId ?? "")
            .ToList();
        var restored = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            vm.Details.RestorePaneTree(tree);
            vm.Details.RefreshDetailsTabs();
            return (vm.Details.GroupSplit, vm.Details.GroupRatio,
                string.Join(",", vm.Details.SecondaryTabs.Select(t => t.Key)));
        });
        var persistOk = leaves.Count == 2 && treeTerminals.Contains(termId) &&
                        Math.Abs((tree?.Ratio ?? 0) - 0.4) < 0.01 &&
                        restored.Item1 && Math.Abs(restored.Item2 - 0.4) < 0.01 &&
                        string.Equals(restored.Item3, termId, StringComparison.Ordinal);
        Add($"[PD4] persist ok={persistOk} leaves={leaves.Count} ratio={tree?.Ratio:0.00} " +
            $"treeTerminals='{string.Join(",", treeTerminals)}' restoredSplit={restored.Item1} " +
            $"restoredRatio={restored.Item2:0.00} restoredTabs='{restored.Item3}'");

        WriteProbe(dir, "80-panes.probe.txt", lines);
    }

    /// <summary>终端视图实例（<c>_terminalViews</c> 的键以工作目录与 id 用 \u001f 拼接）。</summary>
    private ContentControl? TerminalViewFor(string id)
    {
        foreach (var entry in _terminalViews)
            if (entry.Key.EndsWith("\u001f" + id, StringComparison.Ordinal)) return entry.Value;
        return null;
    }

    /// <summary>右栏内部分屏列的实际宽度（0/1/2 = 主组 / 拖动条 / 副组）；等布局追上再读。</summary>
    private async Task<double> WaitColumnWidthAsync(int column, double min)
    {
        var width = 0.0;
        for (var i = 0; i < 30; i++)
        {
            await Task.Delay(100);
            width = await Dispatcher.UIThread.InvokeAsync(() => ColumnWidth(this, column));
            if (width > min) break;
        }
        return width;
    }

    private static double ColumnWidth(MainWindow window, int column)
    {
        if (window.FindControl<Grid>("DetailsGroupsGrid") is not { } grid ||
            grid.ColumnDefinitions.Count <= column) return -1;
        return grid.ColumnDefinitions[column].ActualWidth;
    }
}
#endif
