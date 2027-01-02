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
            await UserTurnHalfAsync(root, exe, failures);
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
            // 自检跑的是 Coax.MockAgent：绝不能接到机器级真 leader 上。
            LeaderEnabled = false,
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
            LeaderEnabled = false,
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

    // ──────────────── 真实用户回合隔离（复核 P1-B / P1-C 回归） ────────────────

    /// <summary>
    /// 用 mock agent 跑真回合，验证三个数据语义：
    /// 1) auto-continue 不占用户回合号、不进「真实用户回合」记录；
    /// 2) 回合结算里的交付是助手文本（agentText），用户原话单独存（编排细调合并的输入）；
    /// 3) 忙碌时排队的宿主通知保留 revisionEligible=false，出队后仍不冒充用户回合。
    /// </summary>
    private static async Task UserTurnHalfAsync(string root, string exe, List<string> failures)
    {
        await using var session = new GrokSession(new GrokSessionOptions
        {
            Cwd = root,
            CommandOverride = exe,
            ArgsOverride = [],
            AlwaysApprove = true,
            FsBridgeEnabled = false,
            TerminalBridgeEnabled = false,
            StopGraceMs = 3000,
            LeaderEnabled = false,
        });
        await session.StartAsync();
        await session.NewSessionAsync();

        var runtime = new SessionRuntime { LocalId = "turn-user-turn", Session = session };
        var host = new TurnStubHost();
        runtime.Controller = new SessionController(runtime, host);
        session.Update += update => host.ApplyUpdate(runtime, update);

        const string userPrompt = "读取笔记并写回说明";
        const string hostNotice = "宿主通知：worker 完成 [mock-stop:end_turn]";
        host.NextAutoContinue = "[mock-stop:end_turn] 自动续跑回合";

        // ① 一条真实用户回合：mock 走完整剧本，回合末触发一次 auto-continue。
        await runtime.Controller.SendAsync(userPrompt);
        await WaitUntilAsync(() => !runtime.Busy && runtime.AutoContinues == 1, 90_000);
        await WaitUntilAsync(() => !runtime.Busy, 90_000);

        Check(failures, "R-TURN-AUTOCONTINUE-SEQ", runtime.Controller.UserTurnSeq == 1,
            $"seq={runtime.Controller.UserTurnSeq} autoContinues={runtime.AutoContinues}");
        var second = await runtime.Controller.WaitForUserTurnAsync(1, 1_000);
        Check(failures, "R-TURN-AUTOCONTINUE-NO-USER-TURN", second is null,
            second is null ? "null" : $"seq={second.Seq}");

        // ② 结算记录：Text = 用户原话，AgentText = 助手交付（不是用户原话）。
        var record = await runtime.Controller.WaitForUserTurnAsync(0, 1_000);
        Check(failures, "R-TURN-USER-RECORD-PROMPT", record?.Text == userPrompt,
            record?.Text ?? "(null)");
        Check(failures, "R-TURN-USER-RECORD-AGENTTEXT",
            record is not null && record.AgentText.Contains("先读现有笔记", StringComparison.Ordinal)
            && !record.AgentText.Contains(userPrompt, StringComparison.Ordinal),
            record is null ? "(null)" : $"agent={Head(record.AgentText, 60)}");

        // ③ 忙碌时排队的宿主通知：保留标记，出队后不占用户回合号。
        var longTurn = runtime.Controller.SendAsync("跑完整剧本（宿主隔离用例）");
        Check(failures, "R-TURN-BUSY", runtime.Busy, $"busy={runtime.Busy}");
        await runtime.Controller.SendAsync(hostNotice, revisionEligible: false);
        var queuedOk = runtime.Queue.Count == 1 && !runtime.Queue[0].RevisionEligible;
        Check(failures, "R-TURN-QUEUED-HOST-FLAG", queuedOk,
            $"queued={runtime.Queue.Count} eligible={(runtime.Queue.Count > 0 ? runtime.Queue[0].RevisionEligible : (bool?)null)}");
        await longTurn;
        await WaitUntilAsync(() => !runtime.Busy && runtime.Queue.Count == 0, 90_000);
        Check(failures, "R-TURN-QUEUED-HOST-NO-USER-TURN", runtime.Controller.UserTurnSeq == 2,
            $"seq={runtime.Controller.UserTurnSeq}");

        // ④ 附图合计 16 MiB 闸门：拒绝本次发送，图片放回草稿，不占用户回合号（P1-D 回归）。
        var beforeReject = runtime.Controller.UserTurnSeq;
        var half = (int)(SessionController.MaxTotalImageBytes / 2);
        var images = new List<ImageAttachment>
        {
            new("a.png", "image/png", "", half),
            new("b.png", "image/png", "", half + 1),
        };
        await runtime.Controller.SendAsync("带两张超额附图", images: images);
        Check(failures, "R-TURN-IMAGE-BUDGET",
            host.RejectedImages == 1 && runtime.Controller.UserTurnSeq == beforeReject &&
            !runtime.Busy && runtime.Queue.Count == 0,
            $"rejected={host.RejectedImages} seq={runtime.Controller.UserTurnSeq} busy={runtime.Busy} queue={runtime.Queue.Count}");

        await session.StopAsync();
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition()) return;
            await Task.Delay(50).ConfigureAwait(false);
        }
    }

    private static string Head(string text, int max) =>        text.Length <= max ? text.Replace('\n', ' ') : text[..max].Replace('\n', ' ') + "…";

    /// <summary>
    /// 用户回合隔离用的最小宿主：只实现 SendAsync 路径会用到的钩子。
    /// 更新直接落到行上（无 Avalonia 渲染管线），语义与真实宿主一致：正文进 AssistantRow。
    /// </summary>
    private sealed class TurnStubHost : ISessionControllerHost
    {
        public string? NextAutoContinue { get; set; }

        public void ApplyUpdate(SessionRuntime runtime, GrokUpdate update)
        {
            if (update.Kind != GrokUpdateKind.AgentMessageChunk || string.IsNullOrEmpty(update.Text)) return;
            runtime.TurnAssistant.Append(update.Text);
            runtime.TurnAssistantText = runtime.TurnAssistant.ToString();
            runtime.AssistantRow ??= new AssistantRow("");
            runtime.AssistantRow.Text = runtime.TurnAssistantText;
        }

        public void OnSendBegin(SessionRuntime runtime, string text, IReadOnlyList<ImageAttachment> images,
            int userTurnSeq, bool revisionEligible, bool recordInput = true, bool pinBottom = true)
        {
            var isUserTurn = revisionEligible && userTurnSeq > 0;
            runtime.AssistantRow?.FinalizeStreaming();
            runtime.Rows.Add(new UserRow(text,
                messageId: isUserTurn
                    ? ReviewMessageIds.ForUser(runtime.SessionKey, userTurnSeq)
                    : ReviewMessageIds.ForHost(runtime.SessionKey, ++runtime.HostMessageSeq),
                source: isUserTurn ? UserRowSource.User : UserRowSource.Host));
            runtime.UserRow = null;
            runtime.AssistantRow = null;
            runtime.ThoughtRow = null;
            runtime.ToolRows.Clear();
            runtime.TurnAssistantText = "";
            runtime.TurnAssistant.Clear();
            runtime.Busy = true;
        }

        public void CloseSegment(SessionRuntime runtime)
        {
            runtime.AssistantRow?.FinalizeStreaming();
            runtime.AssistantRow = null;
            runtime.ThoughtRow = null;
        }

        public Task CaptureTurnBaselineAsync(SessionRuntime runtime, string text, bool userTurn) =>
            Task.CompletedTask;

        public void OnMessageQueued(SessionRuntime runtime, string text, IReadOnlyList<ImageAttachment> images,
            bool revisionEligible, bool reviewChain) =>
            runtime.Queue.Add(new QueuedMessage(text)
                { Images = images, RevisionEligible = revisionEligible, ReviewChain = reviewChain });

        public void OnQueuedMessageStarted(SessionRuntime runtime, QueuedMessage message) =>
            runtime.Queue.Remove(message);

        public Task<bool> SendQueuedAsync(SessionRuntime runtime, QueuedMessage message) =>
            runtime.Controller!.SendAsync(message.Text, images: message.Images,
                revisionEligible: message.RevisionEligible, reviewChain: message.ReviewChain, alreadyQueued: true);

        public void OnTurnEnded(SessionRuntime runtime, bool reviewChain, int userTurnSeq, TurnEndedInfo info) =>
            runtime.LastTurnReview = reviewChain;

        public void OnTurnIdle(SessionRuntime runtime) => _ = runtime.Controller?.DrainQueueAsync();

        public void OnTurnBusyChanged(SessionRuntime runtime) { }

        public void OnTurnCompleted(SessionRuntime runtime, GrokPromptResult result) { }

        public void OnPrimaryTurnCompleted(SessionRuntime runtime, string agentText, int userTurnSeq) { }

        public void OnTurnFailed(SessionRuntime runtime, Exception ex) => Console.WriteLine("  [turn] " + ex.Message);

        public bool AutoContinueEnabled => NextAutoContinue is not null;

        public AutoContinueDecision DecideAutoContinue(SessionRuntime runtime, string? stopReason, string turnText)
        {
            var prompt = NextAutoContinue;
            NextAutoContinue = null;
            return prompt is null
                ? new AutoContinueDecision(false, null, "probe: 不再续跑")
                : new AutoContinueDecision(true, prompt, "probe: 续跑一次");
        }

        public void LogAutoContinue(AutoContinueDecision decision) { }

        public void LogAutoContinueAttempt(int count, string prompt) { }

        public int RejectedImages { get; private set; }

        public void OnImagesRejected(SessionRuntime runtime, string text, IReadOnlyList<ImageAttachment> images,
            long totalBytes, long limitBytes)
        {
            RejectedImages++;
            Console.WriteLine($"  [turn] images rejected total={totalBytes} limit={limitBytes}");
        }

        public Task RefreshBillingAsync(GrokSession session) => Task.CompletedTask;

        public bool IsActive(SessionRuntime runtime) => false;
        public void ApplyRuntimeStatus(SessionRuntime runtime) { }
        public void RebuildDisplayWindow(SessionRuntime runtime) { }
        public void BackfillLoadedHistory(SessionRuntime runtime, int desiredUserTurns) { }
        public void FinishReplayThought(SessionRuntime runtime) { }
        public void AfterReplay(SessionRuntime runtime) { }
        public void RefreshQueued() { }
        public void LogUpdateFlushError(SessionRuntime runtime, Exception ex) { }
        public void LogBacklog(SessionRuntime runtime) { }
        public bool ClaimLeaderSession(SessionRuntime runtime) => false;
        public void ReleaseLeaderSession(SessionRuntime runtime) { }
        public WorkspaceState Workspace => throw Unsupported();
        public AgentPreset? CurrentAgentPreset => null;
        public string AgentText => "mock";
        public void OnSessionCapReached(bool showToast) { }
        public Task<bool> EnforceSessionCapAsync(bool needSlot) => Task.FromResult(true);
        public GrokSessionOptions BuildLaunchProfile(WorkspaceState workspace, AgentPreset? preset) => throw Unsupported();
        public string NextSessionLocalId(WorkspaceState workspace) => "mock";
        public void RememberAgentPreset(WorkspaceState workspace, AgentPreset? preset) { }
        public int DetachReplacingRuntime(WorkspaceState workspace, SessionRuntime replacing) => 0;
        public void RegisterRuntime(WorkspaceState workspace, SessionRuntime runtime) { }
        public void OnSessionStarting(WorkspaceState workspace, SessionRuntime runtime, SystemRow? replayNotice) { }
        public void BeginReplayBanner(WorkspaceState workspace, SessionRuntime runtime) { }
        public void EnsureWireLog() { }
        public void HookSession(SessionRuntime runtime) { }
        public void UnhookSession(SessionRuntime runtime) { }
        public void QueueAgentAvailabilityRefresh() { }
        public void SetReplaySuppression(SessionRuntime runtime, bool suppress) { }
        public Task EnsureServicesAsync(WorkspaceState workspace) => Task.CompletedTask;
        public IReadOnlyList<JsonObject> BuildSessionMcpServers(WorkspaceState workspace, string role,
            AgentPreset? preset) => [];
        public void SetMcpSessionSummary(WorkspaceState workspace, IReadOnlyList<JsonObject> servers) { }
        public Task ApplySessionReadyAsync(WorkspaceState workspace, SessionRuntime runtime, string? loadSessionId,
            string? loadFallback, string version, SystemRow? replayNotice) => Task.CompletedTask;
        public Task DetachFailedRuntimeAsync(WorkspaceState workspace, SessionRuntime runtime) => Task.CompletedTask;
        public Task RestoreReclaimedRuntimeAsync(WorkspaceState workspace, SessionRuntime old, int index,
            Exception error) => Task.CompletedTask;
        public void OnSessionStartFailed(WorkspaceState workspace, SessionRuntime runtime, Exception ex,
            SystemRow? replayNotice) { }
        public Task RetireReplacedRuntimeAsync(WorkspaceState workspace, SessionRuntime old,
            SessionRuntime fresh) => Task.CompletedTask;
        public Task RetireReplacedForNewSessionAsync(WorkspaceState workspace, SessionRuntime old,
            SessionRuntime fresh) => Task.CompletedTask;
        public Task RestoreReplacedForNewSessionFailedAsync(WorkspaceState workspace, SessionRuntime old, int index,
            Exception error) => Task.CompletedTask;
        public Task RefreshHistoryIfOpenAsync(WorkspaceState workspace) => Task.CompletedTask;
        public void InsertAttachedPathIfRequested() { }
        public void PostAgentLog(string message) { }
        public void OnHostTransportFallback(string reason) { }
        public void OnLoadRejectedBusy() { }
        public void PrepareLoadState(SessionRuntime runtime) { }
        public void UpdateReplayBanner() { }
        public Task ApplyLoadCompletedAsync(SessionRuntime runtime, string sessionId, string title, bool replay,
            SystemRow notice) => Task.CompletedTask;
        public Task ApplyLoadFailedAsync(SessionRuntime runtime, Exception ex, SystemRow notice) => Task.CompletedTask;

        private static NotSupportedException Unsupported() => new("turn stub host: 用户回合隔离不涉及该钩子");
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
        public void OnTurnEnded(SessionRuntime runtime, bool reviewChain, int userTurnSeq, TurnEndedInfo info) { }
        public void CloseSegment(SessionRuntime runtime) { }
        public void OnPrimaryTurnCompleted(SessionRuntime runtime, string agentText, int userTurnSeq) { }
        public Task RefreshBillingAsync(GrokSession session) => Task.CompletedTask;
        public void OnTurnIdle(SessionRuntime runtime) { }
        public void OnTurnBusyChanged(SessionRuntime runtime) { }

        public void ApplyUpdate(SessionRuntime runtime, GrokUpdate update) => throw Unsupported();
        public void RebuildDisplayWindow(SessionRuntime runtime) => throw Unsupported();
        public void BackfillLoadedHistory(SessionRuntime runtime, int desiredUserTurns) => throw Unsupported();
        public void FinishReplayThought(SessionRuntime runtime) => throw Unsupported();
        public void AfterReplay(SessionRuntime runtime) => throw Unsupported();
        public void RefreshQueued() => throw Unsupported();
        public Task<bool> SendQueuedAsync(SessionRuntime runtime, QueuedMessage message) => throw Unsupported();
        public void LogUpdateFlushError(SessionRuntime runtime, Exception ex) => throw Unsupported();
        public void LogBacklog(SessionRuntime runtime) => throw Unsupported();
        public bool ClaimLeaderSession(SessionRuntime runtime) => throw Unsupported();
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
        public void UnhookSession(SessionRuntime runtime) => throw Unsupported();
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
        public Task RetireReplacedForNewSessionAsync(WorkspaceState workspace, SessionRuntime old,
            SessionRuntime fresh) => throw Unsupported();
        public Task RestoreReplacedForNewSessionFailedAsync(WorkspaceState workspace, SessionRuntime old, int index,
            Exception error) => throw Unsupported();
        public Task RefreshHistoryIfOpenAsync(WorkspaceState workspace) => throw Unsupported();
        public void InsertAttachedPathIfRequested() => throw Unsupported();
        public void PostAgentLog(string message) => throw Unsupported();
        public void OnHostTransportFallback(string reason) => throw Unsupported();
        public void OnMessageQueued(SessionRuntime runtime, string text, IReadOnlyList<ImageAttachment> images,
            bool revisionEligible, bool reviewChain) => throw Unsupported();
        public void OnQueuedMessageStarted(SessionRuntime runtime, QueuedMessage message) => throw Unsupported();
        public void OnImagesRejected(SessionRuntime runtime, string text, IReadOnlyList<ImageAttachment> images,
            long totalBytes, long limitBytes) => throw Unsupported();
        public void OnSendBegin(SessionRuntime runtime, string text, IReadOnlyList<ImageAttachment> images,
            int userTurnSeq, bool revisionEligible, bool recordInput = true, bool pinBottom = true) => throw Unsupported();
        public Task CaptureTurnBaselineAsync(SessionRuntime runtime, string text, bool userTurn) =>
            Task.CompletedTask;
        public void OnTurnCompleted(SessionRuntime runtime, GrokPromptResult result) => throw Unsupported();
        public bool AutoContinueEnabled => false;
        public AutoContinueDecision DecideAutoContinue(SessionRuntime runtime, string? stopReason, string turnText) => throw Unsupported();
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
