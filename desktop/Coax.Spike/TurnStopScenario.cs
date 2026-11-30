using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core;
using Coax.Acp;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;

namespace Coax.Spike;

/// <summary>
/// turn：用 Coax.MockAgent 的 <c>[mock-stop:xxx]</c> 指令逐档验证「正常 RPC 返回 ≠ 成功」。
/// 覆盖两条结算路径：WorkerPool.SendAsync（worker）与 SessionController.SendHostAsync（Primary）。
/// </summary>
public static class TurnStopScenario
{
    private static readonly (string Stop, bool Ok, bool Cancelled, string Status, string? Error)[] Cases =
    [
        ("end_turn", true, false, WorkerSlotStatus.Idle, null),
        ("cancelled", false, true, WorkerSlotStatus.Idle, null),
        ("error", false, false, WorkerSlotStatus.Error, "error"),
        ("fail", false, false, WorkerSlotStatus.Error, "fail"),
    ];

    public static async Task RunAsync(string cwd, List<string> failures)
    {
        Console.WriteLine("=== 场景 turn：Primary / worker 终态按 stopReason 结算（mock agent） ===");
        var exe = ResolveMockAgent();
        if (exe is null)
        {
            failures.Add("turn: 找不到 Coax.MockAgent.exe（先构建 desktop\\Coax.slnx）");
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), "coax-turn-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        try
        {
            await WorkerHalfAsync(root, exe, failures);
            await PrimaryHalfAsync(root, exe, failures);
        }
        catch (Exception ex)
        {
            failures.Add($"turn: 场景异常 {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (Exception) { /* 取证残留不致命 */ }
            Console.WriteLine();
        }
    }

    private static async Task WorkerHalfAsync(string root, string exe, List<string> failures)
    {
        await using var pool = new WorkerPool(new WorkerPoolOptions
        {
            Cwd = root,
            WorkspaceId = "coax-turn",
            ExecutablePath = exe,
            Enabled = true,
            MaxWorkers = 1,
            AlwaysApprove = true,
        });

        var worker = await pool.CreateAsync(WorkerDutyId.Developer, "turn-stop");
        var status = pool.List().FirstOrDefault(w => w.WorkerId == worker.WorkerId)?.Status;
        if (status != WorkerSlotStatus.Idle)
        {
            failures.Add($"turn: mock worker 未就绪 status={status}");
            return;
        }

        foreach (var (stop, ok, cancelled, expectedStatus, expectedError) in Cases)
        {
            var sent = await pool.SendAsync(worker.WorkerId, $"[mock-stop:{stop}] worker settle probe");
            var gotOk = sent["ok"]?.GetValue<bool>() == true;
            var gotCancelled = sent["cancelled"]?.GetValue<bool>() == true;
            var gotStatus = sent["status"]?.GetValue<string>();
            var gotError = sent["error"]?.GetValue<string>();
            var pass = gotOk == ok && gotCancelled == cancelled
                       && gotStatus == expectedStatus && gotError == expectedError;
            Check(failures, $"R-TURN-WORKER-{stop.ToUpperInvariant()}", pass,
                $"ok={gotOk} cancelled={gotCancelled} status={gotStatus} error={gotError ?? "(none)"}");
        }
    }

    private static async Task PrimaryHalfAsync(string root, string exe, List<string> failures)
    {
        await using var session = new GrokSession(new GrokSessionOptions
        {
            Cwd = root,
            CommandOverride = exe,
            ArgsOverride = [],
            AlwaysApprove = false,
            FsBridgeEnabled = false,
            TerminalBridgeEnabled = false,
            StopGraceMs = 3000,
        });
        await session.StartAsync();
        await session.NewSessionAsync();

        var runtime = new SessionRuntime { LocalId = "turn-primary", Session = session };
        runtime.Controller = new SessionController(runtime, new StubHost());

        foreach (var (stop, ok, cancelled, _, expectedError) in Cases)
        {
            var reply = await runtime.Controller.SendHostAsync(
                $"[turn] {stop}", $"[mock-stop:{stop}] primary settle probe");
            // cancelled 档的 Error 是「已取消（cancelled）」这类说明串，只校验取消位与失败位。
            var errorOk = stop == "cancelled"
                ? !string.IsNullOrEmpty(reply.Error)
                : reply.Error == expectedError;
            var pass = reply.Ok == ok && reply.Cancelled == cancelled && errorOk;
            Check(failures, $"R-TURN-PRIMARY-{stop.ToUpperInvariant()}", pass,
                $"ok={reply.Ok} cancelled={reply.Cancelled} error={reply.Error ?? "(none)"}");
        }

        await session.StopAsync();
    }

    private static string? ResolveMockAgent()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "desktop"))) dir = dir.Parent;
        if (dir is null) return null;
        // TFM 目录名从当前产物推出（升级 .NET 后不用改这里）；旧 net9.0 产物也认。
        var tfm = Path.GetFileName(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        foreach (var config in new[] { "Debug", "Release" })
        foreach (var folder in new[] { tfm, "net10.0", "net9.0" })
        {
            var path = Path.Combine(dir.FullName, "desktop", "Coax.MockAgent", "bin", config, folder, "Coax.MockAgent.exe");
            if (File.Exists(path)) return path;
        }
        return null;
    }

    private static void Check(List<string> failures, string name, bool ok, string detail)
    {
        Console.WriteLine($"  [{name}] {(ok ? "PASS" : "FAIL")} {detail}");
        if (!ok) failures.Add(name + ": " + detail);
    }

    /// <summary>SendHostAsync 只用到这几个钩子；其余成员在终态回归里没有语义，调用即报错。</summary>
    private sealed class StubHost : ISessionControllerHost
    {
        public bool IsActive(SessionRuntime runtime) => false;
        public void ApplyRuntimeStatus(SessionRuntime runtime) { }
        public void OnTurnEnded(SessionRuntime runtime) { }
        public Task RefreshBillingAsync(GrokSession session) => Task.CompletedTask;
        public void OnTurnIdle(SessionRuntime runtime) { }

        public void ApplyUpdate(SessionRuntime runtime, GrokUpdate update) => throw Unsupported();
        public void RebuildDisplayWindow(SessionRuntime runtime) => throw Unsupported();
        public void AfterReplay(SessionRuntime runtime) => throw Unsupported();
        public void RefreshQueued() => throw Unsupported();
        public Task SendQueuedAsync(SessionRuntime runtime, QueuedMessage message) => throw Unsupported();
        public void LogUpdateFlushError(SessionRuntime runtime, Exception ex) => throw Unsupported();
        public void LogBacklog(SessionRuntime runtime) => throw Unsupported();
        public void ClaimLeaderSession(SessionRuntime runtime) => throw Unsupported();
        public void ReleaseLeaderSession(SessionRuntime runtime) => throw Unsupported();
        public WorkspaceState Workspace => throw Unsupported();
        public AgentPreset? CurrentAgentPreset => null;
        public string AgentText => "mock";
        public void OnSessionCapReached(bool showToast) => throw Unsupported();
        public Task<bool> EnforceSessionCapAsync(bool needSlot) => throw Unsupported();
        public GrokSessionOptions BuildLaunchProfile(WorkspaceState workspace, AgentPreset? preset) => throw Unsupported();
        public string NextSessionLocalId(WorkspaceState workspace) => throw Unsupported();
        public void RememberAgentPreset(WorkspaceState workspace, AgentPreset? preset) => throw Unsupported();
        public int DetachReplacingRuntime(WorkspaceState workspace, SessionRuntime replacing) => throw Unsupported();
        public void RegisterRuntime(WorkspaceState workspace, SessionRuntime runtime) => throw Unsupported();
        public void OnSessionStarting(WorkspaceState workspace, SessionRuntime runtime, SystemRow? replayNotice) => throw Unsupported();
        public void BeginReplayBanner(WorkspaceState workspace, SessionRuntime runtime) => throw Unsupported();
        public void EnsureWireLog() => throw Unsupported();
        public void HookSession(SessionRuntime runtime) => throw Unsupported();
        public void QueueAgentAvailabilityRefresh() => throw Unsupported();
        public void SetReplaySuppression(SessionRuntime runtime, bool suppress) => throw Unsupported();
        public Task EnsureServicesAsync(WorkspaceState workspace) => throw Unsupported();
        public IReadOnlyList<JsonObject> BuildSessionMcpServers(WorkspaceState workspace, string role,
            AgentPreset? preset) => throw Unsupported();
        public void SetMcpSessionSummary(WorkspaceState workspace, IReadOnlyList<JsonObject> servers) => throw Unsupported();
        public Task ApplySessionReadyAsync(WorkspaceState workspace, SessionRuntime runtime, string? loadSessionId,
            string? loadFallback, string version, SystemRow? replayNotice) => throw Unsupported();
        public Task DetachFailedRuntimeAsync(WorkspaceState workspace, SessionRuntime runtime) => throw Unsupported();
        public Task RestoreReclaimedRuntimeAsync(WorkspaceState workspace, SessionRuntime old, int index,
            Exception error) => throw Unsupported();
        public void OnSessionStartFailed(WorkspaceState workspace, SessionRuntime runtime, Exception ex,
            SystemRow? replayNotice) => throw Unsupported();
        public Task RetireReplacedRuntimeAsync(WorkspaceState workspace, SessionRuntime old,
            SessionRuntime fresh) => throw Unsupported();
        public Task RefreshHistoryIfOpenAsync(WorkspaceState workspace) => throw Unsupported();
        public void InsertAttachedPathIfRequested() => throw Unsupported();
        public void PostAgentLog(string message) => throw Unsupported();
        public void OnMessageQueued(SessionRuntime runtime, string text, IReadOnlyList<ImageAttachment> images) => throw Unsupported();
        public void OnSendBegin(SessionRuntime runtime, string text, IReadOnlyList<ImageAttachment> images) => throw Unsupported();
        public void OnTurnCompleted(SessionRuntime runtime, GrokPromptResult result) => throw Unsupported();
        public bool AutoContinueEnabled => false;
        public AutoContinueDecision DecideAutoContinue(SessionRuntime runtime, string? stopReason) => throw Unsupported();
        public void LogAutoContinue(AutoContinueDecision decision) => throw Unsupported();
        public void OnTurnFailed(SessionRuntime runtime, Exception ex) => throw Unsupported();
        public void LogAutoContinueAttempt(int count, string prompt) => throw Unsupported();
        public void OnLoadRejectedBusy() => throw Unsupported();
        public void PrepareLoadState(SessionRuntime runtime) => throw Unsupported();
        public void SuppressReplay(SessionRuntime? runtime) => throw Unsupported();
        public void UpdateReplayBanner() => throw Unsupported();
        public Task ApplyLoadCompletedAsync(SessionRuntime runtime, string sessionId, string title, bool replay,
            SystemRow notice) => throw Unsupported();
        public Task ApplyLoadFailedAsync(SessionRuntime runtime, Exception ex, SystemRow notice) => throw Unsupported();

        private static NotSupportedException Unsupported() => new("stub host: 终态回归不涉及该钩子");
    }
}
