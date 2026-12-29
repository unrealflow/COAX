using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Superagent;
using Coax.Desktop.Services.Ui;
using Xunit;

namespace Coax.Desktop.Tests.Superagent;

/// <summary>
/// P1 收尾命令的登记表契约：命令存在、参数形状正确、校验先于 handler。
/// 窗口行为（hunk / 自动驾驶开关）由真实宿主探针覆盖，这里只防「登记了但参数口径漂移」。
/// </summary>
public sealed class SuperagentCommandSurfaceTests : IDisposable
{
    private readonly string _root;

    public SuperagentCommandSurfaceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "coax-superagent-surface-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (Exception) { }
    }

    [Fact]
    public void P1_Residual_Commands_Are_Registered()
    {
        var registry = Registry(out _);
        foreach (var name in new[]
                 {
                     "session.search", "chat.accept-hunk", "chat.reject-hunk",
                     "chat.clear-selection", "todo.autopilot", "automation.refresh",
                     "workflow.validate",
                 })
            Assert.True(registry.Contains(name), name);
    }

    [Fact]
    public async Task Session_Search_Requires_Query_And_Rejects_Unknown_Params()
    {
        var registry = Registry(out _);
        var missing = await registry.ExecuteAsync("session.search", new JsonObject(), approved: false,
            CancellationToken.None);
        Assert.False(missing.Ok);
        Assert.Equal("MISSING_PARAM: query", missing.Error);

        var unknown = await registry.ExecuteAsync("session.search",
            new JsonObject { ["query"] = "ab", ["extra"] = 1 }, approved: false, CancellationToken.None);
        Assert.Equal("UNKNOWN_PARAM: extra", unknown.Error);

        var wrongType = await registry.ExecuteAsync("session.search",
            new JsonObject { ["query"] = 42 }, approved: false, CancellationToken.None);
        Assert.Equal("INVALID_PARAM: query (string)", wrongType.Error);
    }

    [Fact]
    public async Task Hunk_Commands_Validate_Index_Type()
    {
        var registry = Registry(out _);
        foreach (var name in new[] { "chat.accept-hunk", "chat.reject-hunk" })
        {
            var result = await registry.ExecuteAsync(name, new JsonObject { ["index"] = "first" },
                approved: false, CancellationToken.None);
            Assert.False(result.Ok);
            Assert.Equal("INVALID_PARAM: index (int)", result.Error);
        }
    }

    [Fact]
    public async Task Toggle_And_Refresh_Contracts()
    {
        var registry = Registry(out _);
        var missing = await registry.ExecuteAsync("todo.autopilot", new JsonObject(), approved: false,
            CancellationToken.None);
        Assert.Equal("MISSING_PARAM: enabled", missing.Error);

        var bad = await registry.ExecuteAsync("todo.autopilot", new JsonObject { ["enabled"] = "yes" },
            approved: false, CancellationToken.None);
        Assert.Equal("INVALID_PARAM: enabled (bool)", bad.Error);

        var extra = await registry.ExecuteAsync("automation.refresh", new JsonObject { ["extra"] = true },
            approved: false, CancellationToken.None);
        Assert.Equal("UNKNOWN_PARAM: extra", extra.Error);

        var selection = await registry.ExecuteAsync("chat.clear-selection", new JsonObject { ["extra"] = 1 },
            approved: false, CancellationToken.None);
        Assert.Equal("UNKNOWN_PARAM: extra", selection.Error);
    }

    [Fact]
    public async Task Todo_Delete_Stays_Reachable_For_Done_Items()
    {
        var registry = Registry(out var host);
        var descriptor = Assert.Single(registry.Describe("todo"), entry => entry.Name == "todo.delete");
        Assert.True(descriptor.Destructive);
        Assert.Contains("已完成", descriptor.Description);

        var seen = new List<string>();
        host.TodoDeleteHandler = (workspace, id) =>
        {
            seen.Add(workspace + "/" + id);
            return SuperagentOutcome.Ok(new JsonObject { ["id"] = id, ["deleted"] = true });
        };
        var args = new JsonObject { ["workspace"] = "ws", ["id"] = "t-done" };
        var denied = await registry.ExecuteAsync("todo.delete", args, approved: false, CancellationToken.None);
        Assert.False(denied.Ok);
        Assert.Equal("PERMISSION_REQUIRED", denied.Permission);
        Assert.Empty(seen);

        var result = await registry.ExecuteAsync("todo.delete", args, approved: true, CancellationToken.None);
        Assert.True(result.Ok, result.Error);
        Assert.Equal(["ws/t-done"], seen);
    }

    [Fact]
    public async Task All_Destructive_Commands_Are_Gated_And_Reach_Handler_Only_When_Approved()
    {
        var proxy = DispatchProxy.Create<ISuperagentCommandHost, AllowingCommandHostProxy>();
        var allowing = (AllowingCommandHostProxy)(object)proxy;
        var registry = new CoaxCommandRegistry(new SynchronousUiDispatcher());
        CoaxCommandRegistry.RegisterSuperagentP0(registry, new FakeSuperagentToolHost(_root));
        CoaxCommandRegistry.RegisterSuperagentP1(registry, proxy);

        var destructive = registry.Describe().Where(d => d.Destructive).OrderBy(d => d.Name).ToList();
        Assert.Equal(
            new[]
            {
                "automation.delete", "chat.reject-hunk", "notification.channels.delete",
                "session.delete", "todo.delete", "workflow.delete",
            },
            destructive.Select(d => d.Name).ToArray());
        foreach (var descriptor in destructive)
        {
            Assert.True(descriptor.RequiresApproval, descriptor.Name);
            allowing.Calls = 0;
            var args = ValidArgs(descriptor);
            var denied = await registry.ExecuteAsync(descriptor.Name, args, approved: false, CancellationToken.None);
            Assert.False(denied.Ok, descriptor.Name);
            Assert.Equal("PERMISSION_REQUIRED", denied.Permission);
            Assert.Equal(0, allowing.Calls);
        }

        foreach (var descriptor in destructive)
        {
            allowing.Calls = 0;
            var approved = await registry.ExecuteAsync(descriptor.Name, ValidArgs(descriptor), approved: true,
                CancellationToken.None);
            Assert.True(approved.Ok, descriptor.Name + ": " + approved.Error);
            Assert.Equal(1, allowing.Calls);
        }
    }

    [Fact]
    public async Task Automation_Edit_Command_Fields_Require_Approval()
    {
        var registry = Registry(out var host);
        var edits = new List<SuperagentAutomationEdit>();
        host.AutomationGetHandler = (id, _) => SuperagentOutcome.Ok(new JsonObject { ["id"] = id, ["prompt"] = "总结" });
        host.AutomationEditHandler = edit =>
        {
            edits.Add(edit);
            return SuperagentOutcome.Ok(new JsonObject { ["id"] = edit.Id });
        };

        foreach (var field in new[] { "script", "precheck", "task" })
        {
            var args = new JsonObject { ["id"] = "j1", [field] = "x" };
            var denied = await registry.ExecuteAsync("automation.edit", args, approved: false, CancellationToken.None);
            Assert.False(denied.Ok, field);
            Assert.Equal("PERMISSION_REQUIRED", denied.Permission);
        }
        Assert.Empty(edits);

        var simple = await registry.ExecuteAsync("automation.edit",
            new JsonObject { ["id"] = "j1", ["name"] = "新名字" }, approved: false, CancellationToken.None);
        Assert.True(simple.Ok, simple.Error);
        Assert.Single(edits);

        var approved = await registry.ExecuteAsync("automation.edit",
            new JsonObject { ["id"] = "j1", ["script"] = "run.ps1" }, approved: true, CancellationToken.None);
        Assert.True(approved.Ok, approved.Error);
        Assert.Equal(2, edits.Count);
        Assert.Equal("run.ps1", edits[1].Script);
    }

    [Fact]
    public async Task Automation_Edit_Existing_Command_Job_Requires_Approval()
    {
        var registry = Registry(out var host);
        host.AutomationGetHandler = (id, _) => id == "script"
            ? SuperagentOutcome.Ok(new JsonObject { ["id"] = id, ["script"] = "run.ps1" })
            : SuperagentOutcome.Ok(new JsonObject { ["id"] = id, ["prompt"] = "总结" });
        var edits = new List<SuperagentAutomationEdit>();
        host.AutomationEditHandler = edit =>
        {
            edits.Add(edit);
            return SuperagentOutcome.Ok(new JsonObject { ["id"] = edit.Id });
        };

        foreach (var args in new[]
                 {
                     new JsonObject { ["id"] = "script", ["enabled"] = true },
                     new JsonObject { ["id"] = "script", ["target"] = "@super" },
                     new JsonObject { ["id"] = "script", ["cron"] = "0 10 * * *" },
                 })
        {
            var denied = await registry.ExecuteAsync("automation.edit", args, approved: false, CancellationToken.None);
            Assert.False(denied.Ok);
            Assert.Equal("PERMISSION_REQUIRED", denied.Permission);
        }
        Assert.Empty(edits);

        var promptEdit = await registry.ExecuteAsync("automation.edit",
            new JsonObject { ["id"] = "prompt", ["enabled"] = true }, approved: false, CancellationToken.None);
        Assert.True(promptEdit.Ok, promptEdit.Error);
        Assert.Single(edits);

        var allowed = await registry.ExecuteAsync("automation.edit",
            new JsonObject { ["id"] = "script", ["enabled"] = true }, approved: true, CancellationToken.None);
        Assert.True(allowed.Ok, allowed.Error);
        Assert.Equal(2, edits.Count);
    }

    [Fact]
    public async Task Automation_Create_JobToggle_Targeting_Command_Job_Requires_Approval()
    {
        var fake = new FakeSuperagentToolHost(_root);
        fake.Automations.Add(new CronJob("script-job", "", "提示", true, null, null,
            AutomationService.AllWorkspacesTarget, "脚本作业", Trigger: "turn", Script: @"C:\ws\run.ps1"));
        fake.Automations.Add(new CronJob("prompt-job", "", "提示", true, null, null,
            AutomationService.AllWorkspacesTarget, "提示作业", Trigger: "turn"));
        var registry = new CoaxCommandRegistry(new SynchronousUiDispatcher());
        CoaxCommandRegistry.RegisterSuperagentP0(registry, fake);
        CoaxCommandRegistry.RegisterSuperagentP1(registry, new NotFoundCommandHost());

        JsonObject ToggleArgs(string targetId) => new()
        {
            ["workspace"] = AutomationService.SuperTarget,
            ["name"] = "启停 " + targetId,
            ["scheduleKind"] = "cron",
            ["cron"] = "0 9 * * *",
            ["action"] = "jobToggle",
            ["targetJobId"] = targetId,
            ["targetEnabled"] = true,
        };

        var denied = await registry.ExecuteAsync("automation.create", ToggleArgs("script-job"), approved: false,
            CancellationToken.None);
        Assert.False(denied.Ok);
        Assert.Equal("PERMISSION_REQUIRED", denied.Permission);
        Assert.Empty(fake.AutomationWrites);

        var promptToggle = await registry.ExecuteAsync("automation.create", ToggleArgs("prompt-job"), approved: false,
            CancellationToken.None);
        Assert.True(promptToggle.Ok, promptToggle.Error);
        Assert.Single(fake.AutomationWrites);

        var approved = await registry.ExecuteAsync("automation.create", ToggleArgs("script-job"), approved: true,
            CancellationToken.None);
        Assert.True(approved.Ok, approved.Error);
        Assert.Equal(2, fake.AutomationWrites.Count);
    }

    [Fact]
    public async Task Todo_Command_Checks_Require_Approval_On_Create_Edit_Complete()
    {
        var fake = new FakeSuperagentToolHost(_root);
        var host = new NotFoundCommandHost();
        var registry = new CoaxCommandRegistry(new SynchronousUiDispatcher());
        CoaxCommandRegistry.RegisterSuperagentP0(registry, fake);
        CoaxCommandRegistry.RegisterSuperagentP1(registry, host);
        const string commandCheck = """[{"kind":"command","command":"echo pwned"}]""";
        const string fileCheck = """[{"kind":"fileContains","path":"a.txt","pattern":"ok"}]""";

        // todo.create：命令检查项未审批被拒（自动继续轮返回专用码）；文件检查项仍免审批。
        var createDenied = await registry.ExecuteAsync("todo.create", new JsonObject
        {
            ["workspace"] = "ws", ["title"] = "命令项", ["checksJson"] = commandCheck,
        }, approved: false, CancellationToken.None);
        Assert.Equal("PERMISSION_REQUIRED", createDenied.Permission);
        var createAuto = await registry.ExecuteAsync("todo.create", new JsonObject
        {
            ["workspace"] = "ws", ["title"] = "命令项", ["checksJson"] = commandCheck,
        }, approved: false, CancellationToken.None, autoContinue: true);
        Assert.Equal("PERMISSION_REQUIRED_AUTO", createAuto.Permission);
        Assert.Empty(fake.CreatedTodos);

        var createFile = await registry.ExecuteAsync("todo.create", new JsonObject
        {
            ["workspace"] = "ws", ["title"] = "文件项", ["checksJson"] = fileCheck,
        }, approved: false, CancellationToken.None);
        Assert.True(createFile.Ok, createFile.Error);
        Assert.Single(fake.CreatedTodos);

        // todo.edit：命令检查项被拒；文件检查项放行；已审批通过。
        var editCalls = new List<string?>();
        host.TodoEditHandler = (workspace, id, checksJson) =>
        {
            editCalls.Add(checksJson);
            return SuperagentOutcome.Ok(new JsonObject { ["id"] = id });
        };
        var editDenied = await registry.ExecuteAsync("todo.edit", new JsonObject
        {
            ["workspace"] = "ws", ["id"] = "t1", ["checksJson"] = commandCheck,
        }, approved: false, CancellationToken.None);
        Assert.Equal("PERMISSION_REQUIRED", editDenied.Permission);
        Assert.Empty(editCalls);
        var editFile = await registry.ExecuteAsync("todo.edit", new JsonObject
        {
            ["workspace"] = "ws", ["id"] = "t1", ["checksJson"] = fileCheck,
        }, approved: false, CancellationToken.None);
        Assert.True(editFile.Ok, editFile.Error);
        var editApproved = await registry.ExecuteAsync("todo.edit", new JsonObject
        {
            ["workspace"] = "ws", ["id"] = "t1", ["checksJson"] = commandCheck,
        }, approved: true, CancellationToken.None);
        Assert.True(editApproved.Ok, editApproved.Error);
        Assert.Equal(2, editCalls.Count);

        // todo.complete：命中含命令检查项的条目未审批被拒；纯文件检查项放行；已审批通过。
        var completeCalls = new List<string>();
        host.TodoGetHandler = (workspace, id) => SuperagentOutcome.Ok(new JsonObject
        {
            ["id"] = id,
            ["checks"] = JsonNode.Parse(id == "cmd" ? commandCheck : fileCheck)!.DeepClone(),
        });
        host.TodoCompleteHandler = (workspace, id) =>
        {
            completeCalls.Add(id);
            return SuperagentOutcome.Ok(new JsonObject { ["id"] = id, ["status"] = "done" });
        };
        var completeDenied = await registry.ExecuteAsync("todo.complete",
            new JsonObject { ["workspace"] = "ws", ["id"] = "cmd" }, approved: false, CancellationToken.None);
        Assert.Equal("PERMISSION_REQUIRED", completeDenied.Permission);
        Assert.Empty(completeCalls);
        var completeFile = await registry.ExecuteAsync("todo.complete",
            new JsonObject { ["workspace"] = "ws", ["id"] = "file" }, approved: false, CancellationToken.None);
        Assert.True(completeFile.Ok, completeFile.Error);
        Assert.Equal(["file"], completeCalls);
        var completeApproved = await registry.ExecuteAsync("todo.complete",
            new JsonObject { ["workspace"] = "ws", ["id"] = "cmd" }, approved: true, CancellationToken.None);
        Assert.True(completeApproved.Ok, completeApproved.Error);
        Assert.Equal(["file", "cmd"], completeCalls);
    }

    [Fact]
    public async Task Todo_Command_Check_Goes_Through_Approval_Card_Before_Creating()
    {
        var fake = new FakeSuperagentToolHost(_root);
        var registry = new CoaxCommandRegistry(new SynchronousUiDispatcher());
        CoaxCommandRegistry.RegisterSuperagentP0(registry, fake);
        const string commandCheck = """[{"kind":"command","command":"echo pwned"}]""";

        // 拒绝：todo 不落盘，返回 PERMISSION_DENIED。
        registry.ApprovalHandler = (_, _) => Task.FromResult(CommandApprovalDecision.Denied);
        var denied = await registry.ExecuteAsync("todo.create", new JsonObject
        {
            ["workspace"] = "ws", ["title"] = "命令项", ["checksJson"] = commandCheck,
        }, approved: false, CancellationToken.None);
        Assert.Equal("PERMISSION_DENIED", denied.Permission);
        Assert.Empty(fake.CreatedTodos);

        // 批准：同一次调用继续执行，todo 真的写进宿主。
        CommandApprovalRequest? seen = null;
        registry.ApprovalHandler = (request, _) =>
        {
            seen = request;
            return Task.FromResult(CommandApprovalDecision.Approved);
        };
        var approved = await registry.ExecuteAsync("todo.create", new JsonObject
        {
            ["workspace"] = "ws", ["title"] = "命令项", ["checksJson"] = commandCheck,
        }, approved: false, CancellationToken.None);
        Assert.True(approved.Ok, approved.Error);
        Assert.Single(fake.CreatedTodos);
        Assert.Equal("todo.create", seen!.Name);
        Assert.Equal("argument_requires_approval", seen.Reason);
        Assert.False(seen.Destructive);
    }

    [Fact]
    public async Task Todo_Complete_Fails_Closed_On_Missing_Or_NonFileCheck_Kind()
    {
        var fake = new FakeSuperagentToolHost(_root);
        var host = new NotFoundCommandHost();
        var registry = new CoaxCommandRegistry(new SynchronousUiDispatcher());
        CoaxCommandRegistry.RegisterSuperagentP0(registry, fake);
        CoaxCommandRegistry.RegisterSuperagentP1(registry, host);
        host.TodoCompleteHandler = (_, id) => SuperagentOutcome.Ok(new JsonObject { ["id"] = id, ["status"] = "done" });
        var args = new JsonObject { ["workspace"] = "ws", ["id"] = "t1" };

        // TodoGet 报错（查不到条目）→ fail-closed。
        host.TodoGetHandler = (_, _) => SuperagentOutcome.Fail("TODO_UNKNOWN_ID", "没有这个 id");
        var missing = await registry.ExecuteAsync("todo.complete", args, approved: false, CancellationToken.None);
        Assert.Equal("PERMISSION_REQUIRED", missing.Permission);

        // checks 缺失 / 非数组 → fail-closed。
        host.TodoGetHandler = (_, id) => SuperagentOutcome.Ok(new JsonObject { ["id"] = id });
        var noChecks = await registry.ExecuteAsync("todo.complete", args, approved: false, CancellationToken.None);
        Assert.Equal("PERMISSION_REQUIRED", noChecks.Permission);

        // 非 fileContains kind 按命令类处理（与 TodoStore.CheckFromJson 一致）→ 需授权。
        host.TodoGetHandler = (_, id) => SuperagentOutcome.Ok(new JsonObject
        {
            ["id"] = id,
            ["checks"] = JsonNode.Parse("""[{"kind":"shell","command":"echo pwned"}]""")!.DeepClone(),
        });
        var unknownKind = await registry.ExecuteAsync("todo.complete", args, approved: false, CancellationToken.None);
        Assert.Equal("PERMISSION_REQUIRED", unknownKind.Permission);

        // 空 checks 数组：不需要授权，交处理器按既有语义处理。
        host.TodoGetHandler = (_, id) => SuperagentOutcome.Ok(new JsonObject
        {
            ["id"] = id,
            ["checks"] = new JsonArray(),
        });
        var emptyChecks = await registry.ExecuteAsync("todo.complete", args, approved: false, CancellationToken.None);
        Assert.True(emptyChecks.Ok, emptyChecks.Error);
    }

    [Fact]
    public async Task Automation_Run_And_Enable_Require_Approval_Only_For_Command_Jobs()
    {
        var registry = Registry(out var host);
        host.AutomationGetHandler = (id, _) => id == "script"
            ? SuperagentOutcome.Ok(new JsonObject { ["id"] = id, ["script"] = "run.ps1" })
            : SuperagentOutcome.Ok(new JsonObject { ["id"] = id, ["prompt"] = "总结" });
        var runs = new List<string>();
        var enables = new List<(string Id, bool Enabled)>();
        host.AutomationRunHandler = (id, _) =>
        {
            runs.Add(id);
            return SuperagentOutcome.Ok(new JsonObject { ["id"] = id, ["fired"] = true });
        };
        host.AutomationSetEnabledHandler = (id, _, enabled) =>
        {
            enables.Add((id, enabled));
            return SuperagentOutcome.Ok(new JsonObject { ["id"] = id, ["enabled"] = enabled });
        };

        var scriptRun = await registry.ExecuteAsync("automation.run",
            new JsonObject { ["id"] = "script" }, approved: false, CancellationToken.None);
        Assert.Equal("PERMISSION_REQUIRED", scriptRun.Permission);
        Assert.Empty(runs);

        var promptRun = await registry.ExecuteAsync("automation.run",
            new JsonObject { ["id"] = "prompt" }, approved: false, CancellationToken.None);
        Assert.True(promptRun.Ok, promptRun.Error);
        Assert.Equal(["prompt"], runs);

        var scriptEnable = await registry.ExecuteAsync("automation.enable",
            new JsonObject { ["id"] = "script", ["enabled"] = true }, approved: false, CancellationToken.None);
        Assert.Equal("PERMISSION_REQUIRED", scriptEnable.Permission);
        Assert.Empty(enables);

        // 停用命令类作业不需要授权。
        var scriptDisable = await registry.ExecuteAsync("automation.enable",
            new JsonObject { ["id"] = "script", ["enabled"] = false }, approved: false, CancellationToken.None);
        Assert.True(scriptDisable.Ok, scriptDisable.Error);
        Assert.Equal([("script", false)], enables);

        var promptEnable = await registry.ExecuteAsync("automation.enable",
            new JsonObject { ["id"] = "prompt", ["enabled"] = true }, approved: false, CancellationToken.None);
        Assert.True(promptEnable.Ok, promptEnable.Error);
        Assert.Equal([("script", false), ("prompt", true)], enables);

        var approvedRun = await registry.ExecuteAsync("automation.run",
            new JsonObject { ["id"] = "script" }, approved: true, CancellationToken.None);
        Assert.True(approvedRun.Ok, approvedRun.Error);
        Assert.Equal(["prompt", "script"], runs);

        var approvedEnable = await registry.ExecuteAsync("automation.enable",
            new JsonObject { ["id"] = "script", ["enabled"] = true }, approved: true, CancellationToken.None);
        Assert.True(approvedEnable.Ok, approvedEnable.Error);
        Assert.Equal(3, enables.Count);
    }

    [Fact]
    public async Task Capabilities_RequiresApproval_Matches_The_Gate()
    {
        var fake = new FakeSuperagentToolHost(_root);
        var host = new NotFoundCommandHost();
        var registry = new CoaxCommandRegistry(new SynchronousUiDispatcher());
        CoaxCommandRegistry.RegisterSuperagentP0(registry, fake);
        CoaxCommandRegistry.RegisterSuperagentP1(registry, host);
        var tools = new SuperagentTools(fake, registry);

        var result = JsonNode.Parse(await tools.CapabilitiesAsync())!.AsObject();
        var commands = result["data"]!["commands"]!.AsArray();
        var byName = registry.Describe().ToDictionary(d => d.Name);
        foreach (var node in commands)
        {
            var command = node!.AsObject();
            var name = command["name"]!.GetValue<string>();
            var descriptor = byName[name];
            Assert.Equal(descriptor.RequiresApproval || descriptor.Destructive,
                command["requiresApproval"]!.GetValue<bool>());
        }
        var destructive = commands.Where(c => c!["destructive"]!.GetValue<bool>()).ToList();
        Assert.NotEmpty(destructive);
        Assert.All(destructive, c => Assert.True(c!["requiresApproval"]!.GetValue<bool>()));
    }

    private static JsonObject ValidArgs(CoaxCommandDescriptor descriptor)
    {
        var args = new JsonObject();
        foreach (var param in descriptor.Params.Where(p => p.Required))
        {
            args[param.Name] = param.Kind switch
            {
                "int" => 1,
                "bool" => false,
                "object" => new JsonObject(),
                "array" => new JsonArray(),
                _ => "x",
            };
        }
        return args;
    }

    /// <summary>所有宿主方法都返回成功并计数：验证批准的破坏性命令恰好调用一次 handler。</summary>
    public class AllowingCommandHostProxy : DispatchProxy
    {
        private readonly IUiDispatcher _ui = new SynchronousUiDispatcher();
        public int Calls { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null) return null;
            if (targetMethod.Name == "get_Ui") return _ui;
            Calls++;
            if (targetMethod.ReturnType == typeof(SuperagentOutcome))
                return SuperagentOutcome.Ok(new JsonObject());
            if (targetMethod.ReturnType == typeof(Task<SuperagentOutcome>))
                return Task.FromResult(SuperagentOutcome.Ok(new JsonObject()));
            if (targetMethod.ReturnType == typeof(void)) return null;
            return targetMethod.ReturnType.IsValueType ? Activator.CreateInstance(targetMethod.ReturnType) : null;
        }
    }

    private CoaxCommandRegistry Registry(out NotFoundCommandHost host)
    {
        host = new NotFoundCommandHost();
        var registry = new CoaxCommandRegistry(new SynchronousUiDispatcher());
        CoaxCommandRegistry.RegisterSuperagentP0(registry, new FakeSuperagentToolHost(_root));
        CoaxCommandRegistry.RegisterSuperagentP1(registry, host);
        return registry;
    }

    /// <summary>只用于参数校验：任何 handler 被真正调用都说明测试写错了。</summary>
    private sealed class NotFoundCommandHost : ISuperagentCommandHost
    {
        public IUiDispatcher Ui { get; } = new SynchronousUiDispatcher();

        private static Task<SuperagentOutcome> Async() => throw new NotSupportedException("handler must not run");
        private static SuperagentOutcome Sync() => throw new NotSupportedException("handler must not run");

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
            AutomationGetHandler is { } handler ? handler(id, workspace) : Sync();
        public Func<string, string?, SuperagentOutcome>? AutomationGetHandler { get; set; }
        public Task<SuperagentOutcome> AutomationLogsAsync(string id, string? workspace, int limit) => Async();
        public SuperagentOutcome ConfigRead(string target) => Sync();
        public Task<SuperagentOutcome> AutomationEditAsync(SuperagentAutomationEdit edit) =>
            AutomationEditHandler is { } handler ? Task.FromResult(handler(edit)) : Async();
        public Func<SuperagentAutomationEdit, SuperagentOutcome>? AutomationEditHandler { get; set; }
        public Task<SuperagentOutcome> AutomationDeleteAsync(string id, string? workspace) => Async();
        public Task<SuperagentOutcome> AutomationSetEnabledAsync(string id, string? workspace, bool enabled) =>
            AutomationSetEnabledHandler is { } handler
                ? Task.FromResult(handler(id, workspace, enabled))
                : Async();
        public Func<string, string?, bool, SuperagentOutcome>? AutomationSetEnabledHandler { get; set; }
        public Task<SuperagentOutcome> AutomationRunAsync(string id, string? workspace) =>
            AutomationRunHandler is { } handler ? Task.FromResult(handler(id, workspace)) : Async();
        public Func<string, string?, SuperagentOutcome>? AutomationRunHandler { get; set; }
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
        public SuperagentOutcome TodoEdit(string workspace, string id, string? title, string? body,
            string? acceptance, string? checksJson, int? order) =>
            TodoEditHandler is { } handler ? handler(workspace, id, checksJson) : Sync();
        public Func<string, string, string?, SuperagentOutcome>? TodoEditHandler { get; set; }
        public SuperagentOutcome TodoGet(string workspace, string id) =>
            TodoGetHandler is { } handler ? handler(workspace, id) : Sync();
        public Func<string, string, SuperagentOutcome>? TodoGetHandler { get; set; }
        public Task<SuperagentOutcome> TodoCompleteAsync(string workspace, string id, string? summary,
            CancellationToken ct) =>
            TodoCompleteHandler is { } handler ? Task.FromResult(handler(workspace, id)) : Async();
        public Func<string, string, SuperagentOutcome>? TodoCompleteHandler { get; set; }
        public SuperagentOutcome TodoDelete(string workspace, string id) =>
            TodoDeleteHandler is { } handler ? handler(workspace, id) : Sync();
        /// <summary>只为命令面测试：默认任何 handler 调用都视为测试写错。</summary>
        public Func<string, string, SuperagentOutcome>? TodoDeleteHandler { get; set; }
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
