using System;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

public sealed class McpPolicyTests
{
    [Fact]
    public void BrowserNeedsWrite()
    {
        Assert.True(McpPolicy.RequiresWrite("chatacp-tools", "browser", []));
        Assert.False(McpPolicy.RequiresWrite("chatacp-tools", "search", []));
        Assert.False(McpPolicy.RequiresWrite("chatacp-tools", "terminal_snapshot", []));
        Assert.False(McpPolicy.RequiresWrite("chatacp-tools", "view_image", []));
    }

    [Fact]
    public void ChangeSnapshotDependsOnAction()
    {
        Assert.False(McpPolicy.RequiresWrite("chatacp-tools", "change_snapshot",
            new JsonObject { ["action"] = "list" }));
        Assert.True(McpPolicy.RequiresWrite("chatacp-tools", "change_snapshot",
            new JsonObject { ["action"] = "undo" }));
    }

    [Fact]
    public void WorkerActionsGated()
    {
        Assert.False(McpPolicy.RequiresWrite("chatacp-workers", "workers",
            new JsonObject { ["action"] = "list" }));
        Assert.True(McpPolicy.RequiresWrite("chatacp-workers", "workers",
            new JsonObject { ["action"] = "send" }));
        Assert.False(McpPolicy.RequiresWrite("chatacp-wci", "wci_search",
            new JsonObject { ["mode"] = "discover" }));
        Assert.True(McpPolicy.RequiresWrite("chatacp-wci", "wci_search",
            new JsonObject { ["mode"] = "flush" }));
    }

    [Fact]
    public void TodoToolsReadOnlyExceptListAndGet()
    {
        Assert.False(McpPolicy.RequiresWrite("chatacp-todo", "todo_list", new JsonObject()));
        Assert.False(McpPolicy.RequiresWrite("chatacp-todo", "todo_get",
            new JsonObject { ["id"] = "todo-1" }));
        Assert.True(McpPolicy.RequiresWrite("chatacp-todo", "todo_note",
            new JsonObject { ["id"] = "todo-1", ["text"] = "x" }));
        Assert.True(McpPolicy.RequiresWrite("chatacp-todo", "todo_complete",
            new JsonObject { ["id"] = "todo-1" }));
        Assert.True(McpPolicy.RequiresWrite("chatacp-todo", "todo_block",
            new JsonObject { ["id"] = "todo-1" }));
        Assert.True(McpPolicy.RequiresWrite("chatacp-todo", "todo_append_check",
            new JsonObject { ["id"] = "todo-1" }));
    }

    [Fact]
    public void WorkerCallerReadOnlyByDefault()
    {
        Assert.False(McpPolicy.CanWrite(McpPolicy.WorkerCaller, allowWorkerSpawn: false));
        Assert.True(McpPolicy.CanWrite(McpPolicy.WorkerCaller, allowWorkerSpawn: true));
        Assert.True(McpPolicy.CanWrite(McpPolicy.PrimaryCaller, allowWorkerSpawn: false));
    }

    [Fact]
    public void AuditEntrySummarizesKeysWithoutValues()
    {
        var args = new JsonObject { ["prompt"] = "secret", ["id"] = "w1" };
        var (keys, chars) = McpAuditEntry.Summarize(args);
        Assert.Equal(["id", "prompt"], keys);
        Assert.True(chars >= 12);
        var json = new McpAuditEntry(1, "primary", "chatacp-workers", "workers", "ok", null, keys, chars, 3)
            .ToJson().ToJsonString();
        Assert.DoesNotContain("secret", json);
        Assert.Contains("\"caller\":\"primary\"", json);
    }

    [Fact]
    public void AuditLogAppendsJsonLine()
    {
        var dir = Path.Combine(Path.GetTempPath(), "coax-audit-" + Guid.NewGuid().ToString("N"));
        try
        {
            var entry = new McpAuditEntry(42, "worker", "chatacp-tools", "search", "ok", null, [], 0, 1);
            McpAuditLog.Append(dir, entry, null);
            var path = McpAuditLog.PathFor(dir);
            Assert.True(File.Exists(path));
            var line = File.ReadAllLines(path)[0];
            var parsed = JsonNode.Parse(line) as JsonObject;
            Assert.Equal("worker", parsed!["caller"]!.GetValue<string>());
            Assert.Equal("search", parsed["tool"]!.GetValue<string>());
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task BridgeSeparatesPrimaryAndWorkerTokens()
    {
        await using var bridge = new McpBridge(Environment.CurrentDirectory, "probe-token",
            (_, _, _, _) => Task.FromResult(new JsonObject { ["ok"] = true }),
            (_, _, _, _) => Task.FromResult(new JsonObject { ["ok"] = true }),
            (_, _, _, _) => Task.FromResult(new JsonObject { ["ok"] = true }),
            (_, _, _, _) => Task.FromResult(new JsonObject { ["ok"] = true }),
            (_, _, _, _) => Task.FromResult(new JsonObject { ["ok"] = true }));

        var primary = bridge.BuildServerEntries(["chatacp-tools"], McpPolicy.PrimaryCaller);
        var worker = bridge.BuildServerEntries(["chatacp-tools"], McpPolicy.WorkerCaller);
        Assert.NotEqual(BearerOf(primary[0]), BearerOf(worker[0]));
        // 未启动 / 无 AcpHost 时公开入口不下发端点，避免 agent 反复握手失败。
        Assert.Empty(bridge.BuildMcpServers(["chatacp-tools"], McpPolicy.PrimaryCaller));

        var body = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}";
        var (okStatus, _) = await bridge.HandleForProbeAsync("/mcp/tools", "probe-token", body);
        Assert.Equal(200, okStatus);

        var (badStatus, _) = await bridge.HandleForProbeAsync("/mcp/tools", "wrong-token", body);
        Assert.Equal(401, badStatus);

        var workerToken = BearerOf(worker[0]).Replace("Bearer ", "");
        var (workerStatus, _) = await bridge.HandleForProbeAsync("/mcp/tools", workerToken, body);
        Assert.Equal(200, workerStatus);
    }

    private static string BearerOf(JsonObject server)
    {
        var headers = server["headers"]!.AsArray();
        return headers[0]!["value"]!.GetValue<string>();
    }
}
