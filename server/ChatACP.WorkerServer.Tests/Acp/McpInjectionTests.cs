using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core;
using ChatACP.WorkerServer.Core.Acp;
using Xunit;

namespace ChatACP.WorkerServer.Tests.Acp;

/// <summary>session/new mcpServers 注入规则（设计文档 §5.3）单测。</summary>
public class McpInjectionTests
{
    private static McpServersBuildArgs Args(Action<McpServersBuildArgs>? patch = null, AgentEntry? entry = null)
    {
        var a = new McpServersBuildArgs
        {
            Entry = entry ?? new AgentEntry { Name = "test" },
            Cwd = "C:/ws",
            McpDir = TestHarness.MediaMcpDir(),
            WorkersMcpScript = Path.Combine(TestHarness.MediaMcpDir(), "workers-mcp.mjs"),
            WorkersEnabled = true,
            InjectMcpToWorkers = "readonly",
            WorkersToolName = "workers",
            WorkerId = "w_ab12cd34",
            ServerBaseUrl = "http://127.0.0.1:4567",
            ServerSecret = "s3cret",
            BridgeUrl = "http://127.0.0.1:9999",
            BridgeToken = "bridge-tok",
        };
        patch?.Invoke(a);
        return a;
    }

    private static JsonObject? Find(List<JsonObject> servers, string name) =>
        servers.FirstOrDefault(s => s["name"]?.GetValue<string>() == name);

    private static Dictionary<string, string> EnvMap(JsonObject spec)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (spec["env"] is JsonArray env)
        {
            foreach (var e in env)
            {
                if (e is not JsonObject eo) continue;
                var k = eo["name"]?.GetValue<string>() ?? "";
                var v = eo["value"]?.GetValue<string>() ?? "";
                map[k] = v;
            }
        }
        return map;
    }

    [Fact]
    public void Workers_Entry_Injected_With_Derived_Token()
    {
        var servers = AgentManager.BuildSessionMcpServers(Args());

        var workers = Find(servers, "chatacp-workers");
        Assert.NotNull(workers);
        Assert.Equal("node", workers!["command"]?.GetValue<string>());
        var args = (workers["args"] as JsonArray)!.Select(a => a!.GetValue<string>()).ToList();
        Assert.Contains("workers-mcp.mjs", args[0]);

        var env = EnvMap(workers);
        Assert.Equal("http://127.0.0.1:4567", env["CHATACP_WORKERS_URL"]); // 不带 /tool
        Assert.Equal(WorkerToken.DeriveWorkerToken("s3cret", "w_ab12cd34"), env["CHATACP_WORKERS_TOKEN"]);
        Assert.Equal("workers", env["CHATACP_WORKERS_TOOL"]);
        Assert.Equal("worker", env["CHATACP_WORKERS_CALLER"]);
        Assert.Equal("w_ab12cd34", env["CHATACP_WORKERS_ID"]);
        Assert.Equal("C:/ws", env["CHATACP_CWD"]);
        // env 必须是 [{name,value}] 数组形态（ACP/Grok 要求，拒绝 plain object）。
        Assert.IsType<JsonArray>(workers["env"]);
    }

    [Fact]
    public void Workers_Entry_Vetoed_By_Enabled_False()
    {
        var servers = AgentManager.BuildSessionMcpServers(Args(a => a.WorkersEnabled = false));
        Assert.Null(Find(servers, "chatacp-workers"));
    }

    [Fact]
    public void Workers_Entry_Vetoed_By_InjectMcpToWorkers_False()
    {
        var servers = AgentManager.BuildSessionMcpServers(Args(a => a.InjectMcpToWorkers = "false"));
        Assert.Null(Find(servers, "chatacp-workers"));
    }

    [Fact]
    public void Workers_Entry_Vetoed_By_Entry_McpWorkers_False()
    {
        var servers = AgentManager.BuildSessionMcpServers(Args(entry: new AgentEntry { Name = "dsh", McpWorkers = false }));
        Assert.Null(Find(servers, "chatacp-workers"));
    }

    [Fact]
    public void Workers_Entry_Vetoed_When_Secret_Missing()
    {
        var servers = AgentManager.BuildSessionMcpServers(Args(a => a.ServerSecret = null));
        Assert.Null(Find(servers, "chatacp-workers"));
    }

    [Fact]
    public void Workers_Entry_Uses_Vendored_Script_Path_When_Provided()
    {
        var servers = AgentManager.BuildSessionMcpServers(Args());
        var workers = Find(servers, "chatacp-workers")!;
        var args = (workers["args"] as JsonArray)!.Select(a => a!.GetValue<string>()).ToList();
        Assert.StartsWith(Path.Combine(TestHarness.MediaMcpDir(), "workers-mcp.mjs"), args[0]);
    }

    [Fact]
    public void Wci_Entry_Never_Injects_Retired_Query_Server()
    {
        // chatacp-wci 已于 2026-12-08 在 ChatACP 退役，COAX 同步：任何配置都不再注入。
        var servers = AgentManager.BuildSessionMcpServers(Args(entry: new AgentEntry { Name = "test", Wci = true }));
        Assert.Null(Find(servers, "chatacp-wci"));
        // entry.wci 仍保留 host_context 自动带上语义。
        Assert.NotNull(Find(servers, "chatacp-context"));

        var noBridge = AgentManager.BuildSessionMcpServers(Args(
            a => { a.BridgeUrl = ""; a.BridgeToken = ""; },
            entry: new AgentEntry { Name = "test", Wci = true }));
        Assert.Null(Find(noBridge, "chatacp-wci"));
        Assert.Null(Find(noBridge, "chatacp-context"));
    }

    [Fact]
    public void Context_Entry_Injected_With_Wci_Or_Explicit_And_AskCaller_Worker()
    {
        // WCI 开启自动带 host_context。
        var servers = AgentManager.BuildSessionMcpServers(Args(entry: new AgentEntry { Name = "test", Wci = true }));
        var ctx = Find(servers, "chatacp-context");
        Assert.NotNull(ctx);
        var env = EnvMap(ctx!);
        Assert.Equal("worker", env["CHATACP_ASK_CALLER"]);
        Assert.False(env.ContainsKey("CHATACP_ASK_URL")); // worker 不拿 ask bridge 坐标

        // 显式 mcpHostContext:true。
        var explicitCtx = AgentManager.BuildSessionMcpServers(Args(entry: new AgentEntry { Name = "test", McpHostContext = true }));
        Assert.NotNull(Find(explicitCtx, "chatacp-context"));

        // mcpHostContext:false 一票否决（dsh 场景）。
        var vetoed = AgentManager.BuildSessionMcpServers(Args(entry: new AgentEntry { Name = "test", Wci = true, McpHostContext = false }));
        Assert.Null(Find(vetoed, "chatacp-context"));
    }

    [Fact]
    public void ViewImage_Entry_Injected_Without_Bridge()
    {
        var servers = AgentManager.BuildSessionMcpServers(Args(
            a => { a.BridgeUrl = ""; a.BridgeToken = ""; },
            entry: new AgentEntry { Name = "test", McpViewImage = true }));
        var vi = Find(servers, "chatacp-view-image");
        Assert.NotNull(vi);
        var env = EnvMap(vi!);
        Assert.Equal("C:/ws", env["CHATACP_CWD"]);
        Assert.False(env.ContainsKey("CHATACP_WORKERS_URL"));
    }

    [Fact]
    public void Default_Entry_No_Injection()
    {
        var servers = AgentManager.BuildSessionMcpServers(Args());
        // workers 默认（enabled+secret）注入 1 个；无 wci/host_context/view_image。
        Assert.Single(servers);
        Assert.Equal("chatacp-workers", servers[0]["name"]?.GetValue<string>());
    }
}
