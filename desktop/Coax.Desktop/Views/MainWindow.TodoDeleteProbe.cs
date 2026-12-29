#if COAX_PROBE
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Todo;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

/// <summary>
/// 「已完成」分区删除入口探针（<c>COAX_PROBE_TODO_DELETE=1</c>）：
/// 临时工作区造两条 Done → 打开 TODO 页并按工作区 / 状态筛选 → 核对 Done 卡片有 ⋯ 菜单 →
/// 删一条后计数减一 → 删最后一条后 <c>HasDone</c> 为 false（整块隐藏）。报告写 <c>92-todo-delete.probe.txt</c>。
/// </summary>
public partial class MainWindow
{
    private const string TodoDeleteProbeFile = "92-todo-delete.probe.txt";

    private async Task RunTodoDeleteProbeAsync(string dir)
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
        void Save() => WriteTodoDeleteProbeReport(dir, string.Join('\n', lines) + Environment.NewLine);

        var vm = _vm;
        for (var i = 0; i < 200 && (vm is null || string.IsNullOrWhiteSpace(vm.Cwd)); i++)
        {
            await Task.Delay(100);
            vm = _vm;
        }
        Add("# TODO 已完成分区删除入口：Done 行有 ⋯ → 删除 → 计数减一 → 全删后分区隐藏");
        Add($"time={DateTime.Now:yyyy-MM-dd HH:mm:ss} pid={Environment.ProcessId}");
        if (vm is null)
        {
            Add("[TD0].assert.vm fail vm=<null>");
            Save();
            return;
        }
        Save();

        var tag = Guid.NewGuid().ToString("N")[..8];
        var ws = Path.Combine(Path.GetTempPath(), "coax-tododel-" + tag);
        Directory.CreateDirectory(ws);
        var store = new TodoStore(ws);
        string firstId = "", secondId = "";
        try
        {
            store.AddTodo("已完成-甲", "原文", null, null, 0, TodoOrigin.Manual, out var first, out var addError);
            firstId = first?.Id ?? "";
            store.AddTodo("已完成-乙", "原文", null, null, 1, TodoOrigin.Manual, out var second, out _);
            secondId = second?.Id ?? "";
            if (firstId.Length == 0 || secondId.Length == 0)
            {
                Check("TD0/fixture", false, "addError=" + (addError ?? "<null>"));
                Save();
                return;
            }
            store.UpdateTodo(firstId, item => item.Status = TodoStatus.Done, out _);
            store.UpdateTodo(secondId, item => item.Status = TodoStatus.Done, out _);

            WorkspaceLauncher.Remember(ws);
            await Dispatcher.UIThread.InvokeAsync(() => vm.RefreshWorkspacesCommand.Execute(null));
            await Task.Delay(400);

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
                Check("TD0/page", false, "TodoPage=<null>");
                Save();
                return;
            }

            var label = WorkspaceLauncher.DisplayName(ws);
            var index = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                page.RefreshCommand.Execute(null);
                return page.WorkspaceFilters.IndexOf(label);
            });
            await Dispatcher.UIThread.InvokeAsync(() => page.WorkspaceFilterIndex = index);
            await Dispatcher.UIThread.InvokeAsync(() => page.StatusFilterIndex = 4); // 已完成
            // 已完成分区默认折叠（ShowDone=false）：展开才能核对行内 ⋯ 与删除后的可见性。
            if (!page.ShowDone)
                await Dispatcher.UIThread.InvokeAsync(() => page.ToggleDoneCommand.Execute(null));
            await Task.Delay(300);
            Check("TD1/fixture", index >= 2 && page.Done.Count == 2 && page.DoneHeader == "Done (2)",
                $"index={index} done={page.Done.Count} header='{page.DoneHeader}' label='{label}'");

            // ── TD2：Done 卡片渲染出 ⋯ 菜单（与另外三区同形态），重试仍在 ──
            var buttons = await Dispatcher.UIThread.InvokeAsync(() => VisibleButtons("⋯"));
            var retry = await Dispatcher.UIThread.InvokeAsync(() => VisibleButtons("Retry"));
            Check("TD2/menu", buttons == 2 && retry == 2, $"dots={buttons} retry={retry}");

            // ── TD2b：整表刷新按 id 复用行，不得清空集合（倒数归零那一下不闪的前置条件） ──
            var stability = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var before = page.Done.ToList();
                var resets = 0;
                void Watch(object? _, NotifyCollectionChangedEventArgs e)
                {
                    if (e.Action == NotifyCollectionChangedAction.Reset) resets++;
                }
                page.NeedsYou.CollectionChanged += Watch;
                page.Running.CollectionChanged += Watch;
                page.Pending.CollectionChanged += Watch;
                page.Done.CollectionChanged += Watch;
                try { page.RefreshCommand.Execute(null); }
                finally
                {
                    page.NeedsYou.CollectionChanged -= Watch;
                    page.Running.CollectionChanged -= Watch;
                    page.Pending.CollectionChanged -= Watch;
                    page.Done.CollectionChanged -= Watch;
                }
                return (resets, same: page.Done.Count == before.Count &&
                    before.Zip(page.Done).All(pair => ReferenceEquals(pair.First, pair.Second)));
            });
            Check("TD2b/stable", stability.resets == 0 && stability.same,
                $"resets={stability.resets} same={stability.same} done={page.Done.Count}");
            await ShotAsync(dir, "92-todo-delete");
            await DumpTreeAsync(dir, "92-todo-delete");
            Save();

            // ── TD3：点删除先出确认条（未删除）；确认后行消失、计数减一 ──
            var victim = page.Done[0];
            var requested = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                page.RequestDeleteTodoCommand.Execute(victim);
                return (Pending: page.HasPendingDeleteTodo, Text: page.PendingDeleteTodoText,
                    StillThere: store.Get(victim.Id) is not null, Done: page.Done.Count);
            });
            Check("TD3/request",
                requested.Pending && requested.StillThere && requested.Done == 2 &&
                requested.Text.Contains(victim.Title, StringComparison.Ordinal) &&
                requested.Text.Contains("cannot be undone", StringComparison.Ordinal),
                $"pending={requested.Pending} stillThere={requested.StillThere} done={requested.Done} text='{requested.Text}'");
            await Dispatcher.UIThread.InvokeAsync(() => page.ConfirmDeleteTodoCommand.ExecuteAsync(null));
            await Task.Delay(300);
            var afterFirst = await Dispatcher.UIThread.InvokeAsync(() => VisibleButtons("⋯"));
            Check("TD3/one",
                page.Done.Count == 1 && page.DoneHeader == "Done (1)" && page.HasDone &&
                store.Get(victim.Id) is null && afterFirst == 1 && !page.HasPendingDeleteTodo,
                $"done={page.Done.Count} header='{page.DoneHeader}' hasDone={page.HasDone} " +
                $"store={store.Get(victim.Id)?.Id ?? "<gone>"} dots={afterFirst} pending={page.HasPendingDeleteTodo}");

            // ── TD4：删最后一条 → HasDone=false、分区隐藏、无残留 ⋯ ──
            var title = page.Done[0].Title;
            var last = page.Done[0];
            await Dispatcher.UIThread.InvokeAsync(() => page.RequestDeleteTodoCommand.Execute(last));
            var pendingLast = await Dispatcher.UIThread.InvokeAsync(() =>
                page.HasPendingDeleteTodo && store.Get(last.Id) is not null && page.Done.Count == 1);
            Check("TD4/request", pendingLast,
                $"pending={page.HasPendingDeleteTodo} store={store.Get(last.Id)?.Id ?? "<gone>"} done={page.Done.Count}");
            await Dispatcher.UIThread.InvokeAsync(() => page.ConfirmDeleteTodoCommand.ExecuteAsync(null));
            await Task.Delay(300);
            var result = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var dots = VisibleButtons("⋯");
                var host = this.FindControl<ContentControl>("TodoPageHost");
                var leftover = host is null
                    ? ""
                    : string.Join(",", host.GetVisualDescendants().OfType<TextBlock>()
                        .Where(block => block.IsEffectivelyVisible && block.Text == title)
                        .Select(block => block.Text!));
                return (dots, leftover);
            });
            Check("TD4/last",
                page.Done.Count == 0 && !page.HasDone && page.DoneHeader == "Done (0)" &&
                store.Load().Items.Count == 0 && result.dots == 0 && result.leftover.Length == 0,
                $"done={page.Done.Count} hasDone={page.HasDone} header='{page.DoneHeader}' " +
                $"store={store.Load().Items.Count} dots={result.dots} leftover='{result.leftover}'");
            Save();
        }
        catch (Exception ex)
        {
            Add("[TD99].assert.exception fail " + ex.GetType().Name + ": " + ex.Message);
            failed++;
            Save();
        }
        finally
        {
            try { WorkspaceLauncher.Forget(ws); } catch (Exception) { /* 注册表不可写 */ }
            try { if (vm is not null) vm.RefreshWorkspacesCommand.Execute(null); } catch (Exception) { /* 刷新失败不影响结论 */ }
            try
            {
                var full = Path.GetFullPath(ws);
                var tempRoot = Path.GetFullPath(Path.GetTempPath());
                if (full.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase) && Directory.Exists(full))
                    Directory.Delete(full, recursive: true);
            }
            catch (Exception) { /* 临时目录残留不影响结论 */ }
            Add($"[TD9] RESULT: {(failed == 0 ? "PASS" : "FAIL")} pass={passed} fail={failed}");
            Save();
        }
    }

    /// <summary>TODO 页可视树里内容等于 <paramref name="content"/> 的按钮数（只看真实渲染的行）。</summary>
    private int VisibleButtons(string content)
    {
        var host = this.FindControl<ContentControl>("TodoPageHost");
        if (host is null) return 0;
        return host.GetVisualDescendants().OfType<Button>()
            .Count(button => button.IsEffectivelyVisible && string.Equals(button.Content as string, content,
                StringComparison.Ordinal));
    }

    private static void WriteTodoDeleteProbeReport(string dir, string text)
    {
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, TodoDeleteProbeFile), text);
        }
        catch (Exception)
        {
            // 证据目录不可写不影响应用退出。
        }
    }
}
#endif
