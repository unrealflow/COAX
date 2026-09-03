using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core;
using ChatACP.WorkerServer.Core.Acp;
using Xunit;

namespace ChatACP.WorkerServer.Tests.Acp;

/// <summary>
/// 端到端（echo-agent.mjs 假 ACP agent）：spawn → initialize → session/new →
/// prompt 流式回声 → 反向方法 → cancel/crash 隔离 → KillTree。
/// </summary>
public class AgentManagerE2ETests
{
    private static async Task DisposeAsyncSafe(IAgentManager manager)
    {
        try { await manager.DisposeAsync().ConfigureAwait(false); }
        catch { /* teardown 尽力而为 */ }
    }

    // ───────────────────── echo / meta / tool updates ─────────────────────

    [Fact]
    public async Task EnsureReady_NewSession_Prompt_StreamsEchoChunks()
    {
        if (TestHarness.FindNodeExe() is null) return; // 无 node → 软跳过

        var fixture = TestHarness.CreateEchoManager();
        await using var _mgr = fixture.Manager;
        var (events, joined) = TestHarness.CollectUpdates(fixture.Manager);

        await fixture.Manager.EnsureReadyAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        var sessionId = await fixture.Manager.NewSessionAsync(fixture.WorkspaceDir, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(30));
        Assert.StartsWith("sess_", sessionId);

        var response = await fixture.PromptAsync(sessionId, "hello echo world");
        Assert.Equal("end_turn", response["stopReason"]?.GetValue<string>());

        lock (events) Assert.True(events.Count >= 2, $"expected >=2 session/update events, got {events.Count}");
        Assert.Equal("echo: hello echo world", joined());

        // echo-agent 的 initialize 能力位。
        Assert.True(fixture.Manager.Capabilities.LoadSession);
        Assert.True(fixture.Manager.Capabilities.SessionList == true);
        Assert.True(fixture.Manager.Pid > 0);
    }

    [Fact]
    public async Task Prompt_Meta_Usage_Parsed()
    {
        if (!TestHarness.FindNodeExe().IsAvailable()) return;
        var fixture = TestHarness.CreateEchoManager();
        await using var _mgr = fixture.Manager;

        var sessionId = await fixture.Manager.NewSessionAsync(fixture.WorkspaceDir, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(30));
        var response = await fixture.PromptAsync(sessionId, "__meta tell me");

        Assert.Equal("end_turn", response["stopReason"]?.GetValue<string>());
        var meta = Assert.IsType<JsonObject>(response["_meta"]);
        var usage = MetaParse.ParsePromptMeta(meta);
        Assert.NotNull(usage);
        Assert.Equal(4242, usage!.TotalTokens);
        Assert.Equal(100, usage.InputTokens);
        Assert.Equal(200, usage.OutputTokens);
        Assert.Equal(3000, usage.CacheReadTokens);
        Assert.Equal(4242, fixture.Manager.LastPromptUsage?.TotalTokens);
    }

    [Fact]
    public async Task Prompt_Thought_And_Tool_Updates_FlowThrough()
    {
        if (!TestHarness.FindNodeExe().IsAvailable()) return;
        var fixture = TestHarness.CreateEchoManager();
        await using var _mgr = fixture.Manager;

        var sessionId = await fixture.Manager.NewSessionAsync(fixture.WorkspaceDir, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(30));
        var (events, joined) = TestHarness.CollectUpdates(fixture.Manager);

        await fixture.PromptAsync(sessionId, "__tool");

        lock (events)
        {
            var kinds = events
                .Select(e => (e.Params["update"] as JsonObject)?["sessionUpdate"]?.GetValue<string>())
                .ToList();
            Assert.Contains("tool_call", kinds);
            Assert.Contains("tool_call_update", kinds);
        }
        Assert.Contains("echo: tool finished", joined());

        var (events2, joined2) = (events, joined); // same collector
        _ = events2;
        await fixture.PromptAsync(sessionId, "__thought");
        Assert.Contains("thinking hard about it...", joined2());
    }

    // ───────────────────── crash isolation / cancel ─────────────────────

    [Fact]
    public async Task Crash_RejectsPending_And_FiresExited()
    {
        if (!TestHarness.FindNodeExe().IsAvailable()) return;
        var fixture = TestHarness.CreateEchoManager();
        await using var _mgr = fixture.Manager;

        var sessionId = await fixture.Manager.NewSessionAsync(fixture.WorkspaceDir, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(30));

        var exitedTcs = new TaskCompletionSource<(int? Code, bool Intentional)>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Manager.OnExited += (code, intentional) => exitedTcs.TrySetResult((code, intentional));

        var promptTask = fixture.PromptAsync(sessionId, "__crash", timeoutMs: 30_000);
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => promptTask).WaitAsync(TimeSpan.FromSeconds(30));
        var message = ex.Message;
        Assert.Contains("agent exited (code=1)", message);

        var exited = await exitedTcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(1, exited.Code);
        Assert.False(exited.Intentional);
    }

    [Fact]
    public async Task Cancel_DuringPrompt_RejectsLocally_WithCancelled()
    {
        if (!TestHarness.FindNodeExe().IsAvailable()) return;
        var fixture = TestHarness.CreateEchoManager();
        await using var _mgr = fixture.Manager;

        var sessionId = await fixture.Manager.NewSessionAsync(fixture.WorkspaceDir, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(30));
        var (events, _) = TestHarness.CollectUpdates(fixture.Manager);

        var promptTask = fixture.PromptAsync(sessionId, "__slow 30000", timeoutMs: 45_000);
        // 等 agent 已开始回包（busy 中）。
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            lock (events) if (events.Count > 0) break;
            Assert.True(DateTime.UtcNow < deadline, "no update received before cancel");
            await Task.Delay(50);
        }

        fixture.Manager.Cancel(sessionId);
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => promptTask).WaitAsync(TimeSpan.FromSeconds(10));
        var wse = Assert.IsType<WorkerServerException>(ex);
        Assert.Equal(ErrorCodes.Cancelled, wse.Code);
    }

    // ───────────────────── reverse fs methods ─────────────────────

    [Fact]
    public async Task ReverseWriteTextFile_WritesDisk()
    {
        if (!TestHarness.FindNodeExe().IsAvailable()) return;
        var fixture = TestHarness.CreateEchoManager();
        await using var _mgr = fixture.Manager;

        var sessionId = await fixture.Manager.NewSessionAsync(fixture.WorkspaceDir, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(30));
        var target = Path.Combine(fixture.WorkspaceDir, "written-by-agent.txt");

        var (events, joined) = TestHarness.CollectUpdates(fixture.Manager);
        await fixture.PromptAsync(sessionId, $"__write {target}").WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(File.Exists(target), "agent reverse write did not land on disk");
        Assert.Equal("echo-agent was here\n", File.ReadAllText(target));
        Assert.Contains($"echo: wrote {target}", joined());
    }

    [Fact]
    public async Task ReverseReadTextFile_ReturnsContent()
    {
        if (!TestHarness.FindNodeExe().IsAvailable()) return;
        var fixture = TestHarness.CreateEchoManager();
        await using var _mgr = fixture.Manager;

        var sessionId = await fixture.Manager.NewSessionAsync(fixture.WorkspaceDir, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(30));
        var source = Path.Combine(fixture.WorkspaceDir, "readable.txt");
        await File.WriteAllTextAsync(source, "readable-content-123");

        var (events, joined) = TestHarness.CollectUpdates(fixture.Manager);
        await fixture.PromptAsync(sessionId, $"__read {source}").WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Contains("readable-content-123", joined());
    }

    [Fact]
    public async Task ReverseReadTextFile_MissingFile_ReportsErrorToAgent()
    {
        if (!TestHarness.FindNodeExe().IsAvailable()) return;
        var fixture = TestHarness.CreateEchoManager();
        await using var _mgr = fixture.Manager;

        var sessionId = await fixture.Manager.NewSessionAsync(fixture.WorkspaceDir, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(30));
        var missing = Path.Combine(fixture.WorkspaceDir, "nope-missing.txt");

        var (events, joined) = TestHarness.CollectUpdates(fixture.Manager);
        await fixture.PromptAsync(sessionId, $"__read {missing}").WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Contains("echo: read failed:", joined());
    }

    // ───────────────────── permission ─────────────────────

    [Fact]
    public async Task PermissionRequest_AsksHandler_AndBuildsOutcome()
    {
        if (!TestHarness.FindNodeExe().IsAvailable()) return;
        var stubHandlers = new StubHandlers
        {
            PermissionResponder = (_, _) => "allow",
        };
        var fixture = TestHarness.CreateEchoManager(handlers: stubHandlers);
        await using var _mgr = fixture.Manager;

        var sessionId = await fixture.Manager.NewSessionAsync(fixture.WorkspaceDir, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(30));
        var (events, joined) = TestHarness.CollectUpdates(fixture.Manager);

        await fixture.PromptAsync(sessionId, "__permission").WaitAsync(TimeSpan.FromSeconds(30));

        lock (stubHandlers.PermissionCalls)
        {
            var call = Assert.Single(stubHandlers.PermissionCalls);
            Assert.Equal("demo permission", call.ToolName);
            Assert.Equal(["allow", "reject"], call.OptionIds);
        }
        var text = joined();
        Assert.Contains("selected", text);
        Assert.Contains("allow", text);
    }

    [Fact]
    public async Task PermissionRequest_AllowAllPolicy_SkipsHandler()
    {
        if (!TestHarness.FindNodeExe().IsAvailable()) return;
        var stubHandlers = new StubHandlers();
        var entry = new AgentEntry
        {
            Name = "echo",
            Command = "node",
            Args = [TestHarness.EchoAgentPath()],
            ApprovalMode = "yolo",
        };
        var fixture = TestHarness.CreateEchoManager(entry: entry, handlers: stubHandlers);
        await using var _mgr = fixture.Manager;

        var sessionId = await fixture.Manager.NewSessionAsync(fixture.WorkspaceDir, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(30));
        var (events, joined) = TestHarness.CollectUpdates(fixture.Manager);

        await fixture.PromptAsync(sessionId, "__permission").WaitAsync(TimeSpan.FromSeconds(30));

        lock (stubHandlers.PermissionCalls) Assert.Empty(stubHandlers.PermissionCalls);
        var text = joined();
        Assert.Contains("selected", text);
        Assert.Contains("allow", text);
    }

    // ───────────────────── sessions ─────────────────────

    [Fact]
    public async Task ListSessions_ReturnsEntries()
    {
        if (!TestHarness.FindNodeExe().IsAvailable()) return;
        var fixture = TestHarness.CreateEchoManager();
        await using var _mgr = fixture.Manager;

        var sessionId = await fixture.Manager.NewSessionAsync(fixture.WorkspaceDir, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(30));
        var result = await fixture.Manager.ListSessionsAsync(sessionId, null).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.NotNull(result);
        var entry = Assert.Single(result!.Entries);
        Assert.Equal("sess_history1", entry.SessionId);
        Assert.Equal("old session", entry.Title);
        Assert.Equal(1700000000000L, entry.UpdatedAt);
        Assert.False(result.HasMore);
    }

    [Fact]
    public async Task LoadSession_ReplaysHistoryAsUpdates()
    {
        if (!TestHarness.FindNodeExe().IsAvailable()) return;
        var fixture = TestHarness.CreateEchoManager();
        await using var _mgr = fixture.Manager;

        var sessionId = await fixture.Manager.NewSessionAsync(fixture.WorkspaceDir, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(30));
        var (events, joined) = TestHarness.CollectUpdates(fixture.Manager);

        var ok = await fixture.Manager.LoadSessionAsync(sessionId, "sess_history1", CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(ok);
        Assert.Contains("replayed: old history line", joined());
    }

    // ───────────────────── spawn semantics ─────────────────────

    [Fact]
    public async Task Spawn_DirectExe_Path_Works()
    {
        var node = TestHarness.FindNodeExe();
        if (node is null) return;
        var entry = new AgentEntry
        {
            Name = "echo-direct",
            Command = node, // 绝对路径 .exe → 直 CreateProcess
            Args = [TestHarness.EchoAgentPath()],
        };
        var fixture = TestHarness.CreateEchoManager(entry: entry);
        await using var _mgr = fixture.Manager;

        var sessionId = await fixture.Manager.NewSessionAsync(fixture.WorkspaceDir, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(30));
        var response = await fixture.PromptAsync(sessionId, "direct exe");
        Assert.Equal("end_turn", response["stopReason"]?.GetValue<string>());
    }

    [Fact]
    public async Task Spawn_BypassCmdShim_RunsNodeDirect()
    {
        var node = TestHarness.FindNodeExe();
        if (node is null) return;
        if (!OperatingSystem.IsWindows()) return;

        var shimDir = Path.Combine(Path.GetTempPath(), "chatacp-acp-shim-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(shimDir);
        try
        {
            File.Copy(TestHarness.EchoAgentPath(), Path.Combine(shimDir, "echo-agent.mjs"));
            await File.WriteAllTextAsync(Path.Combine(shimDir, "fakeagent.cmd"), """
                @ECHO OFF
                SET "_prog=node"
                "%_prog%"  "%dp0%\echo-agent.mjs" %*
                """);

            // 把 shim 目录前置进 PATH（沿用进程 env 的实际大小写键）。
            var pathKey = EnvSanitize.CollectProcessEnv()
                .Select(kv => kv.Key)
                .FirstOrDefault(k => k.Equals("PATH", StringComparison.OrdinalIgnoreCase)) ?? "PATH";
            var oldPath = Environment.GetEnvironmentVariable(pathKey) ?? "";
            var entry = new AgentEntry
            {
                Name = "shimmed",
                Command = "fakeagent",
                Args = [],
                SpawnMode = "bypass",
                Env = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [pathKey] = shimDir + Path.PathSeparator + oldPath,
                },
            };

            var fixture = TestHarness.CreateEchoManager(entry: entry);
            await using var _mgr = fixture.Manager;

            var sessionId = await fixture.Manager.NewSessionAsync(fixture.WorkspaceDir, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(30));
            var response = await fixture.PromptAsync(sessionId, "via shim");
            Assert.Equal("end_turn", response["stopReason"]?.GetValue<string>());
        }
        finally
        {
            try { Directory.Delete(shimDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task PreStartScript_RunsBeforeSpawn()
    {
        if (!TestHarness.FindNodeExe().IsAvailable()) return;
        var wsDir = Path.Combine(Path.GetTempPath(), "chatacp-acp-e2e-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(wsDir);
        var marker = Path.Combine(wsDir, "prestart-marker.txt");
        var script = Path.Combine(wsDir, "prestart.mjs");
        await File.WriteAllTextAsync(script,
            "import { writeFileSync } from 'node:fs';\nwriteFileSync(process.argv[2], 'prestart-ok');\n");

        var entry = new AgentEntry
        {
            Name = "echo",
            Command = "node",
            Args = [TestHarness.EchoAgentPath()],
            PreStartScript = script,
            PreStartScriptArgs = [marker],
        };
        var fixture = TestHarness.CreateEchoManager(entry: entry, workspaceDir: wsDir);
        await using var _mgr = fixture.Manager;

        await fixture.Manager.EnsureReadyAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(File.Exists(marker), "pre-start script did not run before spawn");
        Assert.Equal("prestart-ok", await File.ReadAllTextAsync(marker));
    }

    [Fact]
    public async Task PreStartScript_NonZeroExit_AbortsStart()
    {
        if (!TestHarness.FindNodeExe().IsAvailable()) return;
        var wsDir = Path.Combine(Path.GetTempPath(), "chatacp-acp-e2e-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(wsDir);
        var script = Path.Combine(wsDir, "prestart-fail.mjs");
        await File.WriteAllTextAsync(script, "process.exit(3);\n");

        var entry = new AgentEntry
        {
            Name = "echo",
            Command = "node",
            Args = [TestHarness.EchoAgentPath()],
            PreStartScript = script,
        };
        var fixture = TestHarness.CreateEchoManager(entry: entry, workspaceDir: wsDir);
        await using var _mgr = fixture.Manager;

        var ex = await Assert.ThrowsAnyAsync<Exception>(
            () => fixture.Manager.EnsureReadyAsync(CancellationToken.None)).WaitAsync(TimeSpan.FromSeconds(60));
        var wse = Assert.IsType<WorkerServerException>(ex);
        Assert.Equal(ErrorCodes.Internal, wse.Code);
        Assert.Contains("pre-start script exited with code 3", wse.Message);
        Assert.True(fixture.Manager.Pid is null, "agent must not spawn after failed pre-start");
    }

    [Fact]
    public async Task KillTree_TerminatesProcessTree()
    {
        if (!TestHarness.FindNodeExe().IsAvailable()) return;
        var fixture = TestHarness.CreateEchoManager();
        await using var _mgr = fixture.Manager;

        await fixture.Manager.EnsureReadyAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        var pid = fixture.Manager.Pid;
        Assert.True(pid is > 0);
        var startTime = fixture.Manager.ProcessStartTime;
        Assert.True(startTime > 0);
        Assert.True(AgentSpawn.IsProcessAlive(pid!.Value, startTime));

        fixture.Manager.KillTree();

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (AgentSpawn.IsProcessAlive(pid.Value, startTime))
        {
            Assert.True(DateTime.UtcNow < deadline, "agent process did not die after KillTree");
            await Task.Delay(100);
        }
        Assert.False(AgentSpawn.IsProcessAlive(pid.Value, startTime));
    }
}

/// <summary>node 可用性判定（找不到 → 软跳过测试）。</summary>
internal static class NodeProbeExtensions
{
    public static bool IsAvailable(this string? nodeExe) => !string.IsNullOrEmpty(nodeExe);
}
