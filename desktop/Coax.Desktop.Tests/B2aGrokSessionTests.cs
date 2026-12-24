using System.Reflection;
using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core.Acp;
using Coax.Acp;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// B2-1 / B2-2（C-01 会话级取消与上下文窗口按会话缓存、C-02 固定回放静默窗、C-03 宿主确定性失败提前结束）。
/// 线缆桩复用 LeaderSessionCloseTests 的反射装配方式：替换 _client 为挂在假双工上的 AcpClient。
/// </summary>
public sealed class B2aGrokSessionTests
{
    private static readonly List<JsonObject> EmptyBlocks = [new() { ["type"] = "text", ["text"] = "hi" }];

    private static List<JsonObject> Blocks() => [new() { ["type"] = "text", ["text"] = "hi" }];

    [Fact]
    public void VendorExtensionMethods_UseUnderscoreWireForm()
    {
        Assert.Equal("_x.ai/session/info", GrokProtocol.Vendor.SessionInfo);
        Assert.Equal("_x.ai/session/update_mcp_servers", GrokProtocol.Vendor.McpServersUpdateMethod);
        Assert.Equal("_x.ai/session/compact", GrokProtocol.Vendor.SessionCompact);
    }

    [Fact]
    public async Task CancelAsync_Only_Cancels_Target_Session_Pending_On_Shared_Client()
    {
        var duplex = new FakeDuplex();
        var (session, acp) = CreateLeaderSession(duplex, "A");
        try
        {
            await duplex.ReadLoopStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var blocks = Blocks();
            var promptA = session.PromptAsync("A", blocks);
            var promptB = session.PromptAsync("B", blocks);
            var prompts = await WaitForRequestsAsync(duplex, "session/prompt", 2, r =>
            {
                var sid = Str(r["params"]?["sessionId"]);
                return sid == "A" || sid == "B";
            });
            Assert.Equal(2, prompts.Count);

            await session.CancelAsync("A");

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => promptA.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(promptB.IsCompleted);
            var cancel = Assert.Single(await WaitForRequestsAsync(duplex, "session/cancel", 1));
            Assert.Equal("A", Str(cancel["params"]?["sessionId"]));

            var requestB = prompts.Single(r => Str(r["params"]?["sessionId"]) == "B");
            duplex.Respond(requestB, new JsonObject { ["stopReason"] = "end_turn" });
            var result = await promptB.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("end_turn", result.StopReason);
        }
        finally
        {
            await acp.DisposeAsync();
        }
    }

    [Fact]
    public async Task StopAsync_Releases_All_Pending_Across_Sessions()
    {
        var duplex = new FakeDuplex();
        var (session, acp) = CreateLeaderSession(duplex, "A");
        try
        {
            await duplex.ReadLoopStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var ids = SessionIds(session);
            lock (ids)
            {
                if (!ids.Contains("A")) ids.Add("A");
                if (!ids.Contains("B")) ids.Add("B");
            }
            var blocks = Blocks();
            var promptA = session.PromptAsync("A", blocks);
            var promptB = session.PromptAsync("B", blocks);

            await session.StopAsync(graceMs: 10);

            await Assert.ThrowsAnyAsync<Exception>(() => promptA.WaitAsync(TimeSpan.FromSeconds(5)));
            await Assert.ThrowsAnyAsync<Exception>(() => promptB.WaitAsync(TimeSpan.FromSeconds(5)));
            var cancels = await WaitForRequestsAsync(duplex, "session/cancel", 2);
            Assert.Equal(2, cancels.Count);
            Assert.Contains(cancels, c => Str(c["params"]?["sessionId"]) == "A");
            Assert.Contains(cancels, c => Str(c["params"]?["sessionId"]) == "B");
            var pending = (System.Collections.IDictionary)typeof(AcpClient)
                .GetField("_pending", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(acp)!;
            Assert.Empty(pending.Cast<object>());
        }
        finally
        {
            try { await acp.DisposeAsync(); } catch (Exception) { /* 测试清理 */ }
        }
    }

    [Fact]
    public async Task ContextWindow_Concurrent_Refresh_Dedupes_And_Caches_Per_Session()
    {
        var duplex = new FakeDuplex();
        var (session, acp) = CreateLeaderSession(duplex, "A");
        try
        {
            await duplex.ReadLoopStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var ids = SessionIds(session);
            lock (ids)
            {
                if (!ids.Contains("A")) ids.Add("A");
                if (!ids.Contains("B")) ids.Add("B");
            }

            var first = session.RefreshContextWindowAsync("A", timeoutMs: 1000);
            var again = session.RefreshContextWindowAsync("A", timeoutMs: 1000);
            Assert.Same(first, again);
            await WaitForRequestsAsync(duplex, "_x.ai/session/info", 1,
                r => Str(r["params"]?["sessionId"]) == "A");
            var infoA = Assert.Single(duplex.RequestsOf("_x.ai/session/info"));
            Assert.Equal("A", Str(infoA["params"]?["sessionId"]));
            duplex.Respond(infoA, ContextResult(111_000));
            Assert.Equal(111_000, await first.WaitAsync(TimeSpan.FromSeconds(5)));

            session.ActivateSession("B");
            Assert.Null(session.ContextWindowTokens);

            var refreshB = session.RefreshContextWindowAsync("B", timeoutMs: 1000);
            var infoB = Assert.Single(await WaitForRequestsAsync(duplex, "_x.ai/session/info", 1,
                r => Str(r["params"]?["sessionId"]) == "B"));
            duplex.Respond(infoB, ContextResult(222_000));
            Assert.Equal(222_000, await refreshB.WaitAsync(TimeSpan.FromSeconds(5)));

            session.ActivateSession("A");
            Assert.Equal(111_000, session.ContextWindowTokens);
            session.ActivateSession("B");
            Assert.Equal(222_000, session.ContextWindowTokens);
        }
        finally
        {
            await acp.DisposeAsync();
        }
    }

    [Fact]
    public async Task ContextWindow_Stale_Refresh_Does_Not_Clear_Newer_Inflight()
    {
        var duplex = new FakeDuplex();
        var (session, acp) = CreateLeaderSession(duplex, "A");
        try
        {
            await duplex.ReadLoopStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var ids = SessionIds(session);
            lock (ids)
            {
                if (!ids.Contains("A")) ids.Add("A");
                if (!ids.Contains("B")) ids.Add("B");
            }

            var refreshA = session.RefreshContextWindowAsync("A", timeoutMs: 1000);
            var infoA = Assert.Single(await WaitForRequestsAsync(duplex, "_x.ai/session/info", 1,
                r => Str(r["params"]?["sessionId"]) == "A"));

            session.ActivateSession("B");
            var refreshB = session.RefreshContextWindowAsync("B", timeoutMs: 1000);
            var refreshBAgain = session.RefreshContextWindowAsync("B", timeoutMs: 1000);
            Assert.Same(refreshB, refreshBAgain);
            var infoB = Assert.Single(await WaitForRequestsAsync(duplex, "_x.ai/session/info", 1,
                r => Str(r["params"]?["sessionId"]) == "B"));

            // A 完成时不能清掉已被 B 取代的槽位。
            duplex.Respond(infoA, ContextResult(111_000));
            Assert.Equal(111_000, await refreshA.WaitAsync(TimeSpan.FromSeconds(5)));
            var refreshBStill = session.RefreshContextWindowAsync("B", timeoutMs: 1000);
            Assert.Same(refreshB, refreshBStill);
            Assert.Single(duplex.RequestsOf("_x.ai/session/info"),
                r => Str(r["params"]?["sessionId"]) == "B");

            duplex.Respond(infoB, ContextResult(222_000));
            Assert.Equal(222_000, await refreshB.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            await acp.DisposeAsync();
        }
    }

    [Fact]
    public async Task ReplaySettleWindow_IsFixed_Capped_And_Cleared_By_Live_Prompt()
    {
        var now = 10_000L;
        GrokSession.TickCountForTest = () => now;
        var duplex = new FakeDuplex();
        var (session, acp) = CreateLeaderSession(duplex, "A");
        try
        {
            await duplex.ReadLoopStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var delivered = 0;
            session.SessionNotification += _ => Interlocked.Increment(ref delivered);
            InvokePrivate(session, "BeginReplaySettle");

            // 固定 2 s 窗口：期间持续收到实时帧不延长截止。
            PushNotification(duplex);
            now += 1_000;
            PushNotification(duplex);
            now += 999;
            PushNotification(duplex);
            Assert.Equal(0, Volatile.Read(ref delivered));
            now += 1;
            PushNotification(duplex);
            Assert.Equal(1, Volatile.Read(ref delivered));

            // 总上限 10 s 从首次置位起算：9 s 后再次置位，窗口被截到上限。
            now = 19_000;
            InvokePrivate(session, "BeginReplaySettle");
            now = 19_999;
            PushNotification(duplex);
            Assert.Equal(1, Volatile.Read(ref delivered));
            now = 20_000;
            PushNotification(duplex);
            Assert.Equal(2, Volatile.Read(ref delivered));

            // live 回合（PromptAsync）立即清零静默窗。
            duplex.Responder = req => Str(req["method"]) == "session/prompt"
                ? new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = req["id"]!.DeepClone(),
                    ["result"] = new JsonObject { ["stopReason"] = "end_turn" },
                }
                : null;
            now = 30_000;
            InvokePrivate(session, "BeginReplaySettle");
            PushNotification(duplex);
            Assert.Equal(2, Volatile.Read(ref delivered));
            await session.PromptAsync("A", Blocks()).WaitAsync(TimeSpan.FromSeconds(5));
            now += 100;
            PushNotification(duplex);
            Assert.Equal(3, Volatile.Read(ref delivered));
        }
        finally
        {
            GrokSession.TickCountForTest = null;
            await acp.DisposeAsync();
        }
    }

    [Fact]
    public async Task HostRecovery_Resets_Replay_Suppression_And_Delivers_Live_Heartbeat()
    {
        var now = 50_000L;
        GrokSession.TickCountForTest = () => now;
        var recovery = new FakeDuplex
        {
            Responder = req =>
            {
                var method = Str(req["method"]);
                JsonObject? result = method switch
                {
                    "initialize" => new JsonObject
                    {
                        ["protocolVersion"] = 1,
                        ["agentCapabilities"] = new JsonObject { ["loadSession"] = true },
                    },
                    "session/load" => new JsonObject { ["sessionId"] = "sid-recover" },
                    _ => null,
                };
                return result is null ? null : new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = req["id"]!.DeepClone(),
                    ["result"] = result,
                };
            },
        };
        GrokSession.HostConnectForTest = (_, _) => Task.FromResult<IAcpDuplex>(recovery);
        GrokSession? session = null;
        try
        {
            session = new GrokSession(new GrokSessionOptions { Cwd = Path.GetTempPath() });
            SetProperty(session, nameof(GrokSession.SessionId), "sid-recover");
            var profile = GrokLaunchProfile.Create(new GrokLaunchOptions
            {
                Cwd = Path.GetTempPath(),
                CommandOverride = "cmd",
                ArgsOverride = ["/c", "exit"],
            });
            typeof(GrokSession)
                .GetProperty(nameof(GrokSession.LaunchProfile), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
                .SetValue(session, profile);
            var delivered = 0;
            session.SessionNotification += _ => Interlocked.Increment(ref delivered);

            // session/load 的 ResolveLoadCwd 会扫磁盘会话表，满载时可能超过 5 s；
            // 生产 DoRecoverHostAsync 的 budgetMs = 60_000，等待上限按 60 s 预算加 5 s 裕量对齐。
            await InvokePrivateTask(session, "DoRecoverHostAsync", (int?)null).WaitAsync(TimeSpan.FromSeconds(65));
            await recovery.ReadLoopStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(session.HostTransportActive);

            // 恢复成功后固定 2 s 窗口内仍按回放抑制；窗口到期后实时心跳必须送达（抑制标志已复位）。
            PushNotification(recovery, "sid-recover");
            Assert.Equal(0, Volatile.Read(ref delivered));
            now += 2_000;
            PushNotification(recovery, "sid-recover");
            Assert.Equal(1, Volatile.Read(ref delivered));

            // 越过旧 10 s 总上限仍持续送达：抑制标志没有常驻到下次 prompt。
            now += 11_000;
            PushNotification(recovery, "sid-recover");
            Assert.Equal(2, Volatile.Read(ref delivered));
        }
        finally
        {
            if (session is not null)
            {
                try { await session.DisposeAsync(); } catch (Exception) { /* 测试清理 */ }
            }
            GrokSession.HostConnectForTest = null;
            GrokSession.TickCountForTest = null;
        }
    }

    [Fact]
    public async Task DoRecoverHost_DeterministicHostFailure_Aborts_Early()
    {
        AcpHostTransport.ResolveHostPathForTest = () => null;
        try
        {
            var session = new GrokSession(new GrokSessionOptions { Cwd = Path.GetTempPath() });
            SetProperty(session, nameof(GrokSession.SessionId), "sid-recover");
            var profile = GrokLaunchProfile.Create(new GrokLaunchOptions
            {
                Cwd = Path.GetTempPath(),
                CommandOverride = "cmd",
                ArgsOverride = ["/c", "exit"],
            });
            typeof(GrokSession)
                .GetProperty(nameof(GrokSession.LaunchProfile), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
                .SetValue(session, profile);
            var gaveUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            session.HostReconnectGaveUp += () => gaveUp.TrySetResult();

            var started = Environment.TickCount64;
            var task = InvokePrivateTask(session, "DoRecoverHostAsync", (int?)null);
            await task.WaitAsync(TimeSpan.FromSeconds(5));
            await gaveUp.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(Environment.TickCount64 - started < 5_000);
            Assert.False(session.HostTransportActive);
        }
        finally
        {
            AcpHostTransport.ResolveHostPathForTest = null;
        }
    }

    [Fact]
    public async Task SessionUpdates_With_Foreign_SessionId_Are_Dropped_Before_Events()
    {
        var duplex = new FakeDuplex();
        var (session, acp) = CreateLeaderSession(duplex, "A");
        try
        {
            await duplex.ReadLoopStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var updates = new List<string>();
            var notes = new List<string>();
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            session.Update += u =>
            {
                lock (updates) updates.Add(u.Text ?? "");
                done.TrySetResult();
            };
            session.SessionNotification += n =>
            {
                lock (notes) notes.Add(n.SessionId ?? "");
            };

            // 子会话的流与通知都不属于父会话：先到、且不得触达事件。
            duplex.PushNotification(GrokProtocol.SessionUpdate, new JsonObject
            {
                ["sessionId"] = "child",
                ["update"] = new JsonObject
                {
                    ["sessionUpdate"] = "agent_message_chunk",
                    ["content"] = new JsonObject { ["type"] = "text", ["text"] = "子会话正文" },
                },
            });
            duplex.PushNotification(GrokProtocol.SessionNotification, new JsonObject
            {
                ["sessionId"] = "child",
                ["update"] = new JsonObject { ["sessionUpdate"] = "turn_completed" },
            });
            duplex.PushNotification(GrokProtocol.SessionUpdate, new JsonObject
            {
                ["sessionId"] = "A",
                ["update"] = new JsonObject
                {
                    ["sessionUpdate"] = "agent_message_chunk",
                    ["content"] = new JsonObject { ["type"] = "text", ["text"] = "父会话正文" },
                },
            });
            await done.Task.WaitAsync(TimeSpan.FromSeconds(5));

            lock (updates) Assert.Equal(["父会话正文"], updates);
            lock (notes) Assert.Empty(notes);
            Assert.Equal(2, session.ForeignSessionDrops);
        }
        finally
        {
            await acp.DisposeAsync();
        }
    }

    [Fact]
    public async Task SessionUpdates_MultiSession_Keeps_Registered_Sessions_And_Drops_Unknown()
    {
        var duplex = new FakeDuplex();
        var (session, acp) = CreateLeaderSession(duplex, "A", multiSession: true);
        try
        {
            await duplex.ReadLoopStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // 登记第二条会话（worker 标签页共享连接的真实形态）。
            SessionIds(session).Add("B");

            var delivered = new List<string>();
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            session.Update += u =>
            {
                lock (delivered) delivered.Add((u.Text ?? "") + "@" + (u.SessionId ?? ""));
                if (delivered.Count == 2) done.TrySetResult();
            };
            foreach (var sid in new[] { "B", "A", "unknown" })
            {
                duplex.PushNotification(GrokProtocol.SessionUpdate, new JsonObject
                {
                    ["sessionId"] = sid,
                    ["update"] = new JsonObject
                    {
                        ["sessionUpdate"] = "agent_message_chunk",
                        ["content"] = new JsonObject { ["type"] = "text", ["text"] = sid },
                    },
                });
            }
            await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
            lock (delivered) Assert.Equal(["B@B", "A@A"], delivered);
            Assert.Equal(1, session.ForeignSessionDrops);
        }
        finally
        {
            await acp.DisposeAsync();
        }
    }

    // ───────────────────────────── 线缆桩 ─────────────────────────────

    private static string? Str(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static JsonObject ContextResult(int total) => new()
    {
        ["context"] = new JsonObject { ["total"] = total, ["used"] = 1 },
    };

    private static void PushNotification(FakeDuplex duplex, string sessionId = "A") =>
        duplex.PushNotification("_x.ai/session_notification", new JsonObject
        {
            ["sessionId"] = sessionId,
            ["update"] = new JsonObject { ["sessionUpdate"] = "agent_message_chunk" },
        });

    private static List<string> SessionIds(GrokSession session)
    {
        var state = typeof(GrokSession)
            .GetField("_state", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(session)!;
        return (List<string>)state.GetType()
            .GetField("_sessionIds", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(state)!;
    }

    private static void InvokePrivate(GrokSession session, string method)
    {
        var type = typeof(GrokSession);
        var connection = type.GetField("_connection", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!;
        var target = connection.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic) is not null
            ? connection
            : type.GetField("_state", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!;
        target.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, null);
    }

    private static Task InvokePrivateTask(GrokSession session, string method, params object?[] args)
    {
        var connection = typeof(GrokSession)
            .GetField("_connection", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(session)!;
        return (Task)connection.GetType()
            .GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(connection, args)!;
    }

    private sealed class FakeDuplex : IAcpDuplex
    {
        private readonly object _gate = new();
        private readonly List<JsonObject> _pendingBeforeLoop = [];
        private Action<string>? _onLine;

        public TaskCompletionSource ReadLoopStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<JsonObject> Sent { get; } = [];
        public Func<JsonObject, JsonObject?>? Responder { get; set; }

        public Task SendLineAsync(string line, CancellationToken ct = default)
        {
            var msg = JsonNode.Parse(line) as JsonObject;
            if (msg is null) return Task.CompletedTask;
            lock (_gate) Sent.Add(msg);
            if (msg["id"] is not null && msg["method"] is not null)
            {
                var response = Responder?.Invoke(msg);
                if (response is not null) Push(response);
            }
            return Task.CompletedTask;
        }

        public async Task RunReadLoopAsync(Action<string> onLine, CancellationToken ct)
        {
            List<JsonObject> backlog;
            lock (_gate)
            {
                _onLine = onLine;
                backlog = [.. _pendingBeforeLoop];
                _pendingBeforeLoop.Clear();
            }
            ReadLoopStarted.TrySetResult();
            foreach (var message in backlog) onLine(message.ToJsonString());
            try { await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { /* 测试结束关闭 */ }
        }

        public Task CloseAsync() => Task.CompletedTask;

        public void Push(JsonObject message)
        {
            Action<string>? onLine;
            lock (_gate)
            {
                onLine = _onLine;
                if (onLine is null) _pendingBeforeLoop.Add(message);
            }
            onLine?.Invoke(message.ToJsonString());
        }

        public void PushNotification(string method, JsonObject parameters) =>
            Push(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = parameters });

        public void Respond(JsonObject request, JsonObject result) =>
            Push(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = request["id"]!.DeepClone(),
                ["result"] = result,
            });

        public List<JsonObject> RequestsOf(string method)
        {
            lock (_gate) return Sent.Where(m => Str(m["method"]) == method).ToList();
        }
    }

    /// <summary>
    /// C-12 单写者队列后，请求在入队后由写循环异步送达管道：断言线缆状态前先等请求到达。
    /// </summary>
    private static async Task<List<JsonObject>> WaitForRequestsAsync(FakeDuplex duplex, string method,
        int minCount, Func<JsonObject, bool>? predicate = null)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (true)
        {
            var matched = duplex.RequestsOf(method);
            if (predicate is not null) matched = matched.Where(predicate).ToList();
            if (matched.Count >= minCount) return matched;
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException(
                    $"5 秒内未在假双工上等到 {method} 请求（期望 >= {minCount}，实际 {matched.Count}）");
            await Task.Delay(10);
        }
    }

    private static (GrokSession Session, AcpClient Client) CreateLeaderSession(FakeDuplex duplex, string sessionId,
        bool multiSession = false)
    {
        var session = new GrokSession(new GrokSessionOptions
        {
            Cwd = Path.GetTempPath(),
            MultiSession = multiSession,
        });
        var acp = new AcpClient { HoldOnDuplexClose = true };
        acp.AttachDuplex(duplex);
        SetField(session, "_client", acp);
        SetField(session, "_leaderAddress", "fake-pipe");
        SetField(session, "_leaderAttached", true);
        var connection = typeof(GrokSession)
            .GetField("_connection", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(session)!;
        connection.GetType()
            .GetMethod("WireClient", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(connection, [acp]);
        SetProperty(session, nameof(GrokSession.SessionId), sessionId);
        return (session, acp);
    }

    private static void SetField(GrokSession session, string name, object value)
    {
        var type = typeof(GrokSession);
        var field = type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
        object target = session;
        if (field is null)
        {
            foreach (var holder in new[] { "_connection", "_state" })
            {
                var obj = type.GetField(holder, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!;
                field = obj.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
                if (field is not null)
                {
                    target = obj;
                    break;
                }
            }
        }
        field!.SetValue(target, value);
    }

    private static void SetProperty(object target, string name, object? value) =>
        target.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(target, value);
}
