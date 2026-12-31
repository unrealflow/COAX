using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Coax.MailService;

/// <summary>
/// MCP stdio 服务端：行分隔 JSON-RPC。协议基线 2025-11-25，握手兼容 2025-06-18。
/// <para>
/// 只实现工具面（tools/list、tools/call）与生命周期方法；资源 / 提示留到后续阶段。
/// 服务不主动发起回合：邮件事件由后续阶段的 <c>mail_events_next</c> 长轮询暴露。
/// </para>
/// </summary>
internal sealed class McpStdioServer
{
    internal static readonly string[] SupportedVersions = ["2025-11-25", "2025-06-18"];
    private const string ServerName = "coax-mail";
    private const string ServerVersion = "1.0.0";

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly MailTools _tools;
    private readonly ServiceHost _host;
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    public McpStdioServer(MailTools tools, ServiceHost host)
    {
        _tools = tools;
        _host = host;
    }

    public async Task RunAsync(CancellationToken stop)
    {
        using var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        using var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false))
        {
            AutoFlush = true,
            NewLine = "\n",
        };
        // 在途 tools/call：关闭读循环时先取消它们再等收尾，避免长轮询拖住退出。
        var inflight = new List<Task>();
        using var drain = CancellationTokenSource.CreateLinkedTokenSource(stop);

        while (!stop.IsCancellationRequested)
        {
            string? line;
            try
            {
                line = await stdin.ReadLineAsync(stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            if (line is null) break;
            if (line.Length == 0) continue;

            JsonNode? node;
            try
            {
                node = JsonNode.Parse(line);
            }
            catch (Exception)
            {
                await WriteAsync(stdout, Error(null, -32700, "parse error")).ConfigureAwait(false);
                continue;
            }
            if (node is JsonArray)
            {
                // 2025-06-18 起 JSON-RPC 批量已从 MCP 移除。
                await WriteAsync(stdout, Error(null, -32600, "batch not supported")).ConfigureAwait(false);
                continue;
            }
            if (node is not JsonObject message)
            {
                await WriteAsync(stdout, Error(null, -32600, "invalid request")).ConfigureAwait(false);
                continue;
            }

            if (IsToolCall(message))
            {
                // 长轮询（mail_events_next）不能挡住同一连接上的其他调用：tools/call 并发执行，写回由 gate 串行。
                inflight.Add(Task.Run(() => DispatchAndWriteAsync(message, stdout, drain.Token), CancellationToken.None));
                continue;
            }

            JsonObject? response;
            try
            {
                response = await DispatchAsync(message, drain.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await WriteAsync(stdout, Error(IdOf(message), -32800, "cancelled")).ConfigureAwait(false);
                continue;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("coax-mail: 请求失败：" + ex.GetType().Name + ": " + ex.Message);
                await WriteAsync(stdout, Error(IdOf(message), -32603, "internal error")).ConfigureAwait(false);
                continue;
            }
            if (response is not null) await WriteAsync(stdout, response).ConfigureAwait(false);
        }

        drain.Cancel();
        try
        {
            await Task.WhenAll(inflight).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 已收尾：stdout 马上关闭，剩余写失败由 WriteAsync 吞掉。
        }
    }

    internal static string NegotiateVersion(string? requested) =>
        requested is { Length: > 0 } && SupportedVersions.Contains(requested) ? requested : SupportedVersions[0];

    private async Task<JsonObject?> DispatchAsync(JsonObject message, CancellationToken ct)
    {
        var method = message["method"]?.GetValue<string>() ?? "";
        var id = message["id"]?.DeepClone();
        var parms = message["params"] as JsonObject ?? [];

        switch (method)
        {
            case "initialize":
                return Result(id, new JsonObject
                {
                    ["protocolVersion"] = NegotiateVersion(parms["protocolVersion"]?.GetValue<string>()),
                    ["capabilities"] = new JsonObject
                    {
                        ["tools"] = new JsonObject { ["listChanged"] = false },
                        ["logging"] = new JsonObject(),
                    },
                    ["serverInfo"] = new JsonObject
                    {
                        ["name"] = ServerName,
                        ["version"] = ServerVersion,
                    },
                    ["instructions"] = "COAX 邮箱服务：账户 / 规则 / 收信浏览 / 发信。凭据由 DPAPI 加密存储，读取只返回掩码。",
                });

            case "notifications/initialized":
            case "notifications/cancelled":
            case "notifications/progress":
                return null;

            case "ping":
                return Result(id, new JsonObject());

            case "tools/list":
            {
                var array = new JsonArray();
                foreach (var definition in _tools.Definitions()) array.Add((JsonNode)definition);
                return Result(id, new JsonObject { ["tools"] = array });
            }

            case "tools/call":
            {
                if (id is null) return null; // 通知形态的 tools/call 不产生应答
                var name = parms["name"]?.GetValue<string>() ?? "";
                var arguments = parms["arguments"] as JsonObject ?? new JsonObject();
                var outcome = await _tools.CallAsync(name, arguments, ct).ConfigureAwait(false);
                var payload = new JsonObject
                {
                    ["content"] = new JsonArray(new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = outcome.Text,
                    }),
                };
                if (outcome.Data is not null) payload["structuredContent"] = outcome.Data;
                if (outcome.IsError) payload["isError"] = true;
                return Result(id, payload);
            }

            default:
                return Error(id, -32601, "method not found: " + method);
        }
    }

    private static JsonNode? IdOf(JsonObject message) => message["id"]?.DeepClone();

    private static bool IsToolCall(JsonObject message) =>
        message["method"]?.GetValue<string>() == "tools/call" && message["id"] is not null;

    private async Task DispatchAndWriteAsync(JsonObject message, StreamWriter stdout, CancellationToken ct)
    {
        try
        {
            var response = await DispatchAsync(message, ct).ConfigureAwait(false);
            if (response is not null) await WriteAsync(stdout, response).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await WriteAsync(stdout, Error(IdOf(message), -32800, "cancelled")).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("coax-mail: 请求失败：" + ex.GetType().Name + ": " + ex.Message);
            await WriteAsync(stdout, Error(IdOf(message), -32603, "internal error")).ConfigureAwait(false);
        }
    }

    private static JsonObject Result(JsonNode? id, JsonNode result) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id?.DeepClone(),
        ["result"] = result,
    };

    private static JsonObject Error(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id?.DeepClone(),
        ["error"] = new JsonObject
        {
            ["code"] = code,
            ["message"] = message,
        },
    };

    private async Task WriteAsync(StreamWriter stdout, JsonObject payload)
    {
        var text = payload.ToJsonString(WriteOptions);
        await _writeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await stdout.WriteLineAsync(text).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 通道已关闭（父进程退出）：静默收尾，不再向上抛。
        }
        finally
        {
            _writeGate.Release();
        }
    }
}
