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
