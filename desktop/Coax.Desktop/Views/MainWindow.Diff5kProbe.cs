using System.Diagnostics;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

/// <summary>
/// PF2 取证（<c>COAX_PROBE_DIFF5K=1</c>）：5,000+ 行 diff 的首帧、滚动帧与实际实现窗口。
/// 合成的 <see cref="ChangeEntry"/> 只新增行（不做 LCS），直接走 FillDiffView 的虚拟化分支；
/// 断言虚拟化面板只实现视口附近的行，并记录首帧 / 滚动帧耗时。
/// </summary>
public partial class MainWindow
{
    private async Task RunDiff5kProbeAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        var lines = new List<string>();
        void Add(string text) => lines.Add(text);

        for (var i = 0; i < 120 && _vm is null; i++) await Task.Delay(100);
        var vm = _vm;
        if (vm is null)
        {
            Add("[DP0] vm=<null>");
            WriteProbe(dir, "68-diff5k.probe.txt", lines);
            return;
        }

        const int diffRows = 5_050;
        var body = new StringBuilder(diffRows * 24);
        for (var i = 1; i <= diffRows; i++) body.Append("line ").Append(i).Append(" value\n");
        var path = Path.Combine(vm.Cwd, "probe-diff-5k.txt");
        var buildClock = Stopwatch.StartNew();
        var entry = new ChangeEntry(path, before: "", after: body.ToString(),
            baselineKnown: true, source: "probe-diff5k", computeDiff: true);
        var buildMs = buildClock.Elapsed.TotalMilliseconds;
        // PF2：把「造 diff（LCS/分段）」与「首帧渲染」分开记，首帧预算才可归因。
        Add($"[DP0] pf2.build ok={entry.DiffLines.Count > 5_000} diffBuildMs={buildMs:0.0} " +
            $"rows={entry.DiffLines.Count} added={entry.Added} removed={entry.Removed}");

        var firstClock = Stopwatch.StartNew();
        var opened = await Dispatcher.UIThread.InvokeAsync(() =>
            vm.CliShowDiffEntry(entry));
        await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Render);
        await Task.Delay(120);
        var firstFrameMs = firstClock.Elapsed.TotalMilliseconds;

        // Diff 覆盖层里的虚拟化面板：只认承载 DiffLine 行的那一个（会话流同一个控件类型）。
        var panel = await Dispatcher.UIThread.InvokeAsync(() =>
            this.GetVisualDescendants().OfType<Controls.TranscriptVirtualizingPanel>()
                .FirstOrDefault(p => p.GetVisualDescendants().OfType<Border>()
                    .Any(b => b.Classes.Contains("diffLineRow") || b.Classes.Contains("diffSplitCell"))));
        var scroll = await Dispatcher.UIThread.InvokeAsync(() =>
            panel?.GetVisualAncestors().OfType<ScrollViewer>().FirstOrDefault());
        var realized = await Dispatcher.UIThread.InvokeAsync(() => panel?.GetRealizedElements().Count ?? -1);
        Add($"[DP1] pf2.first-frame ok={opened && panel is not null} rows={vm.DiffLines.Count} " +
            $"realized={realized} firstFrameMs={firstFrameMs:0.0}");

        if (panel is null || scroll is null)
        {
            WriteProbe(dir, "68-diff5k.probe.txt", lines);
            return;
        }

        // 滚动帧：每次下移一屏（与用户滚轮同量级），等一帧 Render 再计时。先滚一次预热。
        var extent = await Dispatcher.UIThread.InvokeAsync(() => scroll.Extent.Height);
        var viewport = await Dispatcher.UIThread.InvokeAsync(() => scroll.Viewport.Height);
        var travel = Math.Max(1, extent - viewport);
        var step = Math.Max(1, viewport);
        var frames = (int)Math.Min(30, Math.Ceiling(travel / step));
        await Dispatcher.UIThread.InvokeAsync(() => scroll.Offset = new Vector(0, 0));
        await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Render);
        await Task.Delay(200);
        var frameMs = new List<double>(frames);
        var realizedMax = 0;
        for (var i = 1; i <= frames; i++)
        {
            var at = step * i;
            var clock = Stopwatch.StartNew();
            await Dispatcher.UIThread.InvokeAsync(() =>
                scroll.Offset = new Vector(0, at));
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Render);
            frameMs.Add(clock.Elapsed.TotalMilliseconds);
            realizedMax = Math.Max(realizedMax,
                await Dispatcher.UIThread.InvokeAsync(() => panel.GetRealizedElements().Count));
        }

        var sorted = frameMs.OrderBy(x => x).ToList();
        double PctOf(double q) => sorted[Math.Clamp((int)Math.Ceiling(sorted.Count * q) - 1, 0, sorted.Count - 1)];
        var realizedFinal = await Dispatcher.UIThread.InvokeAsync(() => panel.GetRealizedElements().Count);
        Add($"[DP2] pf2.scroll frames={frames} p50={PctOf(0.5):0.00} p95={PctOf(0.95):0.00} " +
            $"max={sorted[^1]:0.00} gt16={frameMs.Count(x => x > 16)} realized={realizedFinal} " +
            $"realizedMax={realizedMax} extent={extent:0} viewport={viewport:0}");
        Add($"[DP3] pf2.virtualized ok={realizedFinal > 0 && realizedFinal < diffRows / 5} " +
            $"realized={realizedFinal} rows={vm.DiffLines.Count}");

        if (!ProbeSummary.Fast)
        {
            await ShotAsync(dir, "68-diff5k-top");
            await Dispatcher.UIThread.InvokeAsync(() =>
                scroll.Offset = new Vector(0, travel / 2));
            await Task.Delay(200);
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Render);
            Add($"[DP4] pf2.mid realized={await Dispatcher.UIThread.InvokeAsync(() => panel.GetRealizedElements().Count)}");
            await ShotAsync(dir, "68-diff5k-mid");
        }

        WriteProbe(dir, "68-diff5k.probe.txt", lines);
    }
}
