#if COAX_PROBE
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Agent;
using Coax.Desktop.Services.Todo;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

/// <summary>
/// <c>create_session(workspace, task, todoId?)</c> 绑定 TODO 执行者的真实宿主探针（<c>COAX_PROBE_TODO_BOUND=1</c>，设计文档 §3.3.1）：
/// 临时工作区 + 真实 <c>state.TodoStore</c>，mock agent 不触网。
/// <list type="number">
/// <item>create_todo 写入 Pending 条目。</item>
/// <item>host <c>create_session(..., todoId)</c>：认领 Running、Attempts=1、返回 claimed=true。</item>
/// <item>该会话 <c>SessionRuntime.BoundTodoId</c> 指向条目；自动驾驶 <c>NextRunnable</c> 不再取它。</item>
/// <item>用 <c>Autopilot.CompleteToolAsync</c> 模拟会话提交（弱证据）→ Done。</item>
/// <item>第二条绑定会话不等待回合回收，手动调回收入口 → Paused（未提交完成）。</item>
/// </list>
/// 报告写 <c>90-todo-bound.probe.txt</c>，断言行走 <c>[名].assert.&lt;项&gt; pass/fail</c>，由 ProbeSummary 汇总。
/// </summary>
public partial class MainWindow
{
    private const string TodoBoundProbeFile = "90-todo-bound.probe.txt";
    private const string TodoBoundProbeTrigger = "COAX_PROBE_TODO_BOUND";
    private const string TodoBoundProbeOut = "COAX_PROBE_TODO_BOUND_OUT";
    private const string TodoBoundProbeExit = "COAX_PROBE_TODO_BOUND_EXIT";

    /// <summary>无 <c>--shot</c> 目录时的自带触发；有目录时交给 CaptureEvidenceAsync 分发。</summary>
    internal static void TodoBoundProbeWire()
    {
        if (Environment.GetEnvironmentVariable(TodoBoundProbeTrigger) != "1" ||
            Program.ShotDirectory is { Length: > 0 })
            return;
        try
        {
            Dispatcher.UIThread.Post(() => _ = TodoBoundProbeBootstrapAsync(), DispatcherPriority.Background);
        }
        catch (Exception)
        {
            // 非 Avalonia 宿主（设计器 / 单测直接 new MainWindow）：探针不接。
        }
    }

    private static async Task TodoBoundProbeBootstrapAsync()
    {
        var dir = TodoBoundProbeResolveOutDir();
        Directory.CreateDirectory(dir);
        Console.WriteLine("[todo-bound-probe] out=" + dir);
        try
        {
            for (var i = 0; i < 900; i++)
            {
                if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime
                        { MainWindow: MainWindow window } &&
                    window._vm is { } vm && !string.IsNullOrWhiteSpace(vm.Cwd))
                {
                    try
                    {
                        await window.RunTodoBoundProbeAsync(dir);
                    }
                    catch (Exception ex)
                    {
                        WriteTodoBoundProbeReport(dir,
                            "[FATAL] 探针异常 " + ex.GetType().Name + ": " + ex.Message + "\n" +
                            (ex.StackTrace ?? "") + "\n");
                    }
                    finally
                    {
                        var exit = Program.ShotExit ||
                                   Environment.GetEnvironmentVariable(TodoBoundProbeExit) == "1";
                        if (exit) Dispatcher.UIThread.Post(window.Close);
                    }
                    return;
                }
                await Task.Delay(100);
            }
            WriteTodoBoundProbeReport(dir, "[FATAL] 90 s 内没有等到 MainWindow 的 VM\n");
        }
        catch (Exception ex)
        {
            WriteTodoBoundProbeReport(dir, "[FATAL] bootstrap " + ex.GetType().Name + ": " + ex.Message + "\n");
        }
    }

    private static string TodoBoundProbeResolveOutDir()
    {
        var dir = Environment.GetEnvironmentVariable(TodoBoundProbeOut);
        if (string.IsNullOrWhiteSpace(dir)) dir = Program.ShotDirectory;
        if (string.IsNullOrWhiteSpace(dir))
            dir = Path.Combine(Path.GetTempPath(), "coax-todo-bound-out-" + Guid.NewGuid().ToString("N")[..8]);
        return Path.GetFullPath(dir);
    }

    private static void WriteTodoBoundProbeReport(string dir, string text)
    {
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, TodoBoundProbeFile), text);
        }
        catch (Exception)
        {
            // 证据目录不可写不影响应用退出。
        }
    }

    private async Task RunTodoBoundProbeAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        var lines = new List<string>();
        var passed = 0;
        var failed = 0;
        void Add(string text) => lines.Add(text);
        void Check(string id, bool ok, string detail)
        {
            if (ok) passed++;
            else failed++;
            Add($"[{id}].assert.{id[(id.IndexOf('/') + 1)..]} {(ok ? "pass" : "fail")} {detail}");
        }
        void Save() => WriteTodoBoundProbeReport(
            dir, string.Join("\n", lines) + $"\n[TB99] RESULT: {(failed == 0 ? "PASS" : "FAIL")} pass={passed} fail={failed}\n");

        var vm = _vm;
        for (var i = 0; i < 200 && (vm is null || string.IsNullOrWhiteSpace(vm.Cwd)); i++)
        {
            await Task.Delay(100);
            vm = _vm;
        }
        if (vm is null)
        {
            Add("[FATAL] vm=<null>");
            failed++;
            Save();
            return;
        }

        var original = vm.Cwd;
        var tag = Guid.NewGuid().ToString("N")[..8];
        var probeWs = Path.Combine(Path.GetTempPath(), "coax-agent-" + tag);
        var task1 = "目标：验证 create_session 绑定 TODO 后由本会话执行。范围：仅探针工作区。验收：条目按回收规则变化。约束：不改其它文件。";
        var task2 = "目标：验证第二条绑定会话回合结束未提交完成时回收。范围：仅探针工作区。验收：条目转 Paused。约束：不改其它文件。";
        var task3 = "目标：验证首回合内提交完成时回收不得把条目改回 Paused。范围：仅探针工作区。验收：条目保持 Done。约束：不改其它文件。";
        var host = (IAgentToolHost)vm;

        Add("# Coax create_session(todoId) 绑定执行者探针（§3.3.1）");
        Add($"time={DateTime.Now:yyyy-MM-dd HH:mm:ss} pid={Environment.ProcessId}");
        Add($"startCwd={original} probeWorkspace={probeWs} outDir={dir}");
        Save();

        string? firstLocal = null;
        string? secondLocal = null;
        string? thirdLocal = null;
        try
        {
            Directory.CreateDirectory(probeWs);
            await OpenWorkspaceInProcessAsync(probeWs, null);
            var entered = await WaitAsync(() =>
                _vm is { } v && string.Equals(v.Cwd, probeWs, StringComparison.OrdinalIgnoreCase) &&
                v.ProbeWorkspaceAt(probeWs) is not null, 20000);
            if (!entered) throw new InvalidOperationException("临时工作区未就绪：" + probeWs);

            // ───────── TB1：写入待执行条目 ─────────
            var write = await Dispatcher.UIThread.InvokeAsync(() =>
                host.AgentCreateTodo(probeWs, "绑定探针 TODO", "验证认领 / 绑定 / 回收", null, null, null));
            var todoId = write.Created?.Id ?? "";
            Check("TB1/todo", !string.IsNullOrEmpty(todoId) && write.Created!.Status == "pending",
                $"todo='{todoId}' status='{write.Created?.Status}' error='{write.ErrorCode}'");
            if (string.IsNullOrEmpty(todoId)) throw new InvalidOperationException("临时 TODO 未写入");

            // ───────── TB2：create_session(todoId) 认领并绑定 ─────────
            host.AgentResetCreateLimit();
            var dispatch = await host.AgentCreateSessionAsync(probeWs, task1, todoId);
            var first = dispatch.Created;
            Check("TB2/dispatch",
                first is { Claimed: true } && string.Equals(first.TodoId, todoId, StringComparison.Ordinal),
                $"session='{first?.LocalId}' todo='{first?.TodoId}' claimed={first?.Claimed} " +
                $"error='{dispatch.ErrorCode}' message='{dispatch.Message}'");
            if (first is null) throw new InvalidOperationException("绑定会话未创建：" + dispatch.ErrorCode);
            firstLocal = first.LocalId;

            // ───────── TB3：create_session 返回时首回合已经结束，未提交完成 → 自动 Paused ─────────
            var claimed = await Dispatcher.UIThread.InvokeAsync(
                () => vm.ProbeWorkspaceAt(probeWs)?.TodoStore.Get(todoId));
            Check("TB3/auto-paused",
                claimed is { Status: TodoStatus.Paused } && claimed.Attempts == 1 &&
                claimed.BlockedReason == AgentBoundTodoLifecycle.EndedWithoutDoneReason,
                $"status={claimed?.Status} attempts={claimed?.Attempts} reason='{claimed?.BlockedReason}'");

            // ───────── TB4：绑定已清空（不再占住调用方运行时） ─────────
            var bound = await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeBoundTodoOf(probeWs, first.LocalId));
            var stillRunning = await Dispatcher.UIThread.InvokeAsync(() =>
                vm.ProbeWorkspaceAt(probeWs)?.TodoStore.Load().Items
                    .Where(i => i.Status == TodoStatus.Running).Select(i => i.Id).ToList() ?? []);
            Check("TB4/unbound", bound.Length == 0 && stillRunning.Count == 0,
                $"bound='{bound}' running=[{string.Join(',', stillRunning)}]");

            // ───────── TB5：事件轨迹 = 认领 → 计回合 → 未提交完成 → 绑定回收 ─────────
            var trail = await Dispatcher.UIThread.InvokeAsync(() =>
                vm.ProbeWorkspaceAt(probeWs)?.TodoStore.RecentEventsFor(todoId, 50)
                    .Select(e => e.Kind).ToList() ?? []);
            Check("TB5/events",
                trail.Contains("todo.claimed") && trail.Contains("todo.turn.started") &&
                trail.Contains("todo.paused") && trail.Contains("todo.bound-session-ended"),
                $"trail=[{string.Join(',', trail)}]");

            // ───────── TB6：第二条待执行条目 ─────────
            var write2 = await Dispatcher.UIThread.InvokeAsync(() =>
                host.AgentCreateTodo(probeWs, "绑定探针 TODO 2", "验证回合结束回收", null, null, null));
            var todo2 = write2.Created?.Id ?? "";
            Check("TB6/second-todo", !string.IsNullOrEmpty(todo2) && write2.Created!.Status == "pending",
                $"todo='{todo2}' status='{write2.Created?.Status}' error='{write2.ErrorCode}'");

            // ───────── TB7：第二条 create_session(todoId) 认领 ─────────
            host.AgentResetCreateLimit();
            var dispatch2 = await host.AgentCreateSessionAsync(probeWs, task2, todo2);
            var second = dispatch2.Created;
            secondLocal = second?.LocalId;
            Check("TB7/second-claim",
                second is { Claimed: true } && string.Equals(second.TodoId, todo2, StringComparison.Ordinal),
                $"session='{second?.LocalId}' todo='{second?.TodoId}' claimed={second?.Claimed} " +
                $"error='{dispatch2.ErrorCode}'");

            // ───────── TB8：第二条返回后自动 Paused、绑定为空（不依赖任何手动回收调用） ─────────
            var after2 = await Dispatcher.UIThread.InvokeAsync(
                () => vm.ProbeWorkspaceAt(probeWs)?.TodoStore.Get(todo2));
            var bound2 = second is null
                ? "<no-session>"
                : await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeBoundTodoOf(probeWs, second.LocalId));
            Check("TB8/second-auto",
                after2 is { Status: TodoStatus.Paused } && bound2.Length == 0 &&
                after2.BlockedReason == AgentBoundTodoLifecycle.EndedWithoutDoneReason,
                $"status={after2?.Status} reason='{after2?.BlockedReason}' bound='{bound2}'");

            // ───────── TB9：首回合 todo_complete 只提交申请 → Review；Super 确认后才 Done，不得被回收成 Paused ─────────
            var write3 = await Dispatcher.UIThread.InvokeAsync(() =>
                host.AgentCreateTodo(probeWs, "绑定探针 TODO 3", "首回合内完成", null, null, null));
            var todo3 = write3.Created?.Id ?? "";
            host.AgentResetCreateLimit();
            // 派发返回前（首回合在飞）提交完成申请：回收读到 Review 时只清绑定。
            var dispatch3Task = host.AgentCreateSessionAsync(probeWs, task3, todo3);
            var running3 = await WaitAsync(() =>
                vm.ProbeWorkspaceAt(probeWs)?.TodoStore.Get(todo3)?.Status == TodoStatus.Running, 30000);
            JsonObject? completion = null;
            var review3 = (TodoItem?)null;
            if (running3)
            {
                var autopilot = vm.ProbeRuntimeOf(probeWs)?.Autopilot;
                completion = autopilot is null
                    ? null
                    : await autopilot.CompleteToolAsync(todo3, "首回合完成", null,
                        [new TodoEvidence { Kind = TodoEvidenceKind.Note, Text = "探针在首回合模拟 todo_complete" }],
                        CancellationToken.None);
                review3 = await Dispatcher.UIThread.InvokeAsync(
                    () => vm.ProbeWorkspaceAt(probeWs)?.TodoStore.Get(todo3));
            }
            var dispatch3 = await dispatch3Task;
            thirdLocal = dispatch3.Created?.LocalId;
            // Super 的确认是唯一落 Done 的路径：探针直接调用命令面核心。
            AgentOutcome? super3 = null;
            if (review3 is { Status: TodoStatus.Review })
            {
                var reviewStore = await Dispatcher.UIThread.InvokeAsync(
                    () => vm.ProbeWorkspaceAt(probeWs)?.TodoStore);
                if (reviewStore is not null)
                    super3 = await AgentTodoDetail.CompleteAsync(reviewStore, probeWs, todo3, "Super 验证",
                        TodoPolicy.Read, null);
            }
            var done3 = await Dispatcher.UIThread.InvokeAsync(
                () => vm.ProbeWorkspaceAt(probeWs)?.TodoStore.Get(todo3));
            var bound3 = thirdLocal is null
                ? "<no-session>"
                : await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeBoundTodoOf(probeWs, thirdLocal));
            var paused3 = await Dispatcher.UIThread.InvokeAsync(() =>
                vm.ProbeWorkspaceAt(probeWs)?.TodoStore.RecentEventsFor(todo3, 20)
                    .Count(e => e.Kind == "todo.paused") ?? 0);
            Check("TB9/review-then-done",
                running3 && completion?["ok"]?.GetValue<bool>() == true &&
                completion?["status"]?.GetValue<string>() == "review" &&
                review3 is { Status: TodoStatus.Review } && super3 is { Error: null } &&
                dispatch3.Created is { Claimed: true } &&
                done3 is { Status: TodoStatus.Done, Review: { State: TodoReviewState.Approved, DecidedBy: "agent" } } &&
                bound3.Length == 0 && paused3 == 0,
                $"running={running3} completeOk={completion?["ok"]} status={review3?.Status} " +
                $"super={super3?.Error ?? "ok"} claimed={dispatch3.Created?.Claimed} " +
                $"final={done3?.Status} verifiedBy={done3?.Review?.DecidedBy} bound='{bound3}' paused={paused3}");
        }
        catch (Exception ex)
        {
            Add($"[FATAL] {ex.GetType().Name}: {ex.Message}");
            Add(ex.StackTrace ?? "");
            failed++;
        }
        finally
        {
            // 收尾：先关掉临时工作区的会话（mock agent 以工作区为 cwd，进程不退会占住目录），再切回原工作区。
            foreach (var local in new[] { firstLocal, secondLocal, thirdLocal })
            {
                if (string.IsNullOrEmpty(local) || _vm is not { } closing || closing.ProbeRowCount(local) < 0) continue;
                try
                {
                    closing.ProbeCloseSession(local);
                    var closed = await WaitAsync(() => _vm is { } v && v.ProbeRowCount(local) < 0, 15000);
                    Add($"[CLEANUP] close-session local='{local}' closed={closed}");
                }
                catch (Exception ex)
                {
                    Add($"[CLEANUP] close-session local='{local}' failed {ex.GetType().Name}: {ex.Message}");
                }
            }
            try
            {
                if (_vm is not null && !string.Equals(_vm.Cwd, original, StringComparison.OrdinalIgnoreCase) &&
                    Directory.Exists(original))
                {
                    await OpenWorkspaceInProcessAsync(original, null);
                    await Task.Delay(600);
                }
            }
            catch (Exception ex)
            {
                Add($"[CLEANUP] back-to-origin failed {ex.GetType().Name}: {ex.Message}");
            }
            try { WorkspaceLauncher.Forget(probeWs); } catch (Exception) { /* 注册表不可写 */ }
            try { _vm?.RefreshWorkspacesCommand.Execute(null); } catch (Exception) { /* 退出前的刷新 */ }
            try { await vm.ProbeReleaseWorkspaceAsync(probeWs); } catch (Exception) { /* 已停止 */ }
            string deleted;
            try
            {
                if (Directory.Exists(probeWs)) Directory.Delete(probeWs, true);
                deleted = Directory.Exists(probeWs) ? "failed" : "deleted";
            }
            catch (Exception)
            {
                deleted = Directory.Exists(probeWs) ? "failed" : "absent";
            }
            Add($"[CLEANUP] workspace={probeWs} delete={deleted}");
            Check("TB10/restore",
                !string.Equals(_vm?.Cwd, probeWs, StringComparison.OrdinalIgnoreCase) &&
                (deleted is "deleted" or "absent"),
                $"cwd='{_vm?.Cwd}' probeWsDir='{deleted}'");
            Save();
        }
    }

    private static async Task<bool> WaitAsync(Func<bool?> condition, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + Math.Max(0, timeoutMs);
        while (Environment.TickCount64 < deadline)
        {
            if (await Dispatcher.UIThread.InvokeAsync(condition) is true) return true;
            await Task.Delay(100);
        }
        return false;
    }
}
#endif
