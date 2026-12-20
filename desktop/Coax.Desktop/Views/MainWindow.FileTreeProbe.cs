#if COAX_PROBE
using System.Diagnostics;
using System.Text;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

/// <summary>
/// 文件面板 Git 装饰验收（<c>COAX_PROBE_FILETREE=1</c>，场景 <c>probe.ps1 shot filetree</c>）：
/// <list type="number">
/// <item>临时仓库（改 / 删 / 未跟踪目录各一份）切进真实窗口：文件行字母 + 色档、目录聚合、未变更行无装饰。</item>
/// <item>筛选结果态：命中的变更文件仍带徽章与着色。</item>
/// <item>自动刷新回环：源代码管理面板提交一次，文件树徽章不点刷新自动消失。</item>
/// <item>树内新建文件：该行出现 U（走 BeginNew → CommitEdit → Rescan 生产路径）。</item>
/// <item>ApplyGitStatus 成本：5k / 50k 可见行各测一次，比值不应随行数放大（聚合走字典上溯）。</item>
/// </list>
/// 报告写 <c>80-filetree.probe.txt</c>，断言行 <c>filetree.assert.&lt;项&gt; pass/fail</c> 由 ProbeSummary 汇总。
/// 只对 %TEMP% 下的夹具仓库动 git（与 SCM 探针同一护栏）。
/// </summary>
public partial class MainWindow
{
    private async Task RunFileTreeProbeAsync(string dir)
    {
        var report = new StringBuilder();
        var pass = 0;
        var fail = 0;
        void Check(string name, bool ok, string detail)
        {
            if (ok) pass++; else fail++;
            report.AppendLine($"filetree.assert.{name} {(ok ? "pass" : "fail")} :: {detail}");
        }

        // 证据流程启动得比视图模型早：先等 _vm 就位，否则 OpenWorkspaceInProcessAsync 直接返回 null，
        // 后面所有 git 写操作会落到启动工作区（真实仓库）上。
        await WaitUntilAsync(() => _vm is not null, 30000);
        var original = await Dispatcher.UIThread.InvokeAsync(() => _vm?.Cwd ?? "");
        var root = Path.Combine(Path.GetTempPath(), "coax-filetree-probe-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        report.AppendLine($"root={root}\norigin={original}\n");

        try
        {
            // ── 夹具：base / edit（改）/ sub（不动）/ dead/gone（删）/ newdir（未跟踪目录，折叠）──
            GitRun(root, ["init", "-b", "main"]);
            GitRun(root, ["config", "user.email", "probe@example.com"]);
            GitRun(root, ["config", "user.name", "Probe"]);
            GitRun(root, ["config", "commit.gpgsign", "false"]);
            File.WriteAllText(Path.Combine(root, "base.txt"), "base\n");
            File.WriteAllText(Path.Combine(root, "edit.txt"), "one\n");
            Directory.CreateDirectory(Path.Combine(root, "sub"));
            File.WriteAllText(Path.Combine(root, "sub", "keep.txt"), "keep\n");
            Directory.CreateDirectory(Path.Combine(root, "dead"));
            File.WriteAllText(Path.Combine(root, "dead", "gone.txt"), "gone\n");
            GitRun(root, ["add", "-A"]);
            GitRun(root, ["commit", "-m", "seed", "-q"]);

            File.WriteAllText(Path.Combine(root, "edit.txt"), "two\n");
            File.Delete(Path.Combine(root, "dead", "gone.txt"));
            Directory.CreateDirectory(Path.Combine(root, "newdir"));
            File.WriteAllText(Path.Combine(root, "newdir", "untracked.txt"), "new\n");

            // ── 1. 切进夹具工作区，打开文件面板（生产入口 ShowFilesPane）──
            await OpenWorkspaceInProcessAsync(root, null);
            var switched = await WaitUntilAsync(
                () => _vm is { } v && string.Equals(v.Cwd, root, StringComparison.OrdinalIgnoreCase), 30000);
            Check("fixture/workspace", switched, $"cwd='{await Dispatcher.UIThread.InvokeAsync(() => _vm?.Cwd ?? "")}' root='{root}'");
            // 护栏：没切过去就停下。后面的提交 / 丢弃都是写操作，绝不能落在启动工作区上。
            if (!switched || !IsUnderTemp(await Dispatcher.UIThread.InvokeAsync(() => _vm?.Cwd ?? "")))
                throw new InvalidOperationException(
                    "夹具工作区未生效，拒绝在真实仓库上执行 git 写操作：cwd='" +
                    await Dispatcher.UIThread.InvokeAsync(() => _vm?.Cwd ?? "") + "'");
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_vm is null) return;
                _vm.ShowFilesPane();
                _vm.FileTree.RefreshCommand.Execute(null);
            });
            var decorated = await WaitUntilAsync(
                () => _vm?.FileTree.Rows.Any(r => r.Name == "edit.txt" && r.HasStatus) == true, 30000);
            await Task.Delay(400);

            var rows = await Dispatcher.UIThread.InvokeAsync(() => DumpFileTreeRows(_vm!.FileTree));
            report.AppendLine("rows:\n" + rows);
            var edit = await Dispatcher.UIThread.InvokeAsync(() => FindRowReport(_vm!.FileTree, "edit.txt"));
            var untrackedDir = await Dispatcher.UIThread.InvokeAsync(() => FindRowReport(_vm!.FileTree, "newdir"));
            var deletedDir = await Dispatcher.UIThread.InvokeAsync(() => FindRowReport(_vm!.FileTree, "dead"));
            var unchanged = await Dispatcher.UIThread.InvokeAsync(() => FindRowReport(_vm!.FileTree, "base.txt"));
            var untouchedDir = await Dispatcher.UIThread.InvokeAsync(() => FindRowReport(_vm!.FileTree, "sub"));
            Check("file/modified", decorated && edit.Contains("code=M", StringComparison.Ordinal)
                && edit.Contains("letter=M", StringComparison.Ordinal) && edit.Contains("badge=True", StringComparison.Ordinal), edit);
            Check("dir/untracked-aggregate", untrackedDir.Contains("letter=U", StringComparison.Ordinal)
                && untrackedDir.Contains("tone=added", StringComparison.Ordinal)
                && untrackedDir.Contains("badge=False", StringComparison.Ordinal), untrackedDir);
            Check("dir/deleted-aggregate", deletedDir.Contains("letter=D", StringComparison.Ordinal)
                && deletedDir.Contains("tone=deleted", StringComparison.Ordinal), deletedDir);
            Check("row/unchanged-clean", unchanged.Contains("code= ", StringComparison.Ordinal)
                && unchanged.Contains("badge=False", StringComparison.Ordinal), unchanged);
            Check("dir/untouched-clean", untouchedDir.Contains("badge=False", StringComparison.Ordinal)
                && untouchedDir.Contains("letter=", StringComparison.Ordinal), untouchedDir);

            if (!ProbeSummary.Fast)
            {
                await ShotAsync(dir, "80-filetree-git");
                await DumpTreeAsync(dir, "80-filetree-git");
                await DumpStylesAsync(dir, "80-filetree-git");
            }
            // 决定性证据：从真实可视树读回 TextBlock 的类名 / 文本 / 前景色。
            var styles = await Dispatcher.UIThread.InvokeAsync(ProbeDecorationStyles);
            report.AppendLine("styles:\n" + styles);
            string StyleLine(string name, string kind) =>
                styles.Split('\n').FirstOrDefault(l => l.StartsWith(name + "|" + kind + "|", StringComparison.Ordinal)) ?? "<missing>";
            string NameOf(string row) => StyleLine(row, "name");
            string FgOf(string row) => NameOf(row).Split("fg=").LastOrDefault()?.Split('|')[0] ?? "-";
            var editBadge = StyleLine("edit.txt", "badge");
            var newdirBadge = StyleLine("newdir", "badge");
            Check("style/colors-distinct",
                FgOf("edit.txt") != FgOf("base.txt") && FgOf("newdir") != FgOf("base.txt")
                && FgOf("dead") != FgOf("base.txt"),
                $"edit={FgOf("edit.txt")} newdir={FgOf("newdir")} dead={FgOf("dead")} base={FgOf("base.txt")}");
            Check("style/badge-letter", editBadge.Contains("text=M", StringComparison.Ordinal)
                && editBadge.Contains("vis=True", StringComparison.Ordinal)
                && (newdirBadge == "<missing>" || newdirBadge.Contains("vis=False", StringComparison.Ordinal)),
                $"editBadge=[{editBadge}] newdirBadge=[{newdirBadge}]");

            // ── 2. 筛选结果态：命中的变更文件仍带徽章/着色 ──
            await Dispatcher.UIThread.InvokeAsync(() => _vm!.FileTree.Filter = "edit");
            var filtered = await WaitUntilAsync(
                () => _vm?.FileTree.Filtering == true && _vm.FileTree.Rows.Any(r => r.Name == "edit.txt") == true, 20000);
            var filteredRow = await Dispatcher.UIThread.InvokeAsync(() => FindRowReport(_vm!.FileTree, "edit.txt"));
            report.AppendLine($"filter rows={await Dispatcher.UIThread.InvokeAsync(() => _vm!.FileTree.Rows.Count)} hit=[{filteredRow}]");
            Check("filter/hit-decorated", filtered && filteredRow.Contains("letter=M", StringComparison.Ordinal)
                && filteredRow.Contains("badge=True", StringComparison.Ordinal), filteredRow);
            if (!ProbeSummary.Fast)
            {
                await ShotAsync(dir, "80b-filetree-filter-git");
                await DumpTreeAsync(dir, "80b-filetree-filter-git");
            }
            await Dispatcher.UIThread.InvokeAsync(() => _vm!.FileTree.Filter = "");
            await WaitUntilAsync(() => _vm?.FileTree.Filtering == false, 20000);

            // ── 3. 自动刷新回环：SCM 面板提交一次 → 文件树徽章不点刷新自动消失 ──
            // 再核一次工作区：写操作只允许落在 %TEMP% 夹具上（与 SCM 探针同一护栏）。
            if (!IsUnderTemp(await Dispatcher.UIThread.InvokeAsync(() => _vm?.Cwd ?? "")))
                throw new InvalidOperationException("提交前工作区已不是 %TEMP% 夹具，跳过 git 写操作");
            await Dispatcher.UIThread.InvokeAsync(() => _vm!.OpenDetailsTabCommand.Execute("5"));
            var scmReady = await WaitUntilAsync(() => _vm?.SourceControl.Changes.Count > 0, 30000);
            var changesBefore = await Dispatcher.UIThread.InvokeAsync(() => _vm!.SourceControl.Changes.Count);
            report.AppendLine($"scm ready={scmReady} changes={changesBefore}");
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                _vm!.SourceControl.CommitMessage = "probe: file tree decorations";
                _vm.SourceControl.CommitAllCommand.Execute(null);
            });
            var committed = await WaitUntilAsync(
                () => _vm?.SourceControl is { GitBusy: false, Loading: false } scm && scm.Changes.Count == 0, 90000);
            // 事件到达后文件树自己重读：这里不执行任何 Refresh 命令，只等徽章消失。
            var cleared = await WaitUntilAsync(() => _vm?.FileTree.Rows.All(r => !r.HasStatus) == true, 30000);
            var afterCommit = await Dispatcher.UIThread.InvokeAsync(() => DumpFileTreeRows(_vm!.FileTree));
            report.AppendLine("afterCommit rows:\n" + afterCommit);
            Check("refresh/commit-clears", committed && cleared, $"committed={committed} cleared={cleared}");
            if (!ProbeSummary.Fast)
            {
                await Dispatcher.UIThread.InvokeAsync(() => _vm!.ShowFilesPane());
                await Task.Delay(400);
                await ShotAsync(dir, "80c-filetree-after-commit");
                await DumpTreeAsync(dir, "80c-filetree-after-commit");
            }

            // ── 4. 树内新建文件：该行出现 U（BeginNew → CommitEdit → Rescan → git 刷新）──
            await Dispatcher.UIThread.InvokeAsync(() => _vm!.ShowFilesPane());
            await Task.Delay(300);
            var created = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var tree = _vm!.FileTree;
                var rootRow = tree.Rows.FirstOrDefault(r => r.IsRoot);
                if (rootRow is null) return "no-root";
                tree.BeginNew(rootRow, "create-file");
                var placeholder = tree.Rows.FirstOrDefault(r => r.IsPlaceholder);
                if (placeholder is null) return "no-placeholder";
                placeholder.EditName = "created-probe.txt";
                tree.CommitEdit(placeholder);
                return "ok";
            });
            var createdDecorated = await WaitUntilAsync(
                () => _vm?.FileTree.Rows.Any(r => r.Name == "created-probe.txt" && r.GitLetter == "U") == true, 30000);
            var createdRow = await Dispatcher.UIThread.InvokeAsync(() => FindRowReport(_vm!.FileTree, "created-probe.txt"));
            report.AppendLine($"create=[{created}] row=[{createdRow}]");
            Check("create/untracked-badge", createdDecorated && createdRow.Contains("letter=U", StringComparison.Ordinal),
                $"create={created} row={createdRow}");
            if (!ProbeSummary.Fast) await ShotAsync(dir, "80d-filetree-created");

            // ── 5. ApplyGitStatus 成本：可见行数翻 10 倍，耗时不应随之放大 ──
            _ = MeasureApply(3_000, out _); // 先热身：分层 JIT 的编译成本不能算到行数比值里
            var bench5k = MeasureApply(5_000, out var changes5k);
            var bench50k = MeasureApply(50_000, out var changes50k);
            report.AppendLine($"apply 5k rows={bench5k.TotalMilliseconds:0.00}ms changes={changes5k} " +
                              $"50k rows={bench50k.TotalMilliseconds:0.00}ms changes={changes50k}");
            Check("perf/apply-not-row-quadratic",
                bench50k.TotalMilliseconds <= bench5k.TotalMilliseconds * 5 + 30,
                $"5k={bench5k.TotalMilliseconds:0.00}ms 50k={bench50k.TotalMilliseconds:0.00}ms");
        }
        catch (Exception ex)
        {
            report.AppendLine($"[FATAL] {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
            Check("probe/completed", false, ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            // 切回启动工作区，再删夹具（先复位只读位，git 对象默认只读）。
            try
            {
                if (_vm is not null && !string.Equals(_vm.Cwd, original, StringComparison.OrdinalIgnoreCase)
                    && Directory.Exists(original))
                {
                    await OpenWorkspaceInProcessAsync(original, null);
                    await Task.Delay(600);
                }
            }
            catch (Exception ex)
            {
                report.AppendLine("[CLEANUP] back-to-origin failed " + ex.Message);
            }
            try { WorkspaceLauncher.Forget(root); } catch (Exception) { /* 注册表不可写 */ }
            try { _vm?.RefreshWorkspacesCommand.Execute(null); } catch (Exception) { /* 退出前刷新 */ }
            var deleted = TryDeleteTree(root);
            report.AppendLine($"[CLEANUP] fixture={root} delete={deleted}");
            report.AppendLine($"[SUMMARY] pass={pass} fail={fail}");
            await Dispatcher.UIThread.InvokeAsync(() =>
                File.WriteAllText(Path.Combine(dir, "80-filetree.probe.txt"), report.ToString()));
        }
    }

    private static void GitRun(string root, string[] args)
    {
        var result = SourceControlService.RunResult(root, args, 20000);
        if (!result.Ok) throw new InvalidOperationException("git " + string.Join(' ', args) + " failed: " + result.Text);
    }

    /// <summary>
    /// 从真实可视树读回文件行的装饰证据：TextBlock 的类名、文本（徽章字母）、实际前景色。
    /// 样式选择器不命中是静默失效，只有回读 Foreground 才能证明着色生效。
    /// </summary>
    private string ProbeDecorationStyles()
    {
        var panel = this.GetVisualDescendants().OfType<FileTreePanel>()
            .FirstOrDefault(p => p.IsEffectivelyVisible);
        if (panel is null) return "no-panel";
        var lines = new List<string>();
        foreach (var text in panel.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>())
        {
            if (text.DataContext is not FileTreeNode node) continue;
            var isName = text.Classes.Contains("ftName");
            var isBadge = text.Classes.Contains("gitBadge");
            if (!isName && !isBadge) continue;
            var fg = text.Foreground is Avalonia.Media.ISolidColorBrush brush ? brush.Color.ToString() : "-";
            lines.Add($"{node.Name}|{(isBadge ? "badge" : "name")}|text={text.Text}|fg={fg}|vis={text.IsEffectivelyVisible}");
        }
        return lines.Count == 0 ? "no-rows" : string.Join("\n", lines);
    }

    /// <summary>一行读数：名称 / porcelain 码 / 字母 / 色档 / 是否挂徽章。</summary>
    private static string FindRowReport(FileTreeViewModel tree, string name)
    {
        var row = tree.Rows.FirstOrDefault(r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase));
        return row is null
            ? $"{name}: <missing>"
            : $"{row.Name} code={row.GitCode} letter={row.GitLetter} tone={row.GitTone} badge={row.ShowGitBadge} dir={row.IsDir}";
    }

    private static string DumpFileTreeRows(FileTreeViewModel tree) =>
        string.Join("\n", tree.Rows.Take(40).Select(r =>
            $"  {new string(' ', Math.Min(r.Depth, 6) * 2)}{r.Name} code={r.GitCode} letter={r.GitLetter} tone={r.GitTone}"));

    /// <summary>路径是否在 %TEMP% 之下（探针只允许对临时夹具执行 git 写操作）。</summary>
    private static bool IsUnderTemp(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var tempRoot = Path.GetFullPath(Path.GetTempPath())
                .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return full.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// 合成树测 <see cref="FileTreeViewModel.ApplyGitStatus"/>：200 个目录 + N 个文件行，
    /// 变更表固定 2,000 条（每条都在不同深度里走到可见目录）。先跑一次热身（JIT / 分支预测），
    /// 再计时第二次，避免把首轮编译成本算进「可见行数」的比值。
    /// </summary>
    private static TimeSpan MeasureApply(int rowCount, out int changes)
    {
        var vm = new FileTreeViewModel(Path.GetTempPath());
        for (var d = 0; d < 200; d++)
            vm.Rows.Add(new FileTreeNode("d" + d, "d" + d, true, 0) { RelPath = "d" + d });
        for (var i = 0; i < rowCount; i++)
        {
            var path = $"d{i % 200}/f{i}.txt";
            vm.Rows.Add(new FileTreeNode("f" + i + ".txt", path, false, 1) { RelPath = path });
        }
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < 2_000; i++)
            map[$"d{i % 200}/sub{i % 7}/deep/x{i}.txt"] = i % 3 == 0 ? "??" : "M";

        vm.ApplyGitStatus(map); // 热身：JIT + 首个字典 / 集合分配
        var clock = Stopwatch.StartNew();
        vm.ApplyGitStatus(map);
        clock.Stop();
        changes = map.Count;
        return clock.Elapsed;
    }

    /// <summary>删除临时目录（git 对象带只读位；路径必须以 coax-filetree-probe- 开头）。</summary>
    private static bool TryDeleteTree(string path)
    {
        try
        {
            if (!Directory.Exists(path)) return true;
            var leaf = Path.GetFileName(path).TrimEnd(Path.DirectorySeparatorChar);
            if (!leaf.StartsWith("coax-filetree-probe-", StringComparison.Ordinal)) return false;
            var tempRoot = Path.GetFullPath(Path.GetTempPath())
                .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!Path.GetFullPath(path).StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase)) return false;
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(path, true);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
#endif
