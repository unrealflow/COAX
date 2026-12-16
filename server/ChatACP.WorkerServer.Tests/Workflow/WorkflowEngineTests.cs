using ChatACP.WorkerServer.Core;
using System.Text.Json.Nodes;
using Xunit;
// WorkflowEngineTests.cs — 引擎状态机：default-chain 跑通 / pause-resume / stop /
// 运行互斥 WORKFLOW_BUSY / output_schema / parallel / run_timeoutMs / 报告与保留 /
// builtin 内存槽绑定与禁改名删除 / RunByPresetOrId（wait:false + notify、scriptFile、
// inline 落库）/ WaitAsync 超时快照 / 库恢复。

using System.Diagnostics;
using ChatACP.WorkerServer.Core.Workflow;

namespace ChatACP.WorkerServer.Tests.Workflow;

internal sealed class TestEnv : IDisposable
{
    public string Home { get; } = Path.Combine(Path.GetTempPath(), "wfeng-" + Guid.NewGuid().ToString("N"));
    public string Ws { get; } = Path.Combine(Path.GetTempPath(), "wfengws-" + Guid.NewGuid().ToString("N"));
    public string WorkspaceId => "ws";
    public FakeDispatch Dispatch { get; } = new();
    public FakeConfig Config { get; } = new();
    public FakeRegistry Registry { get; } = new();
    public FakeSink Sink { get; } = new();
    public WorkflowEngine Engine { get; }

    public TestEnv()
    {
        Registry.Add(WorkspaceId, Ws);
        Engine = new WorkflowEngine(Dispatch, Config, Registry, Sink,
            homeDirOverride: Home, enableLibraryPolling: false);
    }

    public string WorkspaceLibrary => Path.Combine(Ws, ".wci", "workflows");

    public void Dispose()
    {
        Engine.Dispose();
        try { Directory.Delete(Home, true); } catch { }
        try { Directory.Delete(Ws, true); } catch { }
    }
}

public class WorkflowEngineTests
{
    private static async Task WaitUntilAsync(Func<bool> cond, int timeoutMs = 10_000)
    {
        var sw = Stopwatch.StartNew();
        while (!cond())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("condition not met in time");
            await Task.Delay(15);
        }
    }

    private static async Task WaitForTerminalAsync(TestEnv env, string workflowId)
    {
        await WaitUntilAsync(() =>
        {
            var item = env.Engine.Active(env.WorkspaceId);
            return item is not null && item.WorkflowId == workflowId &&
                   item.RunStatus is "done" or "error" or "stopped";
        });
    }

    // ── default-chain 全链 ─────────────────────────────────────

    [Fact]
    public async Task DefaultChain_runs_to_done_with_three_steps_and_report()
    {
        using var env = new TestEnv();
        var select = env.Engine.Select(env.WorkspaceId, null);
        Assert.Equal(DefaultScripts.BuiltinDefaultChainId, select.WorkflowId);

        var run = await env.Engine.RunAsync(env.WorkspaceId, select.WorkflowId, "hello", notifyPrimary: false, CancellationToken.None);

        Assert.Equal("done", run.Status);
        Assert.Null(run.LastError);
        Assert.Equal(["designer", "developer", "reviewer"], run.Steps.Select(s => s.Duty).ToArray());
        Assert.All(run.Steps, s => Assert.Equal("done", s.Status));
        Assert.Equal(3, env.Dispatch.Prompts.Count);
        Assert.All(env.Dispatch.Prompts, p => Assert.Contains("hello", p));
        Assert.All(env.Dispatch.Prompts, p => Assert.Contains("[workflow:default-chain", p));
        Assert.All(env.Dispatch.RunLogPaths, p => Assert.True(File.Exists(p)));
        Assert.Equal(3, env.Dispatch.RunLogPaths.Count);
        Assert.NotNull(run.ReportPath);
        Assert.True(File.Exists(run.ReportPath));
        var report = File.ReadAllText(run.ReportPath!);
        Assert.Contains("finishedAt", report);
        Assert.Contains("default-chain", report);
        Assert.Contains("last_text", report); // complete(#{ last_export, last_text }) 结果
        // 未编辑的 builtin：last 指针记 presetId
        Assert.Equal("default-chain", (string?)env.Config.WorkflowLast?["presetId"]);
    }

    [Fact]
    public async Task Report_prunes_to_five_sv_files()
    {
        using var env = new TestEnv();
        var select = env.Engine.Select(env.WorkspaceId, null);
        for (int i = 0; i < 7; i++)
        {
            await env.Engine.RunAsync(env.WorkspaceId, select.WorkflowId, "r" + i, false, CancellationToken.None);
        }
        var dir = Path.Combine(env.Ws, ".vscode", "workers");
        var files = Directory.GetFiles(dir).Where(f => f.Contains("-sv-")).ToList();
        Assert.True(files.Count <= 5, $"expected ≤5 -sv- reports, got {files.Count}");
        Assert.True(files.Count >= 1);
        // 非 -sv- 文件不清理：混入一个干扰文件
    }

    // ── pause / resume ─────────────────────────────────────────

    private const string PauseScript = """
        let meta = #{ name: "pausey", description: "pause test" };
        log("before");
        pause("user", "need input");
        log("after");
        complete("done");
        """;

    [Fact]
    public async Task Pause_suspends_and_resume_completes()
    {
        using var env = new TestEnv();
        var slot = env.Engine.Select(env.WorkspaceId, null);
        env.Engine.UpdateScript(slot.WorkflowId, PauseScript);

        var runTask = env.Engine.RunAsync(env.WorkspaceId, slot.WorkflowId, "in", false, CancellationToken.None);
        await WaitUntilAsync(() => env.Engine.Active(env.WorkspaceId)?.RunStatus == "paused");

        var pausedRun = env.Sink.StateEvents.Last(r => r.Status == "paused");
        Assert.Equal("user", pausedRun.Pause?.Kind);
        Assert.Equal("need input", pausedRun.Pause?.Message);

        var run = await env.Engine.ResumeAsync(slot.WorkflowId, CancellationToken.None);
        Assert.Equal("done", run.Status);
        Assert.Contains(run.Events, e => e.Message == "before");
        Assert.Contains(run.Events, e => e.Message == "after");

        // resume 无可恢复门 → 返回终态 run（不抛）
        var again = await env.Engine.ResumeAsync(slot.WorkflowId, CancellationToken.None);
        Assert.Equal("done", again.Status);
    }

    [Fact]
    public async Task Stop_while_paused_marks_stopped()
    {
        using var env = new TestEnv();
        var slot = env.Engine.Select(env.WorkspaceId, null);
        env.Engine.UpdateScript(slot.WorkflowId, PauseScript);
        var runTask = env.Engine.RunAsync(env.WorkspaceId, slot.WorkflowId, "in", false, CancellationToken.None);
        await WaitUntilAsync(() => env.Engine.Active(env.WorkspaceId)?.RunStatus == "paused");
        env.Engine.Stop(slot.WorkflowId);
        var run = await runTask;
        Assert.Equal("stopped", run.Status);
    }

    [Fact]
    public async Task Resume_without_run_throws_validation()
    {
        using var env = new TestEnv();
        var slot = env.Engine.Select(env.WorkspaceId, null);
        await Assert.ThrowsAsync<WorkerServerException>(() =>
            env.Engine.ResumeAsync(slot.WorkflowId, CancellationToken.None));
    }

    // ── stop / abort ───────────────────────────────────────────

    [Fact]
    public async Task Stop_mid_run_aborts_to_stopped()
    {
        using var env = new TestEnv();
        env.Dispatch.DelayMs = 10_000;
        const string script = """
            let meta = #{ name: "stoppy", description: "stop test" };
            let r = agent("long task", #{ duty: "designer" });
            complete("never");
            """;
        var slot = env.Engine.Select(env.WorkspaceId, null);
        env.Engine.UpdateScript(slot.WorkflowId, script);

        var runTask = env.Engine.RunAsync(env.WorkspaceId, slot.WorkflowId, "", false, CancellationToken.None);
        await WaitUntilAsync(() => env.Sink.StateEvents.Count > 0 &&
                                   env.Sink.StateEvents[^1].Steps.Count > 0);
        env.Engine.Stop(slot.WorkflowId);
        var run = await runTask;
        Assert.Equal("stopped", run.Status);
    }

    // ── 运行互斥 ───────────────────────────────────────────────

    [Fact]
    public async Task Second_run_while_running_is_workflow_busy()
    {
        using var env = new TestEnv();
        // 固定 Delay 在 CI 负载下可能先跑完，第二个 RunAsync 就不再 busy：用门闩把首个 run 钉在运行中。
        env.Dispatch.DelayMs = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        env.Dispatch.RespondGate = gate.Task;
        const string script = """
            let meta = #{ name: "busy", description: "busy test" };
            let r = agent("x", #{ duty: "designer" });
            complete("ok");
            """;
        var slot = env.Engine.Select(env.WorkspaceId, null);
        env.Engine.UpdateScript(slot.WorkflowId, script);

        var first = env.Engine.RunAsync(env.WorkspaceId, slot.WorkflowId, "", false, CancellationToken.None);
        await WaitUntilAsync(() => env.Engine.Active(env.WorkspaceId)?.RunStatus == "running");

        var second = await Assert.ThrowsAsync<WorkerServerException>(() =>
            env.Engine.RunAsync(env.WorkspaceId, slot.WorkflowId, "", false, CancellationToken.None));
        Assert.Equal(ErrorCodes.WorkflowBusy, second.Code);

        var mcpSecond = await Assert.ThrowsAsync<WorkerServerException>(() =>
            env.Engine.RunByPresetOrIdAsync(env.WorkspaceId,
                new WorkersToolArgs { WorkflowId = slot.WorkflowId },
                new ToolCallerContext { CallerChannel = "mcp", CallerRole = "primary" },
                CancellationToken.None));
        Assert.Equal(ErrorCodes.WorkflowBusy, mcpSecond.Code);

        gate.TrySetResult();
        env.Engine.Stop(slot.WorkflowId);
        await first;
    }

    // ── output_schema ──────────────────────────────────────────

    [Fact]
    public async Task Output_schema_valid_json_becomes_output_map()
    {
        using var env = new TestEnv();
        env.Dispatch.SetResponder((_, _, _) => new JsonObject
        {
            ["ok"] = true,
            ["agentId"] = "w-1",
            ["assistantText"] = "here you go: {\"name\":\"design-x\"}",
        });
        const string script = """
            let meta = #{ name: "schemay", description: "schema ok" };
            let r = agent("give json", #{ duty: "designer", output_schema: #{ type: "object", required: ["name"] } });
            if type_of(r.output) == "map" { complete(r.output.name) } else { complete(r.output) }
            """;
        var slot = env.Engine.Select(env.WorkspaceId, null);
        env.Engine.UpdateScript(slot.WorkflowId, script);
        var run = await env.Engine.RunAsync(env.WorkspaceId, slot.WorkflowId, "", false, CancellationToken.None);
        Assert.Equal("done", run.Status);
        Assert.Equal("design-x", Std(run.Result));
        Assert.All(run.Steps, s => Assert.Equal("done", s.Status));
    }

    [Fact]
    public async Task Output_schema_missing_json_marks_step_error()
    {
        using var env = new TestEnv();
        env.Dispatch.SetResponder((_, _, _) => new JsonObject
        {
            ["ok"] = true,
            ["agentId"] = "w-1",
            ["assistantText"] = "plain prose, no json",
        });
        const string script = """
            let meta = #{ name: "schemabad", description: "schema bad" };
            let r = agent("give json", #{ duty: "designer", output_schema: #{ type: "object", required: ["name"] } });
            complete("end");
            """;
        var slot = env.Engine.Select(env.WorkspaceId, null);
        env.Engine.UpdateScript(slot.WorkflowId, script);
        var run = await env.Engine.RunAsync(env.WorkspaceId, slot.WorkflowId, "", false, CancellationToken.None);
        Assert.Equal("done", run.Status); // 步骤级失败不改整体终态
        Assert.Equal("error", run.Steps[0].Status);
        Assert.Contains("output_schema", run.Steps[0].LastError);
        Assert.Contains("output_schema", run.LastError); // done 下失败痕迹浮到顶层
    }

    private static string? Std(object? result)
    {
        if (result is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<string>(out var s)) return s;
        return result?.ToString();
    }

    // ── parallel / budget ──────────────────────────────────────

    [Fact]
    public async Task Parallel_slots_run_concurrently_and_within_16()
    {
        using var env = new TestEnv();
        env.Dispatch.DelayMs = 80;
        env.Dispatch.IdleWorkers.Add(FakeDispatch.Worker("w-d1", "designer"));
        const string script = """
            let meta = #{ name: "parr", description: "parallel test" };
            let items = [];
            for i in [0, 1, 2, 3, 4] {
                items.push(#{ prompt: "p" + to_string(i), duty: "designer" });
            }
            let rs = parallel(items);
            complete(len(rs));
            """;
        var slot = env.Engine.Select(env.WorkspaceId, null);
        env.Engine.UpdateScript(slot.WorkflowId, script);
        var run = await env.Engine.RunAsync(env.WorkspaceId, slot.WorkflowId, "", false, CancellationToken.None);
        Assert.Equal("done", run.Status);
        Assert.Equal(5L, (long?)((System.Text.Json.Nodes.JsonValue)run.Result!).GetValue<long>());
        Assert.Equal(5, env.Dispatch.Prompts.Count);
        Assert.True(env.Dispatch.MaxInFlight >= 2, $"expected concurrent slots, max in flight = {env.Dispatch.MaxInFlight}");
    }

    [Fact]
    public async Task Agent_budget_exhaustion_fails_run()
    {
        using var env = new TestEnv();
        env.Config.Workers.WorkflowAgentBudget = 2;
        const string script = """
            let meta = #{ name: "budgety", description: "budget test" };
            agent("a", #{ duty: "designer" });
            agent("b", #{ duty: "designer" });
            agent("c", #{ duty: "designer" });
            complete("never");
            """;
        var slot = env.Engine.Select(env.WorkspaceId, null);
        env.Engine.UpdateScript(slot.WorkflowId, script);
        var run = await env.Engine.RunAsync(env.WorkspaceId, slot.WorkflowId, "", false, CancellationToken.None);
        Assert.Equal("error", run.Status);
        Assert.Contains("agent budget exceeded", run.LastError);
    }

    // ── run_timeoutMs（仅正整数启用）───────────────────────────

    [Fact]
    public async Task RunTimeout_ms_times_out_to_error()
    {
        using var env = new TestEnv();
        env.Config.Workers.WorkflowRunTimeoutMs = 400;
        const string script = """
            let meta = #{ name: "slowy", description: "timeout test" };
            log("start");
            pause("user", "waiting forever");
            complete("never");
            """;
        var slot = env.Engine.Select(env.WorkspaceId, null);
        env.Engine.UpdateScript(slot.WorkflowId, script);
        var sw = Stopwatch.StartNew();
        var run = await env.Engine.RunAsync(env.WorkspaceId, slot.WorkflowId, "", false, CancellationToken.None);
        sw.Stop();
        Assert.Equal("error", run.Status);
        Assert.Contains("run 超时", run.LastError);
        Assert.True(sw.ElapsedMilliseconds < 9_000, "timeout should abort, not hang");
    }

    // ── builtin 槽：首次编辑落库 / 禁改名删除 ──────────────────

    [Fact]
    public async Task Builtin_first_edit_binds_library_file_and_last_pointer()
    {
        using var env = new TestEnv();
        var slot = env.Engine.Select(env.WorkspaceId, null);
        Assert.True(slot.Storage == "builtin");

        var edited = DefaultScripts.DefaultChainScript.Replace("default-chain", "edited-chain");
        env.Engine.UpdateScript(slot.WorkflowId, edited);
        env.Engine.FlushPersist();

        var bound = env.Engine.List(env.WorkspaceId).Single();
        // TS 语义：绑定文件 stem 以 'default-chain' 为基（uniqueStem），meta.name 仅改显示名
        Assert.Equal("workspace:default-chain", bound.ScriptFile);
        Assert.Equal("edited-chain", bound.Name);
        var filePath = Path.Combine(env.WorkspaceLibrary, "default-chain.rhai");
        Assert.True(File.Exists(filePath));
        Assert.Equal(edited, await File.ReadAllTextAsync(filePath));
        Assert.Equal("workspace:default-chain", (string?)env.Config.WorkflowLast?["scriptFile"]);
    }

    [Fact]
    public async Task Builtin_edit_without_change_keeps_memory_slot()
    {
        using var env = new TestEnv();
        var slot = env.Engine.Select(env.WorkspaceId, null);
        env.Engine.UpdateScript(slot.WorkflowId, DefaultScripts.DefaultChainScript);
        env.Engine.FlushPersist();
        Assert.Empty(Directory.Exists(env.WorkspaceLibrary) ? Directory.GetFiles(env.WorkspaceLibrary) : []);
        Assert.Equal("default-chain", (string?)env.Config.WorkflowLast?["presetId"]);
        await Task.CompletedTask;
    }

    [Fact]
    public void Builtin_rename_move_delete_are_forbidden()
    {
        using var env = new TestEnv();
        var slot = env.Engine.Select(env.WorkspaceId, null);
        Assert.Equal(ErrorCodes.WorkflowValidation,
            Assert.Throws<WorkerServerException>(() => env.Engine.Rename(slot.WorkflowId, "x", "y")).Code);
        Assert.Equal(ErrorCodes.WorkflowValidation,
            Assert.Throws<WorkerServerException>(() => env.Engine.MoveTo(slot.WorkflowId, "global")).Code);
        Assert.Equal(ErrorCodes.WorkflowValidation,
            Assert.Throws<WorkerServerException>(() => env.Engine.Delete(env.WorkspaceId, slot.WorkflowId)).Code);
    }

    [Fact]
    public async Task SaveAs_to_same_file_is_forbidden_but_new_name_ok()
    {
        using var env = new TestEnv();
        var created = env.Engine.Create(env.WorkspaceId, "test-create", "workspace");
        var stem = Path.GetFileNameWithoutExtension(created.FilePath!);
        Assert.Equal(ErrorCodes.WorkflowValidation,
            Assert.Throws<WorkerServerException>(() => env.Engine.SaveAs(created.WorkflowId, stem)).Code);

        var copy = env.Engine.SaveAs(created.WorkflowId, "other-name");
        Assert.EndsWith("other-name.rhai", copy.FilePath);
        Assert.Equal("workspace", copy.Storage);
        Assert.True(File.Exists(Path.Combine(env.WorkspaceLibrary, "other-name.rhai")));
        await Task.CompletedTask;
    }

    // ── 库：create / catalog / open / delete ───────────────────

    [Fact]
    public async Task Create_open_catalog_delete_lifecycle()
    {
        using var env = new TestEnv();
        var created = env.Engine.Create(env.WorkspaceId, "My Flow", "workspace");
        Assert.Equal("workspace", created.Storage);
        Assert.EndsWith("My-Flow.rhai", created.FilePath);
        Assert.True(File.Exists(Path.Combine(env.WorkspaceLibrary, "My-Flow.rhai")));

        var catalog = env.Engine.Catalog(env.WorkspaceId);
        Assert.Contains(catalog, e => e.ScriptFile == "workspace:My-Flow");

        // 打开库脚本 → 成为活动项（同一文件 → 复用既有槽）
        var opened = env.Engine.OpenFromLibrary(env.WorkspaceId, "workspace:My-Flow");
        Assert.Equal(created.WorkflowId, opened.WorkflowId);

        // 删除 → 文件消失 + last 指针 cleared
        env.Engine.Delete(env.WorkspaceId, created.WorkflowId);
        Assert.False(File.Exists(Path.Combine(env.WorkspaceLibrary, "My-Flow.rhai")));
        Assert.Empty(env.Engine.List(env.WorkspaceId));
        Assert.True((bool?)env.Config.WorkflowLast?["cleared"] == true);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Select_unknown_id_throws_validation()
    {
        using var env = new TestEnv();
        Assert.Equal(ErrorCodes.WorkflowValidation,
            Assert.Throws<WorkerServerException>(() => env.Engine.Select(env.WorkspaceId, "workspace:missing")).Code);
        Assert.Equal(ErrorCodes.WorkflowValidation,
            Assert.Throws<WorkerServerException>(() => env.Engine.Select(env.WorkspaceId, "global-nope")).Code);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Restore_last_pointer_on_select_null()
    {
        using var env = new TestEnv();
        // 库里预置一个脚本 + last 指针
        Directory.CreateDirectory(env.WorkspaceLibrary);
        const string script = """
            let meta = #{ name: "persisted", description: "persisted" };
            complete("p");
            """;
        File.WriteAllText(Path.Combine(env.WorkspaceLibrary, "persisted.rhai"), script);
        env.Config.WorkflowLast = new System.Text.Json.Nodes.JsonObject
        { ["scriptFile"] = "workspace:persisted", ["updatedAt"] = 1 };

        var restored = env.Engine.Select(env.WorkspaceId, null);
        Assert.Equal("persisted", restored.MetaName);
        Assert.Contains("persisted.rhai", restored.FilePath);
        Assert.Equal(env.Engine.List(env.WorkspaceId).Single().WorkflowId, restored.WorkflowId);

        // cleared 指针 → 空编辑器
        env.Config.WorkflowLast = new System.Text.Json.Nodes.JsonObject { ["cleared"] = true };
        var empty = env.Engine.Select(env.WorkspaceId, null);
        Assert.Equal("", empty.WorkflowId);
        await Task.CompletedTask;
    }

    // ── RunByPresetOrId（MCP 入口）─────────────────────────────

    private static ToolCallerContext McpCaller() => new() { CallerChannel = "mcp", CallerRole = "primary" };

    private const string TinyScript = """
        let meta = #{ name: "tiny", description: "tiny" };
        let r = agent("t", #{ duty: "designer" });
        complete(r.output);
        """;

    [Fact]
    public async Task RunByPresetOrId_inline_script_saves_and_runs_notify_primary()
    {
        using var env = new TestEnv();
        env.Dispatch.DelayMs = 120;
        var run = (WorkflowRun)await env.Engine.RunByPresetOrIdAsync(env.WorkspaceId,
            new WorkersToolArgs { Script = TinyScript, Name = "inline-wf" },
            McpCaller(), CancellationToken.None);

        // wait:false（MCP 默认）→ onRunStart 即返回 running 快照 + hint
        Assert.Equal("running", run.Status);
        var envelope = env.Engine.GetToolEnvelope(run);
        Assert.NotNull(envelope?.Hint);

        // inline 自动落库（workspace 库，同 stem）
        Assert.True(File.Exists(Path.Combine(env.WorkspaceLibrary, "inline-wf.rhai")));

        // 后台继续 → 终态 + Primary 注入（MCP 默认 notify primary）
        await WaitForTerminalAsync(env, run.WorkflowId);
        Assert.Contains(env.Sink.StateEvents, r => r.Status == "done" && r.WorkflowId == run.WorkflowId);
        var notify = Assert.Single(env.Dispatch.NotifyTexts);
        Assert.StartsWith($"[workflow {run.Name}] done", notify);
        Assert.Contains("report:", notify);
        // MCP 触发 → workflow/focus
        Assert.Contains(env.Sink.FocusEvents, f => f.WorkflowId == run.WorkflowId);
    }

    [Fact]
    public async Task RunByPresetOrId_http_wait_true_no_notify()
    {
        using var env = new TestEnv();
        var run = (WorkflowRun)await env.Engine.RunByPresetOrIdAsync(env.WorkspaceId,
            new WorkersToolArgs { Script = TinyScript },
            new ToolCallerContext { CallerChannel = "http" }, CancellationToken.None);
        Assert.Equal("done", run.Status);
        Assert.Empty(env.Dispatch.NotifyTexts); // 非 MCP 不注入 Primary
        Assert.Null(env.Engine.GetToolEnvelope(run)?.TimedOut);
    }

    [Fact]
    public async Task RunByPresetOrId_scriptFile_runs_library_readonly()
    {
        using var env = new TestEnv();
        Directory.CreateDirectory(env.WorkspaceLibrary);
        File.WriteAllText(Path.Combine(env.WorkspaceLibrary, "pre.rhai"), TinyScript.Replace("tiny", "pre"));

        var run = (WorkflowRun)await env.Engine.RunByPresetOrIdAsync(env.WorkspaceId,
            new WorkersToolArgs { ScriptFile = "workspace:pre" },
            McpCaller(), CancellationToken.None);
        await WaitForTerminalAsync(env, run.WorkflowId);
        // wait:false（MCP 默认）快照保持启动态；终态看后台 run / sink
        Assert.Contains(env.Sink.StateEvents, r => r.WorkflowId == run.WorkflowId && r.Status == "done");
        Assert.Equal("pre", run.Name);
    }

    [Fact]
    public async Task RunByPresetOrId_both_script_and_scriptFile_rejected()
    {
        using var env = new TestEnv();
        var ex = await Assert.ThrowsAsync<WorkerServerException>(() =>
            env.Engine.RunByPresetOrIdAsync(env.WorkspaceId,
                new WorkersToolArgs { Script = "x", ScriptFile = "y" },
                McpCaller(), CancellationToken.None));
        Assert.Equal(ErrorCodes.WorkflowValidation, ex.Code);
    }

    [Fact]
    public async Task RunByPresetOrId_notify_mode_next_unsupported()
    {
        using var env = new TestEnv();
        var ex = await Assert.ThrowsAsync<WorkerServerException>(() =>
            env.Engine.RunByPresetOrIdAsync(env.WorkspaceId,
                new WorkersToolArgs { Script = TinyScript, NotifyMode = "next" },
                McpCaller(), CancellationToken.None));
        Assert.Equal(ErrorCodes.NotifyNextUnsupported, ex.Code);
    }

    [Fact]
    public async Task RunByPresetOrId_preset_id_and_missing_throws()
    {
        using var env = new TestEnv();
        // 内置 presetId → builtin 槽运行
        var run = (WorkflowRun)await env.Engine.RunByPresetOrIdAsync(env.WorkspaceId,
            new WorkersToolArgs { Script = TinyScript, PresetId = "default-chain" },
            McpCaller(), CancellationToken.None);
        await WaitForTerminalAsync(env, run.WorkflowId);

        var missing = await Assert.ThrowsAsync<WorkerServerException>(() =>
            env.Engine.RunByPresetOrIdAsync(env.WorkspaceId,
                new WorkersToolArgs { PresetId = "no-such-preset" },
                McpCaller(), CancellationToken.None));
        Assert.Equal(ErrorCodes.WorkflowValidation, missing.Code);

        var empty = await Assert.ThrowsAsync<WorkerServerException>(() =>
            env.Engine.RunByPresetOrIdAsync(env.WorkspaceId, new WorkersToolArgs(),
                McpCaller(), CancellationToken.None));
        Assert.Equal(ErrorCodes.WorkflowValidation, empty.Code);
    }

    // ── WaitAsync 超时快照 ─────────────────────────────────────

    [Fact]
    public async Task WaitAsync_timeout_returns_timed_out_snapshot()
    {
        using var env = new TestEnv();
        env.Dispatch.DelayMs = 2_000;
        var slot = env.Engine.Select(env.WorkspaceId, null);
        env.Engine.UpdateScript(slot.WorkflowId, TinyScript.Replace("tiny", "waity"));
        var runTask = env.Engine.RunAsync(env.WorkspaceId, slot.WorkflowId, "", false, CancellationToken.None);
        await WaitUntilAsync(() => env.Engine.Active(env.WorkspaceId)?.RunStatus == "running");

        var waited = await env.Engine.WaitAsync(slot.WorkflowId, 200, CancellationToken.None);
        Assert.Equal("running", waited.Status);
        Assert.True(env.Engine.GetToolEnvelope(waited)?.TimedOut);

        env.Engine.Stop(slot.WorkflowId);
        var run = await runTask;
        Assert.Equal("stopped", run.Status);
    }

    // ── dispatch skip 语义（duty 无 worker）────────────────────

    [Fact]
    public async Task Dispatch_skipped_marks_step_skipped()
    {
        using var env = new TestEnv();
        env.Dispatch.SetResponder((_, _, _) => new JsonObject { ["skipped"] = true });
        const string script = """
            let meta = #{ name: "skippy", description: "skip test" };
            let r = agent("x", #{ duty: "designer" });
            if r == () { complete("skipped-ok") } else { complete("not-skipped") }
            """;
        var slot = env.Engine.Select(env.WorkspaceId, null);
        env.Engine.UpdateScript(slot.WorkflowId, script);
        var run = await env.Engine.RunAsync(env.WorkspaceId, slot.WorkflowId, "", false, CancellationToken.None);
        Assert.Equal("done", run.Status);
        Assert.Equal("skipped", run.Steps[0].Status);
        Assert.Equal("DUTY_NOT_ENABLED", run.Steps[0].SkippedReason);
        Assert.Equal("skipped-ok", Std(run.Result));
    }

    // ── 多工作区隔离 ───────────────────────────────────────────

    [Fact]
    public async Task Workspaces_have_independent_active_items()
    {
        using var env = new TestEnv();
        var ws2Path = Path.Combine(Path.GetTempPath(), "wfengws2-" + Guid.NewGuid().ToString("N"));
        env.Registry.Add("ws2", ws2Path);
        try
        {
            var a = env.Engine.Select(env.WorkspaceId, null);
            var b = env.Engine.Select("ws2", null);
            Assert.Equal(DefaultScripts.BuiltinDefaultChainId, a.WorkflowId);
            Assert.NotEqual(a.WorkflowId, b.WorkflowId); // 第二个工作区 builtin id 加后缀
            Assert.Equal("builtin:default-chain-1", b.WorkflowId);
        }
        finally
        {
            try { Directory.Delete(ws2Path, true); } catch { }
        }
        await Task.CompletedTask;
    }
}
