using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Coax.Desktop.Services.Superagent;
using Microsoft.Extensions.AI;

namespace Coax.SuperAgent;

/// <summary>
/// <c>--selftest</c>：不触网的自检，覆盖线上格式与 Messages 客户端两条链路。
/// <para>
/// 1) 协议编解码往返：模型 / 消息 / 选项 / 分片 / 响应逐类还原，含图片、工具调用、工具结果与用量；
/// 2) 客户端端到端：用本地假 HTTP 处理器回放 SSE 与 JSON，验证思考、tool_use、正文、stop_reason 与用量解析。
/// 通过输出 <c>PASS</c> 行，任一失败输出 <c>FAIL</c> 并返回 1。
/// </para>
/// </summary>
internal static class SelfTest
{
    private static int _passed;
    private static int _failed;

    public static async Task<int> RunAsync()
    {
        WireRoundTrip();
        await StreamEndToEndAsync().ConfigureAwait(false);
        await CompleteEndToEndAsync().ConfigureAwait(false);

        Console.Out.WriteLine($"RESULT: {(_failed == 0 ? "PASS" : "FAIL")} pass={_passed} fail={_failed}");
        return _failed == 0 ? 0 : 1;
    }

    private static void Check(string name, bool ok, string detail = "")
    {
        if (ok) _passed++;
        else _failed++;
        Console.Out.WriteLine($"[selftest] {name} {(ok ? "PASS" : "FAIL")} {detail}".TrimEnd());
    }

    private static SuperagentModel ProbeModel(string url = "http://127.0.0.1:1") => new(
        "probe|selftest", "Selftest", "selftest-model", url, "sk-selftest", null, 64000, 8192,
        new Dictionary<string, string>(), new Dictionary<string, string>(), SuperagentModel.SourceGrok);

    private static void WireRoundTrip()
    {
        var model = SuperagentWire.DecodeModel(SuperagentWire.EncodeModel(ProbeModel()));
        Check("wire/model", model.ModelId == "selftest-model" && model.MaxOutputTokens == 8192 &&
                            model.ApiKey == "sk-selftest", model.ToString());

        var image = new DataContent(Encoding.UTF8.GetBytes("png-bytes"), "image/png");
        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, "sys"),
            new(ChatRole.User, [new TextContent("看图"), image]),
            new(ChatRole.Assistant,
            [
                new TextReasoningContent("思考"),
                new FunctionCallContent("call_1", "read_file", new Dictionary<string, object?>
                {
                    ["path"] = "a.txt",
                }),
            ]),
            new(ChatRole.Tool, [new FunctionResultContent("call_1", "file-body")]),
            new(ChatRole.Tool, [new FunctionResultContent("call_2", image)]),
        };
        var decoded = SuperagentWire.DecodeMessages(SuperagentWire.EncodeMessages(messages));
        Check("wire/messages.count", decoded.Count == 5, $"count={decoded.Count}");
        var decodedImage = decoded[1].Contents.OfType<DataContent>().FirstOrDefault();
        Check("wire/messages.image", decodedImage is not null &&
                                     decodedImage.MediaType == "image/png" &&
                                     Encoding.UTF8.GetString(decodedImage.Data.ToArray()) == "png-bytes");
        var call = decoded[2].Contents.OfType<FunctionCallContent>().FirstOrDefault();
        Check("wire/messages.call", call is not null && call.Name == "read_file" &&
                                    call.Arguments?["path"] is System.Text.Json.JsonElement path &&
                                    path.GetString() == "a.txt");
        var results = decoded.Skip(3).SelectMany(m => m.Contents).OfType<FunctionResultContent>().ToList();
        Check("wire/messages.result", results.Count == 2 &&
                                      results[0].Result is "file-body" &&
                                      results[1].Result is DataContent, $"count={results.Count}");

        var tool = AIFunctionFactory.CreateDeclaration("list_workspaces", "列出工作区",
            System.Text.Json.JsonDocument.Parse("""{"type":"object","properties":{"limit":{"type":"integer"}}}""")
                .RootElement.Clone());
        var options = SuperagentWire.DecodeOptions(SuperagentWire.EncodeOptions(new ChatOptions
        {
            Instructions = "be brief",
            Temperature = 0.2f,
            MaxOutputTokens = 4096,
            ToolMode = ChatToolMode.RequireSpecific("list_workspaces"),
            AllowMultipleToolCalls = false,
            Reasoning = new ReasoningOptions { Effort = ReasoningEffort.Medium },
            Tools = [tool],
            StopSequences = ["STOP"],
        }));
        Check("wire/options", options is not null &&
                              options.Instructions == "be brief" &&
                              Math.Abs((options.Temperature ?? 0) - 0.2f) < 1e-5 &&
                              options.Reasoning?.Effort == ReasoningEffort.Medium &&
                              options.AllowMultipleToolCalls == false &&
                              options.ToolMode is RequiredChatToolMode { RequiredFunctionName: "list_workspaces" },
            $"tools={options?.Tools?.Count}");
        var decodedTool = options?.Tools?.OfType<AIFunctionDeclaration>().FirstOrDefault();
        Check("wire/options.tool", decodedTool is not null && decodedTool.Name == "list_workspaces" &&
                                   decodedTool.JsonSchema.ValueKind == System.Text.Json.JsonValueKind.Object);

        var update = new ChatResponseUpdate(ChatRole.Assistant,
            [new TextContent("hi"), new UsageContent(new UsageDetails { InputTokenCount = 3, OutputTokenCount = 4 })])
        {
            MessageId = "msg_1",
            ResponseId = "resp_1",
            FinishReason = ChatFinishReason.ToolCalls,
        };
        var decodedUpdate = SuperagentWire.DecodeUpdate(SuperagentWire.EncodeUpdate(update));
        Check("wire/update", decodedUpdate.MessageId == "msg_1" &&
                             decodedUpdate.FinishReason == ChatFinishReason.ToolCalls &&
                             decodedUpdate.Contents.OfType<TextContent>().Any(t => t.Text == "hi") &&
                             decodedUpdate.Contents.OfType<UsageContent>().Any(u =>
                                 u.Details.InputTokenCount == 3 && u.Details.OutputTokenCount == 4));

        var response = SuperagentWire.DecodeResponse(SuperagentWire.EncodeResponse(new ChatResponse(
            [new ChatMessage(ChatRole.Assistant, "done")])
        {
            FinishReason = ChatFinishReason.Stop,
            Usage = new UsageDetails { InputTokenCount = 7, OutputTokenCount = 8, TotalTokenCount = 15 },
            ResponseId = "resp_2",
        }));
        Check("wire/response", response.Messages.Count == 1 &&
                               response.Messages[0].Contents.OfType<TextContent>().Any(t => t.Text == "done") &&
                               response.Usage?.TotalTokenCount == 15 &&
                               response.FinishReason == ChatFinishReason.Stop);

        var identity = SuperagentWire.DecodeIdentity(SuperagentWire.EncodeIdentity(
            new SuperagentHeaderSnapshot("s-1", "g-1", "a-1", 4)));
        Check("wire/identity", identity is not null && identity.SessionId == "s-1" &&
                               identity.GroupId == "g-1" && identity.AgentId == "a-1" &&
                               identity.TurnIndex == 4);
    }

    private const string StreamSse = """
        event: message_start
        data: {"type":"message_start","message":{"id":"msg_probe","usage":{"input_tokens":11,"cache_read_input_tokens":5}}}

        event: content_block_start
        data: {"type":"content_block_start","index":0,"content_block":{"type":"thinking"}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"先看工作区"}}

        event: content_block_start
        data: {"type":"content_block_start","index":1,"content_block":{"type":"tool_use","id":"toolu_1","name":"list_workspaces"}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"{\"limit\":5}"}}

        event: content_block_stop
        data: {"type":"content_block_stop","index":1}

        event: content_block_start
        data: {"type":"content_block_start","index":2,"content_block":{"type":"text"}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":2,"delta":{"type":"text_delta","text":"好的"}}

        event: message_delta
        data: {"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":21}}

        event: message_stop
        data: {"type":"message_stop"}

        """;

    private const string CompleteJson = """
        {"id":"msg_2","type":"message","role":"assistant",
         "content":[{"type":"text","text":"完成"}],
         "stop_reason":"end_turn",
         "usage":{"input_tokens":3,"output_tokens":4}}
        """;

    private static AnthropicMessagesChatClient CreateClient() =>
        new(ProbeModel(), new StubHandler(), _ => { });

    private static async Task StreamEndToEndAsync()
    {
        using var client = CreateClient();
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync(
                           [new ChatMessage(ChatRole.User, "列一下工作区")], new ChatOptions()))
        {
            updates.Add(update);
        }
        var response = updates.ToChatResponse();
        var contents = response.Messages.SelectMany(m => m.Contents).ToList();
        Check("e2e/stream.thinking", contents.OfType<TextReasoningContent>().Any(t => t.Text == "先看工作区"));
        var call = contents.OfType<FunctionCallContent>().FirstOrDefault();
        var limit = call?.Arguments?["limit"];
        Check("e2e/stream.tool", call is not null && call.Name == "list_workspaces" &&
                                 limit is not null && Convert.ToInt64(limit.ToString()) == 5);
        Check("e2e/stream.text", contents.OfType<TextContent>().Any(t => t.Text == "好的"));
        Check("e2e/stream.finish", response.FinishReason == ChatFinishReason.ToolCalls,
            $"finish={response.FinishReason}");
        Check("e2e/stream.usage", response.Usage?.InputTokenCount == 11 &&
                                  response.Usage?.OutputTokenCount == 21 &&
                                  response.Usage?.CachedInputTokenCount == 5,
            $"in={response.Usage?.InputTokenCount} out={response.Usage?.OutputTokenCount} " +
            $"cache={response.Usage?.CachedInputTokenCount}");
    }

    private static async Task CompleteEndToEndAsync()
    {
        using var client = CreateClient(complete: true);
        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "收尾")]);
        Check("e2e/complete", response.Messages.SelectMany(m => m.Contents)
                                  .OfType<TextContent>().Any(t => t.Text == "完成") &&
                              response.FinishReason == ChatFinishReason.Stop &&
                              response.Usage?.InputTokenCount == 3 &&
                              response.Usage?.OutputTokenCount == 4);
    }

    private static AnthropicMessagesChatClient CreateClient(bool complete) =>
        new(ProbeModel(), new StubHandler(complete), _ => { });

    private sealed class StubHandler(bool complete = false) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = complete ? CompleteJson : StreamSse;
            var media = complete ? "application/json" : "text/event-stream";
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, media),
            });
        }
    }
}

