using System.Text;
using Avalonia.Threading;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

/// <summary>
/// 源代码管理页取证（<c>COAX_PROBE_SOURCECONTROL=1</c>）：打开页签、等 git 状态读完，
/// 落盘分支 / 计数 / 前 10 行（状态字母 + ±行数 + 相对目录），截一张面板图；
/// 再点第一行打开 Diff，落盘 Diff 标题与 hunk 操作按钮的可见性，截第二张图。
/// </summary>
public partial class MainWindow
{
    private async Task RunSourceControlProbeAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        var report = new StringBuilder();

        await Dispatcher.UIThread.InvokeAsync(() => _vm?.OpenDetailsTabCommand.Execute("5"));
        for (var i = 0; i < 80; i++)
        {
            var ready = await Dispatcher.UIThread.InvokeAsync(() => _vm?.SourceControl.Changes.Count > 0);
            if (ready) break;
            await Task.Delay(200);
        }
        await Task.Delay(400);

        var (count, branch, summary) = await Dispatcher.UIThread.InvokeAsync(() =>
            _vm is null ? (0, "", "") : (_vm.SourceControl.Changes.Count, _vm.SourceControl.Branch, _vm.SourceControl.Summary));
        report.Append($"branch={branch} summary={summary} rows={count}\n");
        var rows = await Dispatcher.UIThread.InvokeAsync(() => _vm?.SourceControl.Changes
            .Take(10)
            .Select(e => $"{e.GitLetter}\t{e.GitCode}\t+{e.Added} -{e.Removed}\t{e.GitFolderText}{e.FileName}")
            .ToList() ?? []);
        foreach (var row in rows) report.Append("  " + row + "\n");

        // 视图形态：默认 >10 个变更走树；再手动切一次平铺、切回，记录两态的可见性开关。
        var (view, treeRows, treeTop) = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var vm = _vm?.SourceControl;
            if (vm is null) return ("", 0, "");
            var top = string.Join(" | ", vm.TreeRows
                .Where(n => n.IsFolder && n.Depth == 0)
                .Take(6)
                .Select(n => $"{n.Name}/ ({n.FileCount})"));
            return (vm.IsTreeView ? "tree" : "flat", vm.TreeRows.Count, top);
        });
        report.Append($"view={view} treeRows={treeRows} treeTop=[{treeTop}]\n");

        var toggled = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var vm = _vm?.SourceControl;
            if (vm is null) return "";
            vm.ToggleViewCommand.Execute(null);
            var flat = $"toggled view={vm.IsTreeView} showFlat={vm.ShowFlat} showTree={vm.ShowTree}";
            vm.ToggleViewCommand.Execute(null);
            return flat;
        });
        report.Append(toggled + "\n");

        await Dispatcher.UIThread.InvokeAsync(() =>
            File.WriteAllText(Path.Combine(dir, "61-scm.probe.txt"), report.ToString()));
        await ShotAsync(dir, "61-scm");

        var opened = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var first = _vm?.SourceControl.Changes.FirstOrDefault();
            if (first is null) return false;
            _vm!.SourceControl.OpenDiffCommand.Execute(first);
            return true;
        });
        await Task.Delay(500);
        var (title, lines, hunkActions, hunkCount) = await Dispatcher.UIThread.InvokeAsync(() =>
            _vm is null
                ? ("", 0, false, 0)
                : (_vm.DiffTitle, _vm.DiffLines.Count, _vm.DiffHunkActionsEnabled, _vm.DiffHunks.Count));
        report.Append($"openDiff={opened} title={title} diffLines={lines} hunks={hunkCount} hunkActions={hunkActions}\n");
        await Dispatcher.UIThread.InvokeAsync(() =>
            File.WriteAllText(Path.Combine(dir, "61-scm.probe.txt"), report.ToString()));
        await ShotAsync(dir, "62-scm-diff");
    }
}
