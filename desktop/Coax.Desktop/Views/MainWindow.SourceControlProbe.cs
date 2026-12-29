#if COAX_PROBE
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

/// <summary>
/// 源代码管理页取证（<c>COAX_PROBE_SOURCECONTROL=1</c>）：打开页签，记录列表出现耗时、
/// 树默认折叠层级、目录折叠行数变化、Git 菜单项与命令绑定，再点第一行打开 Diff。
/// <c>COAX_PROBE_SCM_GITOPS=1</c> 时额外跑一次「暂存全部 → 取消暂存」验证命令链路；
/// <c>=2</c> 时跑完整功能清单（提交 / 分支 / 远程 / 贮藏 / 标签 / 拉取推送 / 克隆），结果写
/// <c>67-scm-gitops.txt</c>。两种模式都只对位于 <c>%TEMP%</c> 下的夹具仓库执行，其他根目录直接跳过。
/// <c>COAX_PROBE_SCM_SLOWGIT=1</c> 时记录「枚举慢 git」下提示浮层的响应（配合 PATH 里的慢 git 垫片）。
/// </summary>
public partial class MainWindow
{
    private MenuFlyout? _scmMenuFlyout;

    /// <summary>菜单叶子项的完整路径（父 > 子），用于把执行用例逐条映射回菜单项。</summary>
    private readonly List<string> _scmMenuLeaves = [];

    private async Task RunSourceControlProbeAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        var report = new StringBuilder();
        var clock = Stopwatch.StartNew();
        // 阶段落盘：探针中断（异常 / 提前退出）时靠这份文件看出停在哪一步。
        void Flush() => File.WriteAllText(Path.Combine(dir, "61-scm.probe.txt"), report.ToString());
        // 窗口 DataContext / Hook 可能晚于取证调度：先等 VM，否则「打开页签」是空操作，面板与列表都不出现。
        await WaitUntilAsync(() => _vm is not null, 30000);

        await Dispatcher.UIThread.InvokeAsync(() => _vm?.OpenDetailsTabCommand.Execute("5"));
        var tabState = await Dispatcher.UIThread.InvokeAsync(() =>
            _vm is null
                ? "vm=null"
                : $"tab={_vm.DetailsTab} open={_vm.SourceControlTabOpen} panel={_vm.ShowSourceControlPanel} " +
                  $"frozen={_vm.SourceControl.IsFrozen} summary={_vm.SourceControl.Summary}");
        report.Append("tabState " + tabState + "\n");
        Flush();

        var ready = await WaitUntilAsync(() => _vm?.SourceControl.Changes.Count > 0, 30000);
        var listMs = clock.ElapsedMilliseconds;
        await Task.Delay(300);

        var (count, branch, summary, stats, rows, observedRows) = await Dispatcher.UIThread.InvokeAsync(() =>
            _vm is null
                ? (0, "", "", 0, new List<string>(), new List<string>())
                : (_vm.SourceControl.Changes.Count, _vm.SourceControl.Branch, _vm.SourceControl.Summary,
                    _vm.SourceControl.Changes.Count(e => e.StatsReady),
                    _vm.SourceControl.Changes.Take(10)
                        .Select(e => $"{e.GitLetter}\t{e.GitCode}\t{e.DeltaText}\t{e.FolderText}{e.FileName}" +
                                     $"\tactionable={e.GitActionable}\ttree={e.TreePath}")
                        .ToList(),
                    // 台账补进来的只读行（Git 覆盖不到的改动）单独列出来，方便核对「外部 / 忽略 / 非 Git」。
                    _vm.SourceControl.Changes.Where(e => !e.GitActionable)
                        .Select(e => $"{e.FolderText}{e.FileName}\tgit={e.GitCode}\ttree={e.TreePath}")
                        .ToList()));
        report.Append($"ready={ready} listMs={listMs} branch={branch} summary={summary} rows={count} stats={stats}\n");
        foreach (var row in rows) report.Append("  " + row + "\n");
        report.Append($"observed={observedRows.Count}\n");
        foreach (var row in observedRows) report.Append("  obs " + row + "\n");

        // 视图形态：默认树；记录 0/1 层的目录与开合，核对「折叠到首个分叉」。
        var (view, treeRows, top, level1) = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var vm = _vm?.SourceControl;
            if (vm is null) return ("", 0, "", "");
            var folders = vm.TreeRows.Where(n => n.Depth == 0)
                .Select(n => $"{n.Name}/ {(n.IsFolder ? (n.IsExpanded ? "open" : "closed") : "file")}");
            var children = vm.TreeRows.Where(n => n.Depth == 1).Select(n => n.Name);
            return (vm.IsTreeView ? "tree" : "flat", vm.TreeRows.Count,
                string.Join(" | ", folders), string.Join(" | ", children));
        });
        report.Append($"view={view} treeRows={treeRows} top=[{top}] level1=[{level1}]\n");

        var toggled = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var vm = _vm?.SourceControl;
            if (vm is null) return "";
            var before = vm.TreeRows.Count;
            var folder = vm.TreeRows.FirstOrDefault(n => n.IsFolder);
            if (folder is null) return "no-folder";
            vm.ToggleFolderCommand.Execute(folder);
            var afterOpen = vm.TreeRows.Count;
            var now = vm.TreeRows.FirstOrDefault(n => n.IsFolder && n.Path == folder.Path);
            var open = now?.IsExpanded;
            vm.ToggleFolderCommand.Execute(now ?? folder);
            var afterClose = vm.TreeRows.Count;
            return $"folder={folder.Path} before={before} open={afterOpen} state={open} close={afterClose}";
        });
        report.Append("toggle " + toggled + "\n");

        var listView = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var vm = _vm?.SourceControl;
            if (vm is null) return "";
            vm.ViewAsListCommand.Execute(null);
            return $"flat={vm.ShowFlat} tree={vm.ShowTree}";
        });
        report.Append("list " + listView + "\n");
        await Dispatcher.UIThread.InvokeAsync(() => _vm?.SourceControl.ViewAsTreeCommand.Execute(null));
        await Task.Delay(200);

        await ShotAsync(dir, "61-scm-tree");
        await Dispatcher.UIThread.InvokeAsync(() => _vm?.SourceControl.ViewAsListCommand.Execute(null));
        await Task.Delay(200);
        await ShotAsync(dir, "62-scm-list");
        await Dispatcher.UIThread.InvokeAsync(() => _vm?.SourceControl.ViewAsTreeCommand.Execute(null));

        // ⋯ 菜单：打开 flyout 后把标题与命令绑定落盘；再单独渲染弹出层本身（主窗截图不含它）。
        var menu = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var dump = new StringBuilder();
            var panel = this.GetVisualDescendants().OfType<SourceControlPanel>().FirstOrDefault();
            var button = panel?.FindControl<Button>("ScmMoreButton");
            if (button?.Flyout is not MenuFlyout flyout) return "no-flyout";
            _scmMenuLeaves.Clear();
            flyout.ShowAt(button);
            DumpMenu(flyout.Items, 0, "");
            _scmMenuFlyout = flyout;
            return dump.ToString();

            void DumpMenu(IEnumerable<object?> items, int depth, string parent)
            {
                foreach (var item in items)
                {
                    if (item is Separator)
                    {
                        dump.Append(new string(' ', depth * 2)).Append("---\n");
                        continue;
                    }
                    if (item is not MenuItem mi) continue;
                    var header = mi.Header?.ToString() ?? "";
                    var leaf = mi.Items.Count == 0;
                    var path = parent.Length == 0 ? header : parent + "/" + header;
                    if (leaf) _scmMenuLeaves.Add(path);
                    dump.Append(new string(' ', depth * 2))
                        .Append(header)
                        .Append(leaf ? (mi.Command is null ? "  [command=null]" : "  [ok]") : $"  >{mi.Items.Count}")
                        .Append('\n');
                    DumpMenu(mi.Items, depth + 1, path);
                }
            }
        });
        await Dispatcher.UIThread.InvokeAsync(() =>
            File.WriteAllText(Path.Combine(dir, "63-scm-menu.txt"), menu));

        await Task.Delay(300);
        // 弹层若挂在主窗的 overlay 层上，这张整窗截图就直接含菜单；否则再看 presenter 单独渲染。
        await ShotAsync(dir, "66-scm-menu");
        var menuShot = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var flyout = _scmMenuFlyout;
            _scmMenuFlyout = null;
            if (flyout is null) return "no-flyout";
            try
            {
                var where = "window-tree";
                var presenter = this.GetVisualDescendants().OfType<MenuFlyoutPresenter>().FirstOrDefault();
                Control? host = presenter;
                if (presenter is null)
                {
                    where = "popup";
                    var popup = FlyoutPopup(flyout);
                    presenter = popup?.Child as MenuFlyoutPresenter;
                    host = PopupHost(popup);
                }
                if (presenter is null || host is null)
                    return $"no-presenter windowTree={where} presenter={presenter is not null} host={host?.GetType().Name ?? "null"}";
                var width = (int)Math.Ceiling(host.Bounds.Width);
                var height = (int)Math.Ceiling(host.Bounds.Height);
                if (width <= 0 || height <= 0) return $"empty host={width}x{height}";
                using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(
                    new Avalonia.PixelSize(width, height), new Avalonia.Vector(96, 96));
                bitmap.Render(host);
                bitmap.Save(Path.Combine(dir, "66-scm-menu-presenter.png"), PngBitmapEncoderOptions.Default);
                return $"{where} presenter={presenter.Bounds.Width}x{presenter.Bounds.Height} host={host.GetType().Name} size={width}x{height}";
            }
            finally
            {
                flyout.Hide();
            }
        });
        report.Append("menuShot " + menuShot + "\n");

        // 选项型提示（签出分支）：浮层立即打开，候选在后台枚举；记录执行耗时与候选到位耗时。
        var promptClock = Stopwatch.StartNew();
        var promptImmediate = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var vm = _vm?.SourceControl;
            if (vm is null) return "";
            vm.CheckoutCommand.Execute(null);
            return $"open={vm.PromptOpen} loading={vm.PromptLoading} hasOptions={vm.PromptHasOptions} options={vm.PromptOptions.Count}";
        });
        var promptExecMs = promptClock.ElapsedMilliseconds;
        var promptLoaded = await WaitUntilAsync(() => _vm?.SourceControl is { PromptLoading: false, PromptHasOptions: true }, 20000);
        var promptLoadMs = promptClock.ElapsedMilliseconds;
        var promptFinal = await Dispatcher.UIThread.InvokeAsync(() =>
            _vm is null ? "" : $"options={_vm.SourceControl.PromptOptions.Count} selection={_vm.SourceControl.PromptSelection}");
        report.Append($"prompt execMs={promptExecMs} immediate[{promptImmediate}] loaded={promptLoaded} loadMs={promptLoadMs} {promptFinal}\n");
        await Task.Delay(200);
        await ShotAsync(dir, "63-scm-prompt");
        await Dispatcher.UIThread.InvokeAsync(() => _vm?.SourceControl.PromptCancelCommand.Execute(null));

        // 慢 git：枚举被拖延时，浮层仍立即出现；取消后迟到的候选不能把浮层重新打开。
        if (Environment.GetEnvironmentVariable("COAX_PROBE_SCM_SLOWGIT") == "1")
        {
            var slowClock = Stopwatch.StartNew();
            var immediate = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var vm = _vm?.SourceControl;
                if (vm is null) return "";
                vm.CheckoutCommand.Execute(null);
                var state = $"open={vm.PromptOpen} loading={vm.PromptLoading} options={vm.PromptOptions.Count} acceptEnabled={!vm.PromptLoading}";
                vm.PromptCancelCommand.Execute(null);
                return state;
            });
            var execMs = slowClock.ElapsedMilliseconds;
            await Task.Delay(2600);
            var afterLate = await Dispatcher.UIThread.InvokeAsync(() =>
                _vm is null
                    ? ""
                    : $"open={_vm.SourceControl.PromptOpen} options={_vm.SourceControl.PromptOptions.Count} loading={_vm.SourceControl.PromptLoading}");
            report.Append($"slowgit execMs={execMs} immediate[{immediate}] afterLate[{afterLate}]\n");

            var waitClock = Stopwatch.StartNew();
            await Dispatcher.UIThread.InvokeAsync(() => _vm?.SourceControl.CheckoutCommand.Execute(null));
            var arrived = await WaitUntilAsync(() => _vm?.SourceControl is { PromptLoading: false, PromptHasOptions: true }, 30000);
            report.Append($"slowgitOptions arrived={arrived} ms={waitClock.ElapsedMilliseconds}\n");
            await Dispatcher.UIThread.InvokeAsync(() => _vm?.SourceControl.PromptCancelCommand.Execute(null));
        }

        // 可选：暂存 / 取消暂存（只对临时仓库开启）。
        var gitopsMode = Environment.GetEnvironmentVariable("COAX_PROBE_SCM_GITOPS");
        // 破坏性清单的护栏：只有源码管理根目录在 %TEMP% 下才执行，环境变量本身不算授权。
        var probeRoot = await Dispatcher.UIThread.InvokeAsync(() => _vm?.SourceControl.Root ?? "");
        var tempRoot = Path.GetFullPath(Path.GetTempPath())
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var gitopsAllowed = false;
        if (probeRoot.Length > 0)
        {
            var normalized = Path.GetFullPath(probeRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            gitopsAllowed = normalized.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase);
        }
        if (gitopsMode is { Length: > 0 } && !gitopsAllowed)
        {
            report.Append($"gitops SKIPPED root={probeRoot}（仅允许 %TEMP% 下的夹具仓库）\n");
            gitopsMode = null;
        }
        if (gitopsMode == "1")
        {
            var gate = Stopwatch.StartNew();
            await Dispatcher.UIThread.InvokeAsync(() => _vm?.SourceControl.StageAllCommand.Execute(null));
            await WaitUntilAsync(() => _vm?.SourceControl.GitBusy == false && _vm.SourceControl.GitOutput.Contains("[exit 0]"), 30000);
            await Dispatcher.UIThread.InvokeAsync(() => _vm?.SourceControl.UnstageAllCommand.Execute(null));
            await WaitUntilAsync(() => _vm?.SourceControl.GitBusy == false, 30000);
            var (opsOutput, opsSummary) = await Dispatcher.UIThread.InvokeAsync(() =>
                _vm is null ? ("", "") : (_vm.SourceControl.GitOutput, _vm.SourceControl.Summary));
            report.Append($"gitopsMs={gate.ElapsedMilliseconds} summary={opsSummary}\n");
            report.Append("gitops:\n" + opsOutput + "\n");

            // 暂存会重建 ChangeEntry 列表：选中的 diff 必须按路径接到新条目（行高亮不丢、覆盖层不悬空）。
            var remapPath = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var first = _vm?.SourceControl.Changes.FirstOrDefault();
                if (first is null) return "";
                _vm!.SourceControl.OpenDiffCommand.Execute(first);
                return first.GitPath;
            });
            await WaitUntilAsync(() => _vm?.SelectedDiffFile is { DiffReady: true }, 60000);
            await Dispatcher.UIThread.InvokeAsync(() => _vm?.SourceControl.StageAllCommand.Execute(null));
            await WaitUntilAsync(() => _vm is not null
                && !_vm.SourceControl.GitBusy && !_vm.SourceControl.Loading
                && _vm.SourceControl.Changes.Count > 0, 60000);
            await WaitUntilAsync(() => _vm?.SelectedDiffFile is { DiffReady: true }, 60000);
            var remap = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var vm = _vm!;
                var selected = vm.SelectedDiffFile;
                var inList = selected is not null && vm.SourceControl.Changes.Contains(selected);
                return $"expectPath={remapPath} open={vm.DiffOpen} selected={selected?.GitPath ?? "-"} " +
                       $"inList={inList} ready={selected?.DiffReady} changes={vm.SourceControl.Changes.Count}";
            });
            report.Append($"gitops.remap {remap}\n");
            await Dispatcher.UIThread.InvokeAsync(() => _vm?.SourceControl.UnstageAllCommand.Execute(null));
            await WaitUntilAsync(() => _vm?.SourceControl.GitBusy == false, 30000);
        }

        // 提交图（只读）：验证 Git 输出通道。
        await Dispatcher.UIThread.InvokeAsync(() => _vm?.SourceControl.ShowCommitGraphCommand.Execute(null));
        await WaitUntilAsync(() => _vm?.SourceControl.GitOutputVisible == true, 30000);
        await Task.Delay(300);
        var (outputVisible, outputHead) = await Dispatcher.UIThread.InvokeAsync(() =>
            _vm is null ? (false, "") : (_vm.SourceControl.GitOutputVisible, _vm.SourceControl.GitOutput.Split('\n').FirstOrDefault() ?? ""));
        report.Append($"commitGraph visible={outputVisible} head={outputHead}\n");
        await ShotAsync(dir, "64-scm-output");

        // 三块区块（对齐 VS Code SCM：Changes / Repositories / Graph）：标题行存在、仓库行有分支读数。
        Flush();
        var reposReady = await WaitUntilAsync(() => _vm?.SourceControl.Repositories.Count > 0, 30000);
        Flush();
        var sections = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var vm = _vm!.SourceControl;
            var panel = this.GetVisualDescendants().OfType<SourceControlPanel>().FirstOrDefault();
            List<string> ids = panel is null
                ? []
                : panel.GetVisualDescendants().OfType<Button>()
                    .Where(button => button.IsEffectivelyVisible)
                    .Select(Avalonia.Automation.AutomationProperties.GetAutomationId)
                    .OfType<string>()
                    .Where(id => id.Length > 0)
                    .ToList();
            var active = vm.Repositories.FirstOrDefault(r => r.IsActive);
            var headers = ids.Count(id => id is "scm-group:unstaged" or "scm-group:repositories" or "scm-group:graph");
            return (Ready: reposReady, Headers: headers, Repos: vm.Repositories.Count,
                Active: active?.Name ?? "-", Branch: active?.Branch ?? "-", Sync: active?.SyncText ?? "-");
        });
        report.Append($"scmSections headers={sections.Headers} repos={sections.Repos} active={sections.Active} " +
                      $"branch={sections.Branch} sync={sections.Sync} ok={sections.Headers == 3 && sections.Repos > 0 && sections.Branch.Length > 0}\n");
        Flush();
        await ShotAsync(dir, "69-scm-sections");
        Flush();

        // Graph 区块：收起时不占内容、行集保留；重新展开同一批行（不重跑 git）。
        var graphSection = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var vm = _vm!.SourceControl;
            var rowsBefore = vm.CommitGraphRows.Count;
            vm.ToggleGraphCommand.Execute(null);
            var collapsed = !vm.GraphExpanded && !vm.ShowGraphContent && vm.CommitGraphRows.Count == rowsBefore;
            vm.ToggleGraphCommand.Execute(null);
            var reopened = vm.GraphExpanded && vm.ShowGraphContent && vm.CommitGraphRows.Count == rowsBefore;
            return (rowsBefore, collapsed, reopened);
        });
        report.Append($"scmGraph rows={graphSection.rowsBefore} collapsed={graphSection.collapsed} " +
                      $"reopened={graphSection.reopened} ok={graphSection.rowsBefore > 0 && graphSection.collapsed && graphSection.reopened}\n");

        // ── 三块区块的分界：稳定高度 / 可拖 / 折叠让位 / 恢复默认 ──
        Flush();
        var rowsDefault = await ScmSectionRowHeightsAsync();
        var defaultStable = rowsDefault.Length == 3 && rowsDefault.All(h => h > 20) &&
                            rowsDefault[0] > rowsDefault[1] && rowsDefault[0] > rowsDefault[2];
        report.Append($"scmRows.default rows=[{Join(rowsDefault)}] " +
                      $"stable={defaultStable} ok={defaultStable}\n");

        // Graph 收起：该块只留组行高度，释放的高度让给其余两块（分界不跳成 0 / 不压成一团）。
        var graphCollapse = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            _vm!.SourceControl.GraphExpanded = false;
            return "collapsed";
        });
        await Task.Delay(200);
        var rowsCollapsed = await ScmSectionRowHeightsAsync();
        var collapseOk = rowsCollapsed.Length == 3 && rowsCollapsed[2] <= 30 &&
                         rowsCollapsed[0] + rowsCollapsed[1] >= rowsDefault[0] + rowsDefault[1];
        report.Append($"scmRows.graphCollapsed[{graphCollapse}] rows=[{Join(rowsCollapsed)}] ok={collapseOk}\n");
        await Dispatcher.UIThread.InvokeAsync(() => _vm!.SourceControl.GraphExpanded = true);
        await Task.Delay(200);
        var rowsRestored = await ScmSectionRowHeightsAsync();
        var expandOk = rowsRestored.Length == 3 && Math.Abs(rowsRestored[2] - rowsDefault[2]) <= 2;
        report.Append($"scmRows.graphRestored rows=[{Join(rowsRestored)}] ok={expandOk}\n");

        // 拖动第一条分隔条：走 GridSplitter 自己的指针路径（按下 → 逐步移动 → 松手）。
        var dragStart = await SyntheticPanelRowDragAsync("ScmChangesSplitter", -60);
        var rowsDragged = await ScmSectionRowHeightsAsync();
        var dragTrace = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var panel = this.GetVisualDescendants().OfType<SourceControlPanel>().FirstOrDefault();
            var grid = panel?.FindControl<Grid>("ScmSections");
            var vm = _vm!.SourceControl;
            if (grid is null) return "grid=null";
            return $"bounds={grid.Bounds.Height:0} defs=[{string.Join(",", grid.RowDefinitions.Select(r => r.Height.ToString()))}] " +
                   $"actual=[{string.Join(",", grid.RowDefinitions.Select(r => r.ActualHeight.ToString("0")))}] " +
                   $"vm=[{vm.ChangesSectionHeight:0},{vm.RepositoriesSectionHeight:0},{vm.GraphSectionHeight:0}] " +
                   $"expanded=[{vm.RepositoriesExpanded},{vm.GraphExpanded}]";
        });
        report.Append($"scmRows.dragTrace {dragTrace}\n");
        var draggedOk = rowsDragged.Length == 3 && rowsDragged[0] < rowsDefault[0] - 40 &&
                        rowsDragged[1] > rowsDefault[1] + 40;
        report.Append($"scmRows.drag [{dragStart}] rows=[{Join(rowsDragged)}] ok={draggedOk}\n");
        await ShotAsync(dir, "72-scm-split-drag");
        Flush();

        // 拖动结果写进布局快照（持久化字段）与真实行高同源。
        var persisted = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var snapshot = _vm!.SourceControl.SnapshotLayout();
            return (Changes: snapshot.ChangesHeight, Repositories: snapshot.RepositoriesHeight,
                Graph: snapshot.GraphHeight, Output: snapshot.GitOutputHeight);
        });
        var persistOk = persisted.Changes is > 0 && persisted.Repositories is > 0 &&
                        Math.Abs((persisted.Repositories ?? 0) - rowsDragged[1]) <= 2;
        report.Append($"scmRows.persist changes={persisted.Changes:0.#} repos={persisted.Repositories:0.#} " +
                      $"graph={persisted.Graph:0.#} ok={persistOk}\n");

        // 双击分隔条 / 恢复默认：三块回到默认比例。
        await Dispatcher.UIThread.InvokeAsync(() => _vm!.SourceControl.ResetSectionHeights());
        await Task.Delay(200);
        var rowsReset = await ScmSectionRowHeightsAsync();
        var resetOk = rowsReset.Length == 3 && Math.Abs(rowsReset[0] - rowsDefault[0]) <= 2 &&
                      Math.Abs(rowsReset[1] - rowsDefault[1]) <= 2 &&
                      Math.Abs(rowsReset[2] - rowsDefault[2]) <= 2;
        report.Append($"scmRows.reset rows=[{Join(rowsReset)}] ok={resetOk}\n");

        // Git Output 分隔条：拖高后写回 GitOutputHeight（菜单写操作的输出框保留，只是高度可控）。
        var outputDrag = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var vm = _vm!.SourceControl;
            if (!vm.GitOutputVisible) vm.ShowGitOutputCommand.Execute(null);
            var panel = this.GetVisualDescendants().OfType<SourceControlPanel>().FirstOrDefault();
            var splitter = panel?.FindControl<Border>("ScmOutputSplitter");
            if (splitter is null) return "splitter=null";
            var before = vm.GitOutputHeight;
            var from = UiInputSimulator.Center(splitter, this);
            UiInputSimulator.Drag(splitter, this, from, new Point(from.X, from.Y - 50), 5);
            return $"before={before:0} after={vm.GitOutputHeight:0}";
        });
        await Task.Delay(200);
        var outputHeight = await Dispatcher.UIThread.InvokeAsync(() => _vm!.SourceControl.GitOutputHeight);
        var outputOk = outputHeight >= ScmSectionMetrics.MinGitOutputHeight &&
                       Math.Abs(outputHeight - ScmSectionMetrics.DefaultGitOutputHeight - 50) <= 4;
        report.Append($"scmOutput.drag [{outputDrag}] height={outputHeight:0.#} ok={outputOk}\n");
        await Dispatcher.UIThread.InvokeAsync(() => _vm!.SourceControl.GitOutputVisible = false);

        // ── Graph 点提交 → Diff 覆盖层（左侧 = 该提交的变更文件；单文件 diff 点开才生成）──
        Flush();
        var commitPick = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var vm = _vm!.SourceControl;
            var row = vm.CommitGraphRows.FirstOrDefault();
            if (row is null) return "";
            vm.OpenCommitCommand.Execute(row);
            return $"{row.Hash}|{row.ShortHash}|{row.Subject}";
        });
        var commitLoaded = await WaitUntilAsync(() => _vm is { DiffOpen: true } &&
            (_vm.DiffFiles.Count > 0 || _vm.DiffDisplayNote.Contains("no file changes", StringComparison.Ordinal)),
            30000);
        await Task.Delay(300);
        var commitParts = commitPick.Split('|');
        var commitHash = commitParts.Length > 0 ? commitParts[0] : "";
        var shortHash = commitParts.Length > 1 ? commitParts[1] : "";
        var commitDiff = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var vm = _vm!;
            return (Open: vm.DiffOpen, Files: vm.DiffFiles.Count,
                Paths: string.Join(",", vm.DiffFiles.Select(f => f.GitPath)),
                Title: vm.DiffTitle, GitOutput: vm.SourceControl.GitOutputVisible,
                Note: vm.DiffDisplayNote, CanOpen: vm.CanOpenDiffInFiles,
                Hint: vm.DiffOpenInFilesHint);
        });
        var expected = commitHash.Length == 0
            ? ""
            : await RepoAsync(["--no-pager", "diff-tree", "--no-commit-id", "--name-status", "-r", "-M", commitHash]);
        var expectedPaths = expected.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Split('\t'))
            .Where(parts => parts.Length >= 2)
            .Select(parts => parts[^1].Trim())
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var actualPaths = commitDiff.Paths.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
        var fileSetOk = expectedPaths.Count == actualPaths.Count &&
                        expectedPaths.SequenceEqual(actualPaths, StringComparer.OrdinalIgnoreCase);
        report.Append($"scmCommitDiff pick={commitPick} loaded={commitLoaded} open={commitDiff.Open} " +
                      $"files={commitDiff.Files} expected={expectedPaths.Count} title=[{commitDiff.Title}] " +
                      $"gitOutput={commitDiff.GitOutput} canOpenInFiles={commitDiff.CanOpen} " +
                      $"pathsOk={fileSetOk} ok={commitLoaded && commitDiff.Open && fileSetOk && !commitDiff.GitOutput && !commitDiff.CanOpen}\n");
        report.Append($"scmCommitDiff.paths git=[{string.Join(",", expectedPaths)}] ui=[{string.Join(",", actualPaths)}]\n");

        // 点左侧第一行：右侧是该提交 vs 父提交的 diff（标题以 commit 前缀区分工作区改动）。
        var firstCommitDiff = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var vm = _vm!;
            if (vm.DiffFiles.Count == 0) return "no-files";
            var entry = vm.DiffFiles[0];
            vm.SelectDiffFileCommand.Execute(entry);
            return $"{entry.FileName}\tready={entry.DiffReady}";
        });
        var commitFileReady = await WaitUntilAsync(() => _vm?.SelectedDiffFile is { DiffReady: true }, 30000);
        await Task.Delay(300);
        var commitFileView = await Dispatcher.UIThread.InvokeAsync(() =>
            _vm is null
                ? ""
                : $"lines={_vm.DiffLines.Count} hunks={_vm.DiffHunks.Count} title=[{_vm.DiffTitle}] " +
                  $"hunkActions={_vm.DiffHunkActionsEnabled} note=[{_vm.DiffDisplayNote}]");
        report.Append($"scmCommitDiff.file [{firstCommitDiff}] ready={commitFileReady} {commitFileView} " +
                      $"ok={commitFileReady && commitFileView.Contains("title=[commit " + shortHash)}\n");
        await ShotAsync(dir, "73-scm-commit-diff");

        // 关弹窗：提交的文件集随之收掉（不残留上一个提交的行）。
        var commitEntries = await Dispatcher.UIThread.InvokeAsync(() => _vm!.DiffFiles.ToList());
        await Dispatcher.UIThread.InvokeAsync(() => _vm!.CloseOverlaysCommand.Execute(null));
        await Task.Delay(200);
        var residue = await Dispatcher.UIThread.InvokeAsync(() =>
            _vm!.DiffFiles.Count(entry => commitEntries.Contains(entry)));
        report.Append($"scmCommitDiff.closed residue={residue} open={_vm?.DiffOpen} " +
                      $"ok={residue == 0 && _vm?.DiffOpen == false}\n");
        Flush();

        // 打开第一条 diff（大文件会走截断分支）。
        var openMs = clock.ElapsedMilliseconds;
        var opened = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var first = _vm?.SourceControl.Changes.FirstOrDefault();
            if (first is null) return "";
            _vm!.SourceControl.OpenDiffCommand.Execute(first);
            return $"{first.FileName}\treadyBefore={first.DiffReady}";
        });
        await WaitUntilAsync(() => _vm?.SelectedDiffFile is { DiffReady: true }, 60000);
        await Task.Delay(400);
        var (title, lines, hunks, hunkActions, displayNote, diffNote) = await Dispatcher.UIThread.InvokeAsync(() =>
            _vm?.SelectedDiffFile is { } entry
                ? ($"{entry.FileName} +{entry.Added} -{entry.Removed}", _vm.DiffLines.Count, _vm.DiffHunks.Count,
                    _vm.DiffHunkActionsEnabled, _vm.DiffDisplayNote, entry.Note ?? "")
                : ("", 0, 0, false, "", ""));
        report.Append($"openDiff={opened} openAtMs={openMs} title={title} diffLines={lines} hunks={hunks} hunkActions={hunkActions} note={diffNote} display={displayNote}\n");
        await ShotAsync(dir, "65-scm-diff");

        // ── 三个反馈点：页签来回切 / 切换工作区后页面跟着走 / 行点击（走真实按钮的绑定命令）开 Diff ──

        // 1) 页签条：源代码管理 ←→ 其他页签；× 收起后用页签或空态入口叫回来。
        var tabSwitch = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var vm = _vm!;
            var log = new StringBuilder();
            vm.SelectDetailsTabCommand.Execute("5");
            log.Append($"start tab={vm.DetailsTab} panel={vm.ShowSourceControlPanel}");
            foreach (var key in new[] { "0", "1", "3", "5", "0", "5" })
            {
                vm.SelectDetailsTabCommand.Execute(key);
                log.Append($" | {key} tab={vm.DetailsTab} panel={vm.ShowSourceControlPanel}");
            }
            vm.CloseDetailsTabCommand.Execute("5");
            log.Append($" | close5 tab={vm.DetailsTab} sourceTab={vm.SourceControlTabOpen}");
            vm.SelectDetailsTabCommand.Execute("5");
            log.Append($" | reopen5 tab={vm.DetailsTab} sourceTab={vm.SourceControlTabOpen} panel={vm.ShowSourceControlPanel}");
            return log.ToString();
        });
        report.Append("tabSwitch " + tabSwitch + "\n");

        // 2) 行点击：取列表里第一条的 Button，用它的 Command / CommandParameter（即 XAML 绑定）执行。
        await Dispatcher.UIThread.InvokeAsync(() => _vm!.SourceControl.ViewAsListCommand.Execute(null));
        await Task.Delay(300);
        var rowClick = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var vm = _vm!;
            var panel = this.GetVisualDescendants().OfType<SourceControlPanel>().FirstOrDefault();
            var list = panel?.FindControl<ItemsControl>("ChangeList");
            var button = list?.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(b => b.DataContext is ChangeEntry);
            if (button is null) return $"no-row panel={panel is not null} list={list is not null}";
            var param = button.CommandParameter;
            var bound = button.Command;
            var can = bound?.CanExecute(param) == true;
            bound?.Execute(param);
            return $"cmd={bound?.GetType().Name} can={can} param={(param as ChangeEntry)?.FileName ?? param?.GetType().Name ?? "null"} " +
                   $"open={vm.DiffOpen} selected={vm.SelectedDiffFile?.FileName} same={ReferenceEquals(vm.SelectedDiffFile, param)}";
        });
        report.Append("rowClick " + rowClick + "\n");
        await WaitUntilAsync(() => _vm?.SelectedDiffFile is { DiffReady: true }, 60000);
        await Task.Delay(300);
        var rowClickDiff = await Dispatcher.UIThread.InvokeAsync(() =>
            _vm is null ? "" : $"open={_vm.DiffOpen} title={_vm.DiffTitle} lines={_vm.DiffLines.Count}");
        report.Append("rowClick.diff " + rowClickDiff + "\n");
        await ShotAsync(dir, "69-scm-row-diff");

        // 树视图（默认态）：逐级展开目录（走真实 Button 的绑定命令），再点第一个可见文件行开 Diff。
        await Dispatcher.UIThread.InvokeAsync(() => _vm!.SourceControl.ViewAsTreeCommand.Execute(null));
        await Task.Delay(300);
        var treeFold = new StringBuilder();
        var treeFileClick = "no-file-row";
        for (var step = 0; step < 6; step++)
        {
            var state = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var panel = this.GetVisualDescendants().OfType<SourceControlPanel>().FirstOrDefault();
                var tree = panel?.FindControl<ItemsControl>("ChangeTree");
                var buttons = tree?.GetVisualDescendants().OfType<Button>()
                    .Where(b => b.IsEffectivelyVisible).ToList() ?? [];
                var file = buttons.FirstOrDefault(b => b.DataContext is SourceControlNode { IsFile: true });
                if (file is not null)
                    return (File: file, Folder: (Button?)null, Node: (SourceControlNode?)file.DataContext);
                var folder = buttons.FirstOrDefault(b => b.DataContext is SourceControlNode { IsFolder: true });
                if (folder is not null) folder.Command?.Execute(folder.CommandParameter);
                return (File: (Button?)null, Folder: folder, Node: (SourceControlNode?)folder?.DataContext);
            });
            if (state.File is not null)
            {
                var node = (SourceControlNode)state.File.DataContext!;
                var clicked = await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var vm = _vm!;
                    var can = state.File.Command?.CanExecute(state.File.CommandParameter) == true;
                    state.File.Command?.Execute(state.File.CommandParameter);
                    return $"file={node.Name} can={can} open={vm.DiffOpen} selected={vm.SelectedDiffFile?.FileName} " +
                           $"same={ReferenceEquals(vm.SelectedDiffFile, node.Entry)}";
                });
                treeFileClick = clicked;
                break;
            }
            if (state.Folder is null) { treeFold.Append(" no-folder"); break; }
            treeFold.Append($" {state.Node!.Name}+");
            await Task.Delay(120);
        }
        report.Append($"treeFold expanded=[{treeFold.ToString().Trim()}]\n");
        report.Append($"treeRowClick {treeFileClick} ok={treeFileClick.Contains("same=True")}\n");
        Flush();
        await WaitUntilAsync(() => _vm?.SelectedDiffFile is { DiffReady: true }, 60000);
        await Task.Delay(300);
        await ShotAsync(dir, "69-scm-tree-diff");

        // 3) 切换工作区：第二个仓库的变更集必须换进同一个页面；再切回来时旧 diff 不留在覆盖层上。
        var secondRoot = Path.Combine(Path.GetTempPath(), "coax-scm-ws2-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(secondRoot);
        var homeRoot = await Dispatcher.UIThread.InvokeAsync(() => _vm!.SourceControl.Root);
        try
        {
            SourceControlService.RunResult(secondRoot, ["init", "-q"], 30000);
            await File.WriteAllTextAsync(Path.Combine(secondRoot, "second.txt"), "second\n");
            SourceControlService.RunResult(secondRoot, ["add", "second.txt"], 30000);
            SourceControlService.RunResult(secondRoot, ["-c", "user.name=probe", "-c", "user.email=probe@example.com",
                "commit", "-q", "-m", "seed"], 30000);
            await File.WriteAllTextAsync(Path.Combine(secondRoot, "second.txt"), "second changed\n");

            // 先关掉上一条 diff：切换工作区的检查点从「没有覆盖层」开始，点击那一步才能单独判定。
            await Dispatcher.UIThread.InvokeAsync(() => _vm!.CloseOverlaysCommand.Execute(null));
            await OpenWorkspaceInProcessAsync(secondRoot, null);
            await Dispatcher.UIThread.InvokeAsync(() => _vm!.OpenDetailsTabCommand.Execute("5"));
            var switched = await WaitUntilAsync(() => _vm is not null
                && string.Equals(_vm.SourceControl.Root, secondRoot, StringComparison.OrdinalIgnoreCase)
                && _vm.SourceControl.Changes.Count > 0, 30000);
            await Task.Delay(400);
            var afterSwitch = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var vm = _vm!;
                var host = this.FindControl<ContentControl>("SourceControlHost");
                var panel = this.GetVisualDescendants().OfType<SourceControlPanel>().FirstOrDefault();
                return $"switched={switched} root={vm.SourceControl.Root} changes={vm.SourceControl.Changes.Count} " +
                       $"rows={string.Join(",", vm.SourceControl.Changes.Select(e => e.FileName))} " +
                       $"tabOpen={vm.SourceControlTabOpen} panelShown={vm.ShowSourceControlPanel} " +
                       $"hostBound={ReferenceEquals(host?.Content, vm.SourceControl)} " +
                       $"panelVm={ReferenceEquals(panel?.DataContext, vm.SourceControl)} diffOpen={vm.DiffOpen}";
            });
            report.Append($"wsSwitch.after[{afterSwitch}]\n");

            // 新工作区的行点击同样走 UI 绑定。
            await Dispatcher.UIThread.InvokeAsync(() => _vm!.SourceControl.ViewAsListCommand.Execute(null));
            await Task.Delay(300);
            var secondClick = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var vm = _vm!;
                var panel = this.GetVisualDescendants().OfType<SourceControlPanel>().FirstOrDefault();
                var list = panel?.FindControl<ItemsControl>("ChangeList");
                var button = list?.GetVisualDescendants().OfType<Button>()
                    .FirstOrDefault(b => b.DataContext is ChangeEntry);
                if (button?.Command is null) return "no-row";
                var param = button.CommandParameter;
                button.Command.Execute(param);
                return $"param={(param as ChangeEntry)?.FileName} open={vm.DiffOpen} selected={vm.SelectedDiffFile?.FileName}";
            });
            report.Append("wsSwitch.click " + secondClick + "\n");
            await WaitUntilAsync(() => _vm?.SelectedDiffFile is { DiffReady: true }, 60000);
            await Task.Delay(300);
            await ShotAsync(dir, "70-scm-ws2");
            var secondDiff = await Dispatcher.UIThread.InvokeAsync(() =>
                _vm is null ? "" : $"root={_vm.SourceControl.Root} title={_vm.DiffTitle} open={_vm.DiffOpen}");
            report.Append("wsSwitch.diff " + secondDiff + "\n");

            // 切回原工作区：页面指回原 VM，覆盖层收起（上一条 diff 不属于这里）。
            await OpenWorkspaceInProcessAsync(homeRoot, null);
            await WaitUntilAsync(() => _vm is not null
                && string.Equals(_vm.SourceControl.Root, homeRoot, StringComparison.OrdinalIgnoreCase), 30000);
            await Dispatcher.UIThread.InvokeAsync(() => _vm!.OpenDetailsTabCommand.Execute("5"));
            await Task.Delay(500);
            var backHome = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var vm = _vm!;
                var host = this.FindControl<ContentControl>("SourceControlHost");
                var panel = this.GetVisualDescendants().OfType<SourceControlPanel>().FirstOrDefault();
                return $"root={vm.SourceControl.Root} changes={vm.SourceControl.Changes.Count} " +
                       $"hostBound={ReferenceEquals(host?.Content, vm.SourceControl)} " +
                       $"panelVm={ReferenceEquals(panel?.DataContext, vm.SourceControl)} " +
                       $"diffOpen={vm.DiffOpen} selected={vm.SelectedDiffFile?.FileName ?? "-"} panelShown={vm.ShowSourceControlPanel}";
            });
            report.Append($"wsSwitch.back[{backHome}]\n");
            await ShotAsync(dir, "71-scm-back");
        }
        finally
        {
            try
            {
                if (Directory.Exists(secondRoot) && secondRoot.Contains("coax-scm-ws2-", StringComparison.Ordinal))
                {
                    foreach (var file in Directory.EnumerateFiles(secondRoot, "*", SearchOption.AllDirectories))
                        File.SetAttributes(file, FileAttributes.Normal);
                    Directory.Delete(secondRoot, true);
                }
            }
            catch (Exception)
            {
                // 取证夹具残留不影响结论；git 对象可能带只读位或仍被句柄占着。
            }
        }

        // 全量 Git 功能清单（本地远端夹具）：每条菜单动作都实际执行并记录结果。
        if (gitopsMode == "2")
        {
            var (sweep, coverage) = await RunScmSweepAsync();
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                File.WriteAllText(Path.Combine(dir, "67-scm-gitops.txt"), sweep);
                File.WriteAllText(Path.Combine(dir, "68-scm-menu-coverage.txt"), coverage);
            });
            report.Append("gitopsSweep " + sweep.Split('\n').FirstOrDefault() + "\n");
            report.Append("menuCoverage " + coverage.Split('\n').FirstOrDefault() + "\n");
        }

        // 台账补进来的只读行：前面的快照在 mock 回合写盘前就取了，这里再取一次。
        var observedReady = await WaitUntilAsync(
            () => _vm?.SourceControl.Changes.Any(e => !e.GitActionable) == true, 20000);
        var observedFinal = await Dispatcher.UIThread.InvokeAsync(() =>
            _vm is null
                ? "no-vm"
                : $"ready={observedReady} changes={_vm.SourceControl.Changes.Count} " +
                  $"ledger={_vm.Changes.Count} pending={_vm.Changes.Count(e => e.IsPending)} " +
                  "entries=[" + string.Join(" | ", _vm.Changes.Select(e => $"{e.FileName}:{e.Status}")) + "] " +
                  $"observed={_vm.SourceControl.Changes.Count(e => !e.GitActionable)} " +
                  "[" + string.Join(" | ", _vm.SourceControl.Changes.Where(e => !e.GitActionable)
                      .Select(e => $"{e.FolderText}{e.FileName} git={e.GitCode} tree={e.TreePath}")) + "]");
        report.Append("observedFinal " + observedFinal + "\n");

        // 只读行点击：没有 Git 路径，diff 只给说明，不能拿空路径去跑 git。
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_vm?.SourceControl.Changes.FirstOrDefault(e => !e.GitActionable) is { } entry)
                _vm.SourceControl.OpenDiffCommand.Execute(entry);
        });
        await Task.Delay(400);
        var observedClick = await Dispatcher.UIThread.InvokeAsync(() =>
            _vm?.SourceControl.Changes.FirstOrDefault(e => !e.GitActionable) is { } entry
                ? $"file={entry.FileName} diffReady={entry.DiffReady} lines={entry.DiffLines.Count} " +
                  $"note={entry.Note}"
                : "none");
        report.Append("observedClick " + observedClick + "\n");

        await Dispatcher.UIThread.InvokeAsync(() =>
            File.WriteAllText(Path.Combine(dir, "61-scm.probe.txt"), report.ToString()));
    }

    /// <summary>
    /// 逐条执行菜单里的动作（视图 / 排序 / 输出、提交 4 种、拉取推送、分支、远程、贮藏、标签、
    /// 克隆、撤销、丢弃），每步记录 ok 与 git 侧结果；夹具由调用方准备（工作区带改动、origin 领先一个提交）。
    /// 返回（执行记录, 38 个菜单叶子项 → 用例的对照表）。
    /// </summary>
    private async Task<(string Sweep, string Coverage)> RunScmSweepAsync()
    {
        var sweep = new StringBuilder();
        var total = Stopwatch.StartNew();
        var cases = new Dictionary<string, (bool Ok, string Detail)>(StringComparer.Ordinal);

        var root = await Dispatcher.UIThread.InvokeAsync(() => _vm?.SourceControl.Root ?? "");
        if (root.Length == 0) return ("no-vm\n", "no-vm\n");
        var parent = Path.GetDirectoryName(root) ?? root;
        var originUrl = await RepoAsync(["remote", "get-url", "origin"]);
        sweep.Append($"root={root}\norigin={originUrl}\n");

        void Mark(string id, bool ok, string detail) => cases[id] = (ok, detail);

        async Task Step(string name, bool ok, string detail = "")
        {
            // 完成的命令未必成功：以 Git 输出里最后一条 [exit N] 为准（0 才算通过）。
            var exitOk = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var text = _vm?.SourceControl.GitOutput ?? "";
                var last = text.Split('\n').LastOrDefault(l => l.TrimStart().StartsWith("[exit ", StringComparison.Ordinal));
                // 输出被命令自己改写（克隆的「克隆完成」）时没有 [exit] 行，退回调用方给的判定。
                return last is null || last.Trim() == "[exit 0]";
            });
            ok = ok && exitOk;
            Mark(name, ok, detail);
            var tail = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var text = _vm?.SourceControl.GitOutput ?? "";
                var last = text.Split('\n').Where(l => l.Trim().Length > 0).TakeLast(2).ToArray();
                return string.Join(" / ", last);
            });
            sweep.Append($"{name}\t{(ok ? "ok" : "FAIL")}\t{detail}\t{tail}\n");
        }

        async Task<bool> AcceptPrompt(string? text = null, string? second = null, string? selection = null, bool expectGit = true)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var scm = _vm?.SourceControl;
                if (scm is null) return;
                if (text is not null) scm.PromptText = text;
                if (second is not null) scm.PromptSecondText = second;
                if (selection is not null) scm.PromptSelection = selection;
                scm.PromptAcceptCommand.Execute(null);
            });
            if (!expectGit) return true;
            return await WaitUntilAsync(() => _vm is null || (!_vm.SourceControl.GitBusy && !_vm.SourceControl.Loading), 180000);
        }

        async Task<bool> WaitPrompt(int timeoutMs = 30000) =>
            await WaitUntilAsync(() => _vm?.SourceControl is { PromptOpen: true, PromptLoading: false }, timeoutMs);

        async Task<string> PromptState() =>
            await Dispatcher.UIThread.InvokeAsync(() =>
                _vm is null
                    ? ""
                    : $"options=[{string.Join(",", _vm.SourceControl.PromptOptions)}] sel={_vm.SourceControl.PromptSelection} accept={_vm.SourceControl.PromptAcceptText}");

        // 视图 / 排序 / 输出（只读 UI 状态，逐个执行命令并核对属性）。
        var uiCases = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var vm = _vm!.SourceControl;
            var results = new List<(string Name, bool Ok, string Detail)>();

            vm.SortByCommand.Execute("path");
            results.Add(("sortPath", vm.SortMode == "path", "mode=" + vm.SortMode));
            vm.SortByCommand.Execute("status");
            results.Add(("sortStatus", vm.SortMode == "status", "mode=" + vm.SortMode));
            vm.SortByCommand.Execute("name");
            results.Add(("sortName", vm.SortMode == "name", "mode=" + vm.SortMode));

            vm.ViewAsListCommand.Execute(null);
            results.Add(("viewFlat", vm.ShowFlat && !vm.ShowTree, $"flat={vm.ShowFlat} tree={vm.ShowTree}"));
            vm.ViewAsTreeCommand.Execute(null);
            results.Add(("viewTree", vm.ShowTree && !vm.ShowFlat, $"flat={vm.ShowFlat} tree={vm.ShowTree}"));

            var treeBefore = vm.IsTreeView;
            vm.ToggleViewCommand.Execute(null);
            var flipped = vm.IsTreeView != treeBefore;
            vm.ToggleViewCommand.Execute(null);
            results.Add(("toggleView", flipped && vm.IsTreeView == treeBefore, $"flipped={flipped} back={vm.IsTreeView == treeBefore}"));

            var visibleBefore = vm.GitOutputVisible;
            vm.ShowGitOutputCommand.Execute(null);
            var toggled = vm.GitOutputVisible != visibleBefore;
            vm.ShowGitOutputCommand.Execute(null);
            results.Add(("showGitOutput", toggled && vm.GitOutputVisible == visibleBefore,
                $"toggled={toggled} back={vm.GitOutputVisible == visibleBefore}"));
            return results;
        });
        foreach (var (name, uiOk, detail) in uiCases)
        {
            Mark(name, uiOk, detail);
            sweep.Append($"{name}\t{(uiOk ? "ok" : "FAIL")}\t{detail}\n");
        }

        // 添加共同作者：只追加 Co-authored-by 到提交说明，不跑 git。
        await Dispatcher.UIThread.InvokeAsync(() => _vm!.SourceControl.AddCoAuthorCommand.Execute(null));
        await WaitPrompt();
        await AcceptPrompt(text: "Probe", second: "probe@example.com", expectGit: false);
        var authorMessage = await Dispatcher.UIThread.InvokeAsync(() => _vm!.SourceControl.CommitMessage);
        var authorOk = authorMessage.Contains("Co-authored-by: Probe <probe@example.com>", StringComparison.Ordinal);
        Mark("addCoAuthor", authorOk, "message=" + authorMessage.Replace("\n", "⏎"));
        sweep.Append($"addCoAuthor\t{(authorOk ? "ok" : "FAIL")}\tmessage={authorMessage.Replace("\n", "⏎")}\n");
        await Dispatcher.UIThread.InvokeAsync(() => _vm!.SourceControl.CommitMessage = "");

        // 提交 · 提交所有更改
        var ok = await RunScm(vm =>
        {
            vm.CommitMessage = "probe: commit all";
            vm.CommitAllCommand.Execute(null);
        });
        await Step("commitAll", ok, await RepoAsync(["log", "-1", "--format=%s"]));

        // 更改 · 暂存全部 → 取消暂存 → 再暂存，然后提交 · 提交（普通）
        await File.WriteAllTextAsync(Path.Combine(root, "plain.txt"), "plain\n");
        ok = await RunScm(vm => vm.StageAllCommand.Execute(null));
        await Step("stageAll", ok, "cached=[" + (await RepoAsync(["diff", "--cached", "--name-only"])).Replace('\n', ',') + "]");
        ok = await RunScm(vm => vm.UnstageAllCommand.Execute(null));
        await Step("unstageAll", ok, "cached=[" + (await RepoAsync(["diff", "--cached", "--name-only"])).Replace('\n', ',') + "]");
        ok = await RunScm(vm => vm.StageAllCommand.Execute(null));
        ok = await RunScm(vm =>
        {
            vm.CommitMessage = "probe: plain commit";
            vm.CommitCommand.Execute(null);
        });
        await Step("commit", ok, await RepoAsync(["log", "-1", "--format=%s"]));

        // 提交 · 提交已暂存的更改
        await File.WriteAllTextAsync(Path.Combine(root, "staged2.txt"), "staged 2\n");
        ok = await RunScm(vm => vm.StageAllCommand.Execute(null));
        ok = await RunScm(vm =>
        {
            vm.CommitMessage = "probe: staged commit";
            vm.CommitStagedCommand.Execute(null);
        });
        await Step("commitStaged", ok, await RepoAsync(["log", "-1", "--format=%s"]));

        // 提交 · 提交（修改上次提交）
        ok = await RunScm(vm =>
        {
            vm.CommitMessage = "probe: staged commit amended";
            vm.CommitAmendCommand.Execute(null);
        });
        await Step("commitAmend", ok, await RepoAsync(["log", "-1", "--format=%s"]));

        // 拉取（夹具里 origin 领先一个提交）
        ok = await RunScm(vm => vm.PullCommand.Execute(null));
        await Step("pull", ok, await RepoAsync(["log", "-1", "--format=%s"]));

        // 推送
        ok = await RunScm(vm => vm.PushCommand.Execute(null));
        await Step("push", ok, "head=" + await RepoAsync(["rev-parse", "--short", "HEAD"]));

        // 获取
        ok = await RunScm(vm => vm.FetchCommand.Execute(null));
        await Step("fetch", ok);

        // 拉取、推送 · 同步
        ok = await RunScm(vm => vm.SyncCommand.Execute(null));
        await Step("sync", ok);

        // 分支 · 创建分支
        await Dispatcher.UIThread.InvokeAsync(() => _vm!.SourceControl.CreateBranchCommand.Execute(null));
        await WaitPrompt();
        ok = await AcceptPrompt(text: "probe-tmp");
        await Step("createBranch", ok, await RepoAsync(["rev-parse", "--abbrev-ref", "HEAD"]));

        await File.WriteAllTextAsync(Path.Combine(root, "branch.txt"), "branch\n");
        ok = await RunScm(vm =>
        {
            vm.CommitMessage = "probe: branch commit";
            vm.CommitAllCommand.Execute(null);
        });
        await Step("branchCommit", ok);

        // 分支 · 重命名分支
        await Dispatcher.UIThread.InvokeAsync(() => _vm!.SourceControl.RenameBranchCommand.Execute(null));
        await WaitPrompt();
        ok = await AcceptPrompt(text: "probe-tmp2");
        await Step("renameBranch", ok, await RepoAsync(["rev-parse", "--abbrev-ref", "HEAD"]));

        // 签出到…（选项在后台枚举）
        await Dispatcher.UIThread.InvokeAsync(() => _vm!.SourceControl.CheckoutCommand.Execute(null));
        await WaitPrompt();
        var checkoutOptions = await PromptState();
        ok = await AcceptPrompt(selection: "main");
        await Step("checkout", ok, $"{checkoutOptions} now={await RepoAsync(["rev-parse", "--abbrev-ref", "HEAD"])}");

        // 分支 · 合并分支
        await Dispatcher.UIThread.InvokeAsync(() => _vm!.SourceControl.MergeBranchCommand.Execute(null));
        await WaitPrompt();
        var mergeOptions = await PromptState();
        ok = await AcceptPrompt(selection: "probe-tmp2");
        await Step("mergeBranch", ok, $"{mergeOptions} log={await RepoAsync(["log", "-1", "--format=%s"])}");

        // 分支 · 删除分支
        await Dispatcher.UIThread.InvokeAsync(() => _vm!.SourceControl.DeleteBranchCommand.Execute(null));
        await WaitPrompt();
        var deleteOptions = await PromptState();
        ok = await AcceptPrompt(selection: "probe-tmp2");
        await Step("deleteBranch", ok, $"{deleteOptions} branches=[{await RepoAsync(["branch", "--format=%(refname:short)"])}]");

        // 标签 · 创建标签
        await Dispatcher.UIThread.InvokeAsync(() => _vm!.SourceControl.CreateTagCommand.Execute(null));
        await WaitPrompt();
        ok = await AcceptPrompt(text: "probe-tag");
        await Step("createTag", ok, "tags=[" + await RepoAsync(["tag", "--list"]) + "]");

        // 标签 · 删除标签（选项 + 确认浮层）
        await Dispatcher.UIThread.InvokeAsync(() => _vm!.SourceControl.DeleteTagCommand.Execute(null));
        await WaitPrompt();
        var tagOptions = await PromptState();
        await AcceptPrompt(selection: "probe-tag", expectGit: false);
        await WaitPrompt();
        var tagConfirm = await PromptState();
        ok = await AcceptPrompt();
        await Step("deleteTag", ok, $"{tagOptions} confirm{{{tagConfirm}}} tags=[{await RepoAsync(["tag", "--list"])}]");

        // 贮藏 · 贮藏更改 → 应用贮藏（保留在栈里）→ 清掉 apply 出来的改动 → 弹出贮藏
        await File.AppendAllTextAsync(Path.Combine(root, "README.md"), "stash me\n");
        ok = await RunScm(vm => vm.StashCommand.Execute(null));
        await Step("stash", ok, "stash=[" + (await RepoAsync(["stash", "list", "--format=%gd"])).Replace('\n', ',') + "]");
        ok = await RunScm(vm => vm.StashApplyCommand.Execute(null));
        var applied = (await RepoAsync(["status", "--porcelain=v1"])).Contains("README.md", StringComparison.Ordinal);
        await Step("stashApply", ok && applied,
            $"applied={applied} stash=[{(await RepoAsync(["stash", "list", "--format=%gd"])).Replace('\n', ',')}]");
        // apply 不改栈；把 apply 出来的那份改动清掉，pop 才是干净的一次恢复（否则 git 会报冲突）。
        await RepoAsync(["checkout", "--", "README.md"]);
        ok = await RunScm(vm => vm.StashPopCommand.Execute(null));
        var popped = (await RepoAsync(["stash", "list", "--format=%gd"])).Trim().Length == 0;
        await Step("stashPop", ok && popped, $"empty={popped}");

        // 贮藏 · 贮藏 → 删除贮藏（选项 + 确认浮层）
        await File.AppendAllTextAsync(Path.Combine(root, "README.md"), "stash drop\n");
        ok = await RunScm(vm => vm.StashCommand.Execute(null));
        await Step("stash2", ok, "stash=[" + (await RepoAsync(["stash", "list", "--format=%gd"])).Replace('\n', ',') + "]");
        await Dispatcher.UIThread.InvokeAsync(() => _vm!.SourceControl.DropStashCommand.Execute(null));
        await WaitPrompt();
        var stashOptions = await PromptState();
        await AcceptPrompt(expectGit: false);
        await WaitPrompt();
        var stashConfirm = await PromptState();
        ok = await AcceptPrompt();
        await Step("dropStash", ok, $"{stashOptions} confirm{{{stashConfirm}}} stash=[{await RepoAsync(["stash", "list"])}]");

        // 远程 · 添加远程 → 移除远程
        await Dispatcher.UIThread.InvokeAsync(() => _vm!.SourceControl.AddRemoteCommand.Execute(null));
        await WaitPrompt();
        ok = await AcceptPrompt(text: "probe-remote", second: originUrl);
        await Step("addRemote", ok, "remotes=[" + await RepoAsync(["remote"]) + "]");
        await Dispatcher.UIThread.InvokeAsync(() => _vm!.SourceControl.RemoveRemoteCommand.Execute(null));
        await WaitPrompt();
        var remoteOptions = await PromptState();
        ok = await AcceptPrompt(selection: "probe-remote");
        await Step("removeRemote", ok, $"{remoteOptions} remotes=[{await RepoAsync(["remote"])}]");

        // 克隆…（本地远端）
        var cloneTarget = Path.Combine(parent, "clone-out");
        await Dispatcher.UIThread.InvokeAsync(() => _vm!.SourceControl.CloneCommand.Execute(null));
        await WaitPrompt();
        ok = await AcceptPrompt(text: originUrl, second: cloneTarget);
        var cloned = Directory.Exists(Path.Combine(cloneTarget, ".git"));
        await Step("clone", ok && cloned, $"git-dir={cloned} log={await RepoAsync(["log", "-1", "--format=%s"], cloneTarget)}");

        // 提交 · 撤销上次提交（确认浮层）
        await File.WriteAllTextAsync(Path.Combine(root, "undo.txt"), "undo me\n");
        ok = await RunScm(vm =>
        {
            vm.CommitMessage = "probe: undo me";
            vm.CommitAllCommand.Execute(null);
        });
        await Step("undoCommitSetup", ok);
        await Dispatcher.UIThread.InvokeAsync(() => _vm!.SourceControl.UndoLastCommitCommand.Execute(null));
        await WaitPrompt();
        ok = await AcceptPrompt();
        await Step("undoLastCommit", ok, await RepoAsync(["log", "-1", "--format=%s"]));

        // 更改 · 丢弃所有更改（确认浮层）
        await File.AppendAllTextAsync(Path.Combine(root, "staged2.txt"), "discard me\n");
        await Dispatcher.UIThread.InvokeAsync(() => _vm!.SourceControl.DiscardAllCommand.Execute(null));
        await WaitPrompt();
        var discardConfirm = await PromptState();
        ok = await AcceptPrompt();
        var status = await RepoAsync(["status", "--porcelain=v1"]);
        await Step("discardAll", ok, $"confirm{{{discardConfirm}}} dirty={(status.Length > 0 ? status.Replace('\n', ',') : "none")}");

        // 显示提交图 / 可视化仓库历史（只读）：清空输出后执行，核对首行与 stat。
        await Dispatcher.UIThread.InvokeAsync(() => _vm!.SourceControl.GitOutput = "");
        ok = await RunScm(vm => vm.ShowCommitGraphCommand.Execute(null));
        var graphOutput = await Dispatcher.UIThread.InvokeAsync(() => _vm!.SourceControl.GitOutput);
        await Step("showCommitGraph", ok && graphOutput.Contains('*'), "first=" + FirstLine(graphOutput));

        await Dispatcher.UIThread.InvokeAsync(() => _vm!.SourceControl.GitOutput = "");
        ok = await RunScm(vm => vm.VisualizeHistoryCommand.Execute(null));
        var historyOutput = await Dispatcher.UIThread.InvokeAsync(() => _vm!.SourceControl.GitOutput);
        var hasStat = historyOutput.Contains("files changed", StringComparison.Ordinal);
        await Step("visualizeHistory", ok && hasStat, $"filesChanged={hasStat} first={FirstLine(historyOutput)}");

        sweep.Append($"log=[{await RepoAsync(["log", "--oneline", "-4", "--decorate"])}]\n");
        sweep.Append($"elapsedMs={total.ElapsedMilliseconds}\n");

        // 38 个菜单叶子项 → 执行用例的对照表（未映射 / 未执行都算不通过）。
        var coverage = new StringBuilder();
        var mapped = 0;
        var passed = 0;
        foreach (var leaf in _scmMenuLeaves)
        {
            var id = MapScmMenuCase(leaf);
            if (id is null)
            {
                coverage.Append($"{leaf}\t-\tNO-CASE\n");
                continue;
            }
            mapped++;
            var hit = cases.TryGetValue(id, out var result);
            if (hit && result.Ok) passed++;
            coverage.Append($"{leaf}\t{id}\t{(hit ? (result.Ok ? "ok" : "FAIL") : "NOT-RUN")}\t{(hit ? result.Detail : "")}\n");
        }
        coverage.Insert(0, $"leaves={_scmMenuLeaves.Count} mapped={mapped} ok={passed}\n");
        return (sweep.ToString(), coverage.ToString());

        static string FirstLine(string text) => text.Split('\n').FirstOrDefault(l => l.Trim().Length > 0) ?? "";
    }

    /// <summary>菜单叶子路径（父/子）→ 探针里执行用例的 id；返回 null 表示没有对应用例。</summary>
    private static string? MapScmMenuCase(string leaf) => leaf switch
    {
        "以列表形式查看" => "toggleView",
        "查看与排序/按名称排序" => "sortName",
        "查看与排序/按路径排序" => "sortPath",
        "查看与排序/按状态排序" => "sortStatus",
        "查看与排序/以列表形式查看" => "viewFlat",
        "查看与排序/以树形式查看" => "viewTree",
        "拉取" => "pull",
        "推送" => "push",
        "克隆…" => "clone",
        "签出到…" => "checkout",
        "获取" => "fetch",
        "添加共同作者…" => "addCoAuthor",
        "提交/提交" => "commit",
        "提交/提交已暂存的更改" => "commitStaged",
        "提交/提交所有更改" => "commitAll",
        "提交/提交（修改上次提交）" => "commitAmend",
        "提交/撤销上次提交…" => "undoLastCommit",
        "更改/暂存所有更改" => "stageAll",
        "更改/取消暂存所有更改" => "unstageAll",
        "更改/丢弃所有更改…" => "discardAll",
        "拉取、推送/拉取" => "pull",
        "拉取、推送/推送" => "push",
        "拉取、推送/同步（拉取后推送）" => "sync",
        "分支/创建分支…" => "createBranch",
        "分支/重命名分支…" => "renameBranch",
        "分支/删除分支…" => "deleteBranch",
        "分支/合并分支…" => "mergeBranch",
        "远程/添加远程…" => "addRemote",
        "远程/移除远程…" => "removeRemote",
        "贮藏/贮藏更改" => "stash",
        "贮藏/弹出贮藏" => "stashPop",
        "贮藏/应用贮藏" => "stashApply",
        "贮藏/删除贮藏…" => "dropStash",
        "标签/创建标签…" => "createTag",
        "标签/删除标签…" => "deleteTag",
        "显示提交图" => "showCommitGraph",
        "可视化仓库历史" => "visualizeHistory",
        "显示 Git 输出" => "showGitOutput",
        _ => null,
    };

    /// <summary>执行一条 SCM 命令并等到 git 与刷新都空闲（执行前清空输出，便于核对本次的退出码）。</summary>
    private async Task<bool> RunScm(Action<SourceControlViewModel> act, int timeoutMs = 120000)
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_vm is null) return;
            _vm.SourceControl.GitOutput = "";
            act(_vm.SourceControl);
        });
        await WaitUntilAsync(() => _vm?.SourceControl.GitBusy == true, 5000);
        var done = await WaitUntilAsync(() => _vm is null || (!_vm.SourceControl.GitBusy && !_vm.SourceControl.Loading), timeoutMs);
        await Task.Delay(150);
        return done;
    }

    /// <summary>在指定目录（默认当前工作区）直接跑一条 git（只读核对用），结果合并两路输出。</summary>
    private async Task<string> RepoAsync(string[] args, string? at = null)
    {
        var root = at ?? await Dispatcher.UIThread.InvokeAsync(() => _vm?.SourceControl.Root ?? "");
        if (root.Length == 0) return "";
        return await Task.Run(() => SourceControlService.RunResult(root, args, 30000).Text.Trim());
    }

    /// <summary>Source Control 面板三块区块的实际行高（像素，按 Changes / Repositories / Graph 顺序）。</summary>
    private async Task<double[]> ScmSectionRowHeightsAsync() =>
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var panel = this.GetVisualDescendants().OfType<SourceControlPanel>().FirstOrDefault();
            var grid = panel?.FindControl<Grid>("ScmSections");
            if (grid is null || grid.RowDefinitions.Count < 5) return [];
            // 行 1 / 3 是 5px 的分隔条，这里只取三块内容行。
            return new[] { 0, 2, 4 }
                .Select(index => Math.Round(grid.RowDefinitions[index].ActualHeight))
                .ToArray();
        });

    private static string Join(double[] values) => string.Join(",", values.Select(v => v.ToString("0")));

    /// <summary>
    /// 合成 Source Control 面板行分隔条的拖动：按下 → 逐步移动 → 松手，走 GridSplitter 自己的
    /// PreviousAndNext 行计算与面板的 PointerReleased 收尾（与中缝拖动同一条合成事件链）。
    /// </summary>
    private async Task<string> SyntheticPanelRowDragAsync(string splitterName, double dy)
    {
        var splitter = await Dispatcher.UIThread.InvokeAsync(() =>
            this.GetVisualDescendants().OfType<SourceControlPanel>().FirstOrDefault()
                ?.FindControl<Border>(splitterName));
        if (splitter is null) return $"{splitterName}=<null>";
        if (!splitter.IsEffectivelyVisible) return $"{splitterName}=<hidden>";
        var start = await Dispatcher.UIThread.InvokeAsync(() =>
            splitter.TranslatePoint(new Point(splitter.Bounds.Width / 2, splitter.Bounds.Height / 2), this)
            ?? default);
        var pointer = new Pointer(83, PointerType.Mouse, true);
        var stamp = (ulong)Environment.TickCount64;
        await Dispatcher.UIThread.InvokeAsync(() => splitter.RaiseEvent(new PointerPressedEventArgs(
            splitter, pointer, this, start, stamp,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
            KeyModifiers.None)));
        await Task.Delay(60);
        const int steps = 8;
        for (var i = 1; i <= steps; i++)
        {
            var at = new Point(start.X, start.Y + dy * i / steps);
            await Dispatcher.UIThread.InvokeAsync(() => splitter.RaiseEvent(new PointerEventArgs(
                PointerMovedEvent, splitter, pointer, this, at, stamp + (ulong)i,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other),
                KeyModifiers.None)));
            await Task.Delay(40);
        }
        var end = new Point(start.X, start.Y + dy);
        await Dispatcher.UIThread.InvokeAsync(() => splitter.RaiseEvent(new PointerReleasedEventArgs(
            splitter, pointer, this, end, stamp + 40,
            new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
            KeyModifiers.None, MouseButton.Left)));
        await Task.Delay(250);
        return $"from=({start.X:0},{start.Y:0}) dy={dy:0}";
    }

    /// <summary>PopupFlyoutBase 把弹出层放在私有的 <c>Lazy&lt;Popup&gt;</c> 里（菜单是独立弹窗，主窗可视树里没有）。</summary>
    [UnconditionalSuppressMessage("Trimming", "IL2075",
        Justification = "取证探针按 Avalonia 内部字段名反射定位弹出层；AOT 发布包不运行探针。")]
    private static Popup? FlyoutPopup(FlyoutBase flyout)
    {
        for (var type = flyout.GetType(); type is not null && type != typeof(object); type = type.BaseType)
        {
            var field = type.GetField("_popupLazy", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            if (field is null) continue;
            return field.GetValue(flyout) is Lazy<Popup> { IsValueCreated: true } lazy ? lazy.Value : null;
        }
        return null;
    }

    private static Control? PopupHost(Popup? popup)
    {
        if (popup is null) return null;
        var prop = typeof(Popup).GetProperty("Host",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
        return prop?.GetValue(popup) as Control;
    }

    private static async Task<bool> WaitUntilAsync(Func<bool?> condition, int timeoutMs)
    {
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < timeoutMs)
        {
            if (await Dispatcher.UIThread.InvokeAsync(condition) is true) return true;
            await Task.Delay(100);
        }
        return false;
    }
}
#endif
