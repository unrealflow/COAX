using System.Linq;
using System.Text.Json.Nodes;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>2026-12-11 ChatACP 对齐：工具清单形状与会话注入端点集合。</summary>
public sealed class McpSurfaceParityTests
{
    private static string[] ToolNames(string server) =>
        McpBridge.ToolDefinitions(server)
            .Select(node => (string?)node!["name"] ?? "")
            .Where(name => name.Length > 0)
            .ToArray();

    [Fact]
    public void Tools_Server_Advertises_MemorySearch_And_SessionExport()
    {
        var names = ToolNames("chatacp-tools");
        Assert.Contains("memory_search", names);
        Assert.Contains("session_export", names);
    }

    [Fact]
    public void Context_Server_Only_Advertises_Snapshot_And_AskUser()
    {
        Assert.Equal(["host_context", "ask_user"], ToolNames("chatacp-context"));
    }

    [Fact]
    public void Wci_Manual_Entry_Still_Defines_Tools()
    {
        // 会话不再注入 chatacp-wci，但 HTTP 手动入口保留。
        var names = ToolNames("chatacp-wci");
        Assert.Contains("wci_search", names);
        Assert.Contains("wci_extract", names);
        Assert.Contains("wci_related", names);
    }

    [Fact]
    public void Wanted_Servers_Exclude_Retired_Wci_Server()
    {
        foreach (var role in new[] { "primary", "worker", "worker-readonly", "worker-full" })
        {
            foreach (var inject in new[] { true, false })
            {
                var names = McpToolSurface.WantedServers(role, inject);
                Assert.DoesNotContain("chatacp-wci", names);
                Assert.Contains("chatacp-tools", names);
            }
        }
    }

    [Fact]
    public void Wanted_Servers_Gate_Workers_By_Role_And_Config()
    {
        Assert.Contains("chatacp-workers", McpToolSurface.WantedServers("primary", true));
        Assert.DoesNotContain("chatacp-workers", McpToolSurface.WantedServers("primary", false));
        Assert.DoesNotContain("chatacp-workers", McpToolSurface.WantedServers("worker", true));
        Assert.DoesNotContain("chatacp-workers", McpToolSurface.WantedServers("worker-readonly", true));
    }

    [Fact]
    public void Todo_Server_Advertises_The_Six_Autopilot_Tools()
    {
        Assert.Equal(
            ["todo_list", "todo_get", "todo_note", "todo_complete", "todo_block", "todo_append_check"],
            ToolNames("chatacp-todo"));
    }

    [Fact]
    public void Wanted_Servers_Gate_Todo_To_Primary_And_Inject_Config()
    {
        Assert.Contains("chatacp-todo", McpToolSurface.WantedServers("primary", true));
        Assert.DoesNotContain("chatacp-todo", McpToolSurface.WantedServers("primary", false));
        Assert.DoesNotContain("chatacp-todo", McpToolSurface.WantedServers("worker", true));
        Assert.DoesNotContain("chatacp-todo", McpToolSurface.WantedServers("worker-readonly", true));
    }

    [Fact]
    public void Unknown_Server_Has_No_Tools()
    {
        Assert.Empty(ToolNames("chatacp-unknown"));
    }
}
