using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Coax.Desktop.Services.Superagent;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Xunit;

namespace Coax.Desktop.Tests.Superagent;

/// <summary>
/// <see cref="AnthropicMessagesChatClient"/> 的请求 / 响应映射：用本地替身 HttpMessageHandler，
/// 不监听端口，也不依赖真实端点。
/// </summary>
public sealed class AnthropicMessagesChatClientTests
{
    private const string ToolResponse = """
        {
          "id": "msg_01",
          "type": "message",
          "role": "assistant",
          "stop_reason": "tool_use",
          "content": [
            {"type": "text", "text": "我先读文件"},
            {"type": "thinking", "thinking": "先看 a.txt"},
            {"type": "tool_use", "id": "toolu_01", "name": "superagent_read", "input": {"path": "a.txt", "line": 3}}
          ],
          "usage": {"input_tokens": 12, "output_tokens": 34, "cache_read_input_tokens": 5, "cache_creation_input_tokens": 7}
        }
        """;

    private const string EndResponse = """
        {
          "id": "msg_02",
          "type": "message",
          "role": "assistant",
          "stop_reason": "end_turn",
          "content": [{"type": "text", "text": "看完了"}],
          "usage": {"input_tokens": 1, "output_tokens": 1}
        }
        """;

    [Fact]
    public async Task Response_Content_Blocks_Are_Mapped()
    {
        var stub = new StubHandler(_ => JsonResponse(ToolResponse));
        using var client = new AnthropicMessagesChatClient(TestModel(), stub);

        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "读一下 a.txt")]);
        var message = Assert.Single(response.Messages);

        var text = Assert.Single(message.Contents.OfType<TextContent>());
        Assert.Equal("我先读文件", text.Text);

        var thinking = Assert.Single(message.Contents.OfType<TextReasoningContent>());
        Assert.Equal("先看 a.txt", thinking.Text);

        var call = Assert.Single(message.Contents.OfType<FunctionCallContent>());
        Assert.Equal("toolu_01", call.CallId);
        Assert.Equal("superagent_read", call.Name);
        var path = Assert.IsType<System.Text.Json.JsonElement>(call.Arguments!["path"]);
        Assert.Equal("a.txt", path.GetString());
        var line = Assert.IsType<System.Text.Json.JsonElement>(call.Arguments!["line"]);
        Assert.Equal(3, line.GetInt32());

        var usage = Assert.Single(message.Contents.OfType<UsageContent>()).Details;
        Assert.Equal(12, usage.InputTokenCount);
        Assert.Equal(34, usage.OutputTokenCount);
        Assert.Equal(46, usage.TotalTokenCount);
        Assert.Equal(5, usage.CachedInputTokenCount);
        Assert.Equal(7, usage.AdditionalCounts!["cache_creation_input_tokens"]);

        Assert.Equal(ChatFinishReason.ToolCalls, response.FinishReason);
        Assert.Equal("msg_01", response.ResponseId);
    }

    [Fact]
    public async Task Request_Headers_Body_And_Tool_Result_Are_Written()
    {
        var stub = new StubHandler(_ => JsonResponse(ToolResponse));
        var tools = new List<AITool>
        {
            AIFunctionFactory.Create((Func<string, string>)(path => "contents:" + path), "superagent_read", "读取文件"),
        };
        using var client = new AnthropicMessagesChatClient(TestModel(), stub);

        var conversation = new List<ChatMessage>
        {
            new(ChatRole.System, "你是 Router"),
            new(ChatRole.User, "读一下 a.txt"),
            new(ChatRole.Assistant, new List<AIContent>
            {
                new FunctionCallContent("toolu_01", "superagent_read", new Dictionary<string, object?> { ["path"] = "a.txt" }),
            }),
            new(ChatRole.Tool, new List<AIContent>
            {
                // 与 MAF 实际行为一致：函数返回的 string 被包成 JsonElement(String)。
                new FunctionResultContent("toolu_01", JsonSerializer.SerializeToElement("contents:a.txt")),
            }),
        };

        var options = new ChatOptions
        {
            Instructions = "覆盖用的系统指令",
            MaxOutputTokens = 1234,
            Tools = tools,
        };
        await client.GetResponseAsync(conversation, options);

        var request = stub.Request!;
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("http://127.0.0.1:17889/v1/messages", request.RequestUri!.ToString());
        Assert.Equal("test-key", request.Headers.GetValues("x-api-key").Single());
        Assert.Equal("2023-06-01", request.Headers.GetValues("anthropic-version").Single());

        var body = JsonNode.Parse(stub.RequestBody!)!;
        Assert.Equal("CLAUDE-TEST", body["model"]!.GetValue<string>());
        Assert.Equal(1234, body["max_tokens"]!.GetValue<int>());
        var system = body["system"]!.AsArray();
        Assert.Single(system);
        Assert.Equal("覆盖用的系统指令\n\n你是 Router", system[0]!["text"]!.GetValue<string>());
        Assert.Equal("ephemeral", system[0]!["cache_control"]!["type"]!.GetValue<string>());

        var turns = body["messages"]!.AsArray();
        Assert.Equal(3, turns.Count);
        Assert.Equal("user", turns[0]!["role"]!.GetValue<string>());
        Assert.Equal("assistant", turns[1]!["role"]!.GetValue<string>());

        var toolUse = turns[1]!["content"]!.AsArray()[0]!;
        Assert.Equal("tool_use", toolUse["type"]!.GetValue<string>());
        Assert.Equal("toolu_01", toolUse["id"]!.GetValue<string>());
        Assert.Equal("superagent_read", toolUse["name"]!.GetValue<string>());
        Assert.Equal("a.txt", toolUse["input"]!["path"]!.GetValue<string>());

        var toolResult = turns[2]!["content"]!.AsArray()[0]!;
        Assert.Equal("tool_result", toolResult["type"]!.GetValue<string>());
        Assert.Equal("toolu_01", toolResult["tool_use_id"]!.GetValue<string>());
        Assert.Equal("contents:a.txt", toolResult["content"]!.GetValue<string>());
        // 最后一块打缓存断点：下一次工具循环 / 下一回合可以复用整段前缀。
        Assert.Equal("ephemeral", toolResult["cache_control"]!["type"]!.GetValue<string>());

        var tool = body["tools"]!.AsArray()[0]!;
        Assert.Equal("superagent_read", tool["name"]!.GetValue<string>());
        Assert.Equal("读取文件", tool["description"]!.GetValue<string>());
        Assert.Equal("object", tool["input_schema"]!["type"]!.GetValue<string>());
        Assert.Null(body["tool_choice"]);
    }

    [Fact]
    public async Task System_Message_Becomes_Top_Level_System_When_No_Instructions()
    {
        var stub = new StubHandler(_ => JsonResponse(ToolResponse));
        using var client = new AnthropicMessagesChatClient(TestModel(), stub);

        await client.GetResponseAsync([
            new ChatMessage(ChatRole.System, "你是 Router"),
            new ChatMessage(ChatRole.User, "hi"),
        ]);

        var body = JsonNode.Parse(stub.RequestBody!)!;
        var system = body["system"]!.AsArray();
        Assert.Single(system);
        Assert.Equal("你是 Router", system[0]!["text"]!.GetValue<string>());
        var turns = body["messages"]!.AsArray();
        Assert.Single(turns);
        Assert.Null(body["tools"]);
        Assert.Null(body["tool_choice"]);
    }

    [Fact]
    public async Task User_Image_Content_Becomes_Base64_Image_Block()
    {
        var stub = new StubHandler(_ => JsonResponse(ToolResponse));
        using var client = new AnthropicMessagesChatClient(TestModel(), stub);
        var bytes = new byte[] { 1, 2, 3, 4 };

        await client.GetResponseAsync([
            new ChatMessage(ChatRole.User, new List<AIContent>
            {
                new TextContent("看这张图"),
                new DataContent(bytes, "image/png"),
            }),
        ]);

        var body = JsonNode.Parse(stub.RequestBody!)!;
        var blocks = body["messages"]!.AsArray()[0]!["content"]!.AsArray();
        Assert.Equal(2, blocks.Count);
        Assert.Equal("text", blocks[0]!["type"]!.GetValue<string>());
        var image = blocks[1]!;
        Assert.Equal("image", image["type"]!.GetValue<string>());
        Assert.Equal("base64", image["source"]!["type"]!.GetValue<string>());
        Assert.Equal("image/png", image["source"]!["media_type"]!.GetValue<string>());
        Assert.Equal(Convert.ToBase64String(bytes), image["source"]!["data"]!.GetValue<string>());
        // 缓存断点仍落在最后一块：同一条 user 消息里文本与图片共用前缀。
        Assert.Equal("ephemeral", image["cache_control"]!["type"]!.GetValue<string>());
    }

    [Fact]
    public async Task Base_Url_With_V1_Is_Not_Duplicated()
    {
        var stub = new StubHandler(_ => JsonResponse(ToolResponse));
        using (var client = new AnthropicMessagesChatClient(TestModel("http://127.0.0.1:17889/v1/"), stub))
        {
            await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);
        }
        Assert.Equal("http://127.0.0.1:17889/v1/messages", stub.Request!.RequestUri!.ToString());

        var stub2 = new StubHandler(_ => JsonResponse(ToolResponse));
        using (var client = new AnthropicMessagesChatClient(TestModel("http://127.0.0.1:17889"), stub2))
        {
            await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);
        }
        Assert.Equal("http://127.0.0.1:17889/v1/messages", stub2.Request!.RequestUri!.ToString());
    }

    [Fact]
    public async Task Http_Error_Throws_Without_Leaking_Key()
    {
        var stub = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("{\"error\":{\"message\":\"invalid key\"}}", Encoding.UTF8, "application/json"),
        });
        using var client = new AnthropicMessagesChatClient(TestModel(), stub);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]));
        Assert.Contains("401", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("test-key", ex.Message, StringComparison.Ordinal);
    }

    private const string SsePrefix = """
        event: message_start
        data: {"type":"message_start","message":{"id":"msg_stream","type":"message","role":"assistant","usage":{"input_tokens":12,"cache_read_input_tokens":5,"cache_creation_input_tokens":7}}}

        """;

    [Fact]
    public async Task Streaming_Emits_Reasoning_And_Text_Deltas_As_They_Arrive()
    {
        var stub = new SseHandler(
            (0, SsePrefix),
            (0, """
                event: content_block_start
                data: {"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":""}}

                event: content_block_delta
                data: {"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"先看"}}

                """),
            (180, """
                event: content_block_delta
                data: {"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":" a.txt"}}

                event: content_block_stop
                data: {"type":"content_block_stop","index":0}

                event: content_block_start
                data: {"type":"content_block_start","index":1,"content_block":{"type":"text","text":""}}

                event: content_block_delta
                data: {"type":"content_block_delta","index":1,"delta":{"type":"text_delta","text":"结论"}}

                event: content_block_stop
                data: {"type":"content_block_stop","index":1}

                event: message_delta
                data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":9}}

                event: message_stop
                data: {"type":"message_stop"}

                """));

        using var client = new AnthropicMessagesChatClient(TestModel(), stub);
        var updates = new List<(ChatResponseUpdate Update, DateTimeOffset At)>();
        var reasoning = new StringBuilder();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            updates.Add((update, DateTimeOffset.UtcNow));
            foreach (var content in update.Contents)
            {
                if (content is TextReasoningContent chunk) reasoning.Append(chunk.Text);
            }
        }

        Assert.Equal("先看 a.txt", reasoning.ToString());
        var firstReasoning = updates.FindIndex(pair => pair.Update.Contents.Any(c => c is TextReasoningContent));
        Assert.True(firstReasoning >= 0);
        var last = updates[^1];
        // 第一段思考在流还开着的时候已经交付：与最后一段的到达间隔覆盖注入的 180 ms 停顿。
        Assert.True((last.At - updates[firstReasoning].At).TotalMilliseconds >= 120,
            "思考分片应在流未结束时到达，而不是收尾后一次性出现");

        var body = JsonNode.Parse(stub.RequestBody!)!;
        Assert.True(body["stream"]!.GetValue<bool>());
        Assert.Equal("text/event-stream", stub.Request!.Headers.GetValues("accept").Single());

        var usage = Assert.Single(updates.Select(pair => pair.Update).SelectMany(u => u.Contents).OfType<UsageContent>())
            .Details;
        Assert.Equal(12, usage.InputTokenCount);
        Assert.Equal(9, usage.OutputTokenCount);
        Assert.Equal(21, usage.TotalTokenCount);
        Assert.Equal(5, usage.CachedInputTokenCount);
        Assert.Equal(7, usage.AdditionalCounts!["cache_creation_input_tokens"]);
        Assert.Equal(ChatFinishReason.Stop, last.Update.FinishReason);
        Assert.Equal("msg_stream", last.Update.ResponseId);
    }

    [Fact]
    public async Task Streaming_Assembles_Tool_Use_From_Input_Json_Deltas()
    {
        var stub = new SseHandler((0, """
            event: message_start
            data: {"type":"message_start","message":{"id":"msg_tool","usage":{"input_tokens":3}}}

            event: content_block_start
            data: {"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"toolu_s","name":"superagent_read","input":{}}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"{\"path\":\"a."}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"txt\",\"line\":3}"}}

            event: content_block_stop
            data: {"type":"content_block_stop","index":0}

            event: message_delta
            data: {"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":4}}

            event: message_stop
            data: {"type":"message_stop"}

            """));

        using var client = new AnthropicMessagesChatClient(TestModel(), stub);
        var contents = new List<AIContent>();
        ChatResponseUpdate? last = null;
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            contents.AddRange(update.Contents);
            last = update;
        }

        var call = Assert.Single(contents.OfType<FunctionCallContent>());
        Assert.Equal("toolu_s", call.CallId);
        Assert.Equal("superagent_read", call.Name);
        var path = Assert.IsType<System.Text.Json.JsonElement>(call.Arguments!["path"]);
        Assert.Equal("a.txt", path.GetString());
        var line = Assert.IsType<System.Text.Json.JsonElement>(call.Arguments!["line"]);
        Assert.Equal(3, line.GetInt32());
        Assert.NotNull(last);
        Assert.Equal(ChatFinishReason.ToolCalls, last!.FinishReason);

        var usage = Assert.Single(contents.OfType<UsageContent>()).Details;
        Assert.Equal(3, usage.InputTokenCount);
        Assert.Equal(4, usage.OutputTokenCount);
    }

    [Fact]
    public async Task Streaming_Falls_Back_To_Json_When_Endpoint_Ignores_Stream()
    {
        var stub = new StubHandler(_ => JsonResponse(ToolResponse));
        using var client = new AnthropicMessagesChatClient(TestModel(), stub);

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
            updates.Add(update);

        var only = Assert.Single(updates);
        Assert.Equal(ChatRole.Assistant, only.Role);
        Assert.Equal(ChatFinishReason.ToolCalls, only.FinishReason);
        Assert.Contains(only.Contents, c => c is TextContent { Text: "我先读文件" });
        Assert.Contains(only.Contents, c => c is FunctionCallContent { Name: "superagent_read" });
        Assert.True(JsonNode.Parse(stub.RequestBody!)!["stream"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Streaming_Error_Event_Throws_And_Redacts()
    {
        var stub = new SseHandler((0, """
            event: message_start
            data: {"type":"message_start","message":{"id":"msg_err"}}

            event: error
            data: {"type":"error","error":{"type":"overloaded_error","message":"busy test-key"}}

            """));
        using var client = new AnthropicMessagesChatClient(TestModel(), stub);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
            {
            }
        });
        Assert.Contains("overloaded_error", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("test-key", ex.Message, StringComparison.Ordinal);
        Assert.Contains("<redacted>", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Streaming_Empty_Stream_Fails_With_Visible_Error()
    {
        var stub = new SseHandler();
        using var client = new AnthropicMessagesChatClient(TestModel(), stub);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
            {
            }
        });
        Assert.Contains("SSE", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Tool_Mode_Is_Mapped_To_ToolChoice()
    {
        var tools = TestTools();

        var auto = await SendAndReadBodyAsync(new ChatOptions { Tools = tools, ToolMode = ChatToolMode.Auto });
        Assert.Null(auto["tool_choice"]);

        var autoNoParallel = await SendAndReadBodyAsync(new ChatOptions
        {
            Tools = tools,
            ToolMode = ChatToolMode.Auto,
            AllowMultipleToolCalls = false,
        });
        Assert.Equal("auto", autoNoParallel["tool_choice"]!["type"]!.GetValue<string>());
        Assert.True(autoNoParallel["tool_choice"]!["disable_parallel_tool_use"]!.GetValue<bool>());

        var requireAny = await SendAndReadBodyAsync(new ChatOptions
        {
            Tools = tools,
            ToolMode = ChatToolMode.RequireAny,
            AllowMultipleToolCalls = false,
        });
        Assert.Equal("any", requireAny["tool_choice"]!["type"]!.GetValue<string>());
        Assert.True(requireAny["tool_choice"]!["disable_parallel_tool_use"]!.GetValue<bool>());

        var requireSpecific = await SendAndReadBodyAsync(new ChatOptions
        {
            Tools = tools,
            ToolMode = ChatToolMode.RequireSpecific("superagent_read"),
        });
        Assert.Equal("tool", requireSpecific["tool_choice"]!["type"]!.GetValue<string>());
        Assert.Equal("superagent_read", requireSpecific["tool_choice"]!["name"]!.GetValue<string>());

        var none = await SendAndReadBodyAsync(new ChatOptions { Tools = tools, ToolMode = ChatToolMode.None });
        Assert.Null(none["tools"]);
        Assert.Null(none["tool_choice"]);
    }

    [Fact]
    public async Task Sampling_Options_Are_Mapped_When_Reasoning_Is_Off()
    {
        var body = await SendAndReadBodyAsync(new ChatOptions
        {
            Temperature = 0.2f,
            TopP = 0.9f,
            TopK = 40,
            StopSequences = ["<END>", "DONE"],
        });
        Assert.Equal(0.2, body["temperature"]!.GetValue<double>(), 4);
        Assert.Equal(0.9, body["top_p"]!.GetValue<double>(), 4);
        Assert.Equal(40, body["top_k"]!.GetValue<int>());
        var stops = body["stop_sequences"]!.AsArray();
        Assert.Equal(2, stops.Count);
        Assert.Equal("<END>", stops[0]!.GetValue<string>());
        Assert.Equal("DONE", stops[1]!.GetValue<string>());
        Assert.Null(body["thinking"]);

        var disabled = await SendAndReadBodyAsync(new ChatOptions
        {
            Reasoning = new ReasoningOptions { Effort = ReasoningEffort.None },
        });
        Assert.Equal("disabled", disabled["thinking"]!["type"]!.GetValue<string>());
        Assert.Null(disabled["thinking"]!["budget_tokens"]);

        var absent = await SendAndReadBodyAsync(new ChatOptions());
        Assert.Null(absent["thinking"]);
        Assert.Null(absent["temperature"]);
        Assert.Null(absent["stop_sequences"]);
    }

    [Fact]
    public async Task Thinking_Excludes_Sampling_Options()
    {
        var body = await SendAndReadBodyAsync(new ChatOptions
        {
            Temperature = 0.2f,
            TopP = 0.9f,
            TopK = 40,
            StopSequences = ["<END>"],
            Reasoning = new ReasoningOptions { Effort = ReasoningEffort.High },
        });
        Assert.Equal("enabled", body["thinking"]!["type"]!.GetValue<string>());
        Assert.Null(body["temperature"]);
        Assert.Null(body["top_p"]);
        Assert.Null(body["top_k"]);

        // stop_sequences 与 thinking 不冲突，仍然下发。
        Assert.Single(body["stop_sequences"]!.AsArray());
    }

    [Fact]
    public async Task Thinking_Budget_Stays_Below_MaxTokens()
    {
        // 默认 max_tokens=8192，Medium 的 8192 必须下调到 8191。
        var medium = await SendAndReadBodyAsync(new ChatOptions
        {
            Reasoning = new ReasoningOptions { Effort = ReasoningEffort.Medium },
        });
        Assert.Equal(8192, medium["max_tokens"]!.GetValue<int>());
        Assert.Equal(8191, medium["thinking"]!["budget_tokens"]!.GetValue<int>());

        var capped = await SendAndReadBodyAsync(new ChatOptions
        {
            MaxOutputTokens = 2000,
            Reasoning = new ReasoningOptions { Effort = ReasoningEffort.High },
        });
        Assert.Equal(2000, capped["max_tokens"]!.GetValue<int>());
        Assert.Equal(1999, capped["thinking"]!["budget_tokens"]!.GetValue<int>());

        // 没有空间放下 budget 时给出可读错误，请求不发出。
        var stub = new StubHandler(_ => JsonResponse(ToolResponse));
        using var client = new AnthropicMessagesChatClient(TestModel(), stub);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "hi")],
            new ChatOptions
            {
                MaxOutputTokens = 1,
                Reasoning = new ReasoningOptions { Effort = ReasoningEffort.Low },
            }));
        Assert.Contains("max_tokens", ex.Message, StringComparison.Ordinal);
        Assert.Null(stub.Request);
    }

    [Fact]
    public async Task Structured_Response_Format_Is_Rejected()
    {
        var stub = new StubHandler(_ => JsonResponse(ToolResponse));
        using var client = new AnthropicMessagesChatClient(TestModel(), stub);

        await Assert.ThrowsAsync<NotSupportedException>(() => client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "hi")],
            new ChatOptions { ResponseFormat = ChatResponseFormat.Json }));
        Assert.Null(stub.Request);
    }

    [Fact]
    public async Task Tool_Result_Exception_Is_Marked_Error()
    {
        var stub = new StubHandler(_ => JsonResponse(ToolResponse));
        using var client = new AnthropicMessagesChatClient(TestModel(), stub);

        await client.GetResponseAsync([
            new ChatMessage(ChatRole.Assistant, new List<AIContent>
            {
                new FunctionCallContent("toolu_01", "superagent_read", new Dictionary<string, object?> { ["path"] = "a.txt" }),
            }),
            new ChatMessage(ChatRole.Tool, new List<AIContent>
            {
                new FunctionResultContent("toolu_01", "boom") { Exception = new InvalidOperationException("boom") },
            }),
        ]);

        var body = JsonNode.Parse(stub.RequestBody!)!;
        var toolResult = body["messages"]!.AsArray()[1]!["content"]!.AsArray()[0]!;
        Assert.Equal("tool_result", toolResult["type"]!.GetValue<string>());
        Assert.True(toolResult["is_error"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Tool_Result_Image_Becomes_Content_Block_Array()
    {
        var stub = new StubHandler(_ => JsonResponse(ToolResponse));
        using var client = new AnthropicMessagesChatClient(TestModel(), stub);
        var bytes = new byte[] { 1, 2, 3 };

        await client.GetResponseAsync([
            new ChatMessage(ChatRole.User, "读图"),
            new ChatMessage(ChatRole.Assistant, new List<AIContent>
            {
                new FunctionCallContent("toolu_01", "superagent_read",
                    new Dictionary<string, object?> { ["path"] = "shot.png" }),
            }),
            new ChatMessage(ChatRole.Tool, new List<AIContent>
            {
                new FunctionResultContent("toolu_01", new AIContent[]
                {
                    new TextContent("[图片] shot.png"),
                    new DataContent(bytes, "image/png"),
                }),
            }),
        ]);

        var body = JsonNode.Parse(stub.RequestBody!)!;
        var toolResult = body["messages"]!.AsArray()[2]!["content"]!.AsArray()[0]!;
        Assert.Equal("tool_result", toolResult["type"]!.GetValue<string>());
        var parts = toolResult["content"]!.AsArray();
        Assert.Equal(2, parts.Count);
        Assert.Equal("text", parts[0]!["type"]!.GetValue<string>());
        Assert.Equal("image", parts[1]!["type"]!.GetValue<string>());
        Assert.Equal("image/png", parts[1]!["source"]!["media_type"]!.GetValue<string>());
        Assert.Equal(Convert.ToBase64String(bytes), parts[1]!["source"]!["data"]!.GetValue<string>());
    }

    [Fact]
    public async Task Agent_Tool_Image_Reaches_Next_Request_As_Image_Block()
    {
        var attempts = 0;
        var stub = new StubHandler(_ =>
        {
            attempts++;
            return JsonResponse(attempts == 1 ? ToolResponse : EndResponse);
        });
        var bytes = new byte[] { 1, 2, 3 };
        var tools = new List<AITool>
        {
            AIFunctionFactory.Create((Func<string, int, AIContent[]>)((path, line) => new AIContent[]
            {
                new TextContent("[图片] " + path),
                new DataContent(bytes, "image/png"),
            }), "superagent_read", "读取图片"),
        };
        using var client = new AnthropicMessagesChatClient(TestModel(), stub);
        var agent = client.AsAIAgent(new ChatClientAgentOptions
        {
            ChatOptions = new ChatOptions { Tools = tools },
        });

        await agent.RunAsync("读图");

        // MAF 的 FunctionInvokingChatClient 必须把工具返回的 AIContent[] 原样保留到下一请求。
        Assert.Equal(2, attempts);
        var body = JsonNode.Parse(stub.RequestBody!)!;
        var toolResult = body["messages"]!.AsArray()[^1]!["content"]!.AsArray()[0]!;
        Assert.Equal("tool_result", toolResult["type"]!.GetValue<string>());
        var parts = toolResult["content"]!.AsArray();
        Assert.Equal(2, parts.Count);
        Assert.Equal("text", parts[0]!["type"]!.GetValue<string>());
        Assert.Equal("image", parts[1]!["type"]!.GetValue<string>());
        Assert.Equal(Convert.ToBase64String(bytes), parts[1]!["source"]!["data"]!.GetValue<string>());
    }

    [Fact]
    public async Task Http_200_Error_Payload_Throws()
    {
        const string errorPayload = """
            {"type":"error","error":{"type":"invalid_request_error","message":"bad request"}}
            """;
        var stub = new StubHandler(_ => JsonResponse(errorPayload));
        using var client = new AnthropicMessagesChatClient(TestModel(), stub);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]));
        Assert.Contains("invalid_request_error", ex.Message, StringComparison.Ordinal);
        Assert.Contains("bad request", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Error_Payload_Redacts_Api_Key_And_Header_Secrets()
    {
        const string errorPayload = """
            {"type":"error","error":{"type":"authentication_error","message":"key test-key rejected; header-secret also bad"}}
            """;
        var stub = new StubHandler(_ => JsonResponse(errorPayload));
        var model = TestModel(extraHeaders: new Dictionary<string, string> { ["x-api-key"] = "header-secret" });
        using var client = new AnthropicMessagesChatClient(model, stub);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]));
        Assert.DoesNotContain("test-key", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("header-secret", ex.Message, StringComparison.Ordinal);
        Assert.Contains("<redacted>", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Instructions_And_System_Messages_Are_Concatenated()
    {
        var stub = new StubHandler(_ => JsonResponse(ToolResponse));
        using var client = new AnthropicMessagesChatClient(TestModel(), stub);

        await client.GetResponseAsync(
            [
                new ChatMessage(ChatRole.System, "系统约束"),
                new ChatMessage(ChatRole.System, "第二条系统消息"),
                new ChatMessage(ChatRole.User, "hi"),
            ],
            new ChatOptions { Instructions = "路由指令" });

        var body = JsonNode.Parse(stub.RequestBody!)!;
        Assert.Equal("路由指令\n\n系统约束\n\n第二条系统消息", body["system"]!.AsArray()[0]!["text"]!.GetValue<string>());
        Assert.Single(body["messages"]!.AsArray());
    }

    [Fact]
    public async Task Model_MaxOutputTokens_Is_The_Default_MaxTokens()
    {
        var stub = new StubHandler(_ => JsonResponse(ToolResponse));
        using var client = new AnthropicMessagesChatClient(TestModel(maxOutputTokens: 32000), stub);

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);
        Assert.Equal(32000, JsonNode.Parse(stub.RequestBody!)!["max_tokens"]!.GetValue<int>());

        var stub2 = new StubHandler(_ => JsonResponse(ToolResponse));
        using var client2 = new AnthropicMessagesChatClient(TestModel(maxOutputTokens: 32000), stub2);
        await client2.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], new ChatOptions { MaxOutputTokens = 500 });
        Assert.Equal(500, JsonNode.Parse(stub2.RequestBody!)!["max_tokens"]!.GetValue<int>());
    }

    private static List<AITool> TestTools() =>
    [
        AIFunctionFactory.Create((Func<string, string>)(path => "contents:" + path), "superagent_read", "读取文件"),
    ];

    private static async Task<JsonObject> SendAndReadBodyAsync(ChatOptions? options)
    {
        var stub = new StubHandler(_ => JsonResponse(ToolResponse));
        using var client = new AnthropicMessagesChatClient(TestModel(), stub);
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], options);
        return JsonNode.Parse(stub.RequestBody!)!.AsObject();
    }

    private static SuperagentModel TestModel(
        string baseUrl = "http://127.0.0.1:17889/v1",
        int? maxOutputTokens = null,
        IReadOnlyDictionary<string, string>? extraHeaders = null) => new(
        Key: "test|CLAUDE-TEST",
        DisplayName: "MyFlicker Test",
        ModelId: "CLAUDE-TEST",
        BaseUrl: baseUrl,
        ApiKey: "test-key",
        ApiKeyEnv: null,
        ContextWindow: 200000,
        MaxOutputTokens: maxOutputTokens,
        ReasoningEfforts: new Dictionary<string, string>(),
        ExtraHeaders: extraHeaders ?? new Dictionary<string, string>(),
        Source: SuperagentModel.SourceGrok);

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    /// <summary>按时间间隔写出多段 SSE 文本的替身端点：验证分片在流未结束时即到达。</summary>
    private sealed class SseHandler : HttpMessageHandler
    {
        private readonly IReadOnlyList<(int DelayMs, string Text)> _frames;

        public SseHandler(params (int DelayMs, string Text)[] frames) => _frames = frames;

        public HttpRequestMessage? Request { get; private set; }

        public string? RequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Request = request;
            RequestBody = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            var stream = new ChannelStream();
            _ = Task.Run(async () =>
            {
                try
                {
                    foreach (var (delay, text) in _frames)
                    {
                        if (delay > 0) await Task.Delay(delay, CancellationToken.None);
                        // C# 原始字符串会吃掉收尾换行：这里补足事件分隔的空行。
                        stream.Write(text.EndsWith('\n') ? text + "\n" : text + "\n\n");
                    }
                }
                finally
                {
                    stream.Complete();
                }
            });
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
            response.Content.Headers.ContentType =
                new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
            return response;
        }
    }

    /// <summary>无阻塞读的字节通道：写入端可以按真实时间间隔追加，HTTP 读取端逐块消费。</summary>
    private sealed class ChannelStream : Stream
    {
        private readonly System.Threading.Channels.Channel<byte[]> _channel =
            System.Threading.Channels.Channel.CreateUnbounded<byte[]>();
        private byte[]? _current;
        private int _offset;

        public void Write(string text) => _channel.Writer.TryWrite(Encoding.UTF8.GetBytes(text));

        public void Complete() => _channel.Writer.TryComplete();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!await EnsureAsync(cancellationToken)) return 0;
            var take = Math.Min(buffer.Length, _current!.Length - _offset);
            _current.AsSpan(_offset, take).CopyTo(buffer.Span);
            _offset += take;
            return take;
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).GetAwaiter().GetResult();

        private async ValueTask<bool> EnsureAsync(CancellationToken cancellationToken)
        {
            if (_current is not null && _offset < _current.Length) return true;
            _current = null;
            _offset = 0;
            while (await _channel.Reader.WaitToReadAsync(cancellationToken))
            {
                if (_channel.Reader.TryRead(out var chunk) && chunk.Length > 0)
                {
                    _current = chunk;
                    _offset = 0;
                    return true;
                }
            }
            return false;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>记录请求并按回调返回响应；不打开任何端口。</summary>
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }

        public string? RequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = request;
            RequestBody = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return respond(request);
        }
    }
}
