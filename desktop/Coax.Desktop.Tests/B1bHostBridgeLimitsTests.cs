using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ChatACP.WorkerServer.Core.Local;
using Coax.Acp;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// B1-5 / S-13 与 B1-3 / S-09：宿主桥请求体 413、TODO 专用凭据只放行三个 todo 工具、
/// 正则 / glob 超时、遍历条目预算与 artifacts 有界 Top-K、MCP 管道超长帧断开。
/// </summary>
public sealed class B1bHostBridgeLimitsTests : IDisposable
{
    private readonly string _root;
    private readonly string _configPath;

    public B1bHostBridgeLimitsTests()
    {
        var id = Guid.NewGuid().ToString("N");
        _root = Path.Combine(Path.GetTempPath(), "coax-bridge-limits-" + id);
        _configPath = Path.Combine(_root, "config", "host-bridge.json");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        HostToolBridge.WalkMaxEntriesForTest = null;
        HostToolBridge.ForceEnumErrorForTest = null;
        try { Directory.Delete(_root, true); } catch (Exception) { /* 测试清理 */ }
    }

    private HostToolBridge NewBridge(
        Func<string, JsonObject, CancellationToken, Task<JsonObject>>? todo = null)
    {
        var bridge = new HostToolBridge(() => null, _root, todo: todo)
        {
            ConfigPathOverride = _configPath,
        };
        bridge.Start();
        return bridge;
    }

    private static async Task<(int Status, string Body)> PostCallAsync(HostToolBridge bridge, string token,
        string body)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        using var request = new HttpRequestMessage(HttpMethod.Post, bridge.Url + "/call")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return ((int)response.StatusCode, text);
    }

    [Fact]
    public async Task Call_Over_Body_Limit_Returns_413_And_Exact_Limit_Passes()
    {
        var reached = new List<string>();
        await using var bridge = NewBridge((name, _, _) =>
        {
            reached.Add(name);
            return Task.FromResult(new JsonObject { ["ok"] = true });
        });
        try
        {
            var prefix = "{\"name\":\"todo_complete\",\"arguments\":{\"id\":\"t1\"}}";
            var exact = prefix + new string(' ', LocalEndpointPolicy.DefaultMaxBodyChars - prefix.Length);
            Assert.Equal(LocalEndpointPolicy.DefaultMaxBodyChars, exact.Length);
            var ok = await PostCallAsync(bridge, bridge.Token, exact);
            Assert.Equal(200, ok.Status);
            Assert.Contains("todo_complete", reached);

            var tooLarge = prefix + new string(' ', LocalEndpointPolicy.DefaultMaxBodyChars - prefix.Length + 1);
            var rejected = await PostCallAsync(bridge, bridge.Token, tooLarge);
            Assert.Equal(413, rejected.Status);
            Assert.Contains("payload-too-large", rejected.Body);
            Assert.Single(reached);
        }
        finally
        {
            await bridge.StopAsync();
        }
    }

    [Fact]
    public async Task TodoToken_Allows_Only_Todo_Tools_And_General_Token_Allows_ListDir()
    {
        var seen = new List<string>();
        await using var bridge = NewBridge((name, _, _) =>
        {
            seen.Add(name);
            return Task.FromResult(new JsonObject { ["ok"] = true });
        });
        try
        {
            var denied = await PostCallAsync(bridge, bridge.TodoToken,
                "{\"name\":\"list_dir\",\"arguments\":{\"path\":\".\"}}");
            Assert.Equal(403, denied.Status);
            Assert.Contains("forbidden", denied.Body);
            Assert.Empty(seen);

            foreach (var name in (string[])["todo_complete", "todo_block", "todo_note"])
            {
                var allowed = await PostCallAsync(bridge, bridge.TodoToken,
                    "{\"name\":\"" + name + "\",\"arguments\":{\"id\":\"t1\"}}");
                Assert.Equal(200, allowed.Status);
            }
            Assert.Equal(["todo_complete", "todo_block", "todo_note"], seen);

            var general = await PostCallAsync(bridge, bridge.Token,
                "{\"name\":\"list_dir\",\"arguments\":{\"path\":\".\"}}");
            Assert.Equal(200, general.Status);
            Assert.Contains("entries", general.Body);

            var wrong = await PostCallAsync(bridge, "not-the-token",
                "{\"name\":\"todo_complete\",\"arguments\":{}}");
            Assert.Equal(401, wrong.Status);

            // TODO 专用凭据只注入进程内，不写入对外清单。
            Assert.True(File.Exists(bridge.ConfigPath));
            Assert.DoesNotContain(bridge.TodoToken, File.ReadAllText(bridge.ConfigPath));
        }
        finally
        {
            await bridge.StopAsync();
        }
    }

    [Fact]
    public void TodoTokenAllows_Covers_Only_Three_Todo_Tools()
    {
        Assert.True(HostToolBridge.TodoTokenAllows("todo_complete", todoOnly: true));
        Assert.True(HostToolBridge.TodoTokenAllows("todo_block", todoOnly: true));
        Assert.True(HostToolBridge.TodoTokenAllows("todo_note", todoOnly: true));
        Assert.False(HostToolBridge.TodoTokenAllows("list_dir", todoOnly: true));
        Assert.False(HostToolBridge.TodoTokenAllows("run_terminal", todoOnly: true));
        Assert.True(HostToolBridge.TodoTokenAllows("list_dir", todoOnly: false));
        Assert.Matches("^[0-9a-f]{64}$",
            new HostToolBridge(() => null, _root).TodoToken);
    }

    [Fact]
    public async Task Health_Is_Unaffected_By_Terminal_Snapshot_Toggle()
    {
        await using var bridge = NewBridge();
        try
        {
            bridge.TerminalSnapshotEnabled = false;
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            using var response = await http.GetAsync(bridge.Url + "/health");
            Assert.Equal(200, (int)response.StatusCode);
            Assert.Equal("{\"ok\":true}", await response.Content.ReadAsStringAsync());
        }
        finally
        {
            await bridge.StopAsync();
        }
    }

    [Fact]
    public async Task Artifacts_Returns_Bounded_TopK_In_Descending_Modified_Order()
    {
        var dir = Path.Combine(_root, "artifacts", "nested");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(_root, "artifacts", "old.txt"), "old");
        File.WriteAllText(Path.Combine(dir, "mid.txt"), "mid");
        File.WriteAllText(Path.Combine(dir, "new.txt"), "new");
        var now = DateTime.UtcNow.AddMinutes(-10);
        File.SetLastWriteTimeUtc(Path.Combine(_root, "artifacts", "old.txt"), now);
        File.SetLastWriteTimeUtc(Path.Combine(dir, "mid.txt"), now.AddMinutes(1));
        File.SetLastWriteTimeUtc(Path.Combine(dir, "new.txt"), now.AddMinutes(2));

        var bridge = new HostToolBridge(() => null, _root);
        var result = await bridge.DispatchAsync("artifacts",
            new JsonObject { ["maxResults"] = 2 }, CancellationToken.None);
        Assert.Equal(2, result["count"]!.GetValue<int>());
        var paths = result["files"]!.AsArray().Select(f => f!["path"]!.GetValue<string>()).ToList();
        Assert.Equal([Path.Combine("nested", "new.txt"), Path.Combine("nested", "mid.txt")], paths);
        Assert.Null(result["truncated"]);
    }

    [Fact]
    public async Task Artifacts_And_Search_Report_Truncated_When_Entry_Budget_Exceeded()
    {
        var dir = Path.Combine(_root, "artifacts");
        Directory.CreateDirectory(dir);
        for (var i = 0; i < 5; i++) File.WriteAllText(Path.Combine(dir, $"f{i}.txt"), "needle");
        HostToolBridge.WalkMaxEntriesForTest = 2;
        try
        {
            var bridge = new HostToolBridge(() => null, _root);
            var artifacts = await bridge.DispatchAsync("artifacts",
                new JsonObject { ["maxResults"] = 10 }, CancellationToken.None);
            Assert.True(artifacts["truncated"]!.GetValue<bool>());
            Assert.Equal(2, artifacts["count"]!.GetValue<int>());

            var search = await bridge.DispatchAsync("file_search",
                new JsonObject { ["query"] = "*", ["path"] = "." }, CancellationToken.None);
            Assert.True(search["truncated"]!.GetValue<bool>());

            var grep = await bridge.DispatchAsync("grep_search",
                new JsonObject { ["query"] = "needle", ["path"] = "." }, CancellationToken.None);
            Assert.True(grep["truncated"]!.GetValue<bool>());
        }
        finally
        {
            HostToolBridge.WalkMaxEntriesForTest = null;
        }
    }

    [Fact]
    public async Task GrepSearch_Catastrophic_Regex_Times_Out_With_Timeout_Error()
    {
        Directory.CreateDirectory(Path.Combine(_root, "sub"));
        File.WriteAllText(Path.Combine(_root, "bad.txt"), new string('a', 40) + "b");
        File.WriteAllText(Path.Combine(_root, "sub", "good.txt"), "hello needle");

        var bridge = new HostToolBridge(() => null, _root);
        var sw = Stopwatch.StartNew();
        var err = await Assert.ThrowsAsync<AcpException>(() => bridge.DispatchAsync("grep_search",
            new JsonObject { ["query"] = "^(a+)+$", ["path"] = "." }, CancellationToken.None));
        sw.Stop();
        Assert.Equal("TIMEOUT", err.Code);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(8), $"elapsed={sw.Elapsed}");
    }

    [Fact]
    public void GlobMatch_Pathological_Pattern_Times_Out_With_Timeout_Error()
    {
        var pattern = string.Join("*", Enumerable.Repeat("a", 30)) + "*b";
        var sw = Stopwatch.StartNew();
        var err = Assert.Throws<AcpException>(() => HostToolBridge.GlobMatch(pattern, new string('a', 200)));
        sw.Stop();
        Assert.Equal("TIMEOUT", err.Code);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(8), $"elapsed={sw.Elapsed}");
    }

    [Fact]
    public async Task McpBridge_Pipe_Overlong_Line_Returns_Error_Frame_And_Disconnects()
    {
        var logs = new List<string>();
        await using var bridge = new McpBridge(_root, "tok",
            (_, _, _, _) => Task.FromResult(new JsonObject()),
            (_, _, _, _) => Task.FromResult(new JsonObject()),
            (_, _, _, _) => Task.FromResult(new JsonObject()),
            (_, _, _, _) => Task.FromResult(new JsonObject()),
            message => logs.Add(message));

        var pipeName = "coax-mcp-limit-" + Guid.NewGuid().ToString("N");
        var server = LocalEndpointPolicy.CreateUserPipe(pipeName, PipeDirection.InOut, 1);
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        var wait = server.WaitForConnectionAsync();
        await client.ConnectAsync(2000).WaitAsync(TimeSpan.FromSeconds(5));
        await wait.WaitAsync(TimeSpan.FromSeconds(5));

        // ServePipeAsync 在首次 await 前会同步有界读，生产路径由 Task.Run 承载；测试同样后台启动。
        var serve = Task.Run(() => bridge.ServePipeAsync(server, CancellationToken.None));
        var replyTask = Task.Run(async () =>
        {
            using var replyReader = new StreamReader(client, Encoding.UTF8,
                detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
            return await replyReader.ReadLineAsync();
        });
        var payload = Encoding.UTF8.GetBytes(new string('a', Program.MaxForwardLineChars + 64));
        try
        {
            await client.WriteAsync(payload, 0, payload.Length).WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception)
        {
            // 服务器在超限时停止读取并回错误帧，写入端可能看到管道已关闭。
        }
        var replyLine = await replyTask.WaitAsync(TimeSpan.FromSeconds(8));
        await serve.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.Contains(logs, l => l.Contains("长度上限"));
        Assert.NotNull(replyLine);
        var reply = JsonNode.Parse(replyLine!)!.AsObject();
        Assert.Equal(413, reply["status"]!.GetValue<int>());
        var body = reply["body"]!.GetValue<string>();
        Assert.Contains("-32603", body);
        Assert.Contains("pipe frame limit", body);
    }

    [Fact]
    public async Task Walk_Depth_Limit_Is_Reported_By_Search_And_Artifacts()
    {
        // 深度 > 12 的目录树：file_search / grep_search / artifacts 都标注 truncated + truncatedReason=depth。
        var dir = Path.Combine(_root, "artifacts", "deep");
        Directory.CreateDirectory(dir);
        for (var i = 0; i <= 14; i++)
        {
            dir = Path.Combine(dir, "d" + i);
            Directory.CreateDirectory(dir);
        }
        File.WriteAllText(Path.Combine(dir, "needle.txt"), "needle");
        var bridge = new HostToolBridge(() => null, _root);

        var search = await bridge.DispatchAsync("file_search",
            new JsonObject { ["query"] = "*", ["path"] = "." }, CancellationToken.None);
        Assert.True(search["truncated"]!.GetValue<bool>());
        Assert.Equal("depth", search["truncatedReason"]!.GetValue<string>());

        var grep = await bridge.DispatchAsync("grep_search",
            new JsonObject { ["query"] = "needle", ["path"] = "." }, CancellationToken.None);
        Assert.True(grep["truncated"]!.GetValue<bool>());
        Assert.Equal("depth", grep["truncatedReason"]!.GetValue<string>());

        var artifacts = await bridge.DispatchAsync("artifacts",
            new JsonObject { ["maxResults"] = 10 }, CancellationToken.None);
        Assert.True(artifacts["truncated"]!.GetValue<bool>());
        Assert.Equal("depth", artifacts["truncatedReason"]!.GetValue<string>());
        Assert.Equal("depth", search["truncatedReason"]!.GetValue<string>());
    }

    [Fact]
    public async Task Walk_Enumeration_Errors_Set_Truncated_And_EnumErrors()
    {
        var artifactsRoot = Path.Combine(_root, "artifacts");
        var blocked = Path.Combine(artifactsRoot, "blocked");
        Directory.CreateDirectory(blocked);
        File.WriteAllText(Path.Combine(blocked, "hidden-needle.txt"), "needle");
        File.WriteAllText(Path.Combine(artifactsRoot, "top-needle.txt"), "needle");
        HostToolBridge.ForceEnumErrorForTest = (path, dirsOnly) =>
            !dirsOnly && string.Equals(Path.GetFileName(path), "blocked", StringComparison.OrdinalIgnoreCase);
        try
        {
            var bridge = new HostToolBridge(() => null, _root);

            var search = await bridge.DispatchAsync("file_search",
                new JsonObject { ["query"] = "*", ["path"] = "." }, CancellationToken.None);
            Assert.True(search["truncated"]!.GetValue<bool>());
            Assert.Equal("enum", search["truncatedReason"]!.GetValue<string>());
            Assert.True(search["enumErrors"]!.GetValue<int>() >= 1);
            Assert.Contains(search["matches"]!.AsArray(),
                m => m!.GetValue<string>() == Path.Combine(artifactsRoot, "top-needle.txt"));

            var grep = await bridge.DispatchAsync("grep_search",
                new JsonObject { ["query"] = "needle", ["path"] = "." }, CancellationToken.None);
            Assert.True(grep["truncated"]!.GetValue<bool>());
            Assert.Equal("enum", grep["truncatedReason"]!.GetValue<string>());
            Assert.True(grep["enumErrors"]!.GetValue<int>() >= 1);

            var artifacts = await bridge.DispatchAsync("artifacts",
                new JsonObject { ["maxResults"] = 10 }, CancellationToken.None);
            Assert.True(artifacts["truncated"]!.GetValue<bool>());
            Assert.Equal("enum", artifacts["truncatedReason"]!.GetValue<string>());
            Assert.True(artifacts["enumErrors"]!.GetValue<int>() >= 1);
        }
        finally
        {
            HostToolBridge.ForceEnumErrorForTest = null;
        }
    }
}
