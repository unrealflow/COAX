using System;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ChatACP.WorkerServer.Core.Local;
using Coax.AcpHost;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// B1-C 残留 P2（MCP）：DELETE / 405 路由（P2-6）、HTTP 上限与管道帧同源（P2-1）、
/// 管道无应答 / 超长帧时的 JSON-RPC 错误帧。
/// </summary>
public sealed class B1cMcpRelayTests
{
    private enum PipeMode
    {
        Normal,
        CloseWithoutReply,
    }

    private sealed class PipeCapture
    {
        public string? LastLine { get; set; }
        public string? LastBody { get; set; }
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static async Task WaitHealthyAsync(int port)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(1) };
        var deadline = Environment.TickCount64 + 5000;
        while (Environment.TickCount64 < deadline)
        {
            try
            {
                using var resp = await http.GetAsync($"http://127.0.0.1:{port}/health").ConfigureAwait(false);
                if ((int)resp.StatusCode == 200) return;
            }
            catch (Exception)
            {
                // 监听器还没起来
            }
            await Task.Delay(50).ConfigureAwait(false);
        }
        throw new TimeoutException("MCP relay did not start");
    }

    private static async Task PipeLoopAsync(string pipeName, PipeMode mode, CancellationToken ct,
        PipeCapture? capture = null)
    {
        while (!ct.IsCancellationRequested)
        {
            using var server = LocalEndpointPolicy.CreateUserPipe(pipeName, PipeDirection.InOut, 1);
            try
            {
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
            }
            catch (Exception)
            {
                return;
            }
            try
            {
                using var reader = new StreamReader(server, new UTF8Encoding(false),
                    detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null) continue;
                if (capture is not null)
                {
                    capture.LastLine = line;
                    capture.LastBody = (string?)JsonNode.Parse(line)?["body"];
                }
                if (mode == PipeMode.CloseWithoutReply) continue; // using 退出即关闭连接
                var body = new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = 1,
                    ["result"] = new JsonObject { ["ok"] = true },
                };
                var reply = new JsonObject
                {
                    ["coax"] = "mcp.result",
                    ["status"] = 200,
                    ["sse"] = false,
                    ["body"] = body.ToJsonString(),
                };
                var bytes = Encoding.UTF8.GetBytes(reply.ToJsonString() + "\n");
                await server.WriteAsync(bytes, ct).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 客户端断开 / 取消
            }
        }
    }

    private sealed class Harness : IAsyncDisposable
    {
        public required int Port { get; init; }
        public required string Token { get; init; }
        public required HttpClient Http { get; init; }
        public required CancellationTokenSource ReplyCts { get; init; }
        public required CancellationTokenSource RelayCts { get; init; }
        public required Task PipeLoop { get; init; }
        public required Task RelayTask { get; init; }
        public required PipeCapture Capture { get; init; }

        public async ValueTask DisposeAsync()
        {
            ReplyCts.Cancel();
            RelayCts.Cancel();
            try { await RelayTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch (Exception) { /* 停止超时 / 取消 */ }
            try { await PipeLoop.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch (Exception) { /* 停止超时 / 取消 */ }
            Http.Dispose();
            ReplyCts.Dispose();
            RelayCts.Dispose();
        }
    }

    private static async Task<Harness> StartAsync(PipeMode mode)
    {
        var port = FreePort();
        var token = "tok-" + Guid.NewGuid().ToString("N");
        var pipeName = "coax-mcp-relay-" + Guid.NewGuid().ToString("N");
        var replyCts = new CancellationTokenSource();
        var relayCts = new CancellationTokenSource();
        var capture = new PipeCapture();
        var pipeLoop = Task.Run(() => PipeLoopAsync(pipeName, mode, replyCts.Token, capture));
        var relayTask = Task.Run(() => McpRelay.RunAsync(port, pipeName, token, relayCts.Token));
        await WaitHealthyAsync(port).ConfigureAwait(false);
        var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(10) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return new Harness
        {
            Port = port,
            Token = token,
            Http = http,
            ReplyCts = replyCts,
            RelayCts = relayCts,
            PipeLoop = pipeLoop,
            RelayTask = relayTask,
            Capture = capture,
        };
    }

    private static StringContent JsonContent(string json) =>
        new(json, Encoding.UTF8, "application/json");

    [Fact]
    public async Task Post_Issues_Session_And_Delete_Removes_It_Without_New_Id()
    {
        await using var h = await StartAsync(PipeMode.Normal);
        const string body = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}";

        using (var post = await h.Http.PostAsync(McpPath, JsonContent(body)))
        {
            Assert.Equal(200, (int)post.StatusCode);
            var sessionId = post.Headers.GetValues("Mcp-Session-Id").FirstOrDefault();
            Assert.NotNull(sessionId);
            Assert.StartsWith("coax-", sessionId!);
            Assert.True(McpRelay.Sessions.IsActive(sessionId));
            var payload = JsonNode.Parse(await post.Content.ReadAsStringAsync())!.AsObject();
            Assert.True(payload["result"]!["ok"]!.GetValue<bool>());

            using var delete = new HttpRequestMessage(HttpMethod.Delete, McpPath);
            delete.Headers.Add("Mcp-Session-Id", sessionId);
            using var deleted = await h.Http.SendAsync(delete);
            Assert.Equal(200, (int)deleted.StatusCode);
            Assert.False(deleted.Headers.Contains("Mcp-Session-Id"));
            var deleteBody = JsonNode.Parse(await deleted.Content.ReadAsStringAsync())!.AsObject();
            Assert.True(deleteBody["ok"]!.GetValue<bool>());
            Assert.False(McpRelay.Sessions.IsActive(sessionId));

            // 已删除的 ID 再来 POST：换发新的会话 ID。
            using var again = new HttpRequestMessage(HttpMethod.Post, McpPath) { Content = JsonContent(body) };
            again.Headers.Add("Mcp-Session-Id", sessionId);
            using var againResp = await h.Http.SendAsync(again);
            Assert.Equal(200, (int)againResp.StatusCode);
            var newId = againResp.Headers.GetValues("Mcp-Session-Id").FirstOrDefault();
            Assert.NotNull(newId);
            Assert.NotEqual(sessionId, newId);
        }
    }

    [Fact]
    public async Task Delete_Without_Session_Header_Returns_Ok()
    {
        await using var h = await StartAsync(PipeMode.Normal);
        using var delete = new HttpRequestMessage(HttpMethod.Delete, McpPath);
        using var resp = await h.Http.SendAsync(delete);
        Assert.Equal(200, (int)resp.StatusCode);
        Assert.False(resp.Headers.Contains("Mcp-Session-Id"));
        var body = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!.AsObject();
        Assert.True(body["ok"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Get_And_Unknown_Methods_Return_405_With_Allow()
    {
        await using var h = await StartAsync(PipeMode.Normal);
        using (var get = await h.Http.GetAsync(McpPath))
        {
            Assert.Equal(405, (int)get.StatusCode);
            Assert.Contains("POST", get.Content.Headers.Allow);
            Assert.Contains("DELETE", get.Content.Headers.Allow);
            var body = JsonNode.Parse(await get.Content.ReadAsStringAsync())!.AsObject();
            Assert.Equal("method-not-allowed", body["error"]!.GetValue<string>());
        }
        using (var put = await h.Http.PutAsync(McpPath, JsonContent("{}")))
        {
            Assert.Equal(405, (int)put.StatusCode);
            Assert.Contains("POST", put.Content.Headers.Allow);
            Assert.Contains("DELETE", put.Content.Headers.Allow);
        }
    }

    [Fact]
    public async Task Post_Over_Mcp_Body_Limit_Returns_413()
    {
        await using var h = await StartAsync(PipeMode.Normal);
        var tooLarge = new string('a', LocalEndpointPolicy.MaxMcpBodyChars + 1);
        using var resp = await h.Http.PostAsync(McpPath, new StringContent(tooLarge, Encoding.UTF8, "application/json"));
        Assert.Equal(413, (int)resp.StatusCode);
        Assert.Contains("payload-too-large", await resp.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Post_Over_Mcp_Byte_Precheck_Limit_Returns_413()
    {
        await using var h = await StartAsync(PipeMode.Normal);
        var tooLarge = new string('a', LocalEndpointPolicy.MaxMcpBodyBytes + 1);
        using var resp = await h.Http.PostAsync(McpPath, new StringContent(tooLarge, Encoding.UTF8, "application/json"));
        Assert.Equal(413, (int)resp.StatusCode);
        Assert.Contains("payload-too-large", await resp.Content.ReadAsStringAsync());
        Assert.Null(h.Capture.LastLine);
    }

    [Fact]
    public async Task Post_NonAscii_Body_Under_Char_Limit_Passes_Byte_Precheck_And_Pipe_Frame_Limit()
    {
        await using var h = await StartAsync(PipeMode.Normal);
        // 中文 3 字节 / 字符：正文 11.5k 字符、约 34.5 KiB 字节，旧实现按 32 KiB 字符常量比字节会提前 413。
        var body = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\",\"params\":\"" +
                   new string('中', 11_500) + "\"}";
        Assert.True(Encoding.UTF8.GetByteCount(body) > LocalEndpointPolicy.MaxMcpBodyChars);
        Assert.True(Encoding.UTF8.GetByteCount(body) <= LocalEndpointPolicy.MaxMcpBodyBytes);
        Assert.True(body.Length < LocalEndpointPolicy.MaxMcpBodyChars);

        using var resp = await h.Http.PostAsync(McpPath, JsonContent(body));
        Assert.Equal(200, (int)resp.StatusCode);
        Assert.Equal(body, h.Capture.LastBody);
        // 请求帧用非转义 Unicode JSON：11.5k 中文字符不会放大成 6 倍 \uXXXX，保持在桌面 64 KiB 单行帧内。
        Assert.NotNull(h.Capture.LastLine);
        Assert.True(h.Capture.LastLine!.Length <= 64 * 1024,
            $"pipe request line too long: {h.Capture.LastLine.Length}");
        Assert.Contains("中", h.Capture.LastLine);
    }

    [Fact]
    public async Task Pipe_Without_Reply_Returns_503_JsonRpc_Error_Frame()
    {
        await using var h = await StartAsync(PipeMode.CloseWithoutReply);
        using var resp = await h.Http.PostAsync(McpPath,
            JsonContent("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}"));
        Assert.Equal(503, (int)resp.StatusCode);
        var payload = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!.AsObject();
        Assert.Equal("2.0", payload["jsonrpc"]!.GetValue<string>());
        Assert.Equal(-32603, payload["error"]!["code"]!.GetValue<int>());
        Assert.Contains("desktop pipe unavailable", payload["error"]!["message"]!.GetValue<string>());
    }

    // / 是本地健康检查路径；MCP 的 POST / DELETE 用 /mcp 走转发路径。
    private const string McpPath = "/mcp";
}
