using System.Reflection;
using System.Text.Json.Nodes;
using Coax.Acp;
using Coax.Acp.Leader;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Orchestrator;

namespace Coax.Spike;

/// <summary>
/// r3：ChatACP 最新提交的两块新能力——leader 端点推导/归属仲裁、任务编排计划契约。
/// 纯本地断言（不起 agent、不碰真实 ~/.chatacp），可直接在 CI 里跑。
/// </summary>
public static class R3Scenario
{
    public static void Run(string cwd, List<string> failures)
    {
        Console.WriteLine("=== 场景 r3：leader 端点与编排计划契约 ===");
        try
        {
            LeaderEndpointScenario(failures);
            LeaderEnvScenario(failures);
            LeaderClaimScenario(failures);
            LeaderCloseScenario(failures);
            LeaderClaimWatchScenario(failures);
            LeaderSpawnScenario(failures);
            LeaderSpawnOnMissingScenario(failures);
            LeaderDiscoveryScenario(failures);
            LeaderReconnectSpawnScenario(failures);
            LeaderSendGuardScenario(failures);
            TurnOutcomeScenario(failures);
            PlanCompilerScenario(failures);
        }
        catch (Exception ex)
        {
            failures.Add($"r3: 场景异常 {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            Console.WriteLine();
        }
    }

    // ───────────────────────────── leader 环境底板 ─────────────────────────────

    private static void LeaderEnvScenario(List<string> failures)
    {
        var env = GrokLaunchProfile.BuildAgentEnv(10 * 1024 * 1024,
            new Dictionary<string, string> { ["COAX_TEST"] = "1" });
        Check(failures, "R3-LEADER-ENV-MCP-CAP",
            env.TryGetValue("GROK_MAX_MCP_OUTPUT_BYTES", out var cap) && cap == "10485760",
            cap ?? "(missing)");
        Check(failures, "R3-LEADER-ENV-EXTRA",
            env.TryGetValue("COAX_TEST", out var extra) && extra == "1", extra ?? "(missing)");

        var profile = GrokLaunchProfile.Create(new GrokLaunchOptions
        {
            Cwd = Directory.GetCurrentDirectory(),
            ExecutablePath = "grok",
        });
        Check(failures, "R3-STDIO-NO-LEADER",
            profile.Args.Contains("--no-leader") && profile.Args.Last() == "stdio",
            string.Join(" ", profile.Args));
        Check(failures, "R3-LEADER-DEFAULT-ON", Coax.Desktop.Program.UseLeader,
            "UseLeader=" + Coax.Desktop.Program.UseLeader);

        // 默认值本身要拦回归：新建的会话 / worker 池都必须默认接共享 leader，
        // 否则某条入口（历史上是 worker 池）会静默又起一个 stdio 单实例。
        var sessionOptions = new GrokSessionOptions { Cwd = Directory.GetCurrentDirectory() };
        var workerOptions = new WorkerPoolOptions { Cwd = Directory.GetCurrentDirectory() };
        Check(failures, "R3-LEADER-WORKER-DEFAULT-ON",
            sessionOptions.LeaderEnabled && workerOptions.LeaderEnabled,
            $"session={sessionOptions.LeaderEnabled} worker={workerOptions.LeaderEnabled}");
    }

    // ───────────────────────────── leader 端点 ─────────────────────────────

    private static void LeaderEndpointScenario(List<string> failures)
    {
        // 金值来自 ChatACP leaderPipe.test.ts：同一路径必须得到同一 16 位管道名。
        var winName = GrokLeaderEndpoint.LeaderPipeName(@"C:\Users\dev\.grok\leader.sock");
        Check(failures, "R3-LEADER-PIPE-WIN", winName == "grok-leader-8610ecbf5f214b09", winName);

        var posixName = GrokLeaderEndpoint.LeaderPipeName("/tmp/grok.sock");
        Check(failures, "R3-LEADER-PIPE-POSIX", posixName == "grok-leader-de3e66568882b7eb", posixName);

        // Rust Path::hash 的前缀：Verb=2 / Disk=5 判别式 + 大写盘符；前 9 字节固定。
        var prefix = GrokLeaderEndpoint.RustPathHashInput(@"c:\a", windows: true);
        var expected = new byte[] { 5, 0, 0, 0, 0, 0, 0, 0, (byte)'C' };
        var ok = prefix.Length >= expected.Length && prefix.Take(expected.Length).SequenceEqual(expected);
        Check(failures, "R3-LEADER-HASH-PREFIX", ok,
            string.Join(",", prefix.Take(9)));

        var expanded = GrokLeaderEndpoint.ExpandHome("~/x/.grok/leader.sock", @"D:\home");
        var expandedOk = expanded.Replace('\\', '/') == "D:/home/x/.grok/leader.sock";
        Check(failures, "R3-LEADER-EXPAND-HOME", expandedOk, expanded);

        var explicitCandidates = GrokLeaderEndpoint.LeaderEndpointCandidates("grok-leader-abc");
        var explicitOk = explicitCandidates.Count > 0
            && explicitCandidates[0].Address == @"\\.\pipe\grok-leader-abc"
            && explicitCandidates[0].Source == "leaderPipe";
        Check(failures, "R3-LEADER-CANDIDATES", explicitOk,
            string.Join("|", explicitCandidates.Select(c => c.Source + "=" + c.Address)));

        // 只有一个已绑定管道时才允许枚举兜底；多个不猜。
        var single = GrokLeaderEndpoint.LeaderEndpointCandidates(
            pipes: ["grok-leader-1111111111111111"]);
        var many = GrokLeaderEndpoint.LeaderEndpointCandidates(
            pipes: ["grok-leader-1111111111111111", "grok-leader-2222222222222222"]);
        Check(failures, "R3-LEADER-PIPE-ENUM",
            single.Any(c => c.Source == "pipeEnumeration")
            && !many.Any(c => c.Source == "pipeEnumeration"),
            $"single={single.Count} many={many.Count}");
    }

    // ───────────────────────────── 会话归属 ─────────────────────────────

    private static void LeaderClaimScenario(List<string> failures)
    {
        var root = Path.Combine(Path.GetTempPath(), "coax-r3-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(root);
        try
        {
            var owner = new LeaderSessionClaimStore("wA-000001", Environment.ProcessId, root);
            var other = new LeaderSessionClaimStore("wB-000002", Environment.ProcessId, root);
            const string sessionId = "sess-1";
            const string cwd = @"D:\SDK\COAX\TestSpace";

            var claim = owner.ClaimOwner(sessionId, cwd);
            var reread = other.Read(sessionId, cwd);
            var claimOk = reread is not null
                && reread.Owner?.WindowId == "wA-000001"
                && other.IsOwnedByOther(reread)
                && !owner.IsOwnedByOther(reread)
                && !other.CanClaim(reread);
            Check(failures, "R3-LEADER-CLAIM-READ", claimOk,
                $"owner={reread?.Owner?.WindowId}");

            other.RequestTakeover(sessionId, cwd);
            var takeover = owner.Read(sessionId, cwd);
            var takeoverOk = takeover?.Takeover?.ByWindowId == "wB-000002"
                && owner.IsTakeoverByOther(takeover)
                && takeover.Owner?.WindowId == "wA-000001";
            Check(failures, "R3-LEADER-TAKEOVER", takeoverOk,
                $"by={takeover?.Takeover?.ByWindowId} owner={takeover?.Owner?.WindowId}");

            owner.Release(sessionId, cwd);
            var released = other.Read(sessionId, cwd);
            var releaseOk = released?.ReleasedAt is not null && other.CanClaim(released);
            Check(failures, "R3-LEADER-RELEASE", releaseOk,
                $"releasedAt={released?.ReleasedAt} canClaim={other.CanClaim(released)}");

            // 属主写是覆盖语义：读方看到最新属主，未释放的前属主不再是障碍。
            var third = new LeaderSessionClaimStore("wC-000003", Environment.ProcessId, root);
            third.ClaimOwner(sessionId, cwd);
            var afterClaim = other.Read(sessionId, cwd);
            var reclaimOk = afterClaim?.Owner?.WindowId == "wC-000003" && other.CanClaim(afterClaim) == false;
            Check(failures, "R3-LEADER-RECLAIM", reclaimOk, $"owner={afterClaim?.Owner?.WindowId}");

            // 键只由 (normalized cwd, sessionId) 决定：大小写 / 斜杠不同仍是同一条。
            var keyA = LeaderSessionClaimStore.ClaimKey(sessionId, @"D:\SDK\COAX\TestSpace");
            var keyB = LeaderSessionClaimStore.ClaimKey(sessionId, "d:/sdk/coax/testspace/");
            Check(failures, "R3-LEADER-CLAIM-KEY", keyA == keyB && keyA.Length == 40, keyA);

            var a = new LeaderSessionTakeover("wA", 10, 1000);
            var b = new LeaderSessionTakeover("wB", 20, 1000);
            var c = new LeaderSessionTakeover("wC", 5, 2000);
            var compareOk = LeaderSessionClaimStore.CompareTakeovers(a, b) < 0
                && LeaderSessionClaimStore.CompareTakeovers(b, c) < 0
                && LeaderSessionClaimStore.CompareTakeovers(c, c) == 0;
            Check(failures, "R3-LEADER-TAKEOVER-ORDER", compareOk, "ts→pid");

            // 原子写：目录里只留 claim 文件，没有半截临时文件。
            var leftovers = Directory.GetFiles(root, "*.tmp-*").Length;
            Check(failures, "R3-LEADER-CLAIM-ATOMIC", leftovers == 0, $"tmp={leftovers}");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (Exception) { /* 取证残留不致命 */ }
        }
    }

    // ───────────────────────────── 未使用会话关闭 ─────────────────────────────

    private static void LeaderCloseScenario(List<string> failures)
    {
        var root = Path.Combine(Path.GetTempPath(), "coax-r3-close-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(root);
        try
        {
            const string self = "wS-000001";
            const string cwd = @"D:\SDK\COAX\TestSpace";
            const string sid = "sess-close";
            var alive = new HashSet<int> { 100, 200 };
            var store = new LeaderSessionClaimStore(self, 100, root,
                isPidAlive: pid => alive.Contains(pid));

            Check(failures, "R3-LEADER-CLOSE-TIMEOUT", GrokSession.LeaderCloseTimeoutMs == 1500,
                GrokSession.LeaderCloseTimeoutMs.ToString());
            Check(failures, "R3-LEADER-CLOSE-NOCLAIM", !store.CanClose(sid, cwd), "false");

            void Write(LeaderSessionOwner? owner, LeaderSessionTakeover? takeover = null, long? releasedAt = null) =>
                store.Write(new LeaderSessionClaim
                {
                    SessionId = sid, Cwd = cwd, Owner = owner, Takeover = takeover, ReleasedAt = releasedAt,
                });

            Write(new LeaderSessionOwner("wO-000002", 200, 1));
            var liveOwner = !store.CanClose(sid, cwd) && store.IsOwnedByOther(store.Read(sid, cwd));
            Check(failures, "R3-LEADER-CLOSE-OTHER-LIVE", liveOwner, "blocked");

            Write(new LeaderSessionOwner(self, 100, 1));
            Check(failures, "R3-LEADER-CLOSE-SELF", store.CanClose(sid, cwd), "allowed");

            Write(new LeaderSessionOwner("wO-000002", 300, 1));
            Check(failures, "R3-LEADER-CLOSE-OTHER-DEAD", store.CanClose(sid, cwd), "allowed");

            Write(new LeaderSessionOwner("wO-000002", 200, 1), releasedAt: 2);
            Check(failures, "R3-LEADER-CLOSE-RELEASED", store.CanClose(sid, cwd), "allowed");

            Write(new LeaderSessionOwner(self, 100, 1), new LeaderSessionTakeover("wO-000002", 200, 3));
            var foreignTakeover = !store.CanClose(sid, cwd) && store.HasForeignLiveTakeover(store.Read(sid, cwd));
            Check(failures, "R3-LEADER-CLOSE-FOREIGN-TAKEOVER", foreignTakeover, "blocked");

            var parseOk = GrokSession.ParseCloseOutcome(new JsonObject { ["success"] = true, ["outcome"] = "notResident" }) == "notResident"
                && GrokSession.ParseCloseOutcome(new JsonObject
                {
                    ["success"] = true,
                    ["_meta"] = new JsonObject { ["x.ai/closeOutcome"] = "superseded" },
                }) == "superseded"
                && GrokSession.ParseCloseOutcome(new JsonObject { ["success"] = false, ["outcome"] = "closed" }) == "error";
            Check(failures, "R3-LEADER-CLOSE-PARSE", parseOk, "notResident/superseded/error");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (Exception) { /* 取证残留不致命 */ }
        }
    }

    // ───────────────────────────── detached 拉起 ─────────────────────────────

    private static void LeaderSpawnScenario(List<string> failures)
    {
        var args = GrokLeaderDiscovery.LeaderSpawnArgs(null);
        var baseOk = args.SequenceEqual(new[]
        {
            "agent", "leader", "--no-exit-on-disconnect", "--relay-on-demand",
        });
        Check(failures, "R3-LEADER-SPAWN-ARGS", baseOk, string.Join(" ", args));

        var env = new Dictionary<string, string>
        {
            ["GROK_WS_URL"] = "https://example.invalid/ws",
            ["GROK_WS_ORIGIN"] = "https://example.invalid",
        };
        var withWs = GrokLeaderDiscovery.LeaderSpawnArgs(env).Skip(4).ToArray();
        var wsOk = withWs.SequenceEqual(new[]
        {
            "--grok-ws-url", "https://example.invalid/ws",
            "--grok-ws-origin", "https://example.invalid",
        });
        Check(failures, "R3-LEADER-SPAWN-WS-ARGS", wsOk, string.Join(" ", withWs));

        // 拉起后 250ms 轮询：前两次探针失败、第三次成功。
        var probes = 0;
        var log = new List<string>();
        var hit = GrokLeaderDiscovery.SpawnAndWaitAsync(
                "grok", new Dictionary<string, string>(), null,
                _ => Task.FromResult(++probes >= 3),
                TimeSpan.FromSeconds(5), log.Add, (_, _) => Task.CompletedTask,
                () => new GrokLeaderDiscovery.LeaderSpawnInfo(42, "leader.log"))
            .GetAwaiter().GetResult();
        Check(failures, "R3-LEADER-SPAWN-POLL", hit && probes == 3, $"hit={hit} probes={probes}");

        var timedOut = GrokLeaderDiscovery.SpawnAndWaitAsync(
                "grok", new Dictionary<string, string>(), null,
                _ => Task.FromResult(false),
                TimeSpan.Zero, log.Add, (_, _) => Task.CompletedTask,
                () => new GrokLeaderDiscovery.LeaderSpawnInfo(43, "leader.log"))
            .GetAwaiter().GetResult();
        Check(failures, "R3-LEADER-SPAWN-TIMEOUT", !timedOut,
            $"hit={timedOut} log={log.LastOrDefault() ?? "(none)"}");
    }

    // ─────────────────── 候选全灭时的 autoStart 兜底（重连同一入口） ───────────────────

    private static void LeaderSpawnOnMissingScenario(List<string> failures)
    {
        // 一个候选都接不上时拉起一次，并按 250ms 轮询到成功（重连路径的第 3 次探针命中）。
        var probes = 0;
        var spawns = 0;
        var hit = GrokLeaderDiscovery.SpawnAndProbeAsync(
                "grok", new Dictionary<string, string>(), null,
                _ => Task.FromResult<string?>(++probes >= 3 ? "connected" : null),
                TimeSpan.FromSeconds(5), null,
                () =>
                {
                    spawns++;
                    return new GrokLeaderDiscovery.LeaderSpawnInfo(51, "leader.log");
                },
                (_, _) => Task.CompletedTask)
            .GetAwaiter().GetResult();
        Check(failures, "R3-LEADER-MISSING-SPAWN", hit == "connected" && spawns == 1 && probes == 3,
            $"hit={hit ?? "(null)"} spawns={spawns} probes={probes}");

        // 拉起后仍探不到端点：返回 null，由调用方记一次失败并进入下一轮退避。
        var noHit = GrokLeaderDiscovery.SpawnAndProbeAsync(
                "grok", new Dictionary<string, string>(), null,
                _ => Task.FromResult<string?>(null),
                TimeSpan.Zero, null,
                () =>
                {
                    spawns++;
                    return new GrokLeaderDiscovery.LeaderSpawnInfo(52, "leader.log");
                },
                (_, _) => Task.CompletedTask)
            .GetAwaiter().GetResult();
        Check(failures, "R3-LEADER-MISSING-TIMEOUT", noHit is null && spawns == 2,
            $"hit={noHit ?? "(null)"} spawns={spawns}");
    }

    // ─────────────────── 端点候选：WS 后缀与显式优先级 ───────────────────

    private static void LeaderDiscoveryScenario(List<string> failures)
    {
        // 用一个不存在的可执行文件：list 查询失败按「没有 leader」处理，只验证候选推导。
        const string noExe = "coax-spike-no-such-exe";
        var timeout = TimeSpan.FromMilliseconds(200);

        var suffixName = Path.GetFileName(
            GrokLeaderEndpoint.SuffixedLeaderSocketPath("https://example.invalid/ws"));
        Check(failures, "R3-LEADER-WS-SUFFIX-NAME",
            suffixName == "leader-httpsexampleinvalidws.sock", suffixName);

        var env = new Dictionary<string, string> { ["GROK_WS_URL"] = "https://example.invalid/ws" };
        var withWs = GrokLeaderDiscovery.DiscoverEndpointsAsync(noExe, null, null, env, timeout)
            .GetAwaiter().GetResult();
        var ws = withWs.FirstOrDefault(c => c.Source == "wsSuffix");
        var expected = OperatingSystem.IsWindows()
            ? GrokLeaderEndpoint.LeaderPipePath(GrokLeaderEndpoint.SuffixedLeaderSocketPath("https://example.invalid/ws"))
            : GrokLeaderEndpoint.SuffixedLeaderSocketPath("https://example.invalid/ws");
        Check(failures, "R3-LEADER-WS-SUFFIX", ws?.Address == expected,
            $"wsSuffix={ws?.Address ?? "(none)"} expected={expected} " +
            $"sources=[{string.Join(",", withWs.Select(c => c.Source))}]");

        var plain = GrokLeaderDiscovery.DiscoverEndpointsAsync(
                noExe, null, null, new Dictionary<string, string>(), timeout)
            .GetAwaiter().GetResult();
        var plainOk = plain.All(c => c.Source != "wsSuffix") && plain.Any(c => c.Source == "defaultSocket");
        Check(failures, "R3-LEADER-WS-SUFFIX-OFF", plainOk,
            $"sources=[{string.Join(",", plain.Select(c => c.Source))}]");

        var explicitFirst = GrokLeaderDiscovery.DiscoverEndpointsAsync(
                noExe, "coax-explicit-pipe", null, new Dictionary<string, string>(), timeout)
            .GetAwaiter().GetResult();
        var explicitOk = explicitFirst.Count > 0
                         && explicitFirst[0].Source == "leaderPipe"
                         && explicitFirst[0].Address == @"\\.\pipe\coax-explicit-pipe";
        Check(failures, "R3-LEADER-DISCOVER-EXPLICIT-FIRST", explicitOk,
            explicitFirst.Count == 0
                ? "(no candidates)"
                : $"{explicitFirst[0].Source}={explicitFirst[0].Address}");

        // 列表里的可达项不能抢占显式配置：ChatACP 先试本地候选，再问 CLI（§5.4 step 4）。
        const string otherSocket = @"C:\Users\dev\.grok\leader-other.sock";
        var otherAddress = OperatingSystem.IsWindows()
            ? GrokLeaderEndpoint.LeaderPipePath(otherSocket)
            : otherSocket;
        Func<CancellationToken, Task<IReadOnlyList<LeaderListEntry>>> listOf(
                params LeaderListEntry[] entries) =>
            _ => Task.FromResult<IReadOnlyList<LeaderListEntry>>(entries);

        var withList = GrokLeaderDiscovery.DiscoverEndpointsAsync(
                noExe, "coax-explicit-pipe", null, new Dictionary<string, string>(), timeout,
                listOverride: listOf(new LeaderListEntry(11, otherSocket, "Reachable", null)))
            .GetAwaiter().GetResult();
        var listLast = withList.Count > 1
                       && withList[0].Source == "leaderPipe"
                       && withList[0].Address == @"\\.\pipe\coax-explicit-pipe"
                       && withList[^1].Source == "leaderList"
                       && withList[^1].Address == otherAddress;
        Check(failures, "R3-LEADER-DISCOVER-LIST-LAST", listLast,
            string.Join(" | ", withList.Select(c => c.Source + "=" + c.Address)));

        // 多个可达项 / 没有 socketPath：不追加列表候选（ChatACP 只在唯一可达项时重试）。
        var twoReachable = GrokLeaderDiscovery.DiscoverEndpointsAsync(
                noExe, null, null, new Dictionary<string, string>(), timeout,
                listOverride: listOf(
                    new LeaderListEntry(11, otherSocket, "Reachable", null),
                    new LeaderListEntry(12, @"C:\Users\dev\.grok\leader-third.sock", "Reachable", null)))
            .GetAwaiter().GetResult();
        Check(failures, "R3-LEADER-DISCOVER-LIST-AMBIGUOUS",
            twoReachable.All(c => c.Source != "leaderList"),
            string.Join(" | ", twoReachable.Select(c => c.Source)));

        var noSocket = GrokLeaderDiscovery.DiscoverEndpointsAsync(
                noExe, null, null, new Dictionary<string, string>(), timeout,
                listOverride: listOf(new LeaderListEntry(11, null, "Reachable", null)))
            .GetAwaiter().GetResult();
        Check(failures, "R3-LEADER-DISCOVER-LIST-NO-SOCKET",
            noSocket.All(c => c.Source != "leaderList"),
            string.Join(" | ", noSocket.Select(c => c.Source)));
    }

    // ───────────── 生产重连分支：发现不到端点也要走 autoStart ─────────────

    private static void LeaderReconnectSpawnScenario(List<string> failures)
    {
        var logs = new List<string>();
        var session = new GrokSession(new GrokSessionOptions
        {
            Cwd = Path.GetTempPath(),
            // 指向不存在的可执行文件：拉起会失败，用日志判定「确实尝试了拉起」。
            ExecutablePath = Path.Combine(Path.GetTempPath(), "coax-spike-no-such-grok.exe"),
            LeaderPipe = @"\\.\pipe\coax-spike-no-such-leader",
            LeaderAutoStart = true,
            LeaderStartTimeoutMs = 300,
            LeaderConnectTimeoutMs = 200,
            // 隔离发现：本机若已有 leader，默认 socket / 已绑定管道会先连上，spawn 分支永远跑不到。
            LeaderDiscoveryHome = Path.Combine(Path.GetTempPath(), "coax-spike-leader-" + Guid.NewGuid().ToString("N")),
            LeaderDiscoveryIncludeBoundPipes = false,
            ExtraEnv = new Dictionary<string, string> { ["GROK_SANDBOX"] = "off" },
            Log = logs.Add,
        });
        var connection = typeof(GrokSession)
            .GetField("_connection", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(session)!;
        var method = connection.GetType().GetMethod("DoReconnectLeaderAsync",
            BindingFlags.Instance | BindingFlags.NonPublic);
        var ctsField = connection.GetType().GetField("_reconnectCts",
            BindingFlags.Instance | BindingFlags.NonPublic);
        if (method is null || ctsField is null)
        {
            Check(failures, "R3-LEADER-RECONNECT-SPAWN", false,
                "DoReconnectLeaderAsync / _reconnectCts 缺失");
            return;
        }

        var task = (Task)method.Invoke(connection, null)!;
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline && !task.IsCompleted
               && !logs.Any(l => l.Contains("spawn failed")))
        {
            Thread.Sleep(50);
        }

        // 没有可连接端点时先记「按 autoStart 拉起」，才可能走到 SpawnLeaderAsync 的失败日志。
        var triedSpawn = logs.Any(l => l.Contains("没有可连接端点，按 autoStart 拉起"));
        var spawnInvoked = logs.Any(l => l.Contains("[leader] spawn failed"));
        (ctsField.GetValue(connection) as CancellationTokenSource)?.Cancel();
        try { task.Wait(TimeSpan.FromSeconds(10)); } catch (Exception) { /* 取消收尾 */ }

        Check(failures, "R3-LEADER-RECONNECT-SPAWN", triedSpawn && spawnInvoked,
            $"triedSpawn={triedSpawn} spawnInvoked={spawnInvoked} " +
            $"logs=[{string.Join(" | ", logs.Where(l => l.Contains("reconnect") || l.Contains("spawn")).Take(4))}]");
    }

    // ───────────────────────────── 重连期发送保护 ─────────────────────────────

    private static void LeaderSendGuardScenario(List<string> failures)
    {
        var session = new GrokSession(new GrokSessionOptions { Cwd = Path.GetTempPath() });
        var connection = typeof(GrokSession)
            .GetField("_connection", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(session)!;
        var reconnectField = connection.GetType().GetField("_reconnectTask",
            BindingFlags.Instance | BindingFlags.NonPublic);
        var lostField = connection.GetType().GetField("_leaderLost",
            BindingFlags.Instance | BindingFlags.NonPublic);
        if (reconnectField is null || lostField is null)
        {
            Check(failures, "R3-LEADER-SEND-GUARD", false, "GrokSession 私有字段缺失");
            return;
        }

        // 未完成的重连任务代表退避 / session/load 窗口：新 prompt 必须在这里等待。
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        reconnectField.SetValue(connection, gate.Task);
        var blocks = new List<JsonObject> { new() { ["type"] = "text", ["text"] = "guard probe" } };
        var prompt = session.PromptAsync(blocks);
        Thread.Sleep(300);
        var blocked = !prompt.IsCompleted;
        gate.SetResult();
        var passedAfterWait = false;
        try { prompt.GetAwaiter().GetResult(); }
        catch (InvalidOperationException) { passedAfterWait = true; }
        Check(failures, "R3-LEADER-SEND-WAIT", blocked && passedAfterWait,
            $"reconnecting=True blocked={blocked} passedAfterWait={passedAfterWait}");

        // 重连预算耗尽后：新回合直接失败，不落到断开的旧通道。
        lostField.SetValue(connection, true);
        var refused = false;
        try { session.PromptAsync(blocks).GetAwaiter().GetResult(); }
        catch (InvalidOperationException ex) { refused = ex.Message.Contains("leader 重连失败"); }
        Check(failures, "R3-LEADER-SEND-REFUSED", refused, $"refused={refused}");
    }

    // ───────────────────────────── 旧属主 watch ─────────────────────────────

    private static void LeaderClaimWatchScenario(List<string> failures)
    {
        var root = Path.Combine(Path.GetTempPath(), "coax-r3w-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(root);
        try
        {
            var owner = new LeaderSessionClaimStore("wA-000001", Environment.ProcessId, root);
            var other = new LeaderSessionClaimStore("wB-000002", Environment.ProcessId, root);
            const string sessionId = "sess-watch";
            const string cwd = @"D:\SDK\COAX\TestSpace";
            owner.ClaimOwner(sessionId, cwd);

            var seen = new List<LeaderSessionClaim?>();
            using var watch = owner.Watch(sessionId, cwd, claim =>
            {
                lock (seen) seen.Add(claim);
            });
            other.RequestTakeover(sessionId, cwd);

            var deadline = Environment.TickCount64 + 3_000;
            var observed = false;
            while (Environment.TickCount64 < deadline)
            {
                lock (seen)
                {
                    if (seen.Any(c => c is not null && owner.IsTakeoverByOther(c)))
                    {
                        observed = true;
                        break;
                    }
                }
                Thread.Sleep(50);
            }
            Check(failures, "R3-LEADER-CLAIM-WATCH", observed,
                $"callbacks={seen.Count} takeoverObserved={observed}");

            other.ClearTakeoverIfMine(sessionId, cwd);
            var cleared = owner.Read(sessionId, cwd);
            Check(failures, "R3-LEADER-TAKEOVER-CLEAR", cleared?.Takeover is null,
                $"takeover={cleared?.Takeover?.ByWindowId ?? "(none)"}");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (Exception) { /* 取证残留不致命 */ }
        }
    }

    // ───────────────────────────── 回合终态 ─────────────────────────────

    private static void TurnOutcomeScenario(List<string> failures)
    {
        var endTurn = TurnOutcome.Classify("end_turn");
        var cancelled = TurnOutcome.Classify("cancelled");
        var error = TurnOutcome.Classify("error");
        var fail = TurnOutcome.Classify("fail");
        var refusal = TurnOutcome.Classify("refusal");
        var unknown = TurnOutcome.Classify("max_tokens");
        Check(failures, "R3-TURN-OUTCOME",
            endTurn == TurnOutcomeKind.Completed
            && unknown == TurnOutcomeKind.Completed
            && cancelled == TurnOutcomeKind.Cancelled
            && error == TurnOutcomeKind.Failed
            && fail == TurnOutcomeKind.Failed
            && refusal == TurnOutcomeKind.Failed
            && TurnOutcome.IsFailure("error")
            && !TurnOutcome.IsFailure("cancelled"),
            $"end={endTurn} cancelled={cancelled} error={error} fail={fail} refusal={refusal} max={unknown}");
    }

    // ───────────────────────────── 编排计划契约 ─────────────────────────────

    private static void PlanCompilerScenario(List<string> failures)
    {
        var good = JsonNode.Parse("""
        {
          "goal": "把设置页改成分组",
          "primary": { "title": "落地设置页分组", "prompt": "按计划改代码并自测", "writes": ["desktop/Coax.Desktop/Views/Settings.axaml"] },
          "steps": [
            { "id": "scan", "title": "扫描现有结构", "assignee": "designer", "writes": [], "prompt": "列出分组候选" },
            { "id": "review", "title": "复核改动", "assignee": "reviewer", "dependsOn": ["scan"], "writes": [], "prompt": "检查一致性" }
          ]
        }
        """);
        var options = OrchestratorPlanOptions.Default();
        var valid = OrchestratorPlanCompiler.ParseAndValidate(good, options);
        var validOk = valid.Ok && valid.Plan is { HasChannels: true, Design: not null, Steps.Count: 2 }
            && valid.Plan.Waves.Count >= 2;
        Check(failures, "R3-ORC-PLAN-OK", validOk,
            valid.Ok ? $"steps={valid.Plan!.Steps.Count} waves={valid.Plan.Waves.Count}" : valid.Error ?? "");

        var missingPrimary = JsonNode.Parse("""
        { "goal": "x", "steps": [ { "id": "a", "title": "A", "assignee": "developer", "writes": [], "prompt": "p" } ] }
        """);
        var missing = OrchestratorPlanCompiler.ParseAndValidate(missingPrimary, options);
        var missingOk = missing.Rejected
            && missing.Issues.Any(i => i.Code == "MISSING_PRIMARY_TASK");
        Check(failures, "R3-ORC-PLAN-MISSING-PRIMARY", missingOk,
            string.Join(",", missing.Issues.Select(i => i.Code)));

        var overlap = JsonNode.Parse("""
        {
          "goal": "x",
          "primary": { "title": "P", "prompt": "p", "writes": ["src/File.cs"] },
          "steps": [ { "id": "a", "title": "A", "assignee": "developer", "writes": ["src/file.cs"], "prompt": "p" } ]
        }
        """);
        var overlapped = OrchestratorPlanCompiler.ParseAndValidate(overlap, options);
        var overlapOk = overlapped.Rejected
            && overlapped.Issues.Any(i => i.Code == "PRIMARY_WRITE_OVERLAP");
        Check(failures, "R3-ORC-PLAN-WRITE-OVERLAP", overlapOk,
            string.Join(",", overlapped.Issues.Select(i => i.Code)));

        var badRole = JsonNode.Parse("""
        {
          "goal": "x",
          "primary": { "title": "P", "prompt": "p", "writes": [] },
          "steps": [ { "id": "a", "title": "A", "assignee": "developer", "writes": [], "prompt": "p" } ]
        }
        """);
        var restricted = OrchestratorPlanCompiler.ParseAndValidate(badRole,
            OrchestratorPlanOptions.Default(new HashSet<string>(StringComparer.Ordinal) { "designer", "reviewer" }));
        var roleOk = !restricted.Ok
            && restricted.Issues.Any(i => i.Code == "ROLE_UNAVAILABLE");
        Check(failures, "R3-ORC-PLAN-ROLE", roleOk,
            string.Join(",", restricted.Issues.Select(i => i.Code)));

        var script = OrchestratorPlanCompiler.CompilePlanToRhai(valid.Plan!, "plan-test", "用户原话");
        var hasName = script.Contains("orchestrator-plan-test", StringComparison.Ordinal);
        var hasParallel = script.Contains("parallel([", StringComparison.Ordinal);
        var hasComplete = script.Contains("planId: \"plan-test\"", StringComparison.Ordinal);
        var scriptOk = hasName && hasParallel && hasComplete;
        Check(failures, "R3-ORC-RHAI", scriptOk,
            $"name={hasName} parallel={hasParallel} complete={hasComplete}");

        var primaryText = OrchestratorPlanCompiler.BuildPrimaryTurnText(valid.Plan!, "原始需求");
        var primaryOk = primaryText.Contains("原始需求", StringComparison.Ordinal)
            && primaryText.Contains("落地设置页分组", StringComparison.Ordinal);
        Check(failures, "R3-ORC-PRIMARY-TEXT", primaryOk,
            primaryText.Length > 0 ? primaryText.Split('\n')[0] : "");
    }

    private static void Check(List<string> failures, string tag, bool ok, string detail)
    {
        Console.WriteLine($"  [{tag}] {(ok ? "PASS" : "FAIL")} {detail}");
        if (!ok) failures.Add($"r3: {tag} — {detail}");
    }

    private static string Compact(string text, int max = 120)
    {
        var flat = text.ReplaceLineEndings(" ");
        return flat.Length <= max ? flat : flat[..max] + "…";
    }
}
