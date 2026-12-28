using System.IO;
using System.Reflection;
using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core.Acp;
using Coax.Acp;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// Grok leader 未使用会话关闭（2026-12-18 设计）：
/// claim 判定矩阵 CanClose / HasForeignLiveTakeover，以及 GrokSession.CloseSessionAsync 的线缆契约。
/// </summary>
public sealed class LeaderSessionCloseTests
{
    private const string SelfWindow = "w-self-000001";
    private const int SelfPid = 100;
    private const int OtherLivePid = 200;
    private const int OtherDeadPid = 300;

    private static string TempRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "coax-leader-close-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void Cleanup(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch (Exception) { /* 临时目录 */ }
    }

    private static LeaderSessionClaimStore NewStore(string root) =>
        new(SelfWindow, pid: SelfPid, rootDir: root,
            isPidAlive: pid => pid is SelfPid or OtherLivePid);

    private static void WriteClaim(LeaderSessionClaimStore store, string cwd,
        LeaderSessionOwner? owner = null, LeaderSessionTakeover? takeover = null, long? releasedAt = null)
    {
        store.Write(new LeaderSessionClaim
        {
            SessionId = "sid-claim",
            Cwd = cwd,
            Owner = owner,
            Takeover = takeover,
            ReleasedAt = releasedAt,
        });
    }

    [Fact]
    public void Watch_PollsTheFileStamp_AndFiresOnlyOnChange()
    {
        // 2026-12-28 空闲日志：7 个会话各挂一条 1 s 看护，旧实现每秒读盘 + 解析 + 重新序列化。
        // 改成先看文件戳：文件未变时整轮没有读盘与 JSON 分配，变更仍在同一拍可达。
        var root = TempRoot();
        try
        {
            var store = NewStore(root);
            const string cwd = @"D:\work\watch";
            WriteClaim(store, cwd, new LeaderSessionOwner(SelfWindow, SelfPid, 1));
            var callbacks = 0;
            var lastOwner = "";
            using var changed = new ManualResetEventSlim(false);
            using var watch = store.Watch("sid-claim", cwd, claim =>
            {
                Interlocked.Increment(ref callbacks);
                lastOwner = claim?.Owner?.WindowId ?? "";
                changed.Set();
            }, pollIntervalMs: 30);
            Assert.Equal(1, Volatile.Read(ref callbacks)); // 初始回调
            changed.Reset();
            Thread.Sleep(250);
            Assert.Equal(1, Volatile.Read(ref callbacks)); // 文件未变：不再回调
            WriteClaim(store, cwd, new LeaderSessionOwner("w-other-000002", OtherLivePid, 2));
            Assert.True(changed.Wait(3000), "claim 文件变化必须在下一次轮询送达");
            Assert.Equal("w-other-000002", lastOwner);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void CanClose_NoClaim_IsFalse()
    {
        var root = TempRoot();
        try
        {
            var store = NewStore(root);
            Assert.False(store.CanClose("sid-claim", root));
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void CanClose_OwnerSelf_IsTrue()
    {
        var root = TempRoot();
        try
        {
            var store = NewStore(root);
            WriteClaim(store, root, new LeaderSessionOwner(SelfWindow, SelfPid, 1));
            Assert.True(store.CanClose("sid-claim", root));
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void CanClose_OtherLiveOwner_IsFalse()
    {
        var root = TempRoot();
        try
        {
            var store = NewStore(root);
            WriteClaim(store, root, new LeaderSessionOwner("w-other", OtherLivePid, 1));
            Assert.False(store.CanClose("sid-claim", root));
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void CanClose_OtherDeadOwner_IsTrue()
    {
        var root = TempRoot();
        try
        {
            var store = NewStore(root);
            WriteClaim(store, root, new LeaderSessionOwner("w-other", OtherDeadPid, 1));
            Assert.True(store.CanClose("sid-claim", root));
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void CanClose_ReleasedOtherOwner_IsTrue()
    {
        var root = TempRoot();
        try
        {
            var store = NewStore(root);
            WriteClaim(store, root, new LeaderSessionOwner("w-other", OtherLivePid, 1), releasedAt: 2);
            Assert.True(store.CanClose("sid-claim", root));
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void CanClose_NullOwner_IsTrue()
    {
        var root = TempRoot();
        try
        {
            var store = NewStore(root);
            WriteClaim(store, root, owner: null);
            Assert.True(store.CanClose("sid-claim", root));
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void CanClose_ForeignLiveTakeover_BlocksEveryCase()
    {
        var root = TempRoot();
        try
        {
            var store = NewStore(root);
            var takeover = new LeaderSessionTakeover("w-other", OtherLivePid, 5);
            WriteClaim(store, root, new LeaderSessionOwner(SelfWindow, SelfPid, 1), takeover);
            Assert.False(store.CanClose("sid-claim", root));
            WriteClaim(store, root, new LeaderSessionOwner("w-other", OtherDeadPid, 1), takeover, releasedAt: 2);
            Assert.False(store.CanClose("sid-claim", root));
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void CanClose_ForeignDeadTakeover_AndOwnTakeover_DoNotBlock()
    {
        var root = TempRoot();
        try
        {
            var store = NewStore(root);
            WriteClaim(store, root, new LeaderSessionOwner(SelfWindow, SelfPid, 1),
                new LeaderSessionTakeover("w-other", OtherDeadPid, 5));
            Assert.True(store.CanClose("sid-claim", root));
            WriteClaim(store, root, new LeaderSessionOwner(SelfWindow, SelfPid, 1),
                new LeaderSessionTakeover(SelfWindow, SelfPid, 6));
            Assert.True(store.CanClose("sid-claim", root));
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void HasForeignLiveTakeover_Matrix()
    {
        var root = TempRoot();
        try
        {
            var store = NewStore(root);
            Assert.False(store.HasForeignLiveTakeover(null));
            Assert.False(store.HasForeignLiveTakeover(new LeaderSessionClaim()));
            Assert.False(store.HasForeignLiveTakeover(new LeaderSessionClaim
            {
                Takeover = new LeaderSessionTakeover(SelfWindow, SelfPid, 1),
            }));
            Assert.False(store.HasForeignLiveTakeover(new LeaderSessionClaim
            {
                Takeover = new LeaderSessionTakeover("w-other", OtherDeadPid, 1),
            }));
            Assert.True(store.HasForeignLiveTakeover(new LeaderSessionClaim
            {
                Takeover = new LeaderSessionTakeover("w-other", OtherLivePid, 1),
            }));
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void ParseCloseOutcome_Matrix()
    {
        Assert.Equal("closed", GrokSession.ParseCloseOutcome(
            new JsonObject { ["success"] = true, ["outcome"] = "closed" }));
        Assert.Equal("notResident", GrokSession.ParseCloseOutcome(
            new JsonObject { ["success"] = true, ["outcome"] = "notResident" }));
        Assert.Equal("superseded", GrokSession.ParseCloseOutcome(
            new JsonObject { ["success"] = true, ["outcome"] = "superseded" }));
        Assert.Equal("closed", GrokSession.ParseCloseOutcome(
            new JsonObject { ["success"] = true, ["_meta"] = new JsonObject { ["x.ai/closeOutcome"] = "closed" } }));
        Assert.Equal("error", GrokSession.ParseCloseOutcome(
            new JsonObject { ["success"] = false, ["outcome"] = "closed" }));
        Assert.Equal("error", GrokSession.ParseCloseOutcome(new JsonObject { ["success"] = true }));
        Assert.Equal("error", GrokSession.ParseCloseOutcome(null));
    }

    [Fact]
    public async Task CloseSessionAsync_SendsSessionCloseWithSessionId()
    {
        var duplex = new FakeLeaderDuplex
        {
            Responder = req => req["method"]?.GetValue<string>() == "session/close"
                ? Ok(req, new JsonObject { ["success"] = true, ["outcome"] = "closed" })
                : null,
        };
        var (session, acp) = CreateLeaderSession(duplex, "sid-1");
        try
        {
            await duplex.ReadLoopStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var outcome = await session.CloseSessionAsync(500);
            Assert.Equal("closed", outcome);
            var request = Assert.Single(duplex.Requests);
            Assert.Equal("session/close", request["method"]?.GetValue<string>());
            Assert.Equal("sid-1", request["params"]?["sessionId"]?.GetValue<string>());
        }
        finally { await acp.DisposeAsync(); }
    }

    [Theory]
    [InlineData("closed")]
    [InlineData("notResident")]
    [InlineData("superseded")]
    public async Task CloseSessionAsync_ReturnsLeaderOutcome(string expected)
    {
        var duplex = new FakeLeaderDuplex
        {
            Responder = req => Ok(req, new JsonObject { ["success"] = true, ["outcome"] = expected }),
        };
        var (session, acp) = CreateLeaderSession(duplex, "sid-2");
        try
        {
            await duplex.ReadLoopStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(expected, await session.CloseSessionAsync(500));
        }
        finally { await acp.DisposeAsync(); }
    }

    [Fact]
    public async Task CloseSessionAsync_FallsBackToMetaOutcome()
    {
        var duplex = new FakeLeaderDuplex
        {
            Responder = req => Ok(req, new JsonObject
            {
                ["success"] = true,
                ["_meta"] = new JsonObject { ["x.ai/closeOutcome"] = "notResident" },
            }),
        };
        var (session, acp) = CreateLeaderSession(duplex, "sid-3");
        try
        {
            await duplex.ReadLoopStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("notResident", await session.CloseSessionAsync(500));
        }
        finally { await acp.DisposeAsync(); }
    }

    [Fact]
    public async Task CloseSessionAsync_SuccessFalse_IsError()
    {
        var duplex = new FakeLeaderDuplex
        {
            Responder = req => Ok(req, new JsonObject { ["success"] = false, ["outcome"] = "closed" }),
        };
        var (session, acp) = CreateLeaderSession(duplex, "sid-4");
        try
        {
            await duplex.ReadLoopStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("error", await session.CloseSessionAsync(500));
        }
        finally { await acp.DisposeAsync(); }
    }

    [Fact]
    public async Task CloseSessionAsync_MethodNotFound_IsErrorAndNeverThrows()
    {
        var duplex = new FakeLeaderDuplex
        {
            Responder = req => new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = req["id"]!.DeepClone(),
                ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Method not found" },
            },
        };
        var (session, acp) = CreateLeaderSession(duplex, "sid-5");
        try
        {
            await duplex.ReadLoopStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("error", await session.CloseSessionAsync(500));
        }
        finally { await acp.DisposeAsync(); }
    }

    [Fact]
    public async Task CloseSessionAsync_Timeout_IsTimeout()
    {
        var duplex = new FakeLeaderDuplex { Responder = _ => null };
        var (session, acp) = CreateLeaderSession(duplex, "sid-6");
        try
        {
            await duplex.ReadLoopStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var started = Environment.TickCount64;
            Assert.Equal("timeout", await session.CloseSessionAsync(60));
            Assert.True(Environment.TickCount64 - started < 2000);
        }
        finally { await acp.DisposeAsync(); }
    }

    [Fact]
    public async Task CloseSessionAsync_SendFailure_IsErrorAndNeverThrows()
    {
        var duplex = new FakeLeaderDuplex { ThrowOnSend = true };
        var (session, acp) = CreateLeaderSession(duplex, "sid-7");
        try
        {
            await duplex.ReadLoopStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("error", await session.CloseSessionAsync(500));
        }
        finally { await acp.DisposeAsync(); }
    }

    [Fact]
    public async Task CloseSessionAsync_NonLeaderOrLost_IsSkipped()
    {
        var plain = new GrokSession(new GrokSessionOptions { Cwd = Path.GetTempPath() });
        Assert.Equal("skipped", await plain.CloseSessionAsync(200));

        var duplex = new FakeLeaderDuplex { Responder = _ => null };
        var (lost, acp) = CreateLeaderSession(duplex, "sid-8", leaderLost: true);
        try
        {
            Assert.Equal("skipped", await lost.CloseSessionAsync(200));
            Assert.Empty(duplex.Requests);
        }
        finally { await acp.DisposeAsync(); }
    }

    // ───────────────────────────── 线缆桩 ─────────────────────────────

    private sealed class FakeLeaderDuplex : IAcpDuplex
    {
        private readonly object _gate = new();
        private Action<string>? _onLine;

        public TaskCompletionSource ReadLoopStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<JsonObject> Requests { get; } = [];
        public Func<JsonObject, JsonObject?>? Responder { get; set; }
        public bool ThrowOnSend { get; set; }
        public int? Pid => null;
        public int? ExitCode => null;

        public Task SendLineAsync(string line, CancellationToken ct = default)
        {
            if (ThrowOnSend) return Task.FromException(new IOException("pipe broken"));
            var msg = JsonNode.Parse(line) as JsonObject;
            if (msg is null || msg["method"] is null) return Task.CompletedTask;
            lock (_gate) Requests.Add(msg);
            var response = Responder?.Invoke(msg);
            if (response is null) return Task.CompletedTask;
            Action<string>? onLine;
            lock (_gate) onLine = _onLine;
            onLine?.Invoke(response.ToJsonString());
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
    }

    private static JsonObject Ok(JsonObject request, JsonObject result) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = request["id"]!.DeepClone(),
        ["result"] = result,
    };

    private static (GrokSession Session, AcpClient Client) CreateLeaderSession(
        FakeLeaderDuplex duplex, string sessionId, bool leaderLost = false)
    {
        var session = new GrokSession(new GrokSessionOptions { Cwd = Path.GetTempPath() });
        var acp = new AcpClient { HoldOnDuplexClose = true };
        acp.AttachDuplex(duplex);
        SetField(session, "_client", acp);
        SetField(session, "_leaderAddress", "fake-pipe");
        SetField(session, "_leaderAttached", true);
        SetField(session, "_leaderLost", leaderLost);
        typeof(GrokSession)
            .GetProperty(nameof(GrokSession.SessionId), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(session, sessionId);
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
}
