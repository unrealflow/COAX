using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core.Workers;
using Coax.Acp;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>F5：宿主桥的 terminal 命令族（send / wait --for tui-idle）分发语义。</summary>
public sealed class HostToolBridgeTerminalTests
{
    [Fact]
    public async Task TerminalSendReachesWindowTarget()
    {
        string? seenId = null;
        string? seenText = null;
        var bridge = new HostToolBridge(() => null, Environment.CurrentDirectory)
        {
            TerminalSendTarget = (id, text) =>
            {
                seenId = id;
                seenText = text;
                return Task.FromResult(true);
            },
        };

        var result = await bridge.DispatchAsync("terminal_send",
            new JsonObject { ["terminalId"] = "term-2", ["text"] = "echo hi\r" },
            CancellationToken.None);

        Assert.True(result["ok"]!.GetValue<bool>());
        Assert.Equal("term-2", seenId);
        Assert.Equal("echo hi\r", seenText);
    }

    [Fact]
    public async Task TerminalSendFailsWhenTabIsMissing()
    {
        var bridge = new HostToolBridge(() => null, Environment.CurrentDirectory)
        {
            TerminalSendTarget = (_, _) => Task.FromResult(false),
        };

        var ex = await Assert.ThrowsAsync<AcpException>(() => bridge.DispatchAsync("terminal_send",
            new JsonObject { ["text"] = "x" }, CancellationToken.None));
        Assert.Equal("NOT_FOUND", ex.Code);
    }

    [Fact]
    public async Task TerminalWaitForTuiIdleReturnsWhenQuiet()
    {
        var bridge = new HostToolBridge(() => null, Environment.CurrentDirectory)
        {
            TerminalIdleProbe = _ => Task.FromResult((true, Environment.TickCount64 - 5_000)),
        };

        var result = await bridge.DispatchAsync("terminal_wait_for_exit",
            new JsonObject { ["for"] = "tui-idle", ["terminalId"] = "term-1", ["quietMs"] = 100 },
            CancellationToken.None);

        Assert.True(result["ok"]!.GetValue<bool>());
        Assert.True(result["running"]!.GetValue<bool>());
        Assert.Equal("term-1", result["terminalId"]!.GetValue<string>());
    }

    [Fact]
    public async Task TerminalWaitWithoutIdleModeDelegatesToAgentBridge()
    {
        // 无会话时普通 wait 交给 agent 终端桥，应报 SESSION_NOT_READY 而不是被 idle 分支吞掉。
        var bridge = new HostToolBridge(() => null, Environment.CurrentDirectory);
        var ex = await Assert.ThrowsAsync<AcpException>(() =>
            bridge.DispatchAsync("terminal_wait_for_exit", new JsonObject(), CancellationToken.None));
        Assert.Equal("SESSION_NOT_READY", ex.Code);
    }

    [Fact]
    public async Task RunTerminalDeniesDestructiveCommandBeforeStart()
    {
        var bridge = new HostToolBridge(() => null, Environment.CurrentDirectory);
        var ex = await Assert.ThrowsAsync<AcpException>(() => bridge.DispatchAsync("run_terminal",
            new JsonObject { ["command"] = "Remove-Item -LiteralPath $HOME -Recurse -Force" },
            CancellationToken.None));
        Assert.Equal("DESTRUCTIVE_COMMAND_BLOCKED", ex.Code);
        Assert.Contains("只读自动变量", ex.Message);
    }

    [Fact]
    public async Task RunTerminalHonorsConfirmPolicyDeny()
    {
        var policy = ConfirmPolicy.Parse("ask", new JsonArray("deny:re:.*forbidden.*"));
        var bridge = new HostToolBridge(() => null, Environment.CurrentDirectory) { ConfirmPolicy = policy };
        var ex = await Assert.ThrowsAsync<AcpException>(() => bridge.DispatchAsync("run_terminal",
            new JsonObject { ["command"] = "echo forbidden" }, CancellationToken.None));
        Assert.Equal("DESTRUCTIVE_COMMAND_BLOCKED", ex.Code);
        Assert.Contains("用户审批策略", ex.Message);
    }

    [Fact]
    public async Task TerminalSendDeniesDestructivePayload()
    {
        var reached = false;
        var bridge = new HostToolBridge(() => null, Environment.CurrentDirectory)
        {
            TerminalSendTarget = (_, _) =>
            {
                reached = true;
                return Task.FromResult(true);
            },
        };

        var ex = await Assert.ThrowsAsync<AcpException>(() => bridge.DispatchAsync("terminal_send",
            new JsonObject { ["text"] = "rm -rf ~\r" }, CancellationToken.None));
        Assert.Equal("DESTRUCTIVE_COMMAND_BLOCKED", ex.Code);
        Assert.False(reached);
    }
}
