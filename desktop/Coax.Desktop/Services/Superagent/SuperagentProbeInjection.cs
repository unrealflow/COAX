#if COAX_PROBE
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;

namespace Coax.Desktop.Services.Superagent;

/// <summary>
/// 真实宿主探针（<c>COAX_PROBE_SUPERAGENT=1</c>）的替身注入：模型目录、聊天客户端与本地存储根。
/// 只在探针触发时生效；生产默认路径仍走 <see cref="SuperagentModelCatalog"/> /
/// <see cref="SuperagentClientFactory"/> / <c>%LOCALAPPDATA%\Coax\superagent</c>。
/// <para>
/// <c>COAX_PROBE_SUPERAGENT_LIVE=1</c> 时只保留临时存储根：模型目录与客户端回落生产实现，
/// 用于一次真实模型快速验证（会消耗 token，只在人工触发时使用）。
/// </para>
/// </summary>
internal static class SuperagentProbeInjection
{
    public const string Trigger = "COAX_PROBE_SUPERAGENT";

    /// <summary>真实模型档：仍用探针的临时存储根，但模型目录与客户端走生产实现（会消耗 token）。</summary>
    public const string LiveTrigger = "COAX_PROBE_SUPERAGENT_LIVE";

    /// <summary>替身模型：base URL 指向本机拒绝端口，真正的网络调用已被 clientFactory 拦下。</summary>
    private static readonly SuperagentModel ProbeModel = new(
        "probe|superagent", "Probe 模型", "probe-model", "http://127.0.0.1:1", "sk-probe", null,
        64000, 8192, new Dictionary<string, string>(), new Dictionary<string, string>(),
        SuperagentModel.SourceGrok);

    private static SuperagentProbeChatClient? _client;
    private static string? _storeRoot;

    public static bool Active => Environment.GetEnvironmentVariable(Trigger) == "1";

    /// <summary>真实模型档（<c>COAX_PROBE_SUPERAGENT_LIVE=1</c>）：不注入目录 / 客户端，其余探针开关照旧。</summary>
    public static bool Live => Active && Environment.GetEnvironmentVariable(LiveTrigger) == "1";

    /// <summary>注入的模型目录；非探针为 null，<see cref="SuperagentSession"/> 回落真实目录。</summary>
    public static Func<IReadOnlyList<SuperagentModel>>? CatalogProvider => Active && !Live ? () => [ProbeModel] : null;

    /// <summary>
    /// 注入的回合传输：替身档把 <see cref="Client"/> 包成脚本化事件流（桌面投影取证，不拉子进程）；
    /// 真实模型档 / 生产为 null，走 <see cref="SuperagentHostProcess"/>。
    /// </summary>
    public static Func<string, System.Text.Json.Nodes.JsonObject, CancellationToken,
        IAsyncEnumerable<System.Text.Json.Nodes.JsonObject>>? TransportProvider =>
        Active && !Live ? SuperagentProbeTurn.From((_, _) => Client) : null;

    public static SuperagentProbeChatClient Client => _client ??= new SuperagentProbeChatClient();

    /// <summary>探针的 Super 历史落临时目录，不碰用户真实的 <c>%LOCALAPPDATA%\Coax\superagent</c>。</summary>
    public static SuperagentStore CreateStore()
    {
        if (!Active) return new SuperagentStore();
        _storeRoot ??= Path.Combine(Path.GetTempPath(),
            "coax-superagent-probe-store-" + Guid.NewGuid().ToString("N")[..8]);
        return new SuperagentStore(_storeRoot);
    }

    /// <summary>三态 / 自动继续断言做完后恢复默认：客户端回到延迟回复。</summary>
    public static void Reset()
    {
        if (_client is { } client) client.Block = false;
    }

    /// <summary>探针收尾：删临时存储根（仍被句柄占用时留给外部清理）。</summary>
    public static string Cleanup()
    {
        Reset();
        var root = _storeRoot;
        _storeRoot = null;
        _client = null;
        if (root is null) return "absent";
        for (var attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                if (!Directory.Exists(root)) return "absent";
                Directory.Delete(root, recursive: true);
                return "deleted";
            }
            catch (Exception)
            {
                Thread.Sleep(200);
            }
        }
        return "failed";
    }
}

/// <summary>
/// 探针替身聊天客户端：默认延迟 <see cref="DelayMs"/> 后回一段文本；<see cref="Block"/> 为 true 时
/// 一直等到停止键取消。不触网、不调模型，覆盖「发送 → 助手行 → 停止 → 系统提示」的完整回合生命周期。
/// </summary>
internal sealed class SuperagentProbeChatClient : IChatClient
{
    private static readonly ChatClientMetadata Metadata = new("coax-probe");
    private bool _disposed;

    /// <summary>下一轮一直等待取消（停止键用例）。</summary>
    public bool Block { get; set; }

    /// <summary>首轮回复前的延迟：让探针能观察到忙碌态再收到助手行。</summary>
    public int DelayMs { get; set; } = 600;

    /// <summary>最近一次请求里最后一条 user 消息的图片块数量（探针断言多模态直传）。</summary>
    public int LastUserImageCount { get; private set; }

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        LastUserImageCount = CountImages(messages);
        if (Block) await Task.Delay(Timeout.Infinite, cancellationToken);
        else await Task.Delay(DelayMs, cancellationToken);
        return new ChatResponse(new ChatMessage(ChatRole.Assistant, ProbeReply));
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        LastUserImageCount = CountImages(messages);
        if (Block) await Task.Delay(Timeout.Infinite, cancellationToken);
        else await Task.Delay(DelayMs / 2, cancellationToken);
        // 先交付一段思考，停顿后再给正文：真实宿主可观察到回合中途的思考行。
        yield return new ChatResponseUpdate(ChatRole.Assistant, [new TextReasoningContent(ProbeThought)]);
        if (!Block) await Task.Delay(DelayMs / 2, cancellationToken);
        yield return new ChatResponseUpdate(ChatRole.Assistant, [new TextContent(ProbeReply)]);
    }

    private static int CountImages(IEnumerable<ChatMessage> messages)
    {
        var last = messages.LastOrDefault(message => message.Role == ChatRole.User);
        return last?.Contents.OfType<DataContent>()
                   .Count(content => content.HasTopLevelMediaType("image")) ?? 0;
    }

    public const string ProbeThought = "探针思考：先确认工作区状态。";

    public const string ProbeReply = "探针回复：已收到 Super agent 消息。";

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        if (serviceKey is not null) return null;
        if (serviceType == typeof(IChatClient) || serviceType == typeof(SuperagentProbeChatClient)) return this;
        if (serviceType == typeof(ChatClientMetadata)) return Metadata;
        if (serviceType == typeof(HttpClient)) return null;
        return null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
    }
}
#endif
