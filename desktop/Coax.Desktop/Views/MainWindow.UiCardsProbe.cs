using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Coax.Desktop.Controls;

namespace Coax.Desktop.Views;

/// <summary>
/// 2026-12-12：三条需求的真实宿主取证入口（仅 --shot 探针）：
/// worker 思考结束态 / 批量折叠分支、Markdown 表格铺满、JSON 卡与截断工具输出。
/// </summary>
public partial class MainWindow
{
    private async Task RunUiCardsProbeAsync(string dir)
    {
        var lines = new List<string>();

        // ── 启动后的页签恢复会晚于本次探针：等它落定再切工作台，并等首条消息建好会话 ──
        await Task.Delay(2500);
        for (var wait = 0; wait < 30; wait++)
        {
            if (await Dispatcher.UIThread.InvokeAsync(() => _vm?.ProbeHasActiveSession == true)) break;
            await Task.Delay(500);
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_vm is not { } vm) return;
            vm.WorkflowMainMode = false;
            vm.Details.ShowPaneTab(0);
            vm.DetailsTab = 0;
            vm.DetailsOpen = true;
            vm.WorkbenchTabOpen = true;
            if (vm.Workers.Count == 0)
            {
                vm.Workers.Add(new Coax.Desktop.ViewModels.WorkerRow(
                    new ChatACP.WorkerServer.Core.WorkerListItem
                    {
                        WorkerId = "probe-worker",
                        Label = "probe-worker",
                        Status = "running",
                        Busy = false,
                    }));
            }

            vm.SelectedWorker = vm.Workers[0];
        });
        await Task.Delay(700);
        var panes = await Dispatcher.UIThread.InvokeAsync(() =>
            _vm is { } vm
                ? $"workbench={vm.ShowWorkbenchPanel} open={vm.DetailsOpen} tab={vm.DetailsTab} " +
                  $"tabOpen={vm.WorkbenchTabOpen} picker={vm.DetailsPickerOpen} mode={vm.WorkflowMainMode}"
                : "no-vm");
        lines.Add($"[MD] panes {panes}");

        var fold = await Dispatcher.UIThread.InvokeAsync(() => _vm?.ProbeWorkerFoldSync() ?? "no-vm");
        var foldOk = fold.Contains("doneRunning=false", StringComparison.OrdinalIgnoreCase) &&
                     fold.Contains("stickyDoneFold=Expanded", StringComparison.Ordinal) &&
                     fold.Contains("runningFold=Preview", StringComparison.Ordinal) &&
                     fold.Contains("firstDoneRunning=False", StringComparison.Ordinal) &&
                     fold.Contains("firstDoneFold=Expanded", StringComparison.Ordinal);
        lines.Add($"[MD] worker-fold {fold} ok={foldOk}");

        var keys = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_vm is not { } vm) return "no-vm";
            var view = this.GetVisualDescendants().OfType<Control>()
                .FirstOrDefault(c => string.Equals(c.Name, "WorkerView", StringComparison.Ordinal));
            var button = view?.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(b => b.Focusable && b.IsEffectivelyVisible);
            var focused = button?.Focus() == true;
            var panel = WorkerPanelFocused();
            var before = string.Join(",", vm.WorkerTranscript.OfType<Coax.Desktop.ViewModels.ThoughtRow>()
                .Select(t => t.FoldMode.ToString()));
            ToggleAllThinking();
            var expand = string.Join(",", vm.WorkerTranscript.OfType<Coax.Desktop.ViewModels.ThoughtRow>()
                .Select(t => t.FoldMode.ToString()));
            ToggleAllThinking();
            var collapse = string.Join(",", vm.WorkerTranscript.OfType<Coax.Desktop.ViewModels.ThoughtRow>()
                .Select(t => t.FoldMode.ToString()));
            return $"view={view is not null} focus={focused} panel={panel} " +
                   $"before=[{before}] expand=[{expand}] collapse=[{collapse}]";
        });
        var keysOk = keys.Contains("panel=True", StringComparison.Ordinal) &&
                     keys.Contains("expand=[Expanded", StringComparison.Ordinal) &&
                     keys.Contains("collapse=[Collapsed", StringComparison.Ordinal);
        lines.Add($"[MD] worker-keys {keys} ok={keysOk}");

        // ── 会话流：围栏 / 裸 JSON 卡 + 两列表格 + 截断 JSON 工具行 ──
        var seeded = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_vm is not { } vm) return "no-vm";
            // 工具行先入，助手正文后入，使其落在列表尾部、滚动到底后仍在视口内。
            var tool = vm.ProbeSeedJsonToolRow();
            var transcript = vm.ProbeSeedJsonTranscript();
            return $"transcript={transcript};tool={tool}";
        });
        lines.Add($"[MD] seed {seeded} " +
                  $"ok={seeded.Contains("sectionJson=true", StringComparison.OrdinalIgnoreCase)}");

        await Task.Delay(1500);
        await Dispatcher.UIThread.InvokeAsync(() =>
            FindNamed<ScrollViewer>("TranscriptScroll")?.ScrollToEnd());
        await Task.Delay(800);
        var chat = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var blocks = this.GetVisualDescendants().OfType<MarkdownBlock>()
                .Where(b => b.IsEffectivelyVisible).ToList();
            var cards = this.GetVisualDescendants().OfType<JsonCard>()
                .Where(c => c.IsEffectivelyVisible).ToList();
            var trees = cards.Select(c => c.GetVisualDescendants().OfType<JsonTree>().Count()).ToList();
            var parts = new List<string>();
            var tables = 0;
            var filled = 0;
            foreach (var block in blocks)
            {
                foreach (var table in block.GetVisualDescendants().OfType<Border>()
                             .Where(b => b.Classes.Contains("mdTable")))
                {
                    tables++;
                    if (Math.Abs(table.Bounds.Width - block.Bounds.Width) <= 2) filled++;
                    parts.Add($"host={block.Bounds.Width:0.#}/table={table.Bounds.Width:0.#}");
                }
            }

            var cardsOk = cards.Count == 2 && trees.Count == 2 && trees.All(n => n >= 1);
            var tablesOk = tables >= 1 && filled == tables;
            return $"blocks={blocks.Count} cards={cards.Count} trees=[{string.Join(",", trees)}] " +
                   $"tables={tables} filled={filled} cardsOk={cardsOk} tablesOk={tablesOk} " +
                   $"[{string.Join(";", parts)}]";
        });
        var chatOk = chat.Contains("cardsOk=True", StringComparison.Ordinal) &&
                     chat.Contains("tablesOk=True", StringComparison.Ordinal);
        lines.Add($"[MD] chat {chat} ok={chatOk}");

        await ShotAsync(dir, "60-md-cards");
        await DumpTreeAsync(dir, "60-md-cards");
        await DumpStylesAsync(dir, "60-md-cards");

        // ── 文件查看器：同一份 Markdown 样例里的表格也要铺满内容宽 ──
        var mdPath = Path.Combine(_vm?.Cwd ?? Directory.GetCurrentDirectory(),
            "docs", "evidence", "2026-10-20", "markdown-demo.md");
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_vm is null) return;
            if (!_vm.ShowFilesPanel) _vm.ToggleSidePaneCommand.Execute(null);
            _vm.FileViewer.Open(mdPath);
        });
        await Task.Delay(1200);
        var viewer = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var blocks = this.GetVisualDescendants().OfType<MarkdownBlock>()
                .Where(b => b.IsEffectivelyVisible).ToList();
            var parts = new List<string>();
            var fills = 0;
            var tables = 0;
            foreach (var block in blocks)
            {
                foreach (var table in block.GetVisualDescendants().OfType<Border>()
                             .Where(b => b.Classes.Contains("mdTable")))
                {
                    tables++;
                    var delta = Math.Abs(table.Bounds.Width - block.Bounds.Width);
                    if (delta <= 2) fills++;
                    parts.Add($"host={block.Bounds.Width:0.#}/table={table.Bounds.Width:0.#}");
                }
            }

            var tablesOk = tables >= 1 && fills == tables;
            return $"tables={tables} filled={fills} tablesOk={tablesOk} [{string.Join(";", parts)}]";
        });
        var viewerOk = viewer.Contains("tablesOk=True", StringComparison.Ordinal);
        lines.Add($"[MD] viewer {viewer} ok={viewerOk}");

        await ShotAsync(dir, "61-md-viewer");
        await DumpTreeAsync(dir, "61-md-viewer");
        WriteProbe(dir, "60-md-cards.probe.txt", lines);
    }
}
