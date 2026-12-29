using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;

namespace Coax.Desktop.Services.Superagent;

/// <summary>
/// <see cref="IChatClient"/> 的进程外实现：每条请求转发给 <c>Coax.SuperAgent</c>，流式分片按到达顺序还原。
/// <para>
/// MAF 的 <c>FunctionInvokingChatClient</c> 仍包在本客户端外层，工具调用 / 结果继续在桌面进程执行；
/// 子进程只把 Messages 请求发出去并把响应解析回来，因此工具面、记忆、TODO 监视的行为不变。
/// </para>
/// </summary>
internal sealed class SuperagentIpcChatClient : IChatClient
{
    private readonly SuperagentModel _model;
    private readonly SuperagentConversationContext? _context;
    private readonly Action<string>? _log;
    private readonly ChatClientMetadata _metadata;

    public SuperagentIpcChatClient(SuperagentModel model, SuperagentConversationContext? context = null,
        Action<string>? log = null)
    {
        _model = model;
        _context = context;
        _log = log;
        _metadata = new ChatClientMetadata("coax-superagent", TryUri(model.BaseUrl), model.ModelId);
    }

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var payload = BuildPayload(messages, options);
        await foreach (var frame in SuperagentHostProcess
                           .StreamAsync("chat.complete", payload, cancellationToken).ConfigureAwait(false))
        {
            switch ((string?)frame["ev"])
            {
                case "log":
                    _log?.Invoke((string?)frame["message"] ?? "");
                    break;
                case "done":
                    return SuperagentWire.DecodeResponse(frame["response"]);
                case "cancelled":
                    throw new OperationCanceledException(cancellationToken);
                case "error":
                    throw Failure(frame);
            }
        }
        throw new InvalidOperationException("Super agent 独立进程没有返回响应（连接已关闭）");
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var payload = BuildPayload(messages, options);
        await foreach (var frame in SuperagentHostProcess
                           .StreamAsync("chat.stream", payload, cancellationToken).ConfigureAwait(false))
        {
            switch ((string?)frame["ev"])
            {
                case "update":
                    yield return SuperagentWire.DecodeUpdate(frame["u"]);
                    break;
                case "done":
                case "cancelled":
                    yield break;
                case "error":
                    throw Failure(frame);
                case "log":
                    _log?.Invoke((string?)frame["message"] ?? "");
                    break;
            }
        }
    }

    private JsonObject BuildPayload(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        var payload = new JsonObject
        {
            ["model"] = SuperagentWire.EncodeModel(_model),
            ["messages"] = SuperagentWire.EncodeMessages(messages),
            ["options"] = SuperagentWire.EncodeOptions(options),
        };
        if (_context?.Snapshot() is { } identity) payload["identity"] = SuperagentWire.EncodeIdentity(identity);
        return payload;
    }

    private static Exception Failure(JsonObject frame)
    {
        var kind = (string?)frame["kind"] ?? "Unknown";
        var message = (string?)frame["message"] ?? "未知错误";
        return new InvalidOperationException($"Super agent 独立进程错误（{kind}）：{message}");
    }

    private static Uri? TryUri(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) ? uri : null;

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        if (serviceKey is not null) return null;
        if (serviceType == typeof(IChatClient)) return this;
        if (serviceType == typeof(ChatClientMetadata)) return _metadata;
        return null;
    }

    public void Dispose()
    {
        // 子进程由 SuperagentHostProcess 统一持有：客户端释放不影响进程与后续请求。
    }
}
