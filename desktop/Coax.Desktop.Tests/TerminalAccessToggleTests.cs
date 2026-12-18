using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// B1-2（S-04）：终端读取开关改为共享可变状态，tools/list 与 tools/call 实时同口径；
/// 关闭后三类上下文工具与 snapshot / history 都拒绝，ToolFilter 为 null 时不过滤。
/// </summary>
public sealed class TerminalAccessToggleTests : IDisposable
{
    private readonly string _root;
    private readonly TerminalAccessState _access = new();
    private int _snapshotCalls;
    private int _historyCalls;
    private int _contextCalls;
    private readonly McpToolSurface _surface;

    public TerminalAccessToggleTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "coax-term-toggle-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        var options = new McpToolSurfaceOptions
        {
            Cwd = _root,
            Memory = new MemoryStore(_root),
            Workers = null!,
            Workflows = null!,
            TerminalAccess = _access,
            ReadTerminal = (_, _, _, _) =>
            {
                Interlocked.Increment(ref _snapshotCalls);
                return Task.FromResult(new JsonObject { ["tabId"] = "t1", ["text"] = "snapshot" });
            },
            ReadTerminalHistory = (_, _, _) =>
            {
                Interlocked.Increment(ref _historyCalls);
                return Task.FromResult(new JsonObject { ["tabId"] = "t1", ["commands"] = new JsonArray() });
            },
            ReadTerminalContext = (_, _) =>
            {
                Interlocked.Increment(ref _contextCalls);
                return Task.FromResult(new JsonObject
                {
                    ["tabId"] = "t1",
                    ["title"] = "shell",
                    ["cwd"] = _root,
                    ["running"] = false,
                    ["selection"] = "selected",
                    ["historyEnabled"] = true,
                    ["lastCommand"] = "git status",
                    ["exitCode"] = 0,
                    ["lastOutput"] = "ok",
                });
            },
        };
        _surface = new McpToolSurface(options);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (Exception) { /* 测试清理 */ }
    }

    private McpBridge NewBridge() => new(_root, "tok",
        _surface.ToolsAsync, _surface.ContextAsync, _surface.WorkersAsync, _surface.TodoAsync)
    {
        ToolFilter = _surface.ToolEnabled,
    };

    private static JsonObject ListRequest() => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = 1,
        ["method"] = "tools/list",
    };

    private static JsonObject CallRequest(string name) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = 2,
        ["method"] = "tools/call",
        ["params"] = new JsonObject
        {
            ["name"] = name,
            ["arguments"] = new JsonObject(),
        },
    };

    private static async Task<string[]> ListNamesAsync(McpBridge bridge)
    {
        var (status, body) = await bridge.HandleForProbeAsync("/mcp/tools", "tok", ListRequest().ToJsonString());
        Assert.Equal(200, status);
        var tools = (JsonNode.Parse(body!) as JsonObject)!["result"]!["tools"]!.AsArray();
        return [.. tools.Select(t => t!["name"]!.GetValue<string>())];
    }

    private static async Task<JsonObject> CallAsync(McpBridge bridge, string name)
    {
        var (status, body) = await bridge.HandleForProbeAsync("/mcp/tools", "tok", CallRequest(name).ToJsonString());
        Assert.Equal(200, status);
        var reply = (JsonNode.Parse(body!) as JsonObject)!;
        Assert.Null(reply["error"]);
        return reply["result"]!.AsObject();
    }

    [Fact]
    public async Task Shared_State_Toggle_Updates_ToolList_And_ToolEnabled_Live()
    {
        var bridge = NewBridge();

        // 初始：snapshot 开、history 关。
        Assert.True(_surface.ToolEnabled("chatacp-tools", "terminal_snapshot"));
        Assert.False(_surface.ToolEnabled("chatacp-tools", "terminal_history"));
        Assert.True(_surface.ToolEnabled("chatacp-tools", "terminal_selection"));
        Assert.True(_surface.ToolEnabled("chatacp-tools", "terminal_cwd"));
        Assert.False(_surface.ToolEnabled("chatacp-tools", "terminal_last_command"));

        var initial = await ListNamesAsync(bridge);
        Assert.Contains("terminal_snapshot", initial);
        Assert.Contains("terminal_selection", initial);
        Assert.Contains("terminal_cwd", initial);
        Assert.DoesNotContain("terminal_history", initial);
        Assert.DoesNotContain("terminal_last_command", initial);

        // 打开命令历史：history 与 last_command 立即出现。
        _access.History = true;
        var withHistory = await ListNamesAsync(bridge);
        Assert.Contains("terminal_history", withHistory);
        Assert.Contains("terminal_last_command", withHistory);

        // 关闭终端读取：上下文三件套与 snapshot 全部撤下；history 独立于 snapshot 开关。
        _access.Snapshot = false;
        Assert.False(_surface.ToolEnabled("chatacp-tools", "terminal_snapshot"));
        Assert.False(_surface.ToolEnabled("chatacp-tools", "terminal_selection"));
        Assert.False(_surface.ToolEnabled("chatacp-tools", "terminal_cwd"));
        Assert.False(_surface.ToolEnabled("chatacp-tools", "terminal_last_command"));
        Assert.True(_surface.ToolEnabled("chatacp-tools", "terminal_history"));

        var off = await ListNamesAsync(bridge);
        Assert.DoesNotContain("terminal_snapshot", off);
        Assert.DoesNotContain("terminal_selection", off);
        Assert.DoesNotContain("terminal_cwd", off);
        Assert.DoesNotContain("terminal_last_command", off);
        Assert.Contains("terminal_history", off);

        // 再打开 snapshot：恢复同名工具。
        _access.Snapshot = true;
        var back = await ListNamesAsync(bridge);
        Assert.Contains("terminal_snapshot", back);
        Assert.Contains("terminal_selection", back);
        Assert.Contains("terminal_cwd", back);
        Assert.Contains("terminal_last_command", back);
    }

    [Fact]
    public async Task ToolsCall_Rejects_Disabled_Terminal_Tools_Without_Touching_Handler()
    {
        var bridge = NewBridge();
        _access.Snapshot = false;
        _access.History = false;

        foreach (var name in (string[])
                 [
                     "terminal_snapshot", "terminal_history", "terminal_selection",
                     "terminal_last_command", "terminal_cwd",
                 ])
        {
            var result = await CallAsync(bridge, name);
            Assert.True(result["isError"]!.GetValue<bool>(), name);
            var text = result["content"]!.AsArray()[0]!["text"]!.GetValue<string>();
            Assert.Contains("tool-not-allowed", text);
        }
        Assert.Equal(0, _snapshotCalls);
        Assert.Equal(0, _historyCalls);
        Assert.Equal(0, _contextCalls);

        // 关闭状态直接调工具面同样拒绝（不依赖桥层过滤）。
        var direct = await _surface.ToolsAsync("terminal_selection", new JsonObject(), "primary",
            CancellationToken.None);
        Assert.Equal("tool-not-allowed", direct["error"]!.GetValue<string>());
        Assert.Equal(0, _contextCalls);

        // 运行中打开开关：同一桥、同一 surface 立即可调用。
        _access.Snapshot = true;
        _access.History = true;
        Assert.False((await CallAsync(bridge, "terminal_snapshot"))["isError"]!.GetValue<bool>());
        Assert.False((await CallAsync(bridge, "terminal_history"))["isError"]!.GetValue<bool>());
        Assert.False((await CallAsync(bridge, "terminal_selection"))["isError"]!.GetValue<bool>());
        Assert.False((await CallAsync(bridge, "terminal_cwd"))["isError"]!.GetValue<bool>());
        Assert.False((await CallAsync(bridge, "terminal_last_command"))["isError"]!.GetValue<bool>());
        Assert.Equal(1, _snapshotCalls);
        Assert.Equal(1, _historyCalls);
        Assert.Equal(3, _contextCalls);

        // 只关命令历史：last_command 被拒，其余上下文工具仍可用。
        _access.History = false;
        var last = await CallAsync(bridge, "terminal_last_command");
        Assert.True(last["isError"]!.GetValue<bool>());
        Assert.Contains("tool-not-allowed", last["content"]!.AsArray()[0]!["text"]!.GetValue<string>());
        Assert.Equal(3, _contextCalls);
        Assert.False((await CallAsync(bridge, "terminal_cwd"))["isError"]!.GetValue<bool>());
        Assert.Equal(4, _contextCalls);
    }

    [Fact]
    public async Task Null_ToolFilter_Leaves_ToolsCall_Unfiltered()
    {
        var calls = 0;
        await using var bridge = new McpBridge(_root, "tok",
            (_, _, _, _) =>
            {
                calls++;
                return Task.FromResult(new JsonObject { ["ok"] = true });
            },
            (_, _, _, _) => Task.FromResult(new JsonObject()),
            (_, _, _, _) => Task.FromResult(new JsonObject()),
            (_, _, _, _) => Task.FromResult(new JsonObject()));

        Assert.Null(bridge.ToolFilter);
        var result = await CallAsync(bridge, "terminal_snapshot");
        Assert.False(result["isError"]!.GetValue<bool>());
        Assert.Equal(1, calls);
    }
}
