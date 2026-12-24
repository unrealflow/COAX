using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ChatACP.WorkerServer.Core.Acp;
using Coax.Acp;
using Coax.Acp.Leader;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// B4-D（B4-3）：GrokSession 拆分为连接层（GrokConnection）与 per-session 状态机（GrokSessionState）
/// 后的行为等价与回归：重连替换 client 后状态机立即使用新 client、leader 重连回放窗持续心跳、
/// 交互取消域与事件接线保持原语义。
/// </summary>
public sealed class B4dGrokSplitTests
{
    private static List<JsonObject> Blocks() => [new() { ["type"] = "text", ["text"] = "hi" }];

    [Fact]
    public async Task GrokSession_Facade_Delegates_To_Connection_And_SessionState_Layers()
    {
        var session = new GrokSession(new GrokSessionOptions { Cwd = Path.GetTempPath() });
        try
        {
            var connection = Connection(session);
            var state = State(session);
            Assert.Equal("Coax.Acp.GrokConnection", connection.GetType().FullName);
            Assert.Equal("Coax.Acp.GrokSessionState", state.GetType().FullName);
            Assert.Null(session.SessionId);
            Assert.False(session.LeaderAttached);
            Assert.False(session.IsRecovering);
            Assert.NotNull(session.Transcript);
            Assert.Equal(typeof(GrokLaunchProfile), typeof(GrokSession).GetProperty(nameof(GrokSession.LaunchProfile))!.PropertyType);
        }
        finally
        {
            await session.DisposeAsync();
        }
    }

    [Fact]
    public async Task HostRecovery_StateMachine_Uses_New_Client_After_Client_Swap()
    {
        var recovery = new FakeDuplex
        {
            Responder = req =>
            {
                var method = req["method"]?.GetValue<string>();
                JsonObject? result = method switch
                {
                    "initialize" => new JsonObject
                    {
                        ["protocolVersion"] = 1,
                        ["agentCapabilities"] = new JsonObject { ["loadSession"] = true },
                    },
                    "session/load" => new JsonObject { ["sessionId"] = "sid-recover" },
                    "session/prompt" => new JsonObject { ["stopReason"] = "end_turn" },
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
        var session = new GrokSession(new GrokSessionOptions { Cwd = Path.GetTempPath() });
        try
        {
            SetProperty(session, nameof(GrokSession.SessionId), "sid-recover");
            var profile = GrokLaunchProfile.Create(new GrokLaunchOptions
            {
                Cwd = Path.GetTempPath(),
                CommandOverride = "cmd",
                ArgsOverride = ["/c", "exit"],
            });
            SetProperty(session, nameof(GrokSession.LaunchProfile), profile);

            await InvokeConnectionTask(session, "DoRecoverHostAsync", (int?)null)
                .WaitAsync(ReconnectBudgetWait);
            await recovery.ReadLoopStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(session.HostTransportActive);

            var result = await session.PromptAsync("sid-recover", Blocks()).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("end_turn", result.StopReason);
            var prompt = Assert.Single(recovery.RequestsOf("session/prompt"));
            Assert.Equal("sid-recover", prompt["params"]?["sessionId"]?.GetValue<string>());
        }
        finally
        {
            GrokSession.HostConnectForTest = null;
            GrokSession.TickCountForTest = null;
            await session.DisposeAsync();
        }
    }

    [Fact]
    public async Task LeaderReconnect_Sets_Fixed_ReplayWindow_And_Delivers_Heartbeats()
    {
        var clock = new TickClock(50_000);
        GrokSession.TickCountForTest = () => clock.Now;
        await using var leader = new FakeLeaderPipe();
        var logs = new List<string>();
        var session = new GrokSession(new GrokSessionOptions
        {
            Cwd = Path.GetTempPath(),
            ExecutablePath = Path.Combine(Path.GetTempPath(), "coax-b4d-no-such-grok.exe"),
            LeaderPipe = leader.PipePath,
            LeaderAutoStart = false,
            LeaderConnectTimeoutMs = 3_000,
            LeaderDiscoveryHome = Path.Combine(Path.GetTempPath(), "coax-b4d-leader-" + Guid.NewGuid().ToString("N")),
            LeaderDiscoveryIncludeBoundPipes = false,
            ExtraEnv = new Dictionary<string, string> { ["GROK_SANDBOX"] = "off" },
            Log = message =>
            {
                lock (logs) logs.Add(message);
            },
        });
        try
        {
            SetProperty(session, nameof(GrokSession.SessionId), "sid-leader");
            var delivered = 0;
            session.SessionNotification += _ => Interlocked.Increment(ref delivered);
            var reconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            session.LeaderReconnected += () => reconnected.TrySetResult();

            // 与生产重连预算对齐：GrokConnection.DoReconnectLeaderAsync 的 budgetMs = 60_000，
            // 此处按 60 s 预算加 5 s 调度裕量等待，避免全量并行负载下线程池 / 管道调度稍慢就误超时。
            await InvokeConnectionTask(session, "DoReconnectLeaderAsync").WaitAsync(ReconnectBudgetWait);
            await reconnected.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(session.LeaderAttached);
            Assert.Equal(leader.PipePath, session.LeaderAddress);
            Assert.False(session.IsReplayingFrames);

            static int Suppressed(List<string> log)
            {
                lock (log) return log.Count(l => l.Contains("replay notification skipped", StringComparison.Ordinal));
            }

            // 固定 2 s 窗口：每秒心跳都被抑制，实时帧不顺延窗口。
            await leader.PushNotificationAsync(GrokProtocol.SessionNotification, Heartbeat());
            await WaitUntilAsync(() => Suppressed(logs) == 1, TimeSpan.FromSeconds(5));
            clock.Advance(1_000);
            await leader.PushNotificationAsync(GrokProtocol.SessionNotification, Heartbeat());
            await WaitUntilAsync(() => Suppressed(logs) == 2, TimeSpan.FromSeconds(5));
            clock.Advance(1_000);
            await leader.PushNotificationAsync(GrokProtocol.SessionNotification, Heartbeat());
            await WaitUntilAsync(() => Volatile.Read(ref delivered) == 1, TimeSpan.FromSeconds(5));
            Assert.Equal(2, Suppressed(logs));

            // 越过 10 s 总上限后仍持续送达：抑制标志没有常驻到下次 prompt。
            clock.Advance(11_000);
            await leader.PushNotificationAsync(GrokProtocol.SessionNotification, Heartbeat());
            await WaitUntilAsync(() => Volatile.Read(ref delivered) == 2, TimeSpan.FromSeconds(5));
            Assert.Equal(2, Suppressed(logs));

            // 实时 prompt 清窗：窗内新置位的静默被 PromptAsync 立即清零。
            clock.Set(100_000);
            InvokeConnection(session, "BeginReplaySettle");
            await leader.PushNotificationAsync(GrokProtocol.SessionNotification, Heartbeat());
            await WaitUntilAsync(() => Suppressed(logs) == 3, TimeSpan.FromSeconds(5));
            var prompt = await session.PromptAsync("sid-leader", Blocks()).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("end_turn", prompt.StopReason);
            await leader.PushNotificationAsync(GrokProtocol.SessionNotification, Heartbeat());
            await WaitUntilAsync(() => Volatile.Read(ref delivered) == 3, TimeSpan.FromSeconds(5));
            Assert.Equal(3, Suppressed(logs));
            Assert.Contains(leader.PromptSessionIds(), id => id == "sid-leader");
        }
        finally
        {
            GrokSession.TickCountForTest = null;
            await session.DisposeAsync();
        }
    }

    [Fact]
    public async Task CancelInteractions_Dismisses_Pending_Permission_And_Raises_Resolved()
    {
        var session = new GrokSession(new GrokSessionOptions
        {
            Cwd = Path.GetTempPath(),
            LeaderEnabled = false,
            FsBridgeEnabled = false,
            TerminalBridgeEnabled = false,
        });
        var selector = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource<GrokPermissionRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolved = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            session.PermissionSelector = _ => selector.Task;
            session.PermissionRequested += request => entered.TrySetResult(request);
            session.InteractionResolved += toolCallId => resolved.TrySetResult(toolCallId);

            var payload = new JsonObject
            {
                ["sessionId"] = "s1",
                ["toolCall"] = new JsonObject { ["toolCallId"] = "tc-1", ["title"] = "write file" },
                ["options"] = new JsonArray(
                    new JsonObject { ["optionId"] = "allow_once", ["name"] = "Allow once", ["kind"] = "allow_once" }),
            };
            var reverse = HandleReverse(session, GrokProtocol.SessionRequestPermission, payload);
            var request = await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("tc-1", request.ToolCallId);
            Assert.Equal(1, session.ReverseRequestCounts[GrokProtocol.SessionRequestPermission]);

            session.CancelInteractions();

            var result = await reverse.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(AcpClient.SkipReply, result);
            Assert.Equal("tc-1", await resolved.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            selector.TrySetResult(null);
        }
        finally
        {
            selector.TrySetResult(null);
            await session.DisposeAsync();
        }
    }

    [Fact]
    public async Task InteractionResolved_Closes_Card_Even_For_Foreign_Session()
    {
        var session = new GrokSession(new GrokSessionOptions
        {
            Cwd = Path.GetTempPath(),
            LeaderEnabled = false,
            FsBridgeEnabled = false,
            TerminalBridgeEnabled = false,
        });
        var resolved = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var updates = 0;
        try
        {
            session.InteractionResolved += toolCallId => resolved.TrySetResult(toolCallId);
            session.Update += _ => Interlocked.Increment(ref updates);

            // 子代理审批的解决帧带子会话 id：请求侧不按会话过滤，解决侧必须先关卡片再谈过滤。
            session.OnNotification(GrokProtocol.SessionUpdate, new JsonObject
            {
                ["sessionId"] = "child-1",
                ["update"] = new JsonObject
                {
                    ["sessionUpdate"] = GrokProtocol.NotificationKind.InteractionResolved,
                    ["tool_call_id"] = "tc-child",
                },
            });
            Assert.Equal("tc-child", await resolved.Task.WaitAsync(TimeSpan.FromSeconds(5)));

            // 同一条外部会话的正文仍按会话过滤丢弃。
            session.OnNotification(GrokProtocol.SessionUpdate, new JsonObject
            {
                ["sessionId"] = "child-1",
                ["update"] = new JsonObject
                {
                    ["sessionUpdate"] = GrokProtocol.UpdateKind.AgentMessageChunk,
                    ["content"] = new JsonObject { ["type"] = "text", ["text"] = "child text" },
                },
            });
            Assert.Equal(0, Volatile.Read(ref updates));
        }
        finally
        {
            await session.DisposeAsync();
        }
    }

    [Fact]
    public async Task Shutdown_Session_Stop_Suppresses_Host_Recovery_And_Leader_Reconnect_On_Exit()
    {
        var (session, _, duplex) = CreateWiredSession(leaderAttached: true, hostTransport: true);
        var leaderReconnects = 0;
        var hostReconnects = 0;
        session.LeaderReconnecting += () => Interlocked.Increment(ref leaderReconnects);
        session.HostReconnecting += () => Interlocked.Increment(ref hostReconnects);
        try
        {
            await duplex.ReadLoopStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // 关窗顺序：会话先 StopAsync 置 intentional stop，再停宿主传输；OnExited 不得启动恢复 / 重连。
            await session.StopAsync(graceMs: 10).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, Volatile.Read(ref leaderReconnects));
            Assert.Equal(0, Volatile.Read(ref hostReconnects));
            Assert.False(session.IsRecovering);
            Assert.Null(ConnectionField<object>(session, "_reconnectTask"));
            Assert.Null(ConnectionField<object>(session, "_hostRecoverTask"));
        }
        finally
        {
            await session.DisposeAsync();
        }
    }

    [Fact]
    public async Task Shutdown_Intentional_Stop_Suppresses_Reconnect_On_Duplex_Close()
    {
        var (session, client, duplex) = CreateWiredSession(leaderAttached: true, hostTransport: true);
        var leaderReconnects = 0;
        var hostReconnects = 0;
        session.LeaderReconnecting += () => Interlocked.Increment(ref leaderReconnects);
        session.HostReconnecting += () => Interlocked.Increment(ref hostReconnects);
        try
        {
            await duplex.ReadLoopStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            InvokeConnection(session, "BeginIntentionalStop");
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            client.DuplexClosed += () => closed.TrySetResult();
            duplex.EndReadLoop();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, Volatile.Read(ref leaderReconnects));
            Assert.Equal(0, Volatile.Read(ref hostReconnects));
            Assert.False(session.IsRecovering);
            Assert.Null(ConnectionField<object>(session, "_reconnectTask"));
            Assert.Null(ConnectionField<object>(session, "_hostRecoverTask"));
        }
        finally
        {
            await session.DisposeAsync();
        }
    }

    private static JsonObject Heartbeat() => new()
    {
        ["sessionId"] = "sid-leader",
        ["update"] = new JsonObject { ["sessionUpdate"] = "agent_message_chunk" },
    };

    // 生产 GrokConnection.DoReconnectLeaderAsync / DoRecoverHostAsync 的 budgetMs 均为 60_000；
    // 测试等待按该预算加 5 s 调度裕量，与生产口径对齐。
    private static readonly TimeSpan ReconnectBudgetWait = TimeSpan.FromSeconds(65);

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException($"条件在 {timeout.TotalSeconds:F1}s 内未满足");
            await Task.Delay(10);
        }
    }

    private static (GrokSession Session, AcpClient Client, ClosableDuplex Duplex) CreateWiredSession(
        bool leaderAttached, bool hostTransport)
    {
        var duplex = new ClosableDuplex();
        var session = new GrokSession(new GrokSessionOptions { Cwd = Path.GetTempPath() });
        var client = new AcpClient { HoldOnDuplexClose = true };
        client.AttachDuplex(duplex);
        var connection = Connection(session);
        SetConnectionField(connection, "_client", client);
        SetConnectionField(connection, "_leaderAddress", "fake-pipe");
        SetConnectionField(connection, "_leaderAttached", leaderAttached);
        SetConnectionField(connection, "_hostTransportActive", hostTransport);
        connection.GetType().GetMethod("WireClient", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(connection, [client]);
        return (session, client, duplex);
    }

    private static void SetConnectionField(object connection, string name, object value) =>
        connection.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(connection, value);

    private static T? ConnectionField<T>(GrokSession session, string name) where T : class =>
        (T?)Connection(session).GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(Connection(session));

    private static object Connection(GrokSession session) =>
        typeof(GrokSession).GetField("_connection", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(session)!;

    private static object State(GrokSession session) =>
        typeof(GrokSession).GetField("_state", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(session)!;

    private static Task InvokeConnectionTask(GrokSession session, string method, params object?[] args)
    {
        var connection = Connection(session);
        return (Task)connection.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(connection, args)!;
    }

    private static void InvokeConnection(GrokSession session, string method)
    {
        var connection = Connection(session);
        connection.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(connection, null);
    }

    private static Task<object?> HandleReverse(GrokSession session, string method, JsonObject p) =>
        (Task<object?>)typeof(GrokSession)
            .GetMethod("HandleReverseRequestAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(session, [method, p])!;

    private static void SetProperty(GrokSession session, string name, object? value) =>
        typeof(GrokSession).GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(session, value);

    private sealed class ClosableDuplex : IAcpDuplex
    {
        private readonly TaskCompletionSource _end = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReadLoopStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void EndReadLoop() => _end.TrySetResult();

        public Task SendLineAsync(string line, CancellationToken ct = default) => Task.CompletedTask;

        public async Task RunReadLoopAsync(Action<string> onLine, CancellationToken ct)
        {
            ReadLoopStarted.TrySetResult();
            var cancelled = Task.Delay(Timeout.Infinite, ct);
            var finished = await Task.WhenAny(_end.Task, cancelled).ConfigureAwait(false);
            if (finished == cancelled) throw new OperationCanceledException(ct);
        }

        public Task CloseAsync() => Task.CompletedTask;
    }

    private sealed class TickClock
    {
        private long _now;

        public TickClock(long now) => _now = now;

        public long Now => Volatile.Read(ref _now);

        public void Advance(long ms) => Volatile.Write(ref _now, Volatile.Read(ref _now) + ms);

        public void Set(long value) => Volatile.Write(ref _now, value);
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

        public List<JsonObject> RequestsOf(string method)
        {
            lock (_gate) return Sent.Where(m => m["method"]?.GetValue<string>() == method).ToList();
        }
    }

    /// <summary>最小假 leader 管道：注册握手 + initialize / session/load / session/prompt 应答，支持推送通知。</summary>
    private sealed class FakeLeaderPipe : IAsyncDisposable
    {
        private readonly NamedPipeServerStream _server;
        private readonly CancellationTokenSource _cts = new();
        private readonly SemaphoreSlim _writeGate = new(1, 1);
        private readonly Task _loop;
        private readonly List<string> _promptSessions = [];
        private readonly object _sessionGate = new();

        public FakeLeaderPipe()
        {
            var name = "coax-b4d-leader-" + Guid.NewGuid().ToString("N");
            PipePath = @"\\.\pipe\" + name;
            _server = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            _loop = Task.Run(RunAsync);
        }

        public string PipePath { get; }

        public IReadOnlyList<string> PromptSessionIds()
        {
            lock (_sessionGate) return [.. _promptSessions];
        }

        public Task PushNotificationAsync(string method, JsonObject parameters)
        {
            var line = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = method,
                ["params"] = parameters,
            };
            return WriteAcpAsync(line.ToJsonString());
        }

        private async Task RunAsync()
        {
            try
            {
                await _server.WaitForConnectionAsync(_cts.Token).ConfigureAwait(false);
                var buffer = new byte[64 * 1024];
                var pending = new List<byte>();
                while (!_cts.IsCancellationRequested)
                {
                    var read = await _server.ReadAsync(buffer, _cts.Token).ConfigureAwait(false);
                    if (read <= 0) break;
                    for (var i = 0; i < read; i++) pending.Add(buffer[i]);
                    while (pending.Count >= 4)
                    {
                        var length = (pending[0] << 24) | (pending[1] << 16) | (pending[2] << 8) | pending[3];
                        if (pending.Count < 4 + length) break;
                        var body = Encoding.UTF8.GetString(pending.GetRange(4, length).ToArray());
                        pending.RemoveRange(0, 4 + length);
                        await HandleAsync(body).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) { /* 测试清理 */ }
            catch (IOException) { /* 连接关闭 */ }
            catch (ObjectDisposedException) { /* 测试清理 */ }
        }

        private async Task HandleAsync(string text)
        {
            JsonObject? frame;
            try { frame = JsonNode.Parse(text) as JsonObject; }
            catch (Exception) { return; }
            if (frame is null) return;
            var type = frame["type"]?.GetValue<string>();
            if (type == "register")
            {
                await WriteFrameAsync(new JsonObject
                {
                    ["type"] = "registered",
                    ["client_id"] = 1,
                    ["ready"] = true,
                    ["leader_protocol_version"] = GrokLeaderEndpoint.LeaderProtocolVersion,
                    ["leader_binary_version"] = "b4d-fake",
                }.ToJsonString()).ConfigureAwait(false);
                return;
            }
            if (type != "acp" || frame["payload"]?.GetValue<string>() is not { } payload) return;
            if (JsonNode.Parse(payload) is not JsonObject line) return;
            var method = line["method"]?.GetValue<string>();
            var id = line["id"]?.DeepClone();
            if (id is null || method is null) return;

            JsonObject response;
            switch (method)
            {
                case "initialize":
                    response = Result(id, new JsonObject
                    {
                        ["protocolVersion"] = 1,
                        ["agentCapabilities"] = new JsonObject { ["loadSession"] = true },
                        ["_meta"] = new JsonObject { ["agentVersion"] = "b4d-fake" },
                    });
                    break;
                case "session/load":
                    response = Result(id, new JsonObject { ["sessionId"] = "sid-leader" });
                    break;
                case "session/prompt":
                    var sessionId = line["params"]?["sessionId"]?.GetValue<string>() ?? "";
                    lock (_sessionGate) _promptSessions.Add(sessionId);
                    response = Result(id, new JsonObject { ["stopReason"] = "end_turn" });
                    break;
                default:
                    response = new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = id,
                        ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "method not found" },
                    };
                    break;
            }
            await WriteAcpAsync(response.ToJsonString()).ConfigureAwait(false);
        }

        private static JsonObject Result(JsonNode id, JsonObject result) => new()
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["result"] = result,
        };

        private Task WriteAcpAsync(string line)
        {
            var frame = new JsonObject { ["type"] = "acp", ["payload"] = line };
            return WriteFrameAsync(frame.ToJsonString());
        }

        private async Task WriteFrameAsync(string text)
        {
            var body = Encoding.UTF8.GetBytes(text);
            var frame = new byte[4 + body.Length];
            frame[0] = (byte)(body.Length >> 24);
            frame[1] = (byte)(body.Length >> 16);
            frame[2] = (byte)(body.Length >> 8);
            frame[3] = (byte)body.Length;
            body.CopyTo(frame, 4);
            await _writeGate.WaitAsync(_cts.Token).ConfigureAwait(false);
            try
            {
                await _server.WriteAsync(frame, _cts.Token).ConfigureAwait(false);
                await _server.FlushAsync(_cts.Token).ConfigureAwait(false);
            }
            finally
            {
                _writeGate.Release();
            }
        }

        public async ValueTask DisposeAsync()
        {
            try { _cts.Cancel(); } catch (Exception) { /* 测试清理 */ }
            try { _server.Dispose(); } catch (Exception) { /* 测试清理 */ }
            try { await _loop.ConfigureAwait(false); } catch (Exception) { /* 测试清理 */ }
            _writeGate.Dispose();
            _cts.Dispose();
        }
    }
}
