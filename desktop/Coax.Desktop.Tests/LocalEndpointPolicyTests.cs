using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using ChatACP.WorkerServer.Core.Local;
using Coax.Acp;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// B1-1（S-07 / S-08）：LocalEndpointPolicy 的 token / Host / Origin / health 约定、
/// 管道 CurrentUserOnly 选项、cua.config 鉴权、清单原子写与 AcpHost 启动参数。
/// </summary>
public sealed class LocalEndpointPolicyTests
{
    [Fact]
    public void Matches_Rejects_Empty_Wrong_And_DifferentLength()
    {
        Assert.True(LocalEndpointPolicy.Matches("secret-token", "secret-token"));
        Assert.False(LocalEndpointPolicy.Matches("secret-token", "secret-toke2"));
        Assert.False(LocalEndpointPolicy.Matches("secret-token", "secret-token-longer"));
        Assert.False(LocalEndpointPolicy.Matches("", "secret-token"));
        Assert.False(LocalEndpointPolicy.Matches("secret-token", ""));
        Assert.False(LocalEndpointPolicy.Matches(null, "secret-token"));
        Assert.False(LocalEndpointPolicy.Matches("secret-token", null));
    }

    [Theory]
    [InlineData("127.0.0.1:41234", 41234, true)]
    [InlineData("localhost:41234", 41234, true)]
    [InlineData("LOCALHOST:41234", 41234, true)]
    [InlineData("127.0.0.1:41235", 41234, false)]
    [InlineData("evil.example:41234", 41234, false)]
    [InlineData("127.0.0.1", 41234, false)]
    [InlineData("", 41234, false)]
    [InlineData(null, 41234, false)]
    [InlineData("127.0.0.1:0", 0, false)]
    public void HostAllowed_Accepts_Only_Loopback_With_Exact_Port(string? host, int port, bool expected)
    {
        Assert.Equal(expected, LocalEndpointPolicy.HostAllowed(host, port));
    }

    [Theory]
    [InlineData(null, 41234, true)]
    [InlineData("", 41234, true)]
    [InlineData("http://127.0.0.1:41234", 41234, true)]
    [InlineData("http://localhost:41234", 41234, true)]
    [InlineData("http://127.0.0.1:41235", 41234, false)]
    [InlineData("https://127.0.0.1:41234", 41234, false)]
    [InlineData("http://evil.example:41234", 41234, false)]
    public void OriginAllowed_Allows_Missing_And_Loopback_Only(string? origin, int port, bool expected)
    {
        Assert.Equal(expected, LocalEndpointPolicy.OriginAllowed(origin, port));
    }

    [Fact]
    public void HeadersAllowed_Requires_Both_Host_And_Origin()
    {
        Assert.True(LocalEndpointPolicy.HeadersAllowed("127.0.0.1:5000", null, 5000));
        Assert.True(LocalEndpointPolicy.HeadersAllowed("localhost:5000", "http://localhost:5000", 5000));
        Assert.False(LocalEndpointPolicy.HeadersAllowed("evil.example:5000", null, 5000));
        Assert.False(LocalEndpointPolicy.HeadersAllowed("127.0.0.1:5000", "http://evil.example:5000", 5000));
    }

    [Fact]
    public void HealthPayload_Is_Minimal_Ok_True()
    {
        var json = LocalEndpointPolicy.HealthPayload().ToJsonString();
        Assert.Equal("{\"ok\":true}", json);
    }

    [Fact]
    public async Task CurrentUserPipe_Flags_CurrentUserOnly_And_RoundTrips()
    {
        Assert.True(LocalEndpointPolicy.CurrentUserPipe.HasFlag(PipeOptions.CurrentUserOnly));
        Assert.True(LocalEndpointPolicy.CurrentUserPipe.HasFlag(PipeOptions.Asynchronous));

        var name = "coax-test-user-pipe-" + Guid.NewGuid().ToString("N");
        using var server = LocalEndpointPolicy.CreateUserPipe(name, PipeDirection.InOut, 1);
        var accept = server.WaitForConnectionAsync();
        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(2000).WaitAsync(TimeSpan.FromSeconds(5));
        await accept.WaitAsync(TimeSpan.FromSeconds(5));

        var ping = System.Text.Encoding.UTF8.GetBytes("ping\n");
        var serverRead = Task.Run(async () =>
        {
            var buf = new byte[16];
            var n = await server.ReadAsync(buf, 0, buf.Length);
            return System.Text.Encoding.UTF8.GetString(buf, 0, n);
        });
        await client.WriteAsync(ping, 0, ping.Length).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("ping\n", await serverRead.WaitAsync(TimeSpan.FromSeconds(5)));

        var pong = System.Text.Encoding.UTF8.GetBytes("pong\n");
        var clientRead = Task.Run(async () =>
        {
            var buf = new byte[16];
            var n = await client.ReadAsync(buf, 0, buf.Length);
            return System.Text.Encoding.UTF8.GetString(buf, 0, n);
        });
        await server.WriteAsync(pong, 0, pong.Length).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("pong\n", await clientRead.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void CuaConfig_Requires_Matching_Token()
    {
        var dir = Path.Combine(Path.GetTempPath(), "coax-cua-auth-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var config = new DshCuaSpawnConfig("dsh", ["cua"], dir,
                new Dictionary<string, string> { ["MODE"] = "test" });
            var bridge = new McpBridge(dir, "secret-token",
                (_, _, _, _) => Task.FromResult(new JsonObject()),
                (_, _, _, _) => Task.FromResult(new JsonObject()),
                (_, _, _, _) => Task.FromResult(new JsonObject()),
                (_, _, _, _) => Task.FromResult(new JsonObject()))
            {
                CuaConfig = () => DshCuaConfigResult.Ok(config),
            };

            var missing = bridge.BuildCuaConfigReply(new JsonObject { ["coax"] = "cua.config" });
            Assert.False(missing["ok"]!.GetValue<bool>());
            Assert.Equal("unauthorized", missing["error"]!.GetValue<string>());

            var wrong = bridge.BuildCuaConfigReply(new JsonObject
            {
                ["coax"] = "cua.config",
                ["token"] = "wrong-token",
            });
            Assert.False(wrong["ok"]!.GetValue<bool>());
            Assert.Equal("unauthorized", wrong["error"]!.GetValue<string>());

            var ok = bridge.BuildCuaConfigReply(new JsonObject
            {
                ["coax"] = "cua.config",
                ["token"] = "secret-token",
            });
            Assert.True(ok["ok"]!.GetValue<bool>());
            Assert.Equal("dsh", ok["config"]!["launcher"]!.GetValue<string>());
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { /* 测试清理 */ }
        }
    }

    [Fact]
    public void AcpHostStartInfo_Carries_Token_In_Environment_Only()
    {
        var info = AcpHostTransport.BuildMcpRelayStartInfo(4321, "pipe-x", "secret-token", "Coax.AcpHost.exe");
        Assert.Contains("--mcp-port", info.ArgumentList);
        Assert.Contains("--mcp-pipe", info.ArgumentList);
        Assert.DoesNotContain("--mcp-token", info.ArgumentList);
        Assert.DoesNotContain("secret-token", info.ArgumentList);
        Assert.Equal("secret-token", info.Environment["COAX_MCP_TOKEN"]);
    }

    [Fact]
    public async Task McpManifest_AtomicWrite_Keeps_Json_Intact_And_FieldSet_Unchanged()
    {
        var dir = Path.Combine(Path.GetTempPath(), "coax-manifest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "mcp.coax.json");
            var writer = Task.Run(() =>
            {
                for (var n = 0; n < 40; n++)
                {
                    var payload = McpBridge.BuildManifestPayload(
                        "http://127.0.0.1:4321", "token-" + n, 100 + n, 200 + n, true,
                        "coax-mcp-pipe", ["/mcp/tools", "/mcp/cua"], n);
                    McpBridge.WriteManifestAtomic(path, payload);
                }
            });
            var reader = Task.Run(async () =>
            {
                for (var n = 0; n < 120; n++)
                {
                    try
                    {
                        if (!File.Exists(path)) continue;
                        var text = File.ReadAllText(path);
                        var node = JsonNode.Parse(text) as JsonObject;
                        Assert.NotNull(node);
                        Assert.True(node!.ContainsKey("url"));
                        Assert.True(node.ContainsKey("token"));
                        Assert.True(node.ContainsKey("pid"));
                        Assert.True(node.ContainsKey("listenerPid"));
                        Assert.True(node.ContainsKey("listening"));
                        Assert.True(node.ContainsKey("pipe"));
                        Assert.True(node.ContainsKey("endpoints"));
                    }
                    catch (IOException)
                    {
                        // 原子替换窗口内的短暂共享冲突：下一轮重读。
                    }
                    await Task.Delay(1);
                }
            });
            await Task.WhenAll(writer, reader);

            var final = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            Assert.NotNull(final);
            Assert.Equal("http://127.0.0.1:4321", final!["url"]!.GetValue<string>());
            Assert.Equal("coax-mcp-pipe", final["pipe"]!.GetValue<string>());
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { /* 测试清理 */ }
        }
    }

    [Fact]
    public async Task HostBridgeManifest_AtomicWrite_Keeps_Contract_Fields()
    {
        var dir = Path.Combine(Path.GetTempPath(), "coax-hostcfg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "host-bridge.json");
            var payload = HostToolBridge.BuildConfigPayload("http://127.0.0.1:4322", "host-token", 4242, 1700);
            HostToolBridge.WriteConfigAtomic(path, payload);
            var node = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            Assert.NotNull(node);
            Assert.Equal(1, node!["version"]!.GetValue<int>());
            Assert.Equal("http://127.0.0.1:4322", node["url"]!.GetValue<string>());
            Assert.Equal("host-token", node["token"]!.GetValue<string>());
            Assert.Equal(4242, node["pid"]!.GetValue<int>());
            Assert.Equal(1700, node["updatedAt"]!.GetValue<long>());
            Assert.Empty(Directory.GetFiles(dir, "*.tmp-*"));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { /* 测试清理 */ }
        }
    }
}
