using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using Xunit;

namespace Coax.Desktop.Tests.Superagent;

/// <summary>
/// <see cref="CoaxCommandRegistry"/>：显式登记、参数校验、权限判定、UI 线程执行与审计脱敏。
/// </summary>
public sealed class CoaxCommandRegistryTests : IDisposable
{
    private readonly string _root;
    private readonly FakeSuperagentToolHost _host;
    private readonly List<string> _audit = [];
    private readonly List<JsonObject?> _seen = [];
    private readonly CoaxCommandRegistry _registry;

    public CoaxCommandRegistryTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "coax-superagent-registry-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _host = new FakeSuperagentToolHost(_root);
        _registry = new CoaxCommandRegistry(new SynchronousUiDispatcher(), _audit.Add);
        _registry.Register(
            new CoaxCommandDescriptor("test.echo", "回显", "test",
                [
                    new("workspace", "string", true, "工作区"),
                    new("limit", "int", false, "条数"),
                    new("force", "bool", false, "强制"),
                ], RequiresApproval: false, Destructive: false),
            (args, _) =>
            {
                _seen.Add(args);
                return Task.FromResult(CoaxCommandResult.Success(new JsonObject
                {
                    ["workspace"] = args["workspace"]!.GetValue<string>(),
                }));
            });
        _registry.Register(
            new CoaxCommandDescriptor("test.risky", "需要授权", "test",
                [new("token", "string", true, "密钥")], RequiresApproval: true, Destructive: true),
            (args, _) =>
            {
                _seen.Add(args);
                return Task.FromResult(CoaxCommandResult.Success());
            });
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (Exception) { }
    }

    [Fact]
    public async Task Unknown_Command_Is_Structured_Error()
    {
        var result = await _registry.ExecuteAsync("test.missing", null, approved: false, CancellationToken.None);
        Assert.False(result.Ok);
        Assert.Equal("UNKNOWN_COMMAND", result.Error);
    }

    [Fact]
    public async Task Missing_Param_Is_Rejected_Before_Handler()
    {
        var result = await _registry.ExecuteAsync("test.echo", new JsonObject(), approved: false, CancellationToken.None);
        Assert.False(result.Ok);
        Assert.Equal("MISSING_PARAM: workspace", result.Error);
        Assert.Empty(_seen);
    }

    [Theory]
    [InlineData("limit", "\"not-a-number\"")]
    [InlineData("force", "\"yes\"")]
    [InlineData("workspace", "42")]
    public async Task Wrong_Param_Type_Is_Rejected(string name, string rawJson)
    {
        var args = new JsonObject { ["workspace"] = "ws" };
        args[name] = JsonNode.Parse(rawJson);
        var result = await _registry.ExecuteAsync("test.echo", args, approved: false, CancellationToken.None);
        Assert.False(result.Ok);
        Assert.Equal("INVALID_PARAM: " + name + " (" + (name == "limit" ? "int" : name == "force" ? "bool" : "string") + ")",
            result.Error);
        Assert.Empty(_seen);
    }

    [Fact]
    public async Task Unknown_Param_Is_Rejected()
    {
        var args = new JsonObject { ["workspace"] = "ws", ["extra"] = 1 };
        var result = await _registry.ExecuteAsync("test.echo", args, approved: false, CancellationToken.None);
        Assert.False(result.Ok);
        Assert.Equal("UNKNOWN_PARAM: extra", result.Error);
        Assert.Empty(_seen);
    }

    [Fact]
    public async Task RequiresApproval_Blocks_Handler_Until_Approved()
    {
        var args = new JsonObject { ["token"] = "sk-secret" };
        var blocked = await _registry.ExecuteAsync("test.risky", args, approved: false, CancellationToken.None);
        Assert.False(blocked.Ok);
        Assert.Equal("PERMISSION_REQUIRED", blocked.Permission);
        Assert.Empty(_seen);

        // 自动继续轮：不弹卡，返回专用错误码。
        var auto = await _registry.ExecuteAsync("test.risky", args, approved: false,
            CancellationToken.None, autoContinue: true);
        Assert.Equal("PERMISSION_REQUIRED_AUTO", auto.Permission);
        Assert.Empty(_seen);

        var approved = await _registry.ExecuteAsync("test.risky", args, approved: true, CancellationToken.None);
        Assert.True(approved.Ok);
        Assert.Single(_seen);
    }

    [Fact]
    public async Task Valid_Call_Runs_Handler_And_Redacts_Audit()
    {
        var args = new JsonObject { ["workspace"] = "ws", ["token"] = "sk-secret" };
        var result = await _registry.ExecuteAsync("test.echo", args, approved: false, CancellationToken.None);
        // token 未登记 → UNKNOWN_PARAM；用已登记参数验证执行与审计。
        Assert.Equal("UNKNOWN_PARAM: token", result.Error);

        var valid = new JsonObject { ["workspace"] = "ws", ["limit"] = 3, ["force"] = true };
        var executed = await _registry.ExecuteAsync("test.echo", valid, approved: false, CancellationToken.None);
        Assert.True(executed.Ok);
        Assert.Equal("ws", executed.Data!["workspace"]!.GetValue<string>());
        Assert.Single(_seen);

        var line = Assert.Single(_audit);
        Assert.Contains("name=test.echo", line);
        Assert.Contains("ok=True", line);
        Assert.DoesNotContain("secret", line);
    }

    [Fact]
    public async Task Audit_Redacts_Secret_Keys()
    {
        var args = new JsonObject { ["token"] = "sk-secret" };
        await _registry.ExecuteAsync("test.risky", args, approved: true, CancellationToken.None);

        var line = Assert.Single(_audit);
        Assert.Contains("<redacted>", line);
        Assert.DoesNotContain("sk-secret", line);
    }

    [Fact]
    public void Duplicate_Registration_Is_Rejected_And_Describe_Filters_By_Domain()
    {
        Assert.Throws<InvalidOperationException>(() => _registry.Register(
            new CoaxCommandDescriptor("test.echo", "重复", "test", [], false, false),
            (_, _) => Task.FromResult(CoaxCommandResult.Success())));

        Assert.True(_registry.Contains("test.echo"));
        Assert.Equal(2, _registry.Describe("test").Count);
        Assert.Empty(_registry.Describe("other"));
    }

    [Fact]
    public async Task Destructive_Without_RequiresApproval_Is_Gated_And_Audited_With_Redaction()
    {
        var calls = 0;
        var audit = new List<string>();
        var registry = new CoaxCommandRegistry(new SynchronousUiDispatcher(), audit.Add);
        registry.Register(
            new CoaxCommandDescriptor("test.purge", "破坏性命令", "test",
                [new("token", "string", true, "密钥")], RequiresApproval: false, Destructive: true),
            (_, _) =>
            {
                calls++;
                return Task.FromResult(CoaxCommandResult.Success());
            });

        var args = new JsonObject { ["token"] = "sk-secret" };
        var denied = await registry.ExecuteAsync("test.purge", args, approved: false, CancellationToken.None);
        Assert.False(denied.Ok);
        Assert.Equal("PERMISSION_REQUIRED", denied.Permission);
        Assert.Equal(0, calls);

        var auto = await registry.ExecuteAsync("test.purge", args, approved: false,
            CancellationToken.None, autoContinue: true);
        Assert.Equal("PERMISSION_REQUIRED_AUTO", auto.Permission);
        Assert.Equal(0, calls);

        var approved = await registry.ExecuteAsync("test.purge", args, approved: true, CancellationToken.None);
        Assert.True(approved.Ok);
        Assert.Equal(1, calls);

        Assert.Equal(3, audit.Count);
        Assert.Contains("denied=true", audit[0]);
        Assert.Contains("reason=destructive", audit[0]);
        Assert.Contains("approved=False", audit[0]);
        Assert.Contains("auto=False", audit[0]);
        Assert.Contains("<redacted>", audit[0]);
        Assert.DoesNotContain("sk-secret", audit[0]);
        Assert.Contains("auto=True", audit[1]);
        Assert.Contains("ok=True", audit[2]);
        Assert.Contains("approved=True", audit[2]);
    }

    [Fact]
    public async Task Validation_Runs_Before_Destructive_Gate()
    {
        var registry = new CoaxCommandRegistry(new SynchronousUiDispatcher());
        registry.Register(
            new CoaxCommandDescriptor("test.purge", "破坏性命令", "test",
                [new("id", "string", true, "目标")], RequiresApproval: true, Destructive: true),
            (_, _) => Task.FromResult(CoaxCommandResult.Success()));

        var result = await registry.ExecuteAsync("test.purge", new JsonObject(), approved: false,
            CancellationToken.None);
        Assert.Equal("MISSING_PARAM: id", result.Error);
        Assert.Null(result.Permission);
    }

    [Fact]
    public async Task ApprovalPredicate_Gates_Runtime_Condition_And_Audits()
    {
        var calls = 0;
        var audit = new List<string>();
        var registry = new CoaxCommandRegistry(new SynchronousUiDispatcher(), audit.Add);
        registry.Register(
            new CoaxCommandDescriptor("test.conditional", "条件审批", "test",
                [new("danger", "bool", true, "是否危险")], RequiresApproval: false, Destructive: false),
            (_, _) =>
            {
                calls++;
                return Task.FromResult(CoaxCommandResult.Success());
            },
            args => args["danger"] is JsonValue value && value.TryGetValue<bool>(out var flag) && flag);

        var denied = await registry.ExecuteAsync("test.conditional",
            new JsonObject { ["danger"] = true }, approved: false, CancellationToken.None);
        Assert.Equal("PERMISSION_REQUIRED", denied.Permission);
        Assert.Equal(0, calls);
        Assert.Contains("reason=argument_requires_approval", Assert.Single(audit));
        Assert.Contains("denied=true", audit[0]);

        var allowed = await registry.ExecuteAsync("test.conditional",
            new JsonObject { ["danger"] = false }, approved: false, CancellationToken.None);
        Assert.True(allowed.Ok);
        Assert.Equal(1, calls);

        var approved = await registry.ExecuteAsync("test.conditional",
            new JsonObject { ["danger"] = true }, approved: true, CancellationToken.None);
        Assert.True(approved.Ok);
        Assert.Equal(2, calls);
        Assert.Equal(3, audit.Count);
    }

    [Fact]
    public async Task Approval_Card_Approved_Runs_Handler_And_Audits_Approved()
    {
        var calls = 0;
        var audit = new List<string>();
        var registry = new CoaxCommandRegistry(new SynchronousUiDispatcher(), audit.Add);
        registry.Register(
            new CoaxCommandDescriptor("test.risky", "需要授权", "test",
                [new("token", "string", true, "密钥")], RequiresApproval: true, Destructive: true),
            (_, _) =>
            {
                calls++;
                return Task.FromResult(CoaxCommandResult.Success());
            });

        CommandApprovalRequest? seen = null;
        registry.ApprovalHandler = (request, _) =>
        {
            seen = request;
            return Task.FromResult(CommandApprovalDecision.Approved);
        };

        var result = await registry.ExecuteAsync("test.risky", new JsonObject { ["token"] = "sk-secret" },
            approved: false, CancellationToken.None);

        // 批准 = 同一次调用以已授权身份继续执行：handler 真的跑了一次，结果原样返回。
        Assert.True(result.Ok);
        Assert.Equal(1, calls);
        Assert.NotNull(seen);
        Assert.Equal("test.risky", seen.Name);
        Assert.Equal("requires_approval", seen.Reason);
        Assert.True(seen.Destructive);
        // 卡片摘要复用 Summarize：凭据键脱敏，原文不进卡片。
        Assert.Contains("<redacted>", seen.ArgsSummary);
        Assert.DoesNotContain("sk-secret", seen.ArgsSummary);
        // 审计能读到批准终态与执行耗时。
        var line = Assert.Single(audit);
        Assert.Contains("decision=approved", line);
        Assert.Contains("approved=True", line);
        Assert.Contains("ms=", line);
        Assert.DoesNotContain("sk-secret", line);
    }

    [Fact]
    public async Task Approval_Card_Denied_Skips_Handler_And_Returns_PermissionDenied()
    {
        var calls = 0;
        var audit = new List<string>();
        var registry = new CoaxCommandRegistry(new SynchronousUiDispatcher(), audit.Add);
        registry.Register(
            new CoaxCommandDescriptor("test.purge", "破坏性命令", "test", [],
                RequiresApproval: false, Destructive: true),
            (_, _) =>
            {
                calls++;
                return Task.FromResult(CoaxCommandResult.Success());
            });
        var requested = false;
        registry.ApprovalHandler = (_, _) =>
        {
            requested = true;
            return Task.FromResult(CommandApprovalDecision.Denied);
        };

        var result = await registry.ExecuteAsync("test.purge", new JsonObject(), approved: false,
            CancellationToken.None);

        Assert.True(requested);
        Assert.False(result.Ok);
        Assert.Equal("PERMISSION_DENIED", result.Permission);
        Assert.Equal(0, calls);
        var line = Assert.Single(audit);
        Assert.Contains("decision=denied", line);
        Assert.Contains("reason=destructive", line);
        Assert.Contains("denied=true", line);
    }

    [Fact]
    public async Task Approval_Card_Timeout_Skips_Handler_And_Returns_PermissionTimeout()
    {
        var calls = 0;
        var audit = new List<string>();
        var registry = new CoaxCommandRegistry(new SynchronousUiDispatcher(), audit.Add)
        {
            ApprovalTimeout = TimeSpan.FromMilliseconds(50),
        };
        registry.Register(
            new CoaxCommandDescriptor("test.risky", "需要授权", "test", [], RequiresApproval: true, Destructive: false),
            (_, _) =>
            {
                calls++;
                return Task.FromResult(CoaxCommandResult.Success());
            });
        // 卡一直挂着没人点：注册表的截止时间必须终止等待，而不是留一条永远等下去的调用。
        registry.ApprovalHandler = async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return CommandApprovalDecision.Approved;
        };

        var result = await registry.ExecuteAsync("test.risky", new JsonObject(), approved: false,
            CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Equal("PERMISSION_TIMEOUT", result.Permission);
        Assert.Equal(0, calls);
        Assert.Contains("decision=timeout", Assert.Single(audit));
    }

    [Fact]
    public async Task Approval_Card_Turn_Cancel_Returns_PermissionCancelled()
    {
        var calls = 0;
        var audit = new List<string>();
        var registry = new CoaxCommandRegistry(new SynchronousUiDispatcher(), audit.Add);
        registry.Register(
            new CoaxCommandDescriptor("test.risky", "需要授权", "test", [], RequiresApproval: true, Destructive: false),
            (_, _) =>
            {
                calls++;
                return Task.FromResult(CoaxCommandResult.Success());
            });
        registry.ApprovalHandler = async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return CommandApprovalDecision.Approved;
        };

        var result = await registry.ExecuteAsync("test.risky", new JsonObject(), approved: false,
            new CancellationToken(canceled: true));

        Assert.False(result.Ok);
        Assert.Equal("PERMISSION_CANCELLED", result.Permission);
        Assert.Equal(0, calls);
        Assert.Contains("decision=cancelled", Assert.Single(audit));
    }

    [Fact]
    public async Task Auto_Turn_And_Free_Command_Never_Request_Approval()
    {
        var calls = 0;
        var asked = 0;
        var registry = new CoaxCommandRegistry(new SynchronousUiDispatcher());
        registry.Register(
            new CoaxCommandDescriptor("test.risky", "需要授权", "test", [], RequiresApproval: true, Destructive: false),
            (_, _) =>
            {
                calls++;
                return Task.FromResult(CoaxCommandResult.Success());
            });
        registry.Register(
            new CoaxCommandDescriptor("test.echo", "免审批", "test", [], RequiresApproval: false, Destructive: false),
            (_, _) =>
            {
                calls++;
                return Task.FromResult(CoaxCommandResult.Success());
            });
        registry.ApprovalHandler = (_, _) =>
        {
            asked++;
            return Task.FromResult(CommandApprovalDecision.Approved);
        };

        // 自动继续轮不能自己批准自己：不弹卡、不询问，给专用码。
        var auto = await registry.ExecuteAsync("test.risky", new JsonObject(), approved: false,
            CancellationToken.None, autoContinue: true);
        Assert.Equal("PERMISSION_REQUIRED_AUTO", auto.Permission);

        // 免审批命令不因为挂了审批表面就多弹一张卡。
        var free = await registry.ExecuteAsync("test.echo", new JsonObject(), approved: false,
            CancellationToken.None);
        Assert.True(free.Ok);

        Assert.Equal(0, asked);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void P0_Registration_Only_Exposes_Free_Commands()
    {
        var registry = new CoaxCommandRegistry(new SynchronousUiDispatcher());
        CoaxCommandRegistry.RegisterSuperagentP0(registry, _host);

        var names = registry.Describe().Select(d => d.Name).ToList();
        Assert.Equal(
            new[]
            {
                "automation.create", "automation.list", "session.create", "session.list", "session.send",
                "session.stop", "todo.create", "todo.list", "workspace.list",
            },
            names.Order().ToArray());
        foreach (var descriptor in registry.Describe())
        {
            Assert.False(descriptor.RequiresApproval, descriptor.Name);
            Assert.False(descriptor.Destructive, descriptor.Name);
        }
        // §3.3.1：create_session 的绑定参数与工具面同步（todoId 可选）。
        var sessionCreate = registry.Describe().Single(d => d.Name == "session.create");
        Assert.Equal(new[] { "workspace", "task", "todoId" },
            sessionCreate.Params.Select(p => p.Name).ToArray());
    }
}
