using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Coax.Desktop.Tests.Superagent;

/// <summary>
/// 本地假 Anthropic Messages Provider：按“精确前缀”模拟 prompt cache，
/// 并把每次请求的 system / tools / messages 规范化为稳定文本后计算最长公共前缀。
/// <para>
/// cache_read = 与上一条请求共享的前缀（按字符数 / 4 折算 token），
/// input = 本次新增部分。Super agent 与 Grok Build 各自独立命名空间，互不污染。
/// </para>
/// <para>
/// 回合脚本：请求里还没有 tool_result 时返回 <c>read_file</c> 的 tool_use；
/// 收到 tool_result 后返回最终文本。Grok 的 title / summary 辅助请求返回普通文本。
/// </para>
/// </summary>
internal sealed class FakeAnthropicProvider : IDisposable
{
    private readonly HttpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private readonly object _gate = new();
    private readonly Dictionary<string, List<string>> _prefixes = new(StringComparer.Ordinal);
    private readonly List<FakeRequest> _requests = [];
    private bool _measuring;
    private readonly string _baseUrl;
    private int _toolCallSeq;

    public FakeAnthropicProvider()
    {
        Exception? last = null;
        for (var attempt = 0; attempt < 12; attempt++)
        {
            var port = Random.Shared.Next(20000, 45000);
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            try
            {
                listener.Start();
                _listener = listener;
                _baseUrl = $"http://127.0.0.1:{port}";
                _loop = Task.Run(AcceptLoopAsync);
                return;
            }
            catch (Exception ex) when (ex is HttpListenerException or IOException)
            {
                last = ex;
                listener.Close();
            }
        }
        throw new InvalidOperationException("无法启动本地假 Provider 端口", last);
    }

    public string BaseUrl => _baseUrl;

    public IReadOnlyList<FakeRequest> Requests
    {
        get { lock (_gate) return _requests.ToArray(); }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _requests.Clear();
            _prefixes.Clear();
            _measuring = false;
        }
    }

    /// <summary>只标记之后的请求为测量窗口；缓存前缀保留，避免把预热请求算进命中率。</summary>
    public void BeginMeasurement()
    {
        lock (_gate) _measuring = true;
    }

    /// <summary>只统计测量窗口内的主对话请求：带工具定义、路径以 /v1/messages 结尾。</summary>
    public IReadOnlyList<FakeRequest> ConversationRequests(string ns) =>
        Requests.Where(r => r.Measured && r.Namespace == ns && r.ToolCount > 0 &&
                            r.Path.EndsWith("/v1/messages", StringComparison.Ordinal))
            .ToArray();

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                break;
            }

            try
            {
                await HandleAsync(context).ConfigureAwait(false);
            }
            catch (Exception)
            {
                try
                {
                    context.Response.StatusCode = 500;
                    context.Response.OutputStream.Close();
                }
                catch (Exception) { /* 连接已断 */ }
            }
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        var request = context.Request;
        var response = context.Response;
        var path = request.Url?.AbsolutePath ?? "/";

        if (request.HttpMethod != "POST")
        {
            if (path.EndsWith("/models", StringComparison.Ordinal))
            {
                WriteJson(response, new
                {
                    @object = "list",
                    data = new object[]
                    {
                        new { id = "fake-model", @object = "model", created = 0, owned_by = "fake" },
                        new { id = "fake-test", @object = "model", created = 0, owned_by = "fake" },
                    },
                });
            }
            else
            {
                WriteText(response, "ok");
            }
            return;
        }

        string body;
        using (var reader = new StreamReader(request.InputStream, Encoding.UTF8))
            body = await reader.ReadToEndAsync().ConfigureAwait(false);

        if (path.EndsWith("/responses", StringComparison.Ordinal))
        {
            // Grok 的会话标题 / 摘要辅助请求；返回一个合法的 Responses 结果即可。
            WriteJson(response, new
            {
                id = "resp_fake",
                @object = "response",
                created_at = 0,
                status = "completed",
                model = "fake-model",
                output = new object[]
                {
                    new
                    {
                        type = "message",
                        id = "msg_fake",
                        status = "completed",
                        role = "assistant",
                        content = new object[]
                        {
                            new { type = "output_text", text = "Fake session", annotations = Array.Empty<object>() },
                        },
                    },
                },
                usage = new { input_tokens = 1, output_tokens = 1, total_tokens = 2 },
            });
            return;
        }

        if (!path.EndsWith("/messages", StringComparison.Ordinal))
        {
            WriteText(response, "ok");
            return;
        }

        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        var ns = NamespaceOf(path);
        var canonical = Canonical(root);
        int cachedChars;
        lock (_gate)
        {
            if (!_prefixes.TryGetValue(ns, out var seen))
            {
                seen = [];
                _prefixes[ns] = seen;
            }
            // 真实缓存保留多条前缀（标题 / 摘要请求也会写一条），命中取与任一条的最长公共前缀。
            cachedChars = 0;
            foreach (var previous in seen)
                cachedChars = Math.Max(cachedChars, LongestCommonPrefix(previous, canonical));
            seen.Add(canonical);
            if (seen.Count > 128) seen.RemoveAt(0);
        }

        var promptTokens = Tokens(canonical.Length);
        var cachedTokens = Math.Min(promptTokens, Tokens(cachedChars));
        var inputTokens = Math.Max(0, promptTokens - cachedTokens);
        var hasTools = root.TryGetProperty("tools", out var tools) && tools.ValueKind == JsonValueKind.Array &&
                       tools.GetArrayLength() > 0;
        var toolCount = hasTools ? tools.GetArrayLength() : 0;
        var cacheBlocks = CountCacheBlocks(root);
        lock (_gate)
        {
            _requests.Add(new FakeRequest(ns, path, hasTools, toolCount, cacheBlocks,
                promptTokens, cachedTokens, canonical, _measuring));
        }

        var stream = root.TryGetProperty("stream", out var streamNode) && streamNode.ValueKind == JsonValueKind.True;
        var lastHasToolResult = LastMessageHasToolResult(root);
        var readFile = hasTools ? FindTool(tools, "read_file") : null;

        if (!lastHasToolResult && readFile is { } tool)
        {
            var id = "toolu_fake_" + Interlocked.Increment(ref _toolCallSeq);
            var input = BuildReadFileInput(tool);
            if (stream)
                WriteToolUseSse(response, id, "read_file", input, inputTokens, cachedTokens);
            else
                WriteToolUseJson(response, id, "read_file", input, inputTokens, cachedTokens);
            return;
        }

        var text = "第 " + CountAssistantTurns(root) + " 回合完成";
        if (stream)
            WriteTextSse(response, text, inputTokens, cachedTokens);
        else
            WriteTextJson(response, text, inputTokens, cachedTokens);
    }

    private static string NamespaceOf(string path)
    {
        var index = path.LastIndexOf("/v1/messages", StringComparison.Ordinal);
        if (index <= 0) return "default";
        return path[1..index].Replace('/', '_');
    }

    private static bool LastMessageHasToolResult(JsonElement root)
    {
        if (!root.TryGetProperty("messages", out var messages) || messages.ValueKind != JsonValueKind.Array ||
            messages.GetArrayLength() == 0)
            return false;
        var last = messages[messages.GetArrayLength() - 1];
        if (!last.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            return false;
        foreach (var block in content.EnumerateArray())
        {
            if (block.TryGetProperty("type", out var type) && type.GetString() == "tool_result") return true;
        }
        return false;
    }

    private static int CountAssistantTurns(JsonElement root)
    {
        if (!root.TryGetProperty("messages", out var messages) || messages.ValueKind != JsonValueKind.Array) return 1;
        var turns = 0;
        foreach (var message in messages.EnumerateArray())
        {
            if (message.TryGetProperty("role", out var role) && role.GetString() == "user") turns++;
        }
        return Math.Max(1, turns);
    }

    private static JsonElement? FindTool(JsonElement tools, string name)
    {
        foreach (var tool in tools.EnumerateArray())
        {
            if (tool.TryGetProperty("name", out var value) && value.GetString() == name) return tool;
        }
        return null;
    }

    private static Dictionary<string, string> BuildReadFileInput(JsonElement tool)
    {
        var input = new Dictionary<string, string>(StringComparer.Ordinal);
        JsonElement properties = default;
        var hasProperties = false;
        if (tool.TryGetProperty("input_schema", out var schema) &&
            schema.TryGetProperty("properties", out properties) &&
            properties.ValueKind == JsonValueKind.Object)
            hasProperties = true;

        if (hasProperties && properties.TryGetProperty("target_file", out _)) input["target_file"] = "note.txt";
        else
        {
            if (hasProperties && properties.TryGetProperty("workspace", out _)) input["workspace"] = "ws";
            if (hasProperties && properties.TryGetProperty("path", out _)) input["path"] = "note.txt";
        }

        if (schema.ValueKind == JsonValueKind.Object &&
            schema.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in required.EnumerateArray())
            {
                var key = item.GetString();
                if (!string.IsNullOrWhiteSpace(key) && !input.ContainsKey(key)) input[key] = "x";
            }
        }
        return input;
    }

    private static int CountCacheBlocks(JsonElement root)
    {
        var count = 0;
        if (root.TryGetProperty("system", out var system))
        {
            if (system.ValueKind == JsonValueKind.Array)
            {
                foreach (var block in system.EnumerateArray())
                {
                    if (block.TryGetProperty("cache_control", out _)) count++;
                }
            }
        }
        if (root.TryGetProperty("messages", out var messages) && messages.ValueKind == JsonValueKind.Array)
        {
            foreach (var message in messages.EnumerateArray())
            {
                if (!message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array) continue;
                foreach (var block in content.EnumerateArray())
                {
                    if (block.TryGetProperty("cache_control", out _)) count++;
                }
            }
        }
        return count;
    }

    private static string Canonical(JsonElement root)
    {
        var builder = new StringBuilder();
        if (root.TryGetProperty("tools", out var tools) && tools.ValueKind == JsonValueKind.Array)
        {
            builder.Append("tools");
            // Grok 每次 -p 是独立进程，工具表的哈希顺序可能变化；真实会话在同一进程内稳定。
            // 按名字排序后再算前缀，避免把进程间顺序抖动误算成缓存未命中。
            foreach (var tool in tools.EnumerateArray()
                         .OrderBy(t => TextOf(t, "name"), StringComparer.Ordinal))
            {
                builder.Append('\u0001').Append(TextOf(tool, "name"));
                builder.Append('\u0001').Append(TextOf(tool, "description"));
                if (tool.TryGetProperty("input_schema", out var schema)) builder.Append('\u0001').Append(schema.GetRawText());
                if (tool.TryGetProperty("cache_control", out _)) builder.Append('\u0001').Append("cache");
            }
        }
        if (root.TryGetProperty("system", out var system)) AppendSystem(builder, system);
        if (root.TryGetProperty("messages", out var messages) && messages.ValueKind == JsonValueKind.Array)
        {
            foreach (var message in messages.EnumerateArray())
            {
                builder.Append('\u0002').Append(TextOf(message, "role"));
                if (!message.TryGetProperty("content", out var content)) continue;
                if (content.ValueKind == JsonValueKind.String)
                {
                    builder.Append('\u0003').Append(content.GetString());
                    continue;
                }
                if (content.ValueKind != JsonValueKind.Array) continue;
                foreach (var block in content.EnumerateArray()) AppendBlock(builder, block);
            }
        }
        return builder.ToString();
    }

    private static void AppendSystem(StringBuilder builder, JsonElement system)
    {
        if (system.ValueKind == JsonValueKind.String)
        {
            builder.Append('\u0004').Append(system.GetString());
            return;
        }
        if (system.ValueKind != JsonValueKind.Array) return;
        foreach (var block in system.EnumerateArray())
        {
            if (block.TryGetProperty("type", out var type) && type.GetString() == "text")
                builder.Append('\u0004').Append(TextOf(block, "text"));
        }
    }

    private static void AppendBlock(StringBuilder builder, JsonElement block)
    {
        builder.Append('\u0005').Append(TextOf(block, "type"));
        switch (TextOf(block, "type"))
        {
            case "text":
                builder.Append('\u0006').Append(TextOf(block, "text"));
                break;
            case "tool_use":
                builder.Append('\u0006').Append(TextOf(block, "id"));
                builder.Append('\u0006').Append(TextOf(block, "name"));
                if (block.TryGetProperty("input", out var input)) builder.Append('\u0006').Append(input.GetRawText());
                break;
            case "tool_result":
                builder.Append('\u0006').Append(TextOf(block, "tool_use_id"));
                if (block.TryGetProperty("content", out var content)) builder.Append('\u0006').Append(content.GetRawText());
                break;
            default:
                builder.Append('\u0006').Append(block.GetRawText());
                break;
        }
    }

    private static string TextOf(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) ? value.GetString() ?? "" : "";

    private static int LongestCommonPrefix(string a, string b)
    {
        var max = Math.Min(a.Length, b.Length);
        var i = 0;
        while (i < max && a[i] == b[i]) i++;
        return i;
    }

    /// <summary>粗粒度 token 折算：4 字符 ≈ 1 token；只用于两端同一口径的对比。</summary>
    private static int Tokens(int chars) => chars <= 0 ? 0 : (chars + 3) / 4;

    private void WriteTextJson(HttpListenerResponse response, string text, int inputTokens, int cachedTokens) =>
        WriteJson(response, MessageBody(new object[] { new { type = "text", text } }, "end_turn",
            inputTokens, cachedTokens));

    private void WriteToolUseJson(HttpListenerResponse response, string id, string name,
        Dictionary<string, string> input, int inputTokens, int cachedTokens) =>
        WriteJson(response, MessageBody(
            new object[] { new { type = "tool_use", id, name, input } },
            "tool_use", inputTokens, cachedTokens));

    private static object MessageBody(object[] content, string stopReason, int inputTokens, int cachedTokens) => new
    {
        id = "msg_fake",
        type = "message",
        role = "assistant",
        model = "fake-model",
        content,
        stop_reason = stopReason,
        stop_sequence = (string?)null,
        usage = new
        {
            input_tokens = inputTokens,
            cache_read_input_tokens = cachedTokens,
            cache_creation_input_tokens = 0,
            output_tokens = 8,
        },
    };

    private void WriteTextSse(HttpListenerResponse response, string text, int inputTokens, int cachedTokens) =>
        WriteSse(response, inputTokens, cachedTokens, writer =>
        {
            WriteEvent(writer, "content_block_start",
                new { type = "content_block_start", index = 0, content_block = new { type = "text", text = "" } });
            WriteEvent(writer, "content_block_delta",
                new { type = "content_block_delta", index = 0, delta = new { type = "text_delta", text } });
            WriteEvent(writer, "content_block_stop", new { type = "content_block_stop", index = 0 });
        }, "end_turn");

    private void WriteToolUseSse(HttpListenerResponse response, string id, string name,
        Dictionary<string, string> input, int inputTokens, int cachedTokens) =>
        WriteSse(response, inputTokens, cachedTokens, writer =>
        {
            WriteEvent(writer, "content_block_start",
                new
                {
                    type = "content_block_start",
                    index = 0,
                    content_block = new { type = "tool_use", id, name, input = new { } },
                });
            WriteEvent(writer, "content_block_delta",
                new
                {
                    type = "content_block_delta",
                    index = 0,
                    delta = new { type = "input_json_delta", partial_json = JsonSerializer.Serialize(input) },
                });
            WriteEvent(writer, "content_block_stop", new { type = "content_block_stop", index = 0 });
        }, "tool_use");

    private void WriteSse(HttpListenerResponse response, int inputTokens, int cachedTokens,
        Action<StreamWriter> writeContent, string stopReason)
    {
        response.StatusCode = 200;
        response.ContentType = "text/event-stream";
        response.AddHeader("Cache-Control", "no-cache");
        using var writer = new StreamWriter(response.OutputStream, new UTF8Encoding(false));
        writer.NewLine = "\n";
        writer.AutoFlush = true;
        WriteEvent(writer, "message_start", new
        {
            type = "message_start",
            message = new
            {
                id = "msg_fake",
                type = "message",
                role = "assistant",
                model = "fake-model",
                content = Array.Empty<object>(),
                usage = new
                {
                    input_tokens = inputTokens,
                    cache_read_input_tokens = cachedTokens,
                    cache_creation_input_tokens = 0,
                    output_tokens = 1,
                },
            },
        });
        writeContent(writer);
        WriteEvent(writer, "message_delta", new
        {
            type = "message_delta",
            delta = new { stop_reason = stopReason, stop_sequence = (string?)null },
            usage = new { output_tokens = 8 },
        });
        WriteEvent(writer, "message_stop", new { type = "message_stop" });
    }

    private static void WriteEvent(StreamWriter writer, string name, object payload)
    {
        writer.Write("event: ");
        writer.WriteLine(name);
        writer.Write("data: ");
        writer.WriteLine(JsonSerializer.Serialize(payload));
        writer.WriteLine();
    }

    private static void WriteJson(HttpListenerResponse response, object payload)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        response.StatusCode = 200;
        response.ContentType = "application/json";
        response.ContentLength64 = bytes.Length;
        response.OutputStream.Write(bytes, 0, bytes.Length);
        response.OutputStream.Close();
    }

    private static void WriteText(HttpListenerResponse response, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        response.StatusCode = 200;
        response.ContentType = "text/plain";
        response.ContentLength64 = bytes.Length;
        response.OutputStream.Write(bytes, 0, bytes.Length);
        response.OutputStream.Close();
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch (Exception) { }
        try { _listener.Stop(); } catch (Exception) { }
        try { _listener.Close(); } catch (Exception) { }
        try { _loop.Wait(2000); } catch (Exception) { }
        _cts.Dispose();
    }
}

internal sealed record FakeRequest(
    string Namespace,
    string Path,
    bool HasTools,
    int ToolCount,
    int CacheBlocks,
    int PromptTokens,
    int CachedTokens,
    string Canonical,
    bool Measured)
{
    public double HitRate => PromptTokens == 0 ? 0 : (double)CachedTokens / PromptTokens;
}
