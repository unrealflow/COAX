using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core.Acp;
using Xunit;

namespace ChatACP.WorkerServer.Tests.Acp;

/// <summary>B2-1（C-01）：pending 带 sessionId，CancelPendingByMethod 支持按会话过滤。</summary>
public sealed class AcpClientPendingTests
{
    [Fact]
    public async Task CancelPendingByMethod_Filters_By_SessionId()
    {
        var duplex = new FakeDuplex();
        await using var client = new AcpClient { HoldOnDuplexClose = true };
        client.AttachDuplex(duplex);
        await duplex.ReadLoopStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var promptA = client.RequestAsync("session/prompt",
            new JsonObject { ["sessionId"] = "A", ["prompt"] = new JsonArray() }, 0);
        var promptB = client.RequestAsync("session/prompt",
            new JsonObject { ["sessionId"] = "B", ["prompt"] = new JsonArray() }, 0);
        // 写循环异步（B3-3），等两帧都上管道再断言。
        for (var i = 0; i < 100 && duplex.RequestsOf("session/prompt").Count < 2; i++)
            await Task.Delay(20);
        Assert.Equal(2, duplex.RequestsOf("session/prompt").Count);

        var released = client.CancelPendingByMethod("session/prompt",
            new OperationCanceledException("cancel A"), "A");
        Assert.Equal(1, released);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => promptA.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(promptB.IsCompleted);

        var requestB = duplex.RequestsOf("session/prompt")
            .Single(r => Str(r["params"]?["sessionId"]) == "B");
        duplex.Respond(requestB, new JsonObject { ["stopReason"] = "end_turn" });
        var resultB = await promptB.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("end_turn", Str(resultB["stopReason"]));
    }

    [Fact]
    public async Task CancelPendingByMethod_Without_Session_Releases_All_Matching_Pending()
    {
        var duplex = new FakeDuplex();
        await using var client = new AcpClient { HoldOnDuplexClose = true };
        client.AttachDuplex(duplex);
        await duplex.ReadLoopStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var promptA = client.RequestAsync("session/prompt",
            new JsonObject { ["sessionId"] = "A", ["prompt"] = new JsonArray() }, 0);
        var promptB = client.RequestAsync("session/prompt",
            new JsonObject { ["sessionId"] = "B", ["prompt"] = new JsonArray() }, 0);
        var modelA = client.RequestAsync("session/set_model",
            new JsonObject { ["sessionId"] = "A", ["modelId"] = "m" }, 0);

        var released = client.CancelPendingByMethod("session/prompt",
            new OperationCanceledException("cancel all"));
        Assert.Equal(2, released);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => promptA.WaitAsync(TimeSpan.FromSeconds(5)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => promptB.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(modelA.IsCompleted);
    }

    private static string? Str(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private sealed class FakeDuplex : IAcpDuplex
    {
        private readonly object _gate = new();
        private Action<string>? _onLine;

        public TaskCompletionSource ReadLoopStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<JsonObject> Sent { get; } = [];

        public Task SendLineAsync(string line, CancellationToken ct = default)
        {
            if (JsonNode.Parse(line) is JsonObject msg)
            {
                lock (_gate) Sent.Add(msg);
            }
            return Task.CompletedTask;
        }

        public async Task RunReadLoopAsync(Action<string> onLine, CancellationToken ct)
        {
            lock (_gate) _onLine = onLine;
            ReadLoopStarted.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { /* 测试结束关闭 */ }
        }

        public Task CloseAsync() => Task.CompletedTask;

        public void Respond(JsonObject request, JsonObject result)
        {
            Action<string>? onLine;
            lock (_gate) onLine = _onLine;
            onLine?.Invoke(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = request["id"]!.DeepClone(),
                ["result"] = result,
            }.ToJsonString());
        }

        public List<JsonObject> RequestsOf(string method)
        {
            lock (_gate) return Sent.Where(m => Str(m["method"]) == method).ToList();
        }
    }
}
