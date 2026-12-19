using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core;
using ChatACP.WorkerServer.Core.Acp;
using Xunit;

namespace ChatACP.WorkerServer.Tests.Acp;

/// <summary>B3-3（C-12）：单写者写队列 + 有界反向请求闸门（交互方法不占槽）。</summary>
public sealed class AcpClientWriteQueueTests
{
    [Fact]
    public async Task Concurrent_Requests_Write_Without_Interleaving_And_All_Complete()
    {
        var duplex = new FakeDuplex { SendDelayMs = 5 };
        await using var client = new AcpClient { HoldOnDuplexClose = true };
        client.AttachDuplex(duplex);
        await duplex.ReadLoopStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var tasks = Enumerable.Range(0, 20)
            .Select(i => Task.Run(() => client.RequestAsync("session/ping",
                new JsonObject { ["i"] = i }, timeoutMs: 0)))
            .ToArray();
        var requests = await WaitForRequestsAsync(duplex, "session/ping", 20);
        Assert.Equal(1, duplex.MaxConcurrentSends);
        Assert.Equal(20, requests.Select(r => r["id"]!.GetValue<long>()).Distinct().Count());

        foreach (var request in requests)
            duplex.Respond(request, new JsonObject { ["ok"] = true });
        var results = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.All(results, r => Assert.True(r["ok"]!.GetValue<bool>()));
    }

    [Fact]
    public async Task Reverse_NonInteractive_Requests_Respect_Concurrency_Gate()
    {
        var duplex = new FakeDuplex();
        var twoStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        await using var client = new AcpClient { HoldOnDuplexClose = true, ReverseRequestConcurrency = 2 };
        client.RequestHandler = async (method, _) =>
        {
            if (method != "fs/read_text_file") return null;
            if (Interlocked.Increment(ref started) == 2) twoStarted.TrySetResult();
            await release.Task.ConfigureAwait(false);
            return new JsonObject { ["content"] = "ok" };
        };
        client.AttachDuplex(duplex);
        await duplex.ReadLoopStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        for (var i = 1; i <= 6; i++)
            duplex.PushRequest(i, "fs/read_text_file", new JsonObject { ["path"] = $"f{i}" });

        await twoStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => client.ReverseWaiting == 4, "4 reverse requests should wait for the gate");
        Assert.Equal(2, client.ReverseInFlight);
        Assert.Equal(2, client.ReversePeakInFlight);

        release.TrySetResult();
        await WaitUntilAsync(() => duplex.Responses.Count == 6, "all 6 reverse requests should be answered");
        Assert.Equal(2, client.ReversePeakInFlight);
        Assert.Equal(0, client.ReverseInFlight);
        Assert.Equal(0, client.ReverseWaiting);
        Assert.All(Enumerable.Range(1, 6), id => Assert.Single(duplex.ResponsesOfId(id)));
    }

    [Fact]
    public async Task Interactive_Reverse_Request_Bypasses_Saturated_Gate()
    {
        var duplex = new FakeDuplex();
        var fsStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = new AcpClient { HoldOnDuplexClose = true, ReverseRequestConcurrency = 1 };
        client.RequestHandler = async (method, _) =>
        {
            if (method == "fs/read_text_file")
            {
                fsStarted.TrySetResult();
                await release.Task.ConfigureAwait(false);
                return new JsonObject();
            }
            if (method == "session/request_permission")
                return new JsonObject { ["outcome"] = new JsonObject { ["optionId"] = "allow" } };
            return null;
        };
        client.AttachDuplex(duplex);
        await duplex.ReadLoopStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        duplex.PushRequest(1, "fs/read_text_file", new JsonObject());
        await fsStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        duplex.PushRequest(2, "fs/write_text_file", new JsonObject());
        duplex.PushRequest(3, "session/request_permission", new JsonObject());

        await WaitUntilAsync(() => duplex.ResponsesOfId(3).Count == 1, "permission reply should not wait for the gate");
        Assert.Equal("allow", duplex.ResponsesOfId(3)[0]["result"]!["outcome"]!["optionId"]!.GetValue<string>());
        await WaitUntilAsync(() => client.ReverseWaiting == 1, "fs/write_text_file should wait for the gate");
        Assert.Equal(1, client.ReverseInFlight);
        Assert.Empty(duplex.ResponsesOfId(2));

        release.TrySetResult();
        await WaitUntilAsync(() => duplex.ResponsesOfId(1).Count == 1 && duplex.ResponsesOfId(2).Count == 1,
            "queued non-interactive requests should finish after release");
        Assert.Equal(0, client.ReverseInFlight);
    }

    [Fact]
    public async Task Notify_Does_Not_Block_When_Duplex_Write_Is_Stalled()
    {
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var duplex = new FakeDuplex
        {
            SendOverride = async (_, _) =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    firstStarted.TrySetResult();
                    await release.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
            },
        };
        await using var client = new AcpClient { HoldOnDuplexClose = true };
        client.AttachDuplex(duplex);
        await duplex.ReadLoopStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        _ = client.RequestAsync("session/prompt", new JsonObject(), timeoutMs: 0);
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        client.Notify("session/cancel", new JsonObject());
        client.Notify("session/cancel", new JsonObject());
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 500, $"Notify blocked for {sw.ElapsedMilliseconds}ms");
        Assert.Empty(duplex.RequestsOf("session/cancel"));

        release.TrySetResult();
        var cancels = await WaitForRequestsAsync(duplex, "session/cancel", 2);
        Assert.Equal(2, cancels.Count);
    }

    [Fact]
    public async Task Write_Failure_Settles_Pending_And_Loop_Continues()
    {
        var calls = 0;
        var duplex = new FakeDuplex
        {
            SendOverride = (_, _) =>
                Interlocked.Increment(ref calls) == 1
                    ? Task.FromException(new IOException("broken pipe"))
                    : Task.CompletedTask,
        };
        await using var client = new AcpClient { HoldOnDuplexClose = true };
        client.AttachDuplex(duplex);
        await duplex.ReadLoopStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var failed = client.RequestAsync("session/ping", new JsonObject { ["n"] = 1 }, timeoutMs: 0);
        await Assert.ThrowsAsync<IOException>(() => failed.WaitAsync(TimeSpan.FromSeconds(5)));

        var ok = client.RequestAsync("session/ping", new JsonObject { ["n"] = 2 }, timeoutMs: 0);
        var sent = await WaitForRequestsAsync(duplex, "session/ping", 1);
        duplex.Respond(sent[0], new JsonObject { ["ok"] = true });
        var result = await ok.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(result["ok"]!.GetValue<bool>());
    }

    [Fact]
    public async Task StopAsync_Drains_Queued_Writes_Before_Closing_Duplex()
    {
        var duplex = new FakeDuplex { SendDelayMs = 30 };
        var client = new AcpClient { HoldOnDuplexClose = true };
        client.AttachDuplex(duplex);
        await duplex.ReadLoopStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var tasks = Enumerable.Range(0, 4)
            .Select(i => client.RequestAsync("session/ping", new JsonObject { ["i"] = i }, timeoutMs: 0))
            .ToArray();
        await duplex.FirstSendStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await client.StopAsync(graceMs: 100);

        Assert.True(duplex.Closed);
        Assert.Equal(4, duplex.RequestsOf("session/ping").Count);
        foreach (var task in tasks)
            await Assert.ThrowsAsync<WorkerServerException>(() => task.WaitAsync(TimeSpan.FromSeconds(5)));
        await client.DisposeAsync();
    }

    [Fact]
    public async Task StopAsync_Cancels_Stalled_Write_Loop_And_Settles_Queued_Writes()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var duplex = new FakeDuplex
        {
            SendOverride = async (_, ct) =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            },
        };
        var client = new AcpClient { HoldOnDuplexClose = true };
        client.AttachDuplex(duplex);
        await duplex.ReadLoopStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var inFlight = client.RequestAsync("session/ping", new JsonObject { ["i"] = 1 }, timeoutMs: 0);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var queued = client.RequestAsync("session/ping", new JsonObject { ["i"] = 2 }, timeoutMs: 0);
        client.Notify("session/cancel", new JsonObject());

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await client.StopAsync(graceMs: 100);
        sw.Stop();

        // 写循环卡在 SendLineAsync：等满停机上限后取消令牌，队列里的写以取消结算而不是悬挂。
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => inFlight.WaitAsync(TimeSpan.FromSeconds(5)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => queued.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(duplex.Closed);
        Assert.True(sw.ElapsedMilliseconds < 6000, $"StopAsync took {sw.ElapsedMilliseconds}ms");
        Assert.Equal(1, client.WriteLoopCtsDisposedForTest);
        await client.DisposeAsync();
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(10);
        }
        throw new TimeoutException(what);
    }

    private static async Task<List<JsonObject>> WaitForRequestsAsync(FakeDuplex duplex, string method, int count)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            var list = duplex.RequestsOf(method);
            if (list.Count >= count) return list;
            await Task.Delay(10);
        }
        throw new TimeoutException($"expected {count} '{method}' requests, got {duplex.RequestsOf(method).Count}");
    }

    private static string? Str(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private sealed class FakeDuplex : IAcpDuplex
    {
        private readonly object _gate = new();
        private Action<string>? _onLine;
        private int _activeSends;
        private int _maxConcurrentSends;

        public TaskCompletionSource ReadLoopStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FirstSendStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<JsonObject> Sent { get; } = [];
        public List<JsonObject> Responses { get; } = [];
        public int SendDelayMs { get; init; }
        public Func<string, CancellationToken, Task>? SendOverride { get; init; }
        public bool Closed { get; private set; }
        public int MaxConcurrentSends => Volatile.Read(ref _maxConcurrentSends);

        public async Task SendLineAsync(string line, CancellationToken ct = default)
        {
            FirstSendStarted.TrySetResult();
            var active = Interlocked.Increment(ref _activeSends);
            int seen;
            while (active > (seen = Volatile.Read(ref _maxConcurrentSends)))
            {
                if (Interlocked.CompareExchange(ref _maxConcurrentSends, active, seen) == seen) break;
            }
            try
            {
                if (SendDelayMs > 0) await Task.Delay(SendDelayMs, ct).ConfigureAwait(false);
                if (SendOverride is not null) await SendOverride(line, ct).ConfigureAwait(false);
                if (JsonNode.Parse(line) is JsonObject msg)
                {
                    lock (_gate)
                    {
                        if (msg.ContainsKey("method")) Sent.Add(msg);
                        else Responses.Add(msg);
                    }
                }
            }
            finally
            {
                Interlocked.Decrement(ref _activeSends);
            }
        }

        public async Task RunReadLoopAsync(Action<string> onLine, CancellationToken ct)
        {
            lock (_gate) _onLine = onLine;
            ReadLoopStarted.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { /* 测试结束关闭 */ }
        }

        public Task CloseAsync()
        {
            lock (_gate) Closed = true;
            return Task.CompletedTask;
        }

        public void PushRequest(long id, string method, JsonObject parameters)
        {
            Action<string>? onLine;
            lock (_gate) onLine = _onLine;
            Assert.NotNull(onLine);
            onLine!(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["method"] = method,
                ["params"] = parameters.DeepClone(),
            }.ToJsonString());
        }

        public void Respond(JsonObject request, JsonObject result)
        {
            Action<string>? onLine;
            lock (_gate) onLine = _onLine;
            onLine?.Invoke(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = request["id"]!.DeepClone(),
                ["result"] = result.DeepClone(),
            }.ToJsonString());
        }

        public List<JsonObject> RequestsOf(string method)
        {
            lock (_gate) return Sent.Where(m => Str(m["method"]) == method).ToList();
        }

        public List<JsonObject> ResponsesOfId(long id)
        {
            lock (_gate)
                return Responses.Where(m => m["id"] is JsonValue v && v.TryGetValue<long>(out var l) && l == id).ToList();
        }
    }
}
