using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Superagent;
using Coax.Desktop.Services.Todo;
using Coax.Desktop.Services.Ui;
using Xunit;

namespace Coax.Desktop.Tests.Superagent;

/// <summary>
/// 2026-12-17：Super agent 对 TODO / Automation 的补齐能力。
/// <c>todo.get</c> / <c>todo.complete</c> 与 <c>automation.get</c> / <c>automation.edit</c> / <c>automation.create</c>
/// 扩参的契约：参数登记、省略字段保持原值、目标与触发方式匹配、完成只认机器检查项。
/// </summary>
public sealed class SuperagentCapabilityTests : IDisposable
{
    private readonly string _root;
    private readonly FakeSuperagentToolHost _host;
    private readonly CoaxCommandRegistry _registry;
    private readonly SuperagentTools _tools;

    public SuperagentCapabilityTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "coax-superagent-capability-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _host = new FakeSuperagentToolHost(_root);
        _registry = new CoaxCommandRegistry(new SynchronousUiDispatcher());
        CoaxCommandRegistry.RegisterSuperagentP0(_registry, _host);
        _tools = new SuperagentTools(_host, _registry);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (Exception) { }
    }

    // ───────────────────────────── 参数登记 ─────────────────────────────

    [Fact]
    public async Task New_Commands_Are_Registered_With_Whitelisted_Params()
    {
        var host = new RecordingCommandHost();
        var registry = new CoaxCommandRegistry(new SynchronousUiDispatcher());
        CoaxCommandRegistry.RegisterSuperagentP0(registry, _host);
        CoaxCommandRegistry.RegisterSuperagentP1(registry, host);

        foreach (var name in new[] { "todo.get", "todo.complete", "automation.get" })
            Assert.True(registry.Contains(name), name);

        var edit = registry.Describe("automation").Single(descriptor => descriptor.Name == "automation.edit");
        foreach (var param in new[]
                 {
                     "target", "channels", "precheck", "task", "script", "input", "reuseSession",
                     "missedRunGraceMinutes", "runAgent", "agentPrompt", "agentTimeoutMs",
                 })
            Assert.Contains(edit.Params, p => p.Name == param);
        Assert.Contains("定位", edit.Params.Single(p => p.Name == "workspace").Description);

        var create = registry.Describe("automation").Single(descriptor => descriptor.Name == "automation.create");
        foreach (var param in new[]
                 {
                     "precheck", "task", "script", "input", "reuseSession", "missedRunGraceMinutes",
                     "runAgent", "agentPrompt", "agentTimeoutMs",
                 })
            Assert.Contains(create.Params, p => p.Name == param);

        // 未登记参数仍拒绝，类型仍校验。
        var unknown = await registry.ExecuteAsync("automation.edit",
            new JsonObject { ["id"] = "j1", ["targets"] = "@super" }, approved: false, CancellationToken.None);
        Assert.Equal("UNKNOWN_PARAM: targets", unknown.Error);
        var wrongType = await registry.ExecuteAsync("todo.complete",
            new JsonObject { ["workspace"] = "ws", ["id"] = "t1", ["summary"] = 5 }, approved: false,
            CancellationToken.None);
        Assert.Equal("INVALID_PARAM: summary (string)", wrongType.Error);

        // channels 是数组；传 [] 表示清空。
        var ok = await registry.ExecuteAsync("automation.edit",
            new JsonObject { ["id"] = "j1", ["channels"] = new JsonArray() }, approved: false,
            CancellationToken.None);
        Assert.True(ok.Ok);
        Assert.Empty(host.Edits[0].Channels!);
    }
    [Fact]
    public async Task Registry_Maps_New_Fields_Into_The_Host_Requests()
    {
        var host = new RecordingCommandHost();
        var registry = new CoaxCommandRegistry(new SynchronousUiDispatcher());
        CoaxCommandRegistry.RegisterSuperagentP0(registry, _host);
        CoaxCommandRegistry.RegisterSuperagentP1(registry, host);

        var result = await registry.ExecuteAsync("automation.edit", new JsonObject
        {
            ["id"] = "j1",
            ["workspace"] = "ws",
            ["target"] = "@super",
            ["scheduleKind"] = "cron",
            ["channels"] = new JsonArray("qa", "ops"),
            ["precheck"] = "git status --porcelain",
            ["task"] = "任务",
            ["script"] = "scripts/a.ps1",
            ["input"] = "primaryOutput",
            ["reuseSession"] = true,
            ["missedRunGraceMinutes"] = 15,
            ["runAgent"] = true,
            ["agentPrompt"] = "分析 {logPath}",
            ["agentTimeoutMs"] = 180000,
        }, approved: true, CancellationToken.None);
        Assert.True(result.Ok);

        var edit = Assert.Single(host.Edits);
        Assert.Equal("@super", edit.Target);
        Assert.Equal(new[] { "qa", "ops" }, edit.Channels);
        Assert.Equal("git status --porcelain", edit.Precheck);
        Assert.Equal("任务", edit.Task);
        Assert.Equal("scripts/a.ps1", edit.Script);
        Assert.Equal("primaryOutput", edit.Input);
        Assert.True(edit.ReuseSession);
        Assert.Equal(15, edit.MissedRunGraceMinutes);
        Assert.True(edit.RunAgent);
        Assert.Equal("分析 {logPath}", edit.AgentPrompt);
        Assert.Equal(180000, edit.AgentTimeoutMs);
    }

    // ───────────────────────────── todo.get / todo.complete ─────────────────────────────

    [Fact]
    public void TodoGet_Returns_Body_Checks_Evidence_Handoff_And_Events()
    {
        var store = new TodoStore(_root);
        var checks = new[] { new TodoCheck { Kind = TodoCheckKind.FileContains, Path = "a.txt", Pattern = "ok" } };
        Assert.True(store.AddTodo("标题", "完整正文", "验收说明", checks, 3, TodoOrigin.Agent,
            out var item, out var error), error);
        Assert.True(store.UpdateTodo(item!.Id, changed => changed.Handoff = "上一回合交接", out var updateError),
            updateError);
        store.AppendEvent("todo.note", item.Id, "agent", "进展");

        var outcome = SuperagentTodoDetail.Get(store, item.Id, TodoSettings.Default.MaxBodyBytes);
        Assert.Null(outcome.Error);
        var data = outcome.Data!.AsObject();
        Assert.Equal("标题", data["title"]!.GetValue<string>());
        Assert.Equal("完整正文", data["body"]!.GetValue<string>());
        Assert.Equal("验收说明", data["acceptance"]!.GetValue<string>());
        Assert.Single(data["checks"]!.AsArray());
        Assert.Equal("上一回合交接", data["handoff"]!.GetValue<string>());
        Assert.Equal("pending", data["status"]!.GetValue<string>());
        Assert.False(data["truncated"]!.GetValue<bool>());
        Assert.Contains(data["recentEvents"]!.AsArray(),
            node => node!["kind"]!.GetValue<string>() == "todo.note");

        var unknown = SuperagentTodoDetail.Get(store, "todo-missing", TodoSettings.Default.MaxBodyBytes);
        Assert.Equal("TODO_UNKNOWN_ID", unknown.Error);
    }

    [Fact]
    public void TodoGet_Truncates_Body_To_The_Policy_Byte_Limit()
    {
        var store = new TodoStore(_root);
        Assert.True(store.AddTodo("长正文", new string('汉', 400), null, null, 1, TodoOrigin.Manual,
            out var item, out var error), error);

        var outcome = SuperagentTodoDetail.Get(store, item!.Id, 64);
        Assert.Null(outcome.Error);
        var data = outcome.Data!.AsObject();
        Assert.True(data["truncated"]!.GetValue<bool>());
        var body = data["body"]!.GetValue<string>();
        Assert.True(body.Length < 400);
        Assert.True(Encoding.UTF8.GetByteCount(body) <= 64);
    }

    [Fact]
    public async Task TodoComplete_Runs_Checks_And_Only_Then_Marks_Done()
    {
        File.WriteAllText(Path.Combine(_root, "a.txt"), "ok");
        var store = new TodoStore(_root);
        var checks = new[] { new TodoCheck { Kind = TodoCheckKind.FileContains, Path = "a.txt", Pattern = "ok" } };
        Assert.True(store.AddTodo("可完成", "正文", null, checks, 1, TodoOrigin.Manual, out var item, out var error),
            error);

        var outcome = await SuperagentTodoDetail.CompleteAsync(store, _root, item!.Id, "由 Super 收尾",
            () => TodoSettings.Default, null, CancellationToken.None);
        Assert.Null(outcome.Error);
        Assert.Equal("done", outcome.Data!["status"]!.GetValue<string>());
        Assert.Equal(TodoStatus.Done, store.Get(item.Id)!.Status);
        Assert.Contains(store.RecentEventsFor(item.Id, 40), record =>
            record.Kind == "todo.completed" && record.Actor == "superagent");

        var again = await SuperagentTodoDetail.CompleteAsync(store, _root, item.Id, null,
            () => TodoSettings.Default, null, CancellationToken.None);
        Assert.Null(again.Error);
        Assert.True(again.Data!["alreadyDone"]!.GetValue<bool>());
    }

    [Fact]
    public async Task TodoComplete_Rejects_Failed_Checks_And_Keeps_The_Status()
    {
        File.WriteAllText(Path.Combine(_root, "a.txt"), "no marker here");
        var store = new TodoStore(_root);
        var checks = new[] { new TodoCheck { Kind = TodoCheckKind.FileContains, Path = "a.txt", Pattern = "ok" } };
        Assert.True(store.AddTodo("未通过", "正文", null, checks, 1, TodoOrigin.Manual, out var item, out var error),
            error);

        var outcome = await SuperagentTodoDetail.CompleteAsync(store, _root, item!.Id, null,
            () => TodoSettings.Default, null, CancellationToken.None);
        Assert.Equal("TODO_CHECK_FAILED", outcome.Error);
        var data = outcome.Data!.AsObject();
        Assert.Equal("pending", data["status"]!.GetValue<string>());
        var check = Assert.Single(data["checks"]!.AsArray());
        Assert.False(check!["ok"]!.GetValue<bool>());
        Assert.Contains("not found", check["detail"]!.GetValue<string>());
        Assert.Equal(TodoStatus.Pending, store.Get(item.Id)!.Status);
        Assert.DoesNotContain(store.RecentEventsFor(item.Id, 40), record => record.Kind == "todo.completed");
    }

    [Fact]
    public async Task TodoComplete_Refuses_Items_Without_Machine_Checks()
    {
        var store = new TodoStore(_root);
        Assert.True(store.AddTodo("只有正文", "正文", "人看一遍就行", null, 1, TodoOrigin.Manual,
            out var item, out var error), error);

        var outcome = await SuperagentTodoDetail.CompleteAsync(store, _root, item!.Id, null,
            () => TodoSettings.Default, null, CancellationToken.None);
        Assert.Equal("TODO_NO_EVIDENCE", outcome.Error);
        Assert.Equal(TodoStatus.Pending, store.Get(item.Id)!.Status);
    }

    [Fact]
    public async Task TodoComplete_Verifies_Submitted_Evidence_For_A_Review_Item()
    {
        var store = new TodoStore(_root);
        Assert.True(store.AddTodo("执行会话已交申请", "正文", null, null, 1, TodoOrigin.Manual,
            out var item, out var error), error);
        Assert.NotNull(store.Claim(item!.Id, out _));
        File.WriteAllText(Path.Combine(_root, "review.txt"), "ok");
        Assert.True(store.RequestReview(item.Id,
        [
            new TodoEvidence { Kind = TodoEvidenceKind.File, Path = "review.txt" },
        ], null, "执行会话申请", weakEvidence: false));
        Assert.Equal(TodoStatus.Review, store.Get(item.Id)!.Status);

        var outcome = await SuperagentTodoDetail.CompleteAsync(store, _root, item.Id, "Super 确认",
            () => TodoSettings.Default, null, CancellationToken.None);

        Assert.Null(outcome.Error);
        Assert.Equal("done", outcome.Data!["status"]!.GetValue<string>());
        Assert.Equal("superagent", outcome.Data!["verifiedBy"]!.GetValue<string>());
        var done = store.Get(item.Id)!;
        Assert.Equal(TodoStatus.Done, done.Status);
        Assert.Equal(TodoReviewState.Approved, done.Review!.State);
        Assert.Equal("superagent", done.Review.DecidedBy);
        Assert.NotNull(done.Review.DecidedAt);
        Assert.Contains("review.txt", done.Review.Note ?? "");
        Assert.Single(done.Evidence);
        Assert.Contains(store.RecentEventsFor(item.Id, 40), record =>
            record.Kind == "todo.completed" && record.Actor == "superagent");
    }

    [Fact]
    public async Task TodoComplete_Rejects_Review_Item_When_Evidence_Is_Gone()
    {
        var store = new TodoStore(_root);
        Assert.True(store.AddTodo("证据会消失", "正文", null, null, 1, TodoOrigin.Manual,
            out var item, out var error), error);
        Assert.NotNull(store.Claim(item!.Id, out _));
        var path = Path.Combine(_root, "vanishing.txt");
        File.WriteAllText(path, "ok");
        Assert.True(store.RequestReview(item.Id,
            [new TodoEvidence { Kind = TodoEvidenceKind.File, Path = "vanishing.txt" }], null, null, false));
        File.Delete(path);

        var outcome = await SuperagentTodoDetail.CompleteAsync(store, _root, item.Id, null,
            () => TodoSettings.Default, null, CancellationToken.None);

        Assert.Equal("TODO_CHECK_FAILED", outcome.Error);
        var after = store.Get(item.Id)!;
        Assert.Equal(TodoStatus.Pending, after.Status);
        Assert.Equal(TodoReviewState.Rejected, after.Review!.State);
        Assert.Equal(1, after.VerificationFailures);
        Assert.DoesNotContain(store.RecentEventsFor(item.Id, 40), record => record.Kind == "todo.completed");
    }

    // ───────────────────────────── automation.get / edit ─────────────────────────────

    [Fact]
    public void AutomationGet_Returns_The_Fields_List_Withholds()
    {
        var job = FullJob();
        var data = SuperagentAutomationCapability.Detail(job);

        Assert.Equal("提示词", data["prompt"]!.GetValue<string>());
        Assert.Equal("任务", data["task"]!.GetValue<string>());
        Assert.Equal("scripts/run.ps1", data["script"]!.GetValue<string>());
        Assert.Equal("primaryOutput", data["input"]!.GetValue<string>());
        Assert.Equal("git status --porcelain", data["precheck"]!.GetValue<string>());
        Assert.Equal(new[] { "qa", "ops" }, data["channels"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.True(data["runAgent"]!.GetValue<bool>());
        Assert.Equal("分析 {logPath}", data["agentPrompt"]!.GetValue<string>());
        Assert.Equal(180000, data["agentTimeoutMs"]!.GetValue<int>());
        Assert.True(data["reuseSession"]!.GetValue<bool>());
        Assert.Equal(15, data["missedRunGraceMinutes"]!.GetValue<int>());

        // 定位：未知 id 返回 null，由宿主映射成 AUTOMATION_NOT_FOUND。
        Assert.Null(SuperagentAutomationCapability.Find([job], "missing", null));
        Assert.Same(job, SuperagentAutomationCapability.Find([job], "j1", null));
    }

    [Fact]
    public void AutomationEdit_Keeps_Omitted_Fields()
    {
        var job = FullJob();
        var (next, error, message) = SuperagentAutomationCapability.Merge(job,
            new SuperagentAutomationEdit("j1", null, null, "新提示词", null, null, null), job.Workspace);

        Assert.Null(error);
        Assert.NotNull(next);
        Assert.Equal("新提示词", next!.Prompt);
        Assert.Equal("日报", next.Name);
        Assert.Equal(job.Cron, next.Cron);
        Assert.Equal(job.Enabled, next.Enabled);
        Assert.Equal("git status --porcelain", next.Precheck);
        Assert.Equal("任务", next.Task);
        Assert.Equal("scripts/run.ps1", next.Script);
        Assert.Equal("primaryOutput", next.Input);
        Assert.Equal(job.Channels, next.Channels);
        Assert.True(next.ReuseSession);
        Assert.Equal(15, next.MissedRunGraceMinutes);
        Assert.True(next.RunAgent);
        Assert.Equal("分析 {logPath}", next.AgentPrompt);
        Assert.Equal(180000, next.AgentTimeoutMs);
        Assert.Equal("", message ?? "");
    }

    [Fact]
    public void AutomationEdit_Clears_Only_Fields_Passed_As_Empty()
    {
        var job = FullJob();
        var (next, error, _) = SuperagentAutomationCapability.Merge(job,
            new SuperagentAutomationEdit("j1", null, null, null, null, null, null,
                Channels: [], Precheck: "", AgentPrompt: "", AgentTimeoutMs: 0, MissedRunGraceMinutes: 0),
            job.Workspace);

        Assert.Null(error);
        Assert.NotNull(next);
        Assert.Empty(next!.Channels!);
        Assert.Null(next.Precheck);
        Assert.Null(next.AgentPrompt);
        Assert.Null(next.AgentTimeoutMs);
        Assert.Equal(0, next.MissedRunGraceMinutes);
        Assert.Equal("任务", next.Task);
    }

    [Fact]
    public void AutomationEdit_Target_Must_Match_The_Trigger()
    {
        // @all 的脚本必须是绝对路径：这里只验证目标合并，去掉脚本避免路径校验干扰。
        var turnJob = FullJob() with { Trigger = "turn", Cron = "", Script = null };
        var (all, error, _) = SuperagentAutomationCapability.Merge(turnJob,
            new SuperagentAutomationEdit("j1", null, null, null, null, null, null, Target: "@all"),
            AutomationService.AllWorkspacesTarget);
        Assert.Null(error);
        Assert.Equal(AutomationService.AllWorkspacesTarget, all!.Workspace);

        // cron 作业改到 @all：会让作业永远不派发，直接拒绝。
        var (cronToAll, cronError, message) = SuperagentAutomationCapability.Merge(FullJob(),
            new SuperagentAutomationEdit("j1", null, null, null, null, null, null, Target: "@all"),
            AutomationService.AllWorkspacesTarget);
        Assert.Null(cronToAll);
        Assert.Equal("AUTOMATION_BAD_ARGS", cronError);
        Assert.Contains("@all 只支持主回合触发", message);

        // turn 作业改到 @super：同样不匹配。
        var (turnToSuper, superError, _) = SuperagentAutomationCapability.Merge(turnJob,
            new SuperagentAutomationEdit("j1", null, null, null, null, null, null, Target: "@super"),
            AutomationService.SuperTarget);
        Assert.Null(turnToSuper);
        Assert.Equal("AUTOMATION_BAD_ARGS", superError);

        // @control 是内部目标。
        var (control, controlError, _) = SuperagentAutomationCapability.Merge(FullJob(),
            new SuperagentAutomationEdit("j1", null, null, null, null, null, null, Target: "@control"),
            AutomationService.ControlTarget);
        Assert.Null(control);
        Assert.Equal("AUTOMATION_BAD_ARGS", controlError);

        // cron 作业改到注册工作区：保持原触发方式与未传字段。
        var (moved, movedError, _) = SuperagentAutomationCapability.Merge(turnJob,
            new SuperagentAutomationEdit("j1", null, null, null, null, null, null, Target: "D:\\other"),
            "D:\\other");
        Assert.Null(movedError);
        Assert.Equal("D:\\other", moved!.Workspace);
        Assert.Equal("turn", moved.Trigger);
    }

    [Fact]
    public void AutomationEdit_Rejects_Invalid_Input_Values()
    {
        var (next, error, _) = SuperagentAutomationCapability.Merge(FullJob(),
            new SuperagentAutomationEdit("j1", null, null, null, null, null, null, Input: "stdin"),
            FullJob().Workspace);
        Assert.Null(next);
        Assert.Equal("AUTOMATION_BAD_ARGS", error);
    }

    // ───────────────────────────── automation.create 扩参 ─────────────────────────────

    [Fact]
    public async Task AutomationCreate_Accepts_Task_Script_And_Agent_Fields()
    {
        // 携带 script / task / precheck 的命令类作业必须经用户授权（approved: true）。
        var args = JsonNode.Parse("""
            {"workspace":"ws","name":"脚本作业","scheduleKind":"cron","cron":"0 9 * * *",
             "task":"整理日报","script":"scripts/run.ps1","input":"primaryOutput",
             "precheck":"git status --porcelain","reuseSession":true,"missedRunGraceMinutes":15,
             "runAgent":true,"agentPrompt":"分析 {logPath}","agentTimeoutMs":180000,
             "channels":["qa"]}
            """)!.AsObject();
        var result = await _registry.ExecuteAsync("automation.create", args, approved: true,
            CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        var job = Assert.Single(_host.Automations);
        Assert.Equal("整理日报", job.Task);
        Assert.Equal("scripts/run.ps1", job.Script);
        Assert.Equal("primaryOutput", job.Input);
        Assert.Equal("git status --porcelain", job.Precheck);
        Assert.True(job.ReuseSession);
        Assert.Equal(15, job.MissedRunGraceMinutes);
        Assert.True(job.RunAgent);
        Assert.Equal("分析 {logPath}", job.AgentPrompt);
        Assert.Equal(180000, job.AgentTimeoutMs);
        Assert.Equal(new[] { "qa" }, job.Channels);

        var data = result.Data!;
        Assert.Equal("primaryOutput", data["input"]!.GetValue<string>());
        Assert.True(data["runAgent"]!.GetValue<bool>());
    }

    [Fact]
    public async Task AutomationCreate_Allows_Script_Only_Jobs_But_Rejects_Agent_Fields_For_Super()
    {
        // 纯脚本作业免审批路径不成立：未授权返回 PERMISSION_REQUIRED；授权后成功。
        var scriptOnlyArgs = JsonNode.Parse("""{"workspace":"ws","name":"纯脚本","scheduleKind":"cron","cron":"0 9 * * *","script":"scripts/run.ps1"}""")!.AsObject();
        var scriptDenied = await _registry.ExecuteAsync("automation.create", scriptOnlyArgs, approved: false,
            CancellationToken.None);
        Assert.Equal("PERMISSION_REQUIRED", scriptDenied.Permission);
        Assert.Empty(_host.Automations);
        var scriptOnly = await _registry.ExecuteAsync("automation.create", scriptOnlyArgs, approved: true,
            CancellationToken.None);
        Assert.True(scriptOnly.Ok, scriptOnly.Error);

        var noBody = Parse(await _tools.DoAsync("automation.create",
            JsonDocument.Parse("""{"workspace":"ws","name":"空作业","scheduleKind":"cron","cron":"0 9 * * *"}""")
                .RootElement.Clone()));
        Assert.Equal("AUTOMATION_BAD_ARGS", noBody["error"]!.GetValue<string>());

        var superScript = await _registry.ExecuteAsync("automation.create",
            JsonNode.Parse("""{"workspace":"@super","name":"Super 脚本","scheduleKind":"cron","cron":"0 9 * * *","prompt":"汇总","script":"scripts/run.ps1"}""")!.AsObject(),
            approved: true, CancellationToken.None);
        Assert.Equal("AUTOMATION_BAD_ARGS", superScript.Error);
    }

    // ───────────────────────────── automation.logs / config.read ─────────────────────────────

    [Fact]
    public void Logs_And_Config_Commands_Are_Registered_And_Exposed_As_Tools()
    {
        var registry = new CoaxCommandRegistry(new SynchronousUiDispatcher());
        CoaxCommandRegistry.RegisterSuperagentP0(registry, _host);
        CoaxCommandRegistry.RegisterSuperagentP1(registry, new RecordingCommandHost());

        Assert.True(registry.Contains("automation.logs"));
        Assert.True(registry.Contains("config.read"));
        var logs = registry.Describe("automation").Single(descriptor => descriptor.Name == "automation.logs");
        Assert.Contains(logs.Params, p => p.Name == "id" && p.Required);
        Assert.Contains(logs.Params, p => p.Name == "limit");
        var config = registry.Describe("config").Single();
        Assert.Contains(config.Params, p => p.Name == "target" && p.Required);

        // 工具声明一律来自能力通道的 tools/list（命令别名 + 通用工具面），桌面不再登记 AIFunction。
        var server = SuperagentCapabilityServer.Start(registry, _tools);
        var tools = server.BuildTools().Select(tool => tool.Name).ToList();
        _ = server.DisposeAsync();
        Assert.Contains("automation_get", tools);
        Assert.Contains("automation_logs", tools);
        Assert.Contains("config_read", tools);
        Assert.Contains("todo_get", tools);
        Assert.Contains("memory_list", tools);
        Assert.Contains("memory_get", tools);
        Assert.Contains("memory_search", tools);
        Assert.Contains("coax_do", tools);
        Assert.Contains("create_session", tools);
    }

    [Fact]
    public async Task Any_Module_Registers_A_Command_Once_And_The_Channel_Exposes_And_Runs_It()
    {
        // 通用性判据：新增能力只在提供方注册一次。这里模拟任意模块登记一条命令，
        // Superagent 工具表与通道代码都不需要出现它（tools/list 每次按注册表重建）。
        _registry.Register(
            new CoaxCommandDescriptor("demo.ping", "演示命令：回 pong", "demo", [], false, false),
            (_, _) => Task.FromResult(CoaxCommandResult.Success(new JsonObject { ["pong"] = true })));
        await using var server = SuperagentCapabilityServer.Start(_registry, _tools);

        var (listStatus, listBody) = await server.HandleForProbeAsync(server.Token,
            """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
        Assert.Equal(200, listStatus);
        var tools = JsonNode.Parse(listBody!)!["result"]!["tools"]!.AsArray();
        var coaxDo = tools.Single(tool => tool!["name"]!.GetValue<string>() == "coax_do")!;
        var enumValues = coaxDo["inputSchema"]!["properties"]!["name"]!["enum"]!.AsArray()
            .Select(node => node!.GetValue<string>()).ToList();
        Assert.Contains("demo.ping", enumValues);

        var (callStatus, callBody) = await server.HandleForProbeAsync(server.Token,
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"coax_do","arguments":{"name":"demo.ping","parameters":{}}}}""");
        Assert.Equal(200, callStatus);
        var result = JsonNode.Parse(callBody!)!["result"]!;
        Assert.False(result["isError"]!.GetValue<bool>());
        Assert.Contains("pong", result["content"]![0]!["text"]!.GetValue<string>());
    }

    [Fact]
    public void ConfigRead_Only_Allows_The_Two_Config_Files_And_Redacts_Secrets()
    {
        var home = Path.Combine(_root, "chatacp-home");
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, "cron.json"),
            """[{"id":"j1","name":"日报","appSecret":"s3cret-value","signSecret":"sign-value"}]""");
        File.WriteAllText(Path.Combine(home, "coax-channels.jsonc"), """
            {"channels":[{"name":"ops","webhook":"https://open.feishu.cn/open-apis/bot/v2/hook/token-123","signSecret":"abc"}]}
            """);

        var cron = SuperagentConfigRead.Read("cron.json", home, 1 << 20);
        Assert.Null(cron.Error);
        var cronData = cron.Data!.AsObject();
        var cronText = cronData["content"]!.GetValue<string>();
        Assert.DoesNotContain("s3cret-value", cronText);
        Assert.DoesNotContain("sign-value", cronText);
        Assert.Contains("\"appSecret\":\"***\"", cronText);
        Assert.Contains("\"signSecret\":\"***\"", cronText);
        Assert.True(cronData["redacted"]!.GetValue<bool>());
        Assert.Equal(Path.Combine(home, "cron.json"), cronData["path"]!.GetValue<string>());

        var channels = SuperagentConfigRead.Read("channels", home, 1 << 20);
        Assert.Null(channels.Error);
        var channelText = channels.Data!["content"]!.GetValue<string>();
        Assert.DoesNotContain("token-123", channelText);
        Assert.Contains("https://open.feishu.cn/***", channelText);

        // 白名单之外（含工作区文件、agents.json）一律拒绝。
        Assert.Equal("CONFIG_UNKNOWN_TARGET", SuperagentConfigRead.Read("agents.json", home, 1 << 20).Error);
        Assert.Equal("CONFIG_UNKNOWN_TARGET",
            SuperagentConfigRead.Read(Path.Combine(_root, "a.txt"), home, 1 << 20).Error);
        Assert.Equal("CONFIG_NOT_FOUND", SuperagentConfigRead.Read("cron.json",
            Path.Combine(_root, "empty-home"), 1 << 20).Error);
    }

    [Fact]
    public void AutomationLogs_Filters_Skips_And_Reads_The_Latest_Run_Log_Tail()
    {
        var workspace = Path.Combine(_root, "ws-logs");
        var dir = Path.Combine(workspace, ".chatacp", "validation");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "cron-j1-2026-12-17T09-00-00-000.log"), "old run");
        File.WriteAllText(Path.Combine(dir, "cron-j1-2026-12-17T10-00-00-000.log"),
            "precheck exit=1\n脚本未执行");
        var job = FullJob() with { Id = "j1", Workspace = workspace };
        var skips = new[]
        {
            new CronSkipRecord("j1", workspace, "precheck 非零退出（exit=1）",
                DateTimeOffset.Parse("2026-12-17T10:00:00Z")),
            new CronSkipRecord("other", workspace, "其他作业", DateTimeOffset.Now),
        };

        var rows = SuperagentAutomationLogs.Rows(job, skips, [workspace], 20);
        var skipRows = rows["skips"]!.AsArray();
        Assert.Single(skipRows);
        Assert.Contains("precheck", skipRows[0]!["reason"]!.GetValue<string>());
        Assert.Contains("脚本未执行", rows["logTail"]!.GetValue<string>());
        Assert.DoesNotContain("old run", rows["logTail"]!.GetValue<string>());
        Assert.EndsWith("cron-j1-2026-12-17T10-00-00-000.log", rows["logPath"]!.GetValue<string>());

        // limit 只截断跳过记录，不影响日志尾部。
        var limited = SuperagentAutomationLogs.Rows(job, skips, [workspace], 1);
        Assert.Single(limited["skips"]!.AsArray());

        // 没有日志目录时返回 null，而不是抛。
        var quiet = SuperagentAutomationLogs.Rows(job, [], [Path.Combine(_root, "no-logs")], 5);
        Assert.Null(quiet["logPath"]);
    }

    [Fact]
    public async Task AutomationCreate_All_Turn_Job_Keeps_Absolute_Script_And_Channels()
    {
        var script = Path.Combine(_root, "scripts", "primary-output.ps1");
        // 直接工具 create_automation 与 coax_do 走同一门禁：携带 script 未审批被拒（防绕过回归）。
        var denied = Parse(await _tools.CreateAutomationAsync("@all", "全部回合输出", "", "turn",
            script: script, input: "primaryOutput", channels: new[] { "feishu" }));
        Assert.False(denied["ok"]!.GetValue<bool>());
        Assert.Equal("PERMISSION_REQUIRED", denied["permission"]!.GetValue<string>());
        Assert.Empty(_host.Automations);

        // 授权后同一组字段可以落成 @all turn 作业。
        var args = new JsonObject
        {
            ["workspace"] = "@all",
            ["name"] = "全部回合输出",
            ["prompt"] = "",
            ["scheduleKind"] = "turn",
            ["script"] = script,
            ["input"] = "primaryOutput",
            ["channels"] = new JsonArray("feishu"),
        };
        var created = await _registry.ExecuteAsync("automation.create", args, approved: true, CancellationToken.None);
        Assert.True(created.Ok, created.Error);

        var job = Assert.Single(_host.Automations);
        Assert.Equal(AutomationService.AllWorkspacesTarget, job.Workspace);
        Assert.Equal("turn", job.Trigger);
        Assert.Equal(script, job.Script);
        Assert.Equal("primaryOutput", job.Input);
        Assert.Equal(new[] { "feishu" }, job.Channels);

        // automation.get 回读同一组字段（Detail 是宿主 AutomationGet 的投影）。
        var detail = SuperagentAutomationCapability.Detail(job);
        Assert.Equal(script, detail["script"]!.GetValue<string>());
        Assert.Equal("primaryOutput", detail["input"]!.GetValue<string>());
        Assert.Equal("feishu", detail["channels"]!.AsArray()[0]!.GetValue<string>());
    }

    [Fact]
    public async Task AutomationCreate_Rejects_Relative_Script_On_All_Workspaces_Jobs()
    {
        var rejected = await _registry.ExecuteAsync("automation.create", new JsonObject
        {
            ["workspace"] = "@all",
            ["name"] = "相对脚本",
            ["scheduleKind"] = "turn",
            ["script"] = "scripts/primary-output.ps1",
            ["channels"] = new JsonArray("feishu"),
        }, approved: true, CancellationToken.None);
        Assert.Equal("AUTOMATION_BAD_SCRIPT_PATH", rejected.Error);
        Assert.Empty(_host.Automations);
    }

    private static CronJob FullJob() => new("j1", "0 9 * * *", "提示词", true,
        DateTimeOffset.Parse("2026-12-18T01:00:00Z"), null, @"D:\ws", "日报",
        Precheck: "git status --porcelain", ReuseSession: true, MissedRunGraceMinutes: 15,
        Trigger: "cron", Task: "任务", Script: "scripts/run.ps1", Input: "primaryOutput",
        Channels: ["qa", "ops"], RunAgent: true, AgentPrompt: "分析 {logPath}", AgentTimeoutMs: 180000);

    private static JsonObject Parse(string text) => JsonNode.Parse(text)!.AsObject();

    /// <summary>只记录 automation.edit 入参的命令宿主；其余命令不应被调用。</summary>
    private sealed class RecordingCommandHost : ISuperagentCommandHost
    {
        public IUiDispatcher Ui { get; } = new SynchronousUiDispatcher();

        public List<SuperagentAutomationEdit> Edits { get; } = [];

        private static Task<SuperagentOutcome> Async() => throw new NotSupportedException("handler must not run");
        private static SuperagentOutcome Sync() => throw new NotSupportedException("handler must not run");

        public Task<SuperagentOutcome> AutomationEditAsync(SuperagentAutomationEdit edit)
        {
            Edits.Add(edit);
            return Task.FromResult(SuperagentOutcome.Ok(new JsonObject { ["id"] = edit.Id }));
        }

        public Task<SuperagentOutcome> CompactContextAsync(CancellationToken ct) => Async();
        public Task<SuperagentOutcome> SessionActivateAsync(string workspace, string sessionId, bool replay) => Async();
        public Task<SuperagentOutcome> SessionCloseAsync(string? workspace, string sessionId) => Async();
        public Task<SuperagentOutcome> SessionRenameAsync(string workspace, string sessionId, string title) => Async();
        public Task<SuperagentOutcome> SessionSetPinnedAsync(string? workspace, string sessionId, bool? pinned) => Async();
        public Task<SuperagentOutcome> SessionDeleteAsync(string workspace, string sessionId) => Async();
        public Task<SuperagentOutcome> SessionRestoreAsync(string workspace, string sessionId, bool replay) => Async();
        public Task<SuperagentOutcome> SessionSearchAsync(string query, string? workspace, int limit) => Async();
        public SuperagentOutcome AutomationRefresh() => Sync();
        public SuperagentOutcome AutomationGet(string id, string? workspace) =>
            SuperagentOutcome.Ok(new JsonObject { ["id"] = id, ["prompt"] = "提示词" });
        public Task<SuperagentOutcome> AutomationLogsAsync(string id, string? workspace, int limit) => Async();
        public SuperagentOutcome ConfigRead(string target) => Sync();
        public Task<SuperagentOutcome> AutomationDeleteAsync(string id, string? workspace) => Async();
        public Task<SuperagentOutcome> AutomationSetEnabledAsync(string id, string? workspace, bool enabled) => Async();
        public Task<SuperagentOutcome> AutomationRunAsync(string id, string? workspace) => Async();
        public Task<SuperagentOutcome> AutomationValidateAsync(string? id, string? workspace, string? name,
            string? prompt, string? cron, string? scheduleKind) => Async();
        public SuperagentOutcome NotificationChannelsList() => Sync();
        public SuperagentOutcome NotificationChannelUpsert(string name, string? domain, string? webhook,
            string? signSecret, string? chatId, string? appId, string? appSecret, bool? enabled) => Sync();
        public SuperagentOutcome NotificationChannelDelete(string name) => Sync();
        public Task<SuperagentOutcome> NotificationChannelTestAsync(string name) => Async();
        public SuperagentOutcome WorkflowList(string? workspace, string? storage, string? filter) => Sync();
        public Task<SuperagentOutcome> WorkflowRunAsync(string? workspace, string name, string? input) => Async();
        public Task<SuperagentOutcome> WorkflowWaitAsync(string? workspace, string name, int timeoutMs) => Async();
        public SuperagentOutcome WorkflowStop(string? workspace, string name) => Sync();
        public SuperagentOutcome WorkflowCreate(string? workspace, string name, string? storage) => Sync();
        public SuperagentOutcome WorkflowImport(string? workspace, string path) => Sync();
        public SuperagentOutcome WorkflowExport(string? workspace, string name) => Sync();
        public SuperagentOutcome WorkflowRename(string? workspace, string name, string newName) => Sync();
        public SuperagentOutcome WorkflowDelete(string? workspace, string name) => Sync();
        public SuperagentOutcome WorkflowValidate(string? workspace, string name, bool deep) => Sync();
        public SuperagentOutcome TodoGet(string workspace, string id) => Sync();
        public Task<SuperagentOutcome> TodoCompleteAsync(string workspace, string id, string? summary,
            CancellationToken ct) => Async();
        public SuperagentOutcome TodoEdit(string workspace, string id, string? title, string? body,
            string? acceptance, string? checksJson, int? order) => Sync();
        public SuperagentOutcome TodoDelete(string workspace, string id) => Sync();
        public SuperagentOutcome TodoPause(string workspace, string id, string? reason) => Sync();
        public SuperagentOutcome TodoResume(string workspace, string id) => Sync();
        public SuperagentOutcome TodoCancel(string workspace, string id) => Sync();
        public SuperagentOutcome TodoMove(string workspace, string id, string direction, int steps) => Sync();
        public SuperagentOutcome TodoOpen(string? workspace) => Sync();
        public SuperagentOutcome ChatEdit(string? text, string? target) => Sync();
        public Task<SuperagentOutcome> ChatReplayAsync() => Async();
        public Task<SuperagentOutcome> ChatCopyAsync(string? target) => Async();
        public Task<SuperagentOutcome> ChatKeepAsync() => Async();
        public Task<SuperagentOutcome> ChatUndoAsync() => Async();
        public SuperagentOutcome ChatDiff(string? file) => Sync();
        public SuperagentOutcome ChatAcceptHunk(string? file, int? index) => Sync();
        public Task<SuperagentOutcome> ChatRejectHunkAsync(string? file, int? index) => Async();
        public SuperagentOutcome ChatClearSelection() => Sync();
        public SuperagentOutcome TodoSetAutopilot(bool enabled) => Sync();
    }
}
