using System.IO.Pipes;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core.Local;

namespace Coax.AcpHost;

/// <summary>
/// MCP Streamable HTTP 监听（2026-12-08 内存对照 §4-10）：监听器与每请求调度都在宿主进程，
/// 由命名管道把请求转发给桌面进程处理，桌面进程不再持有 <see cref="HttpListener"/>。
/// <para>
/// 请求帧：<c>{"coax":"mcp","path":...,"auth":...,"accept":...,"body":"..."}</c>；
/// 应答帧：<c>{"coax":"mcp.result","status":200,"sse":false,"body":"..."}</c>。
/// </para>
/// </summary>
internal static class McpRelay
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    // P1-2：请求帧内嵌原始 HTTP body；默认编码器会把非 ASCII 转成 \uXXXX（6 字符），
    // 32 KiB 中文正文会放大到约 192 KiB 字符并撞桌面 64 KiB 帧上限。本地管道用 UTF-8 明文即可。
    private static readonly JsonSerializerOptions PipeRequestJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>会话 ID 登记表（B1-3 / S-06）：随机 ID + 30 分钟空闲 TTL。</summary>
    internal static McpSessionRegistry Sessions { get; } = new();

    public static async Task RunAsync(int port, string pipeName, string token,
        CancellationToken ct, bool allowForwardedLoopbackPort = false)
    {
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        Console.Error.WriteLine($"[mcp] listen 127.0.0.1:{port} pipe={pipeName}");
        using var stopRegistration = ct.Register(() =>
        {
            try { listener.Stop(); } catch (Exception) { /* 已停止 */ }
        });
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await listener.GetContextAsync().ConfigureAwait(false); }
            catch (Exception) { return; }

            _ = Task.Run(async () =>
            {
                try
                {
                    await HandleAsync(ctx, pipeName, token, port, ct, allowForwardedLoopbackPort)
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("[mcp] request failed: " + ex.Message);
                    try { ctx.Response.Abort(); } catch (Exception) { /* 客户端已断开 */ }
                }
            }, CancellationToken.None);
        }
    }

    private static async Task HandleAsync(HttpListenerContext ctx, string pipeName, string token,
        int port, CancellationToken ct, bool allowForwardedLoopbackPort)
    {
        // B1-1 / S-07：回环 HTTP 前端校验 Host / Origin（Origin 缺失放行），不通过 403。
        // SSH 反向转发模式允许远端分配端口的回环 Host / Origin（见 LocalEndpointPolicy.HostAllowed）。
        if (!LocalEndpointPolicy.HeadersAllowed(
                ctx.Request.Headers["Host"], ctx.Request.Headers["Origin"], port,
                allowForwardedLoopbackPort))
        {
            await ReplyJsonAsync(ctx, 403, new JsonObject { ["error"] = "forbidden" }, null)
                .ConfigureAwait(false);
            return;
        }

        var path = (ctx.Request.Url?.AbsolutePath ?? "/").TrimEnd('/');
        if (path.Length == 0) path = "/";

        if (path is "/health" or "/")
        {
            // 最小存活应答：只回 ok:true（外部契约要求 200 + ok:true，不加鉴权；pid / endpoints 不下发）。
            // B1-3 / S-06：/health 与 / 不带 Mcp-Session-Id。
            await ReplyJsonAsync(ctx, 200, LocalEndpointPolicy.HealthPayload(), null).ConfigureAwait(false);
            return;
        }

        var auth = ctx.Request.Headers["Authorization"];
        if (!Authorized(auth, token))
        {
            await ReplyJsonAsync(ctx, 401, new JsonObject { ["error"] = "unauthorized" }, null)
                .ConfigureAwait(false);
            return;
        }

        // P2-6：DELETE 显式结束会话（对齐 ChatACP streamableHttp.ts）；GET / 其他方法 405 + Allow。
        var method = ctx.Request.HttpMethod ?? "POST";
        if (string.Equals(method, "DELETE", StringComparison.OrdinalIgnoreCase))
        {
            Sessions.Remove(ctx.Request.Headers["Mcp-Session-Id"]);
            await ReplyJsonAsync(ctx, 200, new JsonObject { ["ok"] = true }, null).ConfigureAwait(false);
            return;
        }
        if (!string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Response.Headers["Allow"] = "POST, DELETE";
            await ReplyJsonAsync(ctx, 405, new JsonObject { ["error"] = "method-not-allowed" }, null)
                .ConfigureAwait(false);
            return;
        }

        // B1-3 / S-06：随机会话 ID + TTL；未知 / 过期 ID 平滑换发新 ID，不中断既有客户端。
        var sessionId = Sessions.TouchOrIssue(ctx.Request.Headers["Mcp-Session-Id"]);
        // P2-1 / P1-2：Content-Length 预检按字节（MaxMcpBodyBytes = 字符上限 × 3），
        // 实际上限由有界读取按 UTF-8 解码后的字符数裁决（MaxMcpBodyChars）。
        if (ctx.Request.ContentLength64 > LocalEndpointPolicy.MaxMcpBodyBytes)
        {
            await ReplyJsonAsync(ctx, 413, new JsonObject { ["error"] = "payload-too-large" }, sessionId)
                .ConfigureAwait(false);
            return;
        }
        var (boundedBody, exceeded) = await LocalEndpointPolicy.ReadBoundedTextAsync(
            ctx.Request.InputStream, LocalEndpointPolicy.MaxMcpBodyChars, ct).ConfigureAwait(false);
        if (exceeded)
        {
            // P2-1：请求体超过 MCP 上限（32 KiB 字符），立即 413 不再读取。
            await ReplyJsonAsync(ctx, 413, new JsonObject { ["error"] = "payload-too-large" }, sessionId)
                .ConfigureAwait(false);
            return;
        }
        var body = boundedBody ?? "";

        var accept = ctx.Request.Headers["Accept"] ?? "";
        int status;
        JsonNode? payload;
        bool sse;
        if (string.Equals(path, CuaSession.Path, StringComparison.OrdinalIgnoreCase))
            (status, payload, sse) = await HandleCuaBodyAsync(body, pipeName, token, accept, ct).ConfigureAwait(false);
        else
            (status, payload, sse) = await ForwardAsync(pipeName, path, auth ?? "", accept, body, ct)
                .ConfigureAwait(false);

        if (payload is null)
        {
            ctx.Response.StatusCode = status;
            ctx.Response.Headers["Mcp-Session-Id"] = sessionId;
            ctx.Response.Close();
            return;
        }
        if (sse) await ReplySseAsync(ctx, payload, sessionId).ConfigureAwait(false);
        else await ReplyJsonAsync(ctx, status, payload, sessionId).ConfigureAwait(false);
    }

    private static async Task<(int Status, JsonNode? Payload, bool Sse)> HandleCuaBodyAsync(
        string body, string pipeName, string token, string accept, CancellationToken ct)
    {
        JsonNode? parsed;
        try { parsed = JsonNode.Parse(body); }
        catch (Exception)
        {
            return (400, new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = null,
                ["error"] = new JsonObject { ["code"] = -32700, ["message"] = "parse error" },
            }, false);
        }

        JsonNode? response;
        if (parsed is JsonArray batch)
        {
            var results = new JsonArray();
            foreach (var item in batch)
            {
                if (item is not JsonObject message) continue;
                if (await CuaSession.HandleMessageAsync(message, pipeName, token, ct).ConfigureAwait(false) is { } r)
                    results.Add(r);
            }
            response = results.Count == 0 ? null : results;
        }
        else if (parsed is JsonObject single)
        {
            response = await CuaSession.HandleMessageAsync(single, pipeName, token, ct).ConfigureAwait(false);
        }
        else
        {
            return (400, new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = null,
                ["error"] = new JsonObject { ["code"] = -32600, ["message"] = "invalid request" },
            }, false);
        }

        if (response is null) return (202, null, false);
        return (200, response, WantsSse(accept));
    }

    private static async Task<(int Status, JsonNode? Payload, bool Sse)> ForwardAsync(
        string pipeName, string path, string auth, string accept, string body, CancellationToken ct)
    {
        try
        {
            await using var client = new NamedPipeClientStream(".", pipeName,
                PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(2000, ct).ConfigureAwait(false);
            using var reader = new StreamReader(client, Utf8NoBom,
                detectEncodingFromByteOrderMarks: false, bufferSize: 64 * 1024, leaveOpen: true);
            using var writer = new StreamWriter(client, Utf8NoBom, bufferSize: 64 * 1024, leaveOpen: true)
            {
                AutoFlush = true,
                NewLine = "\n",
            };
            var request = new JsonObject
            {
                ["coax"] = "mcp",
                ["path"] = path,
                ["auth"] = auth,
                ["accept"] = accept,
                ["body"] = body,
            };
            await writer.WriteLineAsync(request.ToJsonString(PipeRequestJson)).ConfigureAwait(false);
            var reply = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (reply is null)
            {
                // P2-1：管道无应答（含桌面侧超长帧断开）回 JSON-RPC 错误帧，不再 503 空体。
                return (503, BuildErrorFrame("desktop pipe unavailable"), false);
            }
            var node = JsonNode.Parse(reply) as JsonObject;
            var status = (int?)node?["status"] ?? 503;
            var sse = (bool?)node?["sse"] ?? false;
            var payloadText = (string?)node?["body"];
            return (status, payloadText is null ? null : JsonNode.Parse(payloadText), sse);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[mcp] pipe forward failed: " + ex.Message);
            return (503, BuildErrorFrame("desktop pipe unavailable: " + ex.Message), false);
        }
    }

    internal static JsonObject BuildErrorFrame(string message, int code = -32603) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = null,
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
    };

    private static bool WantsSse(string accept) =>
        accept.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase) &&
        !accept.Contains("application/json", StringComparison.OrdinalIgnoreCase);

    private static bool Authorized(string? header, string token)
    {
        if (string.IsNullOrEmpty(header)) return false;
        const string prefix = "Bearer ";
        return header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
               LocalMcpTokens.IsAuthorized(header[prefix.Length..].Trim(), token);
    }

    private static async Task ReplyJsonAsync(HttpListenerContext ctx, int status, JsonNode payload,
        string? sessionId)
    {
        var bytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        if (sessionId is not null) ctx.Response.Headers["Mcp-Session-Id"] = sessionId;
        ctx.Response.ContentLength64 = bytes.Length;
        try
        {
            await ctx.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
            await ctx.Response.OutputStream.FlushAsync().ConfigureAwait(false);
        }
        catch (Exception) { /* 客户端断开 */ }
        finally { ctx.Response.Close(); }
    }

    private static async Task ReplySseAsync(HttpListenerContext ctx, JsonNode payload, string? sessionId)
    {
        var text = "event: message\ndata: " + payload.ToJsonString() + "\n\n";
        var bytes = Encoding.UTF8.GetBytes(text);
        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = "text/event-stream; charset=utf-8";
        ctx.Response.Headers["Cache-Control"] = "no-cache";
        if (sessionId is not null) ctx.Response.Headers["Mcp-Session-Id"] = sessionId;
        try
        {
            await ctx.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
            await ctx.Response.OutputStream.FlushAsync().ConfigureAwait(false);
        }
        catch (Exception) { /* 客户端断开 */ }
        finally { ctx.Response.Close(); }
    }
}
