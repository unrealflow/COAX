using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using Coax.Desktop.Services.Superagent;
using Microsoft.Extensions.AI;
using Xunit;

namespace Coax.Desktop.Tests.Superagent;

/// <summary>B3-3（C-14）：重试 / Retry-After / 每请求超时 / SSE 坏事件容错 / 诊断结算 / 脱敏形态。</summary>
public sealed class AnthropicMessagesChatClientRetryTests
{
    private const string OkResponse = """
        {"id":"msg_1","type":"message","role":"assistant","content":[{"type":"text","text":"ok"}],"stop_reason":"end_turn","usage":{"input_tokens":1,"output_tokens":1}}
        """;

    [Fact]
    public async Task NonStreaming_429_Retries_With_RetryAfter_And_Rebuilds_Request()
    {
        var attempts = 0;
        var handler = new DelegateHandler(_ =>
        {
            attempts++;
            if (attempts == 1)
            {
                var tooMany = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent(
                        "{\"type\":\"error\",\"error\":{\"type\":\"rate_limit_error\",\"message\":\"slow down\"}}",
                        Encoding.UTF8, "application/json"),
                };
                tooMany.Headers.TryAddWithoutValidation("Retry-After", "0");
                return tooMany;
            }
            return JsonResponse(OkResponse);
        });
        using var client = new AnthropicMessagesChatClient(TestModel(), handler);
        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);
        Assert.Equal(2, attempts);
        Assert.Contains(response.Messages[0].Contents, c => c is TextContent { Text: "ok" });
    }

    [Fact]
    public async Task NonStreaming_429_Rebuilds_HttpRequestMessage_Each_Attempt()
    {
        var attempts = 0;
        var seen = new List<HttpRequestMessage>();
        var handler = new DelegateHandler(request =>
        {
            attempts++;
            seen.Add(request);
            if (attempts == 1)
            {
                var tooMany = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("{\"error\":{\"message\":\"limit\"}}", Encoding.UTF8, "application/json"),
                };
                tooMany.Headers.TryAddWithoutValidation("Retry-After", "0");
                return tooMany;
            }
            return JsonResponse(OkResponse);
        });
        using var client = new AnthropicMessagesChatClient(TestModel(), handler);
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);
        Assert.Equal(2, attempts);
        Assert.False(ReferenceEquals(seen[0], seen[1]));
    }

    [Fact]
    public void RetryAfter_Parses_Seconds_And_HttpDate_With_Cap()
    {
        var now = new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal(TimeSpan.FromSeconds(3), AnthropicMessagesChatClient.ParseRetryAfterValue("3", now));
        Assert.Equal(TimeSpan.FromSeconds(10),
            AnthropicMessagesChatClient.ParseRetryAfterValue(now.AddSeconds(10).ToString("R"), now));
        Assert.Equal(TimeSpan.FromSeconds(30), AnthropicMessagesChatClient.ParseRetryAfterValue("120", now));
        Assert.Equal(TimeSpan.Zero,
            AnthropicMessagesChatClient.ParseRetryAfterValue(now.AddSeconds(-5).ToString("R"), now));
        Assert.Null(AnthropicMessagesChatClient.ParseRetryAfterValue("nonsense", now));
        Assert.Null(AnthropicMessagesChatClient.ParseRetryAfterValue(" ", now));
    }

    [Fact]
    public async Task NonStreaming_5xx_Retries_To_Limit_And_Settles_Diagnostic_Once()
    {
        var attempts = 0;
        var handler = new DelegateHandler(_ =>
        {
            attempts++;
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent("{\"error\":{\"type\":\"overloaded_error\",\"message\":\"busy\"}}",
                    Encoding.UTF8, "application/json"),
            };
        });
        var logs = new List<string>();
        using var client = new AnthropicMessagesChatClient(TestModel(), handler, logs.Add);
        client.RetryDelays = [TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1)];
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]));
        Assert.Equal(3, attempts);
        Assert.Contains("503", ex.Message, StringComparison.Ordinal);
        Assert.Contains("overloaded_error", ex.Message, StringComparison.Ordinal);
        var line = Assert.Single(logs, l => l.StartsWith("Super agent 模型调用 #", StringComparison.Ordinal));
        Assert.Contains("失败=HTTP 503", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NonStreaming_401_Is_Not_Retried()
    {
        var attempts = 0;
        var handler = new DelegateHandler(_ =>
        {
            attempts++;
            return new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("{\"error\":{\"type\":\"authentication_error\",\"message\":\"bad key\"}}",
                    Encoding.UTF8, "application/json"),
            };
        });
        using var client = new AnthropicMessagesChatClient(TestModel(), handler);
        client.RetryDelays = [TimeSpan.FromMilliseconds(1)];
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]));
        Assert.Equal(1, attempts);
        Assert.DoesNotContain("test-key", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Streaming_Retries_Retryable_Status_Before_Streaming()
    {
        var attempts = 0;
        var handler = new DelegateHandler(_ =>
        {
            attempts++;
            if (attempts == 1)
            {
                var tooMany = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("{\"error\":{\"type\":\"rate_limit_error\",\"message\":\"slow\"}}",
                        Encoding.UTF8, "application/json"),
                };
                tooMany.Headers.TryAddWithoutValidation("Retry-After", "0");
                return tooMany;
            }
            return SseResponse("""
                event: message_start
                data: {"type":"message_start","message":{"id":"msg_s","role":"assistant","usage":{"input_tokens":1}}}

                event: content_block_start
                data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}

                event: content_block_delta
                data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"hello"}}

                event: message_stop
                data: {"type":"message_stop"}

                """);
        });
        using var client = new AnthropicMessagesChatClient(TestModel(), handler);
        client.RetryDelays = [TimeSpan.FromMilliseconds(1)];
        var text = new StringBuilder();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            foreach (var content in update.Contents)
                if (content is TextContent chunk) text.Append(chunk.Text);
        }
        Assert.Equal("hello", text.ToString());
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task Streaming_Skips_Malformed_Event_And_Continues()
    {
        var logs = new List<string>();
        var handler = new DelegateHandler(_ => SseResponse("""
            event: message_start
            data: {"type":"message_start","message":{"id":"msg_s","role":"assistant"}}

            event: content_block_delta
            data: {not json}

            event: content_block_start
            data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"after"}}

            event: message_stop
            data: {"type":"message_stop"}

            """));
        using var client = new AnthropicMessagesChatClient(TestModel(), handler, logs.Add);
        var text = new StringBuilder();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            foreach (var content in update.Contents)
                if (content is TextContent chunk) text.Append(chunk.Text);
        }
        Assert.Equal("after", text.ToString());
        Assert.Equal(1, client.SkippedEventsForTest);
        Assert.Contains(logs, l => l.Contains("流事件已跳过", StringComparison.Ordinal));
        Assert.DoesNotContain(logs, l => l.Contains("失败=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Streaming_Aborts_After_Consecutive_Bad_Event_Threshold()
    {
        var sse = new StringBuilder();
        sse.Append("data: {\"type\":\"message_start\",\"message\":{\"id\":\"m\"}}\n\n");
        for (var i = 0; i < 9; i++) sse.Append("data: {bad").Append(i).Append("}\n\n");
        var logs = new List<string>();
        var handler = new DelegateHandler(_ => SseResponse(sse.ToString()));
        using var client = new AnthropicMessagesChatClient(TestModel(), handler, logs.Add);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
            {
            }
        });
        Assert.Contains("连续", ex.Message, StringComparison.Ordinal);
        Assert.Equal(9, client.SkippedEventsForTest);
        Assert.Contains(logs, l => l.Contains("失败=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Streaming_Bad_Event_Logs_Are_Rate_Limited()
    {
        var sse = new StringBuilder();
        sse.Append("data: {\"type\":\"message_start\",\"message\":{\"id\":\"m\"}}\n\n");
        for (var i = 0; i < 9; i++) sse.Append("data: {bad").Append(i).Append("}\n\n");
        var logs = new List<string>();
        var handler = new DelegateHandler(_ => SseResponse(sse.ToString()));
        using var client = new AnthropicMessagesChatClient(TestModel(), handler, logs.Add);
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
            {
            }
        });

        Assert.Equal(9, client.SkippedEventsForTest);
        // 前 3 条逐条 + 第 8 条（skipped % 8 == 0）一条，共 4 条。
        Assert.Equal(4, logs.Count(l => l.Contains("流事件已跳过", StringComparison.Ordinal)));
        Assert.Contains(logs, l => l.Contains("失败=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Request_Timeout_Throws_OperationCanceledException_Without_Retry()
    {
        var attempts = 0;
        var handler = new HangingHandler(() => Interlocked.Increment(ref attempts));
        using var client = new AnthropicMessagesChatClient(TestModel(), handler);
        client.RequestTimeout = TimeSpan.FromMilliseconds(150);
        client.RetryDelays = [TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1)];
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]));
        sw.Stop();
        Assert.Equal(1, attempts);
        Assert.True(sw.ElapsedMilliseconds < 2000, $"timeout took {sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task Caller_Cancellation_Is_Not_Retried()
    {
        var attempts = 0;
        var handler = new HangingHandler(() => Interlocked.Increment(ref attempts));
        using var client = new AnthropicMessagesChatClient(TestModel(), handler);
        client.RetryDelays = [TimeSpan.FromMilliseconds(1)];
        using var cts = new CancellationTokenSource(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: cts.Token));
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task Streaming_Request_Timeout_Covers_Headers_Not_Body()
    {
        var sse = """
            event: message_start
            data: {"type":"message_start","message":{"id":"msg_slow","role":"assistant","usage":{"input_tokens":1}}}

            event: content_block_start
            data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"late"}}

            event: message_stop
            data: {"type":"message_stop"}

            """;
        var handler = new DelayedBodyHandler(sse, delayMs: 400);
        using var client = new AnthropicMessagesChatClient(TestModel(), handler);
        // 请求时限远短于正文停顿：只应约束发送 + 响应头，SSE 正文不被 10 分钟级请求时限截断。
        client.RequestTimeout = TimeSpan.FromMilliseconds(120);
        var text = new StringBuilder();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            foreach (var content in update.Contents)
                if (content is TextContent chunk) text.Append(chunk.Text);
        }
        Assert.Equal("late", text.ToString());
    }

    [Fact]
    public async Task Streaming_Header_Timeout_Settles_Diagnostic_As_Timeout()
    {
        var logs = new List<string>();
        var handler = new HangingHandler(() => { });
        using var client = new AnthropicMessagesChatClient(TestModel(), handler, logs.Add);
        client.RequestTimeout = TimeSpan.FromMilliseconds(120);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
            {
            }
        });
        var line = Assert.Single(logs, l => l.StartsWith("Super agent 模型调用 #", StringComparison.Ordinal));
        Assert.Contains("失败=超时", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Redact_Covers_Short_Empty_Keys_And_Credential_Patterns()
    {
        const string errorPayload = """
            {"type":"error","error":{"type":"authentication_error","message":"Authorization: Bearer hdr-token-123 x-api-key: hdr-key-456 sk-ant-deadbeef1234 ?token=url-secret-789 ?api_key=qkey-000 Bearer standalone-token-aaa keep abc"}}
            """;
        var model = TestModel(apiKey: "abc", extraHeaders: new Dictionary<string, string>
        {
            ["authorization"] = "   ",
            ["x-api-key"] = "",
        });
        using var client = new AnthropicMessagesChatClient(model, new DelegateHandler(_ => JsonResponse(errorPayload)));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]));
        Assert.DoesNotContain("hdr-token-123", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("hdr-key-456", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("deadbeef1234", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("url-secret-789", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("qkey-000", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("standalone-token-aaa", ex.Message, StringComparison.Ordinal);
        Assert.Contains("keep abc", ex.Message, StringComparison.Ordinal);
        Assert.Contains("<redacted>", ex.Message, StringComparison.Ordinal);
    }

    private static SuperagentModel TestModel(string apiKey = "test-key",
        IReadOnlyDictionary<string, string>? extraHeaders = null) => new(
        Key: "test|CLAUDE-TEST",
        DisplayName: "MyFlicker Test",
        ModelId: "CLAUDE-TEST",
        BaseUrl: "http://127.0.0.1:17889/v1",
        ApiKey: apiKey,
        ApiKeyEnv: null,
        ContextWindow: 200000,
        MaxOutputTokens: null,
        ReasoningEfforts: new Dictionary<string, string>(),
        ExtraHeaders: extraHeaders ?? new Dictionary<string, string>(),
        Source: SuperagentModel.SourceGrok);

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage SseResponse(string sse) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(sse.EndsWith('\n') ? sse + "\n" : sse + "\n\n", Encoding.UTF8, "text/event-stream"),
    };

    private sealed class DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(respond(request));
        }
    }

    private sealed class HangingHandler(Action onAttempt) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            onAttempt();
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException("unreachable");
        }
    }

    /// <summary>立即返回 SSE 响应头，正文首块延迟 delayMs 才到达（验证流式请求时限只覆盖响应头）。</summary>
    private sealed class DelayedBodyHandler(string sse, int delayMs) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var content = new DelayedSseContent(sse, delayMs);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private sealed class DelayedSseContent(string sse, int delayMs) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new NotSupportedException();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromResult<Stream>(new DelayedSseStream(Encoding.UTF8.GetBytes(sse), delayMs));
    }

    private sealed class DelayedSseStream(byte[] data, int delayMs) : Stream
    {
        private int _offset;
        private bool _delayed;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_delayed)
            {
                _delayed = true;
                await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
            }
            if (_offset >= data.Length) return 0;
            var n = Math.Min(buffer.Length, data.Length - _offset);
            data.AsSpan(_offset, n).CopyTo(buffer.Span);
            _offset += n;
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
