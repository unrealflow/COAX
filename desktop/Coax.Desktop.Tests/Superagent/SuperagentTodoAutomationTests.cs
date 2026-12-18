using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Superagent;
using Coax.Desktop.Services.Todo;
using Coax.Desktop.Services.Ui;
using Microsoft.Extensions.AI;
using Xunit;

namespace Coax.Desktop.Tests.Superagent;

/// <summary>
/// 命令面 §1.2：create_session 的 task 复制护栏、create_todo、create_automation、list_automations。
/// 工具面与 <c>coax_do</c> 走同一套核心（<see cref="SuperagentTools"/> 的 Core 方法）。
/// </summary>
public sealed class SuperagentTodoAutomationTests : IDisposable
{
    private const string UserMessage = "帮我在 docs 工作区建个会话，让它把 README 里的 TODO 清一遍";

    private const string OrganizedTask =
        "目标：清理 README 中的 TODO。范围：仅 README.md。验收：TODO 段落为空且链接有效。约束：不改其它文档。";

    private readonly string _root;
    private readonly FakeSuperagentToolHost _host;
    private readonly CoaxCommandRegistry _registry;
    private readonly SuperagentTools _tools;

    public SuperagentTodoAutomationTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "coax-superagent-todo-auto-" + Guid.NewGuid().ToString("N"));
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

    [Fact]
    public async Task CreateSession_Rejects_A_Verbatim_Copy_Of_The_Latest_User_Message()
    {
        _host.LastUserText = UserMessage;
        _tools.BeginTurn();

        // 空白归一化后完全相同：换行 / 多余空格也算复制。
        var copy = Parse(await _tools.CreateSessionAsync("ws",
            "  帮我在\ndocs 工作区建个会话，让它把 README 里的 TODO 清一遍  "));
        Assert.False(copy["ok"]!.GetValue<bool>());
        Assert.Equal("TASK_COPY_REJECTED", copy["error"]!.GetValue<string>());
        Assert.Equal(0, _host.CreateCalls);

        // coax_do 路径同样经过护栏，且不消耗限额。
        var viaDo = Parse(await _tools.DoAsync("session.create",
            JsonDocument.Parse("""{"workspace":"ws","task":"帮我在 docs 工作区建个会话，让它把 README 里的 TODO 清一遍"}""")
                .RootElement.Clone()));
        Assert.Equal("TASK_COPY_REJECTED", viaDo["error"]!.GetValue<string>());

        // 注册表直调路径也经过同一核心。
        var viaRegistry = await _registry.ExecuteAsync("session.create",
            new JsonObject { ["workspace"] = "ws", ["task"] = UserMessage }, approved: false);
        Assert.False(viaRegistry.Ok);
        Assert.Equal("TASK_COPY_REJECTED", viaRegistry.Error);
        Assert.Equal(0, _host.CreateCalls);
    }

    [Fact]
    public async Task CreateSession_Accepts_An_Organized_Task()
    {
        _host.LastUserText = UserMessage;
        _tools.BeginTurn();

        var ok = Parse(await _tools.CreateSessionAsync("ws", OrganizedTask));
        Assert.True(ok["ok"]!.GetValue<bool>());
        Assert.Equal("sess-1", ok["data"]!["sessionId"]!.GetValue<string>());
        Assert.Equal(1, _host.CreateCalls);
    }

    [Fact]
    public async Task CreateTodo_Rejects_Empty_Arguments_And_Invalid_Checks()
    {
        Assert.Equal("TODO_BAD_ARGS", Parse(await _tools.CreateTodoAsync("ws"))["error"]!.GetValue<string>());
        Assert.Equal("TODO_BAD_ARGS",
            Parse(await _tools.CreateTodoAsync("ws", "  ", "\n"))["error"]!.GetValue<string>());
        Assert.Equal("TODO_BAD_ARGS", Parse(await _tools.CreateTodoAsync("ws", "标题", "正文", checksJson: "not json"))
            ["error"]!.GetValue<string>());
        Assert.Equal("TODO_BAD_ARGS",
            Parse(await _tools.CreateTodoAsync("ws", "标题", "正文", checksJson: """[{"kind":"command"}]"""))
                ["error"]!.GetValue<string>());
        Assert.Equal("TODO_BAD_ARGS",
            Parse(await _tools.CreateTodoAsync("ws", "标题", "正文",
                checksJson: """[{"kind":"fileContains","path":"a.txt"}]"""))["error"]!.GetValue<string>());
        Assert.Empty(_host.CreatedTodos);
    }

    [Fact]
    public async Task CreateTodo_With_File_Checks_Writes_Item_And_Appends_Order()
    {
        var store = new TodoStore(_root);
        store.AddTodo("已有", "正文", null, null, 7, TodoOrigin.Manual, out _, out _);

        var ok = Parse(await _tools.CreateTodoAsync("ws", "修登录", "定位 401 并补测试", "登录成功且测试通过",
            """[{"kind":"fileContains","path":"a.txt","pattern":"ok","expect":"absent"}]"""));
        Assert.True(ok["ok"]!.GetValue<bool>());
        Assert.Equal("pending", ok["data"]!["status"]!.GetValue<string>());
        Assert.Equal(8, ok["data"]!["order"]!.GetValue<int>());

        var item = Assert.Single(_host.CreatedTodos);
        Assert.Equal(TodoOrigin.Agent, item.Origin);
        Assert.Equal("修登录", item.Title);
        var check = Assert.Single(item.Checks);
        Assert.Equal(TodoCheckKind.FileContains, check.Kind);
        Assert.Equal(TodoExpectation.Absent, check.Expect);
    }

    [Fact]
    public async Task CreateTodo_Command_Check_Requires_Approval_And_Registry_Approved_Path_Writes_It()
    {
        var checksJson = """[{"kind":"command","command":"dotnet test","expectExit":0},{"kind":"fileContains","path":"a.txt","pattern":"ok","expect":"absent"}]""";
        var denied = Parse(await _tools.CreateTodoAsync("ws", "修登录", "正文", checksJson: checksJson));
        Assert.False(denied["ok"]!.GetValue<bool>());
        Assert.Equal("PERMISSION_REQUIRED", denied["permission"]!.GetValue<string>());
        Assert.Empty(_host.CreatedTodos);

        var approved = await _registry.ExecuteAsync("todo.create", new System.Text.Json.Nodes.JsonObject
        {
            ["workspace"] = "ws",
            ["title"] = "修登录",
            ["body"] = "正文",
            ["checksJson"] = checksJson,
        }, approved: true, CancellationToken.None);
        Assert.True(approved.Ok, approved.Error);
        var item = Assert.Single(_host.CreatedTodos);
        Assert.Equal(2, item.Checks.Count);
        Assert.Equal(TodoCheckKind.Command, item.Checks[0].Kind);
        Assert.Equal("dotnet test", item.Checks[0].Command);
        Assert.Equal(0, item.Checks[0].ExpectExit);
        Assert.Equal(TodoExpectation.Absent, item.Checks[1].Expect);
    }

    [Fact]
    public async Task CreateTodo_Stops_At_The_TodoPolicy_Pending_Limit()
    {
        _host.TodoSettings = TodoSettings.Default with { MaxPendingItems = 1 };
        var store = new TodoStore(_root, () => _host.TodoSettings!);
        store.AddTodo("占位", "占位", null, null, 1, TodoOrigin.Manual, out _, out _);

        var full = Parse(await _tools.CreateTodoAsync("ws", "第二条", "正文"));
        Assert.Equal("TODO_LIMIT", full["error"]!.GetValue<string>());
        Assert.Empty(_host.CreatedTodos);
    }

    [Fact]
    public async Task CreateTodo_Reports_Unknown_Workspace()
    {
        var result = Parse(await _tools.CreateTodoAsync("missing", "标题", "正文"));
        Assert.Equal("WORKSPACE_NOT_FOUND", result["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task CreateAutomation_Validates_Cron_And_Schedule_Kind()
    {
        var badCron = Parse(await _tools.CreateAutomationAsync("ws", "日报", "总结昨天", "cron", "不是 cron"));
        Assert.Equal("AUTOMATION_BAD_CRON", badCron["error"]!.GetValue<string>());

        var missingCron = Parse(await _tools.CreateAutomationAsync("ws", "日报", "总结昨天", "cron"));
        Assert.Equal("AUTOMATION_BAD_ARGS", missingCron["error"]!.GetValue<string>());
        // 失败结果保留可读原因（P2-2）：注册表外壳把 outcome.Message 一并带出。
        Assert.Contains("cron", missingCron["message"]!.GetValue<string>());

        var badKind = Parse(await _tools.CreateAutomationAsync("ws", "日报", "总结昨天", "weekly"));
        Assert.Equal("AUTOMATION_BAD_ARGS", badKind["error"]!.GetValue<string>());

        var blankName = Parse(await _tools.CreateAutomationAsync("ws", "  ", "总结昨天", "turn"));
        Assert.Equal("AUTOMATION_BAD_ARGS", blankName["error"]!.GetValue<string>());
        Assert.Empty(_host.AutomationWrites);
    }

    [Fact]
    public async Task CreateAutomation_Creates_Turn_Job_With_Slug_Id()
    {
        var ok = Parse(await _tools.CreateAutomationAsync("ws", "回合后跟进", "跟进未完成的 TODO", "turn"));
        Assert.True(ok["ok"]!.GetValue<bool>());
        var data = ok["data"]!;
        Assert.Equal("turn", data["trigger"]!.GetValue<string>());
        Assert.Equal("", data["cron"]!.GetValue<string>());
        Assert.True(data["enabled"]!.GetValue<bool>());
        Assert.Null(data["nextRun"]);
        Assert.StartsWith("回合后跟进-", data["id"]!.GetValue<string>());
        Assert.Equal("turn::回合后跟进", Assert.Single(_host.AutomationWrites));
        Assert.Equal(_root, data["workspace"]!.GetValue<string>());
    }

    [Fact]
    public async Task CreateAutomation_Creates_Cron_Job_With_Next_Run()
    {
        var ok = Parse(await _tools.CreateAutomationAsync("ws", "daily", "总结昨天", "cron", "0 9 * * *"));
        Assert.True(ok["ok"]!.GetValue<bool>());
        var data = ok["data"]!;
        Assert.Equal("cron", data["trigger"]!.GetValue<string>());
        Assert.Equal("0 9 * * *", data["cron"]!.GetValue<string>());
        Assert.NotNull(data["nextRun"]);
    }

    [Fact]
    public async Task CreateAutomation_Reports_Unknown_Workspace()
    {
        var result = Parse(await _tools.CreateAutomationAsync("missing", "daily", "总结昨天", "cron", "0 9 * * *"));
        Assert.Equal("WORKSPACE_NOT_FOUND", result["error"]!.GetValue<string>());
        Assert.Empty(_host.AutomationWrites);
    }

    [Fact]
    public async Task ListAutomations_Filters_And_Never_Returns_Bodies()
    {
        _host.Automations.Add(new CronJob("a", "0 9 * * *", "机密提示词 A", true,
            DateTimeOffset.Parse("2026-12-16T01:00:00Z"), null, _root, "每天九点"));
        _host.Automations.Add(new CronJob("b", "", "机密提示词 B", false, null, null, "/other", "回合后",
            Trigger: "turn"));

        var all = Parse(await _tools.ListAutomationsAsync());
        Assert.True(all["ok"]!.GetValue<bool>());
        Assert.Equal(2, all["data"]!["automations"]!.AsArray().Count);
        foreach (var row in all["data"]!["automations"]!.AsArray())
        {
            var obj = row!.AsObject();
            Assert.False(obj.ContainsKey("prompt"));
            Assert.False(obj.ContainsKey("task"));
            Assert.False(obj.ContainsKey("script"));
        }

        var byWorkspace = Parse(await _tools.ListAutomationsAsync("ws"));
        Assert.Equal("a", Assert.Single(byWorkspace["data"]!["automations"]!.AsArray())!["id"]!.GetValue<string>());

        var disabled = Parse(await _tools.ListAutomationsAsync(null, enabled: false));
        Assert.Equal("b", Assert.Single(disabled["data"]!["automations"]!.AsArray())!["id"]!.GetValue<string>());

        var unknown = Parse(await _tools.ListAutomationsAsync("missing"));
        Assert.Equal("WORKSPACE_NOT_FOUND", unknown["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task Todo_Create_And_Automation_List_Are_Registered_As_Commands()
    {
        var created = Parse(await _tools.DoAsync("todo.create",
            JsonDocument.Parse("""{"workspace":"ws","title":"通过命令建","body":"正文"}""").RootElement.Clone()));
        Assert.True(created["ok"]!.GetValue<bool>());
        Assert.Equal("pending", created["data"]!["status"]!.GetValue<string>());

        _host.Automations.Add(new CronJob("x", "0 9 * * *", "prompt", true, null, null, _root, "X"));
        var listed = Parse(await _tools.DoAsync("automation.list",
            JsonDocument.Parse("""{"limit":10}""").RootElement.Clone()));
        Assert.True(listed["ok"]!.GetValue<bool>());
        Assert.Equal("x", Assert.Single(listed["data"]!["automations"]!.AsArray())!["id"]!.GetValue<string>());

        var automation = Parse(await _tools.DoAsync("automation.create",
            JsonDocument.Parse("""{"workspace":"ws","name":"每日","prompt":"总结","scheduleKind":"cron","cron":"0 9 * * *"}""")
                .RootElement.Clone()));
        Assert.True(automation["ok"]!.GetValue<bool>());
        Assert.Equal("cron", automation["data"]!["trigger"]!.GetValue<string>());
    }

    [Fact]
    public async Task ListRecentSessions_Includes_Busy_Unread_And_Status()
    {
        _host.RecentSessions.Clear();
        _host.RecentSessions.Add(new SuperagentRecentSessionInfo("run-1", "正在跑", DateTimeOffset.Parse("2026-12-16T10:00:00Z"),
            Busy: true, Unread: 0, Status: "running"));
        _host.RecentSessions.Add(new SuperagentRecentSessionInfo("done-1", "已完成未查看", DateTimeOffset.Parse("2026-12-16T09:00:00Z"),
            Busy: false, Unread: 3, Status: "unread"));

        var result = Parse(await _tools.ListRecentSessionsAsync("ws", 10));
        Assert.True(result["ok"]!.GetValue<bool>());
        var sessions = result["data"]!["sessions"]!.AsArray();
        Assert.Equal(2, sessions.Count);
        Assert.True(sessions[0]!["busy"]!.GetValue<bool>());
        Assert.Equal("running", sessions[0]!["status"]!.GetValue<string>());
        Assert.Equal(3, sessions[1]!["unread"]!.GetValue<int>());
        Assert.Equal("unread", sessions[1]!["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task CreateAutomation_Persists_Channels()
    {
        var ok = Parse(await _tools.CreateAutomationAsync("ws", "夜间巡检", "汇总会话", "cron", "30 23 * * *",
            channels: ["qa", "ops", " qa "]));
        Assert.True(ok["ok"]!.GetValue<bool>());
        Assert.Equal(new[] { "qa", "ops" }, _host.LastAutomationChannels);
        Assert.Equal(new[] { "qa", "ops" }, ok["data"]!["channels"]!.AsArray().Select(n => n!.GetValue<string>()));
    }

    [Fact]
    public async Task CreateAutomation_Without_Channels_Keeps_Default_Semantics()
    {
        var ok = Parse(await _tools.CreateAutomationAsync("ws", "日报", "总结昨天", "cron", "0 9 * * *"));
        Assert.True(ok["ok"]!.GetValue<bool>());
        Assert.Null(_host.LastAutomationChannels);
        Assert.Empty(ok["data"]!["channels"]!.AsArray());
        Assert.Null(Assert.Single(_host.Automations).Channels);
    }

    [Fact]
    public async Task CreateAutomation_Accepts_Super_And_All_Workspaces_Targets()
    {
        var super = Parse(await _tools.CreateAutomationAsync(AutomationService.SuperTarget, "Super 巡检", "汇总",
            "cron", "30 23 * * *", channels: ["qa"]));
        Assert.True(super["ok"]!.GetValue<bool>());
        Assert.Equal(AutomationService.SuperTarget, super["data"]!["workspace"]!.GetValue<string>());
        Assert.Equal(new[] { "qa" }, super["data"]!["channels"]!.AsArray().Select(n => n!.GetValue<string>()));

        var all = Parse(await _tools.CreateAutomationAsync(AutomationService.AllWorkspacesTarget, "全部巡检", "汇总",
            "turn", channels: ["qa"]));
        Assert.True(all["ok"]!.GetValue<bool>());
        Assert.Equal(AutomationService.AllWorkspacesTarget, all["data"]!["workspace"]!.GetValue<string>());

        // @super 只支持定时触发；@all 只支持 Primary 回合触发。
        var turn = Parse(await _tools.CreateAutomationAsync(AutomationService.SuperTarget, "全部巡检", "汇总", "turn"));
        Assert.Equal("AUTOMATION_BAD_ARGS", turn["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task Automation_Create_Command_Accepts_Channels_Array()
    {
        var created = Parse(await _tools.DoAsync("automation.create",
            JsonDocument.Parse("""{"workspace":"@super","name":"夜间巡检","prompt":"汇总","scheduleKind":"cron","cron":"30 23 * * *","channels":["qa","ops"]}""")
                .RootElement.Clone()));
        Assert.True(created["ok"]!.GetValue<bool>());
        Assert.Equal(new[] { "qa", "ops" }, _host.LastAutomationChannels);
        Assert.Equal(AutomationService.SuperTarget, created["data"]!["workspace"]!.GetValue<string>());
    }

    [Fact]
    public async Task CreateAutomation_ToolSignature_Resolves_With_SourceGenerated_Json_Context_Only()
    {
        // 复刻 NativeAOT：只保留 M.E.AI 的源生成上下文，不带反射回退。
        // 参数类型必须在该上下文里（IEnumerable<string> 在，string[] 不在），否则创建工具时抛异常。
        var aotOptions = new JsonSerializerOptions(AIJsonUtilities.DefaultOptions)
        {
            TypeInfoResolver = AIJsonUtilities.DefaultOptions.TypeInfoResolverChain[0],
        };
        var method = typeof(SuperagentTools).GetMethod(nameof(SuperagentTools.CreateAutomationAsync),
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);

        var tool = AIFunctionFactory.Create(method!, _tools,
            new AIFunctionFactoryOptions { SerializerOptions = aotOptions });

        var schema = tool.JsonSchema.GetRawText();
        Assert.Contains("\"channels\"", schema);
        Assert.Contains("\"array\"", schema);

        // 再用模型侧的同形态参数（JSON 数组）走一次封送，确认 AOT 上下文能把它解成 IEnumerable<string>。
        var arguments = new AIFunctionArguments(new Dictionary<string, object?>
        {
            ["workspace"] = "ws",
            ["name"] = "夜间巡检",
            ["prompt"] = "汇总",
            ["scheduleKind"] = "cron",
            ["cron"] = "30 23 * * *",
            ["channels"] = JsonDocument.Parse("[\"qa\",\"ops\"]").RootElement.Clone(),
        });
        var raw = await tool.InvokeAsync(arguments, CancellationToken.None);
        Assert.NotNull(raw);
        Assert.Equal(new[] { "qa", "ops" }, _host.LastAutomationChannels);
    }

    private static JsonObject Parse(string json) => JsonNode.Parse(json)!.AsObject();
}
