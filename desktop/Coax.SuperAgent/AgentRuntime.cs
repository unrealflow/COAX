using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Coax.Desktop.Services.Superagent;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Compaction;
using Microsoft.Extensions.AI;

#pragma warning disable MAAI001 // MAF 1.29.0 上下文压缩仍标记 Experimental；AOT 与探针由发布链路验证。

namespace Coax.SuperAgent;

/// <summary>
/// Super agent 的会话循环（协议 2，<c>agent.turn</c>）：模型调用 → 工具选择 → 经通用能力通道执行 →
/// 结果回流 → 继续，含取消、上下文压缩、用量上报与会话状态序列化。
/// <para>
/// 桌面只提供会话历史与本轮输入，并把这里发出的事件投影成会话流行；工具清单来自能力通道的
/// <c>tools/list</c>，子进程不认识任何具体能力。
/// </para>
/// </summary>
internal sealed class AgentRuntime
{
    /// <summary>保留最近 2 个用户回合原文；更早的回合进入摘要（与桌面压缩卡口径一致）。</summary>
    private const int CompactionKeepTurns = 2;

    /// <summary>摘要上限（字符）；超长截断并写日志。</summary>
    private const int MaxSummaryChars = 4000;

    private const string SummarizationPrompt =
        "你是 Coax Super agent 的上下文压缩器。请把下面的早期对话压缩成一段中文摘要，固定四段：\n" +
        "1. 任务与目标\n2. 关键决定\n3. 工具与结果\n4. 未完成与风险\n" +
        "只保留后续回合继续工作必需的事实，不要寒暄，不要编造。";

    private readonly HttpClient _http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly object _gate = new();
    private readonly Action<string>? _log;

    private string? _agentKey;
    private AIAgent? _agent;
    private ChatClientAgentSession? _session;
    private string? _sentEnvironment;
    private McpToolset? _toolset;

    private readonly Func<SuperagentModel, SuperagentConversationContext?, IChatClient>? _clientFactory;

    /// <summary>
    /// <paramref name="clientFactory"/> 只给单测：在同一进程里跑真实会话循环（对本地假 HTTP 端点）。
    /// 生产恒为 null，客户端一律由模型目录 + <see cref="AnthropicMessagesChatClient"/> 构造。
    /// </summary>
    public AgentRuntime(Action<string>? log,
        Func<SuperagentModel, SuperagentConversationContext?, IChatClient>? clientFactory = null)
    {
        _log = log;
        _clientFactory = clientFactory;
    }
    /// <summary>跑一个用户回合；事件通过 <paramref name="emit"/> 按到达顺序写出（含 <c>turn.end</c>）。</summary>
    public async Task TurnAsync(JsonObject frame, Func<JsonObject, Task> emit, CancellationToken ct)
    {
        var request = SuperagentTurnWire.DecodeRequest(frame);
        var turn = request.TurnId;
        if (request.ConversationReset)
        {
            // 桌面没有可复用的会话状态（新对话 / 压缩后 / 换模型）：丢掉进程内的历史，整段播种。
            _session = null;
            _sentEnvironment = null;
        }
        var segments = new SegmentLog();
        var reply = new StringBuilder();
        var tools = new List<SuperagentContextTool>();
        var toolNames = new Dictionary<string, string>(StringComparer.Ordinal);
        string? failure = null;
        var cancelled = false;
        var started = false;

        async Task Emit(string ev, JsonObject payload) =>
            await emit(SuperagentTurnWire.Frame("", ev, payload)).ConfigureAwait(false);

        try
        {
            var toolset = await EnsureToolsetAsync(request, ct).ConfigureAwait(false);
            if (toolset is null && !string.IsNullOrWhiteSpace(request.CapabilityUrl))
            {
                failure = "CAPABILITY_CHANNEL_UNAVAILABLE";
                await Emit("status", new JsonObject { ["text"] = "能力通道不可用：无法取得工具清单" })
                    .ConfigureAwait(false);
                return;
            }
            var toolList = toolset is null
                ? []
                : (await toolset.ListToolsAsync(ct).ConfigureAwait(false)).ToList();

            var agent = await EnsureAgentAsync(request, toolList, ct).ConfigureAwait(false);
            if (agent is null)
            {
                failure = "AGENT_UNAVAILABLE";
                return;
            }
            if (_session is null)
                _session = await agent.CreateSessionAsync(ct).ConfigureAwait(false) as ChatClientAgentSession;
            if (_session is null)
            {
                failure = "AGENT_SESSION_UNAVAILABLE";
                return;
            }
            await Emit("status", new JsonObject { ["text"] = "Running" }).ConfigureAwait(false);
            started = true;

            var messages = BuildMessages(request);
            var runOptions = SuperagentReasoningEfforts.CreateRunOptions(request.EffortId,
                request.MaxOutputTokens);
            var session = _session!;
            await foreach (var update in agent.RunStreamingAsync(messages, session, runOptions, ct)
                               .ConfigureAwait(false))
            {
                if (ct.IsCancellationRequested) break;
                foreach (var content in update.Contents)
                {
                    switch (content)
                    {
                        case TextReasoningContent thinking when !string.IsNullOrEmpty(thinking.Text):
                            segments.Add(SuperagentSegmentKinds.Thought, thinking.Text);
                            await Emit("delta", SuperagentTurnWire.EncodeDelta(turn, "thought", thinking.Text))
                                .ConfigureAwait(false);
                            break;
                        case TextContent text when !string.IsNullOrEmpty(text.Text):
                            reply.Append(text.Text);
                            segments.Add(SuperagentSegmentKinds.Assistant, text.Text);
                            await Emit("delta", SuperagentTurnWire.EncodeDelta(turn, "text", text.Text))
                                .ConfigureAwait(false);
                            break;
                        case FunctionCallContent call:
                            toolNames[call.CallId] = call.Name;
                            segments.AddTool(call.Name, call.CallId);
                            await Emit("tool.call", SuperagentTurnWire.EncodeToolCall(turn, call.CallId,
                                call.Name, ArgumentsNode(call.Arguments))).ConfigureAwait(false);
                            break;
                        case FunctionResultContent result:
                            var output = ResultText(result.Result);
                            tools.Add(new SuperagentContextTool(
                                toolNames.GetValueOrDefault(result.CallId, "tool"), output));
                            segments.Complete(result.CallId, output, result.Exception is not null);
                            await Emit("tool.result", new JsonObject
                            {
                                ["turn"] = turn,
                                ["call"] = result.CallId,
                                ["name"] = toolNames.GetValueOrDefault(result.CallId, "tool"),
                                ["output"] = output,
                                ["failed"] = result.Exception is not null,
                            }).ConfigureAwait(false);
                            break;
                        case UsageContent { Details: { } details }:
                            await Emit("usage", SuperagentTurnWire.EncodeUsage(Capture(details, request.Model)))
                                .ConfigureAwait(false);
                            break;
                    }
                }
            }
            if (ct.IsCancellationRequested) cancelled = true;
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        catch (Exception ex)
        {
            failure = ex.Message;
            _log?.Invoke("Super agent 回合失败：" + ex.Message);
        }
        finally
        {
            string? sessionJson = null;
            if (started && !cancelled && failure is null && _agent is { } agent && _session is { } session)
            {
                try { sessionJson = (await agent.SerializeSessionAsync(session).ConfigureAwait(false)).GetRawText(); }
                catch (Exception ex) { _log?.Invoke("Super agent 会话状态序列化失败：" + ex.Message); }
            }
            var end = SuperagentTurnWire.EncodeTurnEnd(turn, failure is null && !cancelled, cancelled, failure,
                reply.ToString(), tools, segments.ToJson(), sessionJson, failure is null ? "ready" : "error");
            await emit(SuperagentTurnWire.Frame("", "turn.end", end)).ConfigureAwait(false);
        }
    }

    /// <summary>上下文压缩（<c>agent.compact</c>）：摘要调用与策略管线都在子进程，桌面只记压缩卡。</summary>
    public async Task CompactAsync(JsonObject frame, Func<JsonObject, Task> emit, CancellationToken ct)
    {
        var request = SuperagentTurnWire.DecodeCompact(frame);
        var clock = Stopwatch.StartNew();
        try
        {
            var client = CreateClient(request.Model, request.Identity, null);
            var messages = BuildCompactionInput(request.Turns, request.PreviousSummary);
            var before = BuildIndex(messages);
            var tokensBefore = before.IncludedTokenCount;
            var minGroups = Math.Clamp(RecentGroupCount(before, request.KeepTurns), 2, 32);
            var strategy = new PipelineCompactionStrategy(
                new ToolResultCompactionStrategy(
                    CompactionTriggers.TokensExceed((int)(request.Budget * 0.5)), minGroups),
                new SummarizationCompactionStrategy(
                    client, CompactionTriggers.TokensExceed((int)(request.Budget * 0.7)), minGroups,
                    SummarizationPrompt, CompactionTriggers.TokensBelow((int)(request.Budget * 0.4))),
                new TruncationCompactionStrategy(
                    CompactionTriggers.TokensExceed((int)(request.Budget * 0.9)), minGroups));
            var compacted = (await CompactionProvider.CompactAsync(strategy, messages, logger: null, ct)
                .ConfigureAwait(false)).ToList();
            var summary = ExtractSummary(compacted);
            if (string.IsNullOrWhiteSpace(summary))
            {
                _log?.Invoke("Super agent 压缩产物没有可识别摘要：回退到自研摘要调用");
                summary = await SummarizeFallbackAsync(client, request.Turns, ct).ConfigureAwait(false);
            }
            if (string.IsNullOrWhiteSpace(summary))
                throw new InvalidOperationException("压缩后没有摘要");
            if (summary.Length > MaxSummaryChars) summary = summary[..MaxSummaryChars];
            var tokensAfter = BuildIndex(compacted).IncludedTokenCount;
            await emit(SuperagentTurnWire.Frame("", "compaction", new JsonObject
            {
                ["summary"] = summary,
                ["tokensBefore"] = tokensBefore,
                ["tokensAfter"] = tokensAfter,
                ["elapsedMs"] = clock.ElapsedMilliseconds,
                ["turns"] = request.Turns.Count,
                ["model"] = request.Model.DisplayName,
            })).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await emit(SuperagentTurnWire.Frame("", "error",
                new JsonObject { ["kind"] = "COMPACTION_CANCELLED", ["message"] = "压缩已取消" }))
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await emit(SuperagentTurnWire.Frame("", "error",
                new JsonObject { ["kind"] = "COMPACTION_FAILED", ["message"] = ex.Message }))
                .ConfigureAwait(false);
        }
    }

    private async Task<McpToolset?> EnsureToolsetAsync(SuperagentTurnRequest request, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_toolset is not null) return _toolset;
        }
        var toolset = await McpToolset.ConnectAsync(request.CapabilityUrl, request.CapabilityToken, _log, ct)
            .ConfigureAwait(false);
        lock (_gate) _toolset ??= toolset;
        return _toolset;
    }

    private async Task<AIAgent?> EnsureAgentAsync(SuperagentTurnRequest request, List<AITool> tools,
        CancellationToken ct)
    {
        var key = request.ModelKey ?? request.Model.Key;
        if (_agent is not null && string.Equals(_agentKey, key, StringComparison.Ordinal)) return _agent;

        var client = CreateClient(request.Model, request.Identity, null);
        var agent = client.AsAIAgent(new ChatClientAgentOptions
        {
            Id = "coax-superagent",
            Name = "Super agent",
            ChatOptions = new ChatOptions { Tools = tools },
        });
        _agent = agent;
        _agentKey = key;
        _session = null;
        _sentEnvironment = null;
        if (string.IsNullOrWhiteSpace(request.AgentSessionJson) || request.ConversationReset) return agent;
        try
        {
            using var document = JsonDocument.Parse(request.AgentSessionJson);
            if (await agent.DeserializeSessionAsync(document.RootElement.Clone()).ConfigureAwait(false)
                is ChatClientAgentSession restored)
            {
                _session = restored;
                _log?.Invoke("Super agent 会话已恢复：后续回合只发送增量消息");
            }
        }
        catch (Exception ex)
        {
            _log?.Invoke("Super agent 会话状态恢复失败（按新会话继续）：" + ex.Message);
        }
        return agent;
    }

    private IChatClient CreateClient(SuperagentModel model, SuperagentHeaderSnapshot? identity, Action<string>? log)
    {
        var context = identity is null ? null : SuperagentConversationContext.FromSnapshot(identity);
        if (_clientFactory is { } factory) return factory(model, context);
        return new AnthropicMessagesChatClient(model, _http, log ?? _log, context);
    }

    /// <summary>
    /// 模型上下文：系统提示 → 最新摘要 → 摘要边界之后的回合 → 本轮输入。
    /// 已有会话状态且未换模型时只送本轮新消息（整段重放会让缓存前缀整段失效）。
    /// </summary>
    private List<ChatMessage> BuildMessages(SuperagentTurnRequest request)
    {
        if (_session is not null && !request.ConversationReset)
        {
            var text = request.Prompt;
            if (!string.IsNullOrWhiteSpace(request.Environment) &&
                !string.Equals(request.Environment, _sentEnvironment, StringComparison.Ordinal))
            {
                _sentEnvironment = request.Environment;
                text = text + "\n\n【环境快照】\n" + request.Environment;
            }
            return [BuildUserMessage(text, request.Images)];
        }

        var messages = new List<ChatMessage>(request.Turns.Count * 2 + 3)
        {
            new(ChatRole.System, string.IsNullOrWhiteSpace(request.System) ? BuildSystemPrompt() : request.System),
        };
        if (!string.IsNullOrWhiteSpace(request.Summary))
            messages.Add(new ChatMessage(ChatRole.System, "【上下文摘要】\n" + request.Summary));
        foreach (var turn in request.Turns)
        {
            if (turn.Prompt.Length > 0 || turn.Images.Count > 0)
                messages.Add(BuildUserMessage(turn.Prompt, turn.Images));
            if (turn.Reply.Length > 0) messages.Add(new ChatMessage(ChatRole.Assistant, turn.Reply));
        }
        var current = request.Prompt;
        if (!string.IsNullOrWhiteSpace(request.Environment))
        {
            _sentEnvironment = request.Environment;
            current = current + "\n\n【环境快照】\n" + request.Environment;
        }
        if (current.Length > 0 || request.Images.Count > 0)
            messages.Add(BuildUserMessage(current, request.Images));
        return messages;
    }

    private static ChatMessage BuildUserMessage(string text, IReadOnlyList<SuperagentBlob> images)
    {
        if (images.Count == 0) return new ChatMessage(ChatRole.User, text);
        var contents = new List<AIContent>(images.Count + 1);
        if (!string.IsNullOrEmpty(text)) contents.Add(new TextContent(text));
        foreach (var image in images)
        {
            contents.Add(new DataContent(image.Data, image.MimeType)
            {
                AdditionalProperties = new AdditionalPropertiesDictionary
                {
                    ["pixelWidth"] = image.Width,
                    ["pixelHeight"] = image.Height,
                },
            });
        }
        return new ChatMessage(ChatRole.User, contents);
    }

    /// <summary>
    /// 系统提示：身份 + 全局 AGENT.md（最高优先级）+ 工具契约指针。
    /// 行为规则全部放 <c>~/.chatacp/AGENT.md</c>，代码只留身份与优先级，增删规则不用改代码。
    /// </summary>
    private string BuildSystemPrompt()
    {
        var builder = new StringBuilder();
        builder.AppendLine("你是 Coax 桌面端的 Super agent：一个全局会话，替用户操作 Coax、跟进 TODO。");
        var instructions = GlobalInstructions.Load(_log);
        if (instructions.Length > 0)
        {
            builder.AppendLine();
            builder.AppendLine("【最高优先级 · 全局 AGENT.md】");
            builder.AppendLine("以下是本会话的行为规则，优先级高于本提示的其余任何内容；发生冲突时一律按它执行。");
            builder.AppendLine(instructions);
        }
        builder.AppendLine();
        builder.AppendLine("【图片】");
        builder.AppendLine("- read_file 可读任意路径的文件；图片会作为图像内容返回（长边缩到 1568），直接看图判断，不要凭文件名猜内容。");
        builder.AppendLine("- 工作区内的图片路径可以写进 TODO 的正文 / 验收，后续会话按路径回看。");
        builder.AppendLine("- 临时目录（%TEMP% 等）的图片只在本回合读取内容；不要把临时路径写进 TODO（会被清理），" +
                           "需要留证时把结论或图片复制到工作区后再引用。");
        builder.AppendLine();
        builder.AppendLine("【工具契约】");
        builder.AppendLine("工具清单、参数与错误码以能力通道下发的各工具说明为准；本提示不重复工具规则。" +
                           (instructions.Length > 0
                               ? ""
                               : "AGENT.md 缺失时按默认行为：先结论后背景；失败如实说明；高风险操作走 coax_do 并等待用户授权。"));
        return builder.ToString();
    }

    // ───────────────────────────── 用量 ─────────────────────────────

    /// <summary>一次模型调用 → 原始计数（Anthropic 的 input 不含缓存读写，prompt 取三者之和）。</summary>
    private static SuperagentCallUsage Capture(UsageDetails details, SuperagentModel model)
    {
        var input = details.InputTokenCount ?? 0;
        var cached = details.CachedInputTokenCount;
        var creation = CountOf(details, "cache_creation_input_tokens");
        var output = details.OutputTokenCount ?? 0;
        var apiMs = CountOf(details, "api_duration_ms");
        var name = string.IsNullOrWhiteSpace(model.DisplayName) ? model.ModelId : model.DisplayName;
        return new SuperagentCallUsage(name, input, output, input + (cached ?? 0) + creation,
            cached, creation, apiMs);
    }

    private static long CountOf(UsageDetails details, string key) =>
        details.AdditionalCounts is { } counts && counts.TryGetValue(key, out var value) ? value : 0;

    // ───────────────────────────── 压缩输入 / 摘要 ─────────────────────────────

    private static List<ChatMessage> BuildCompactionInput(IReadOnlyList<SuperagentContextTurn> turns,
        string? previousSummary)
    {
        var messages = new List<ChatMessage>(turns.Count * 2 + 2);
        if (previousSummary is { Length: > 0 } summary)
            messages.Add(new ChatMessage(ChatRole.Assistant, "【此前摘要】\n" + summary));
        foreach (var turn in turns)
        {
            var prompt = turn.Prompt.Length > 4000 ? turn.Prompt[..4000] : turn.Prompt;
            messages.Add(new ChatMessage(ChatRole.User, prompt));
            var reply = new StringBuilder(turn.Reply.Length > 4000 ? turn.Reply[..4000] : turn.Reply);
            foreach (var tool in turn.Tools)
            {
                reply.Append("\n\n[工具] ").Append(tool.Name).Append('\n')
                    .Append(tool.Output.Length > 2000 ? tool.Output[..2000] : tool.Output);
            }
            messages.Add(new ChatMessage(ChatRole.Assistant, reply.ToString()));
        }
        return messages;
    }

    private static string? ExtractSummary(IReadOnlyList<ChatMessage> messages)
    {
        var parts = new List<string>();
        foreach (var message in messages)
        {
            if (message.Role != ChatRole.Assistant) continue;
            if (message.AdditionalProperties is not { } properties ||
                !properties.TryGetValue(CompactionMessageGroup.SummaryPropertyKey, out var marker) ||
                marker is not true)
                continue;
            foreach (var content in message.Contents)
            {
                if (content is TextContent { Text: { Length: > 0 } text }) parts.Add(text);
            }
        }
        return parts.Count == 0 ? null : string.Join("\n", parts);
    }

    private static int RecentGroupCount(CompactionMessageIndex index, int keepTurns)
    {
        var turns = index.Groups
            .Where(group => group.TurnIndex is not null)
            .Select(group => group.TurnIndex!.Value)
            .Distinct()
            .OrderBy(turn => turn)
            .ToList();
        if (turns.Count == 0) return 4;
        var keepFrom = turns.Count >= keepTurns ? turns[^keepTurns] : turns[0];
        return index.Groups.Count(group => group.TurnIndex is { } turn && turn >= keepFrom);
    }

    /// <summary>手工构造消息分组（MAF 1.29.0 的 <c>Create*</c> 工厂是 internal）：token 按 UTF-8 字节 / 4 估算。</summary>
    private static CompactionMessageIndex BuildIndex(IReadOnlyList<ChatMessage> messages)
    {
        var index = new CompactionMessageIndex(new List<CompactionMessageGroup>());
        var turn = 0;
        foreach (var message in messages)
        {
            CompactionGroupKind kind;
            int? turnIndex;
            if (message.Role == ChatRole.System)
            {
                kind = CompactionGroupKind.System;
                turnIndex = null;
            }
            else if (message.Role == ChatRole.User)
            {
                turn++;
                kind = CompactionGroupKind.User;
                turnIndex = turn;
            }
            else
            {
                kind = message.Contents.Any(content => content is FunctionCallContent)
                    ? CompactionGroupKind.ToolCall
                    : CompactionGroupKind.AssistantText;
                turnIndex = turn;
            }
            index.AddGroup(kind, [message], turnIndex);
        }
        return index;
    }

    private static async Task<string?> SummarizeFallbackAsync(IChatClient client,
        IReadOnlyList<SuperagentContextTurn> turns, CancellationToken ct)
    {
        var transcript = new StringBuilder();
        foreach (var turn in turns)
        {
            transcript.Append("用户：").Append(turn.Prompt).Append('\n');
            transcript.Append("助手：").Append(turn.Reply).Append('\n');
            foreach (var tool in turn.Tools)
            {
                transcript.Append("[工具] ").Append(tool.Name).Append("：")
                    .Append(tool.Output.Length > 2000 ? tool.Output[..2000] : tool.Output)
                    .Append('\n');
            }
        }
        var response = await client.GetResponseAsync(
            [
                new ChatMessage(ChatRole.System, SummarizationPrompt),
                new ChatMessage(ChatRole.User, transcript.ToString()),
            ],
            new ChatOptions { MaxOutputTokens = 800 },
            ct).ConfigureAwait(false);
        var text = string.Concat(response.Messages.SelectMany(m => m.Contents)
            .OfType<TextContent>().Select(t => t.Text));
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    // ───────────────────────────── 结果 / 分段 ─────────────────────────────

    private static string ResultText(object? result) => result switch
    {
        null => "",
        string text => text,
        JsonNode node => node.ToJsonString(),
        JsonElement element => element.ValueKind is JsonValueKind.Undefined ? "" : element.GetRawText(),
        Exception failure => "error: " + failure.Message,
        AIContent content => DescribeContent(content),
        IEnumerable<AIContent> contents => string.Join("\n", contents.Select(DescribeContent)),
        _ => result.ToString() ?? "",
    };

    private static string DescribeContent(AIContent content) => content switch
    {
        TextContent text => text.Text ?? "",
        DataContent data when data.HasTopLevelMediaType("image") =>
            $"[图片] {data.MediaType ?? "image/*"} · {data.Data.Length} bytes",
        _ => content.ToString() ?? "",
    };

    private static JsonObject ArgumentsNode(IDictionary<string, object?>? arguments)
    {
        var node = new JsonObject();
        if (arguments is null) return node;
        foreach (var (name, value) in arguments)
        {
            if (JsonBridge.ToNode(value) is { } converted) node[name] = converted;
        }
        return node;
    }
}

/// <summary>分段类型取值域：与桌面落盘 schema 同一字符串（thought / assistant / tool）。</summary>
internal static class SuperagentSegmentKinds
{
    public const string Thought = "thought";
    public const string Assistant = "assistant";
    public const string Tool = "tool";
}

/// <summary>按真实到达顺序累计分段：思考 / 正文每次追加，工具按 callId 回填结果。</summary>
internal sealed class SegmentLog
{
    private readonly List<JsonObject> _segments = [];
    private readonly Dictionary<string, JsonObject> _tools = new(StringComparer.Ordinal);

    public void Add(string kind, string text)
    {
        if (_segments.Count > 0 && (string?)_segments[^1]["kind"] == kind)
        {
            _segments[^1]["text"] = Cap(((string?)_segments[^1]["text"] ?? "") + text);
            return;
        }
        _segments.Add(new JsonObject { ["kind"] = kind, ["text"] = Cap(text) });
    }

    public void AddTool(string name, string callId)
    {
        var node = new JsonObject { ["kind"] = SuperagentSegmentKinds.Tool, ["text"] = "", ["name"] = name, ["call"] = callId };
        _segments.Add(node);
        _tools[callId] = node;
    }

    public void Complete(string callId, string output, bool failed)
    {
        if (!_tools.TryGetValue(callId, out var node)) return;
        node["text"] = Cap(output);
        node["failed"] = failed;
    }

    public JsonArray ToJson()
    {
        var array = new JsonArray();
        foreach (var segment in _segments) array.Add((JsonNode)segment.DeepClone());
        return array;
    }

    private static string Cap(string text) => text.Length <= SessionMaxRowChars ? text : text[..SessionMaxRowChars];

    /// <summary>与桌面 <c>SessionRuntime.MaxRowChars</c> 同口径：单行上限按字符截断。</summary>
    private const int SessionMaxRowChars = 96_000;
}
