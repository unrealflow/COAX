#if COAX_PROBE
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Superagent;
using Coax.Desktop.Services.Todo;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

/// <summary>
/// TODO 面板跨工作区聚合探针（<c>COAX_PROBE_TODO_AGGREGATE=1</c>）：
/// 临时工作区 + 当前工作区（COAX 仓库，只读）共存，逐条核对归属标签与工作区清单同源，
/// 工作区 / 状态筛选叠加、读取失败可见、合并顺序稳定。报告写 <c>91-todo-aggregate.probe.txt</c>。
/// </summary>
public partial class MainWindow
{
    private const string TodoAggregateProbeFile = "91-todo-aggregate.probe.txt";

    private async Task RunTodoAggregateProbeAsync(string dir)
    {
        var lines = new List<string>();
        var passed = 0;
        var failed = 0;
        void Add(string line) => lines.Add(line);
        void Check(string id, bool ok, string detail)
        {
            if (ok) passed++;
            else failed++;
            Add($"[{id}].assert.{id[(id.IndexOf('/') + 1)..]} {(ok ? "pass" : "fail")} {detail}");
        }
        void Save() => WriteTodoAggregateProbeReport(dir, string.Join('\n', lines) + Environment.NewLine);

        var vm = _vm;
        for (var i = 0; i < 200 && (vm is null || string.IsNullOrWhiteSpace(vm.Cwd)); i++)
        {
            await Task.Delay(100);
            vm = _vm;
        }
        Add("# TODO 面板跨工作区聚合验收：归属标签 / 工作区与状态筛选 / 失败提示 / 顺序稳定");
        Add($"time={DateTime.Now:yyyy-MM-dd HH:mm:ss} pid={Environment.ProcessId}");
        if (vm is null)
        {
            Add("[TA0].assert.vm fail vm=<null>");
            Save();
            return;
        }
        Save();

        var current = vm.Cwd;
        var tag = Guid.NewGuid().ToString("N")[..8];
        var wsA = Path.Combine(Path.GetTempPath(), "coax-todoagg-" + tag);
        var wsB = Path.Combine(Path.GetTempPath(), "coax-todoagg2-" + tag);
        Directory.CreateDirectory(wsA);
        Directory.CreateDirectory(wsB);
        var storeA = new TodoStore(wsA);
        var storeB = new TodoStore(wsB);
        string idA1 = "", idA2 = "", idB1 = "", idB2 = "";
        try
        {
            // ── 夹具：A = 待做 + 已完成；B = 待做 + 阻塞（需你处理） ──
            storeA.AddTodo("聚合 A-待做", "原文", null, null, 0, TodoOrigin.Manual, out var createdA1, out _);
            idA1 = createdA1?.Id ?? "";
            storeA.AddTodo("聚合 A-已完成", "原文", null, null, 0, TodoOrigin.Manual, out var createdA2, out _);
            idA2 = createdA2?.Id ?? "";
            storeA.UpdateTodo(idA2, item => item.Status = TodoStatus.Done, out _);
            storeB.AddTodo("聚合 B-待做", "原文", null, null, 0, TodoOrigin.Manual, out var createdB1, out _);
            idB1 = createdB1?.Id ?? "";
            storeB.AddTodo("聚合 B-需你处理", "原文", null, null, 1, TodoOrigin.Manual, out var createdB2, out _);
            idB2 = createdB2?.Id ?? "";
            storeB.UpdateTodo(idB2, item =>
            {
                item.Status = TodoStatus.Blocked;
                item.BlockedReason = "探针夹具";
            }, out _);

            WorkspaceLauncher.Remember(wsA);
            WorkspaceLauncher.Remember(wsB);
            await Dispatcher.UIThread.InvokeAsync(() => vm.RefreshWorkspacesCommand.Execute(null));
            await Task.Delay(400);

            // ── 打开 TODO 页 ──
            if (vm.CurrentMainPanel != MainPanel.Todo)
                await Dispatcher.UIThread.InvokeAsync(() => vm.ToggleTodoPageCommand.Execute(null));
            await Task.Delay(900);
            var page = vm.TodoPage;
            for (var i = 0; i < 40 && page is null; i++)
            {
                await Task.Delay(100);
                page = vm.TodoPage;
            }
            if (page is null)
            {
                Check("TA0/page", false, "TodoPage=<null>");
                Save();
                return;
            }
            await Dispatcher.UIThread.InvokeAsync(() => page.RefreshCommand.Execute(null));
            await Task.Delay(300);

            var labelA = WorkspaceLauncher.DisplayName(wsA);
            var labelB = WorkspaceLauncher.DisplayName(wsB);
            var labelCurrent = WorkspaceLauncher.DisplayName(current);
            Add($"cwd='{current}' labelCurrent='{labelCurrent}' labelA='{labelA}' labelB='{labelB}'");

            // ── TA1：多工作区共存，归属标签与 list_workspaces 一致 ──
            var rows = page.NeedsYou.Concat(page.Running).Concat(page.Pending).Concat(page.Done).ToList();
            var listLabels = ((ISuperagentToolHost)vm).SuperagentListWorkspaces()
                .ToDictionary(info => info.Path, info => info.Label, StringComparer.OrdinalIgnoreCase);
            var rowPaths = rows.Select(row => row.WorkspacePath)
                .Where(path => path.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var labelsMatch = rows.All(row => row.WorkspaceLabel.Length > 0 &&
                string.Equals(row.WorkspaceLabel, listLabels.GetValueOrDefault(row.WorkspacePath, ""),
                    StringComparison.Ordinal));
            Check("TA1/aggregate",
                rowPaths.Count >= 2 &&
                rows.Any(row => row.WorkspacePath == wsA) &&
                rows.Any(row => row.WorkspacePath == wsB) &&
                labelsMatch,
                $"rows={rows.Count} workspaces={rowPaths.Count} A={rows.Count(r => r.WorkspacePath == wsA)} " +
                $"B={rows.Count(r => r.WorkspacePath == wsB)} labelsMatch={labelsMatch}");

            // ── TA2：每一行在真实可视树里都渲染了归属胶囊，且悬停提示带路径 ──
            var chips = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var host = this.FindControl<ContentControl>("TodoPageHost");
                if (host is null) return Array.Empty<string>();
                return host.GetVisualDescendants().OfType<TextBlock>()
                    .Where(block => block.IsEffectivelyVisible && block.Classes.Contains("meta") &&
                                    block.Text is { Length: > 0 })
                    .Select(block => block.Text!)
                    .ToArray();
            });
            var labelsOnScreen = new[] { labelCurrent, labelA, labelB }
                .Where(label => chips.Contains(label)).Distinct().ToList();
            // 复用当前真实队列：COAX 名下至少一条行胶囊；临时工作区 A / B 也各有一条。
            Check("TA2/row-chip",
                labelsOnScreen.Contains(labelA) && labelsOnScreen.Contains(labelB) &&
                rows.Any(row => row.WorkspacePath == wsA && row.WorkspaceTip.Contains(wsA)) &&
                rows.Any(row => row.WorkspacePath == wsB && row.WorkspaceTip.Contains(wsB)),
                $"chips=[{string.Join(',', labelsOnScreen)}] rows={rows.Count} " +
                $"chipA={labelsOnScreen.Contains(labelA)} chipB={labelsOnScreen.Contains(labelB)}");
            await ShotAsync(dir, "91-todo-aggregate");
            await DumpTreeAsync(dir, "91-todo-aggregate");
            Save();

            // ── TA3：工作区筛选（全部 / 仅当前 / 具体） ──
            var filters = page.WorkspaceFilters.ToArray();
            var indexA = Array.IndexOf(filters, labelA);
            var indexB = Array.IndexOf(filters, labelB);
            var currentOnly = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                page.WorkspaceFilterIndex = 1;
                return page.NeedsYou.Concat(page.Running).Concat(page.Pending).Concat(page.Done)
                    .All(row => row.IsCurrentWorkspace);
            });
            var onlyA = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                page.WorkspaceFilterIndex = indexA;
                return page.NeedsYou.Concat(page.Running).Concat(page.Pending).Concat(page.Done)
                    .Where(row => row.WorkspacePath != wsA).ToArray();
            });
            var onlyACount = await Dispatcher.UIThread.InvokeAsync(() =>
                page.NeedsYou.Concat(page.Running).Concat(page.Pending).Concat(page.Done).Count());
            var onlyB = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                page.WorkspaceFilterIndex = indexB;
                return page.NeedsYou.Concat(page.Running).Concat(page.Pending).Concat(page.Done)
                    .Count(row => row.WorkspacePath == wsB);
            });
            Check("TA3/workspace-filter",
                indexA >= 2 && indexB >= 2 && currentOnly && onlyA.Length == 0 && onlyACount == 2 && onlyB == 2,
                $"filters={filters.Length} indexA={indexA} indexB={indexB} currentOnly={currentOnly} " +
                $"leakA={onlyA.Length} rowsA={onlyACount} rowsB={onlyB}");

            // ── TA4：状态筛选与工作区筛选叠加（A 的已完成 / A 的待做） ──
            var doneA = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                page.WorkspaceFilterIndex = indexA;
                page.StatusFilterIndex = 4; // 已完成
                return page.Done.Count == 1 && page.Done[0].Title == "聚合 A-已完成" &&
                       page.Pending.Count == 0;
            });
            var pendingA = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                page.StatusFilterIndex = 1; // 待做
                return page.Pending.Count == 1 && page.Pending[0].Title == "聚合 A-待做" &&
                       page.Done.Count == 0 && page.NeedsYou.Count == 0;
            });
            Check("TA4/status-stack", doneA && pendingA, $"doneA={doneA} pendingA={pendingA}");

            // ── TA5：某工作区读取失败：可见提示 + 其它工作区照常 ──
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                page.WorkspaceFilterIndex = 0;
                page.StatusFilterIndex = 0;
            });
            File.WriteAllText(storeA.QueuePath, "{ 坏掉的队列");
            await Dispatcher.UIThread.InvokeAsync(() => page.RefreshCommand.Execute(null));
            await Task.Delay(300);
            var banner = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var host = this.FindControl<ContentControl>("TodoPageHost");
                return host is null
                    ? ""
                    : string.Join(" | ", host.GetVisualDescendants().OfType<TextBlock>()
                        .Where(block => block.IsEffectivelyVisible && block.Text is { Length: > 0 })
                        .Select(block => block.Text!)
                        .Where(text => text.Contains("部分工作区读取失败", StringComparison.Ordinal) ||
                                       text.Contains(labelA, StringComparison.Ordinal)));
            });
            var bRowsAfterFailure = page.Pending.Count(row => row.WorkspacePath == wsB);
            Check("TA5/failure-visible",
                page.HasLoadError && page.LoadErrorText.Contains(labelA) &&
                banner.Contains("部分工作区读取失败", StringComparison.Ordinal) &&
                banner.Contains(labelA, StringComparison.Ordinal) && bRowsAfterFailure == 1,
                $"hasError={page.HasLoadError} banner='{banner}' bRows={bRowsAfterFailure} " +
                $"error='{page.LoadErrorText.Replace('\n', ' ')}'");
            await ShotAsync(dir, "91-todo-aggregate-failure");
            Save();

            // ── TA6：合并顺序稳定（两次刷新 id 序列逐位相同） ──
            var first = page.NeedsYou.Concat(page.Running).Concat(page.Pending).Concat(page.Done)
                .Select(row => $"{row.WorkspaceLabel}/{row.Id}").ToArray();
            await Dispatcher.UIThread.InvokeAsync(() => page.RefreshCommand.Execute(null));
            await Task.Delay(200);
            var second = page.NeedsYou.Concat(page.Running).Concat(page.Pending).Concat(page.Done)
                .Select(row => $"{row.WorkspaceLabel}/{row.Id}").ToArray();
            Check("TA6/stable-order", first.Length > 0 && first.SequenceEqual(second),
                $"rows={first.Length} same={first.SequenceEqual(second)}");
            Add("order=" + string.Join(',', first.Take(12)));
            Save();
        }
        catch (Exception ex)
        {
            Add("[TA99].assert.exception fail " + ex.GetType().Name + ": " + ex.Message);
            failed++;
            Save();
        }
        finally
        {
            try { WorkspaceLauncher.Forget(wsA); } catch (Exception) { /* 注册表不可写 */ }
            try { WorkspaceLauncher.Forget(wsB); } catch (Exception) { /* 注册表不可写 */ }
            try { vm.RefreshWorkspacesCommand.Execute(null); } catch (Exception) { /* 刷新失败不影响结论 */ }
            foreach (var path in new[] { wsA, wsB })
            {
                try
                {
                    var full = Path.GetFullPath(path);
                    var tempRoot = Path.GetFullPath(Path.GetTempPath());
                    if (full.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase) && Directory.Exists(full))
                        Directory.Delete(full, recursive: true);
                }
                catch (Exception) { /* 临时目录残留不影响结论 */ }
            }
            Add($"[TA9] RESULT: {(failed == 0 ? "PASS" : "FAIL")} pass={passed} fail={failed}");
            Save();
        }
    }

    private static void WriteTodoAggregateProbeReport(string dir, string text)
    {
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, TodoAggregateProbeFile), text);
        }
        catch (Exception)
        {
            // 证据目录不可写不影响应用退出。
        }
    }
}
#endif
