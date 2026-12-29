#if COAX_PROBE
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;

namespace Coax.Desktop.Services.Superagent;

/// <summary>
/// 探针用的脚本化回合传输（<c>COAX_PROBE_SUPERAGENT=1</c>）：把注入的替身 <see cref="IChatClient"/>
/// 包装成 <c>agent.turn</c> 事件流，覆盖桌面侧的行投影 / 用量 / 停止取消 / 压缩卡，不触网、不拉子进程。
/// <para>
/// 真实子进程 + 假 Anthropic 端点的端到端取证尚未接上（见
/// <c>docs/design/2026-12-29-superagent-agent-host-migration.md</c> §6）；生产路径不经这里。
/// </para>
/// </summary>
internal static class SuperagentProbeTurn
{
    public static Func<string, JsonObject, CancellationToken, IAsyncEnumerable<JsonObject>> From(
        Func<SuperagentModel, SuperagentConversationContext, IChatClient> factory) =>
        (op, payload, ct) => op == "agent.compact"
            ? RunCompactAsync(factory, payload, ct)
            : RunTurnAsync(factory, payload, ct);

    private static async IAsyncEnumerable<JsonObject> RunTurnAsync(
        Func<SuperagentModel, SuperagentConversationContext, IChatClient> factory, JsonObject payload,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var request = SuperagentTurnWire.DecodeRequest(payload);
        var turn = request.TurnId;
        var reply = new StringBuilder();
        var segments = new JsonArray();
        var frames = new List<JsonObject>();
        var cancelled = false;
        try
        {
            var client = factory(request.Model, new SuperagentConversationContext(System.IO.Path.GetTempPath(), null));
            var contents = new List<AIContent>();
            if (request.Prompt.Length > 0) contents.Add(new TextContent(request.Prompt));
            foreach (var image in request.Images) contents.Add(new DataContent(image.Data, image.MimeType));
            var messages = contents.Count == 0
                ? new List<ChatMessage>()
                : [new ChatMessage(ChatRole.User, contents)];
            await foreach (var update in client.GetStreamingResponseAsync(messages, null, ct).ConfigureAwait(false))
            {
                foreach (var content in update.Contents)
                {
                    switch (content)
                    {
                        case TextReasoningContent thinking when !string.IsNullOrEmpty(thinking.Text):
                            segments.Add((JsonNode)new JsonObject { ["kind"] = "thought", ["text"] = thinking.Text });
                            frames.Add(SuperagentTurnWire.Frame("", "delta",
                                SuperagentTurnWire.EncodeDelta(turn, "thought", thinking.Text)));
                            break;
                        case TextContent body when !string.IsNullOrEmpty(body.Text):
                            reply.Append(body.Text);
                            segments.Add((JsonNode)new JsonObject { ["kind"] = "assistant", ["text"] = body.Text });
                            frames.Add(SuperagentTurnWire.Frame("", "delta",
                                SuperagentTurnWire.EncodeDelta(turn, "text", body.Text)));
                            break;
                        case UsageContent { Details: { } details }:
                            frames.Add(SuperagentTurnWire.Frame("", "usage",
                                SuperagentTurnWire.EncodeUsage(Capture(details))));
                            break;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        foreach (var frame in frames) yield return frame;
        yield return SuperagentTurnWire.Frame("", "turn.end", SuperagentTurnWire.EncodeTurnEnd(turn,
            !cancelled, cancelled, null, reply.ToString(), [], segments,
            cancelled ? null : "{\"probe\":true}", "ready"));
    }

    private static async IAsyncEnumerable<JsonObject> RunCompactAsync(
        Func<SuperagentModel, SuperagentConversationContext, IChatClient> factory, JsonObject payload,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var request = SuperagentTurnWire.DecodeCompact(payload);
        var client = factory(request.Model, new SuperagentConversationContext(System.IO.Path.GetTempPath(), null));
        var summary = "探针摘要";
        var frame = (JsonObject?)null;
        try
        {
            var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "compress")], null, ct)
                .ConfigureAwait(false);
            var text = string.Concat(response.Messages.SelectMany(message => message.Contents)
                .OfType<TextContent>().Select(content => content.Text));
            if (!string.IsNullOrWhiteSpace(text)) summary = text.Trim();
            frame = SuperagentTurnWire.Frame("", "compaction", new JsonObject
            {
                ["summary"] = summary,
                ["tokensBefore"] = 1000,
                ["tokensAfter"] = 100,
                ["elapsedMs"] = 1,
                ["turns"] = request.Turns.Count,
                ["model"] = request.Model.DisplayName,
            });
        }
        catch (OperationCanceledException)
        {
            // 取消：不发压缩结果。
        }
        if (frame is not null) yield return frame;
    }

    private static SuperagentCallUsage Capture(UsageDetails details)
    {
        var input = details.InputTokenCount ?? 0;
        var cached = details.CachedInputTokenCount;
        var output = details.OutputTokenCount ?? 0;
        var creation = details.AdditionalCounts is { } counts &&
                       counts.TryGetValue("cache_creation_input_tokens", out var value) ? value : 0;
        return new SuperagentCallUsage("探针模型", input, output, input + (cached ?? 0) + creation,
            cached, creation, 0);
    }
}
#endif
