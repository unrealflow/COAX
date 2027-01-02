using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Coax.Acp;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Services;

/// <summary>
/// 会话编排宿主的服务层门面（plan §2.4）：<see cref="SessionController"/> 只依赖本适配器，
/// 不直接持有窗口 ViewModel。适配器把调用转发给窗口 VM，VM 侧只保留界面实现与订阅。
/// </summary>
public sealed class SessionHostAdapter : Coax.Desktop.ViewModels.ISessionControllerHost
{
    private readonly Coax.Desktop.ViewModels.MainWindowViewModel _vm;

    public SessionHostAdapter(Coax.Desktop.ViewModels.MainWindowViewModel vm) => _vm = vm;

    public void ApplyUpdate(SessionRuntime runtime, GrokUpdate update) => _vm.ApplyUpdate(runtime, update);

    public void FinishReplayThought(SessionRuntime runtime) => _vm.FinishReplayThought(runtime);

    public void CloseSegment(SessionRuntime runtime) => _vm.CloseSegment(runtime);

    public void RebuildDisplayWindow(SessionRuntime runtime) => _vm.RebuildDisplayWindow(runtime);

    public void BackfillLoadedHistory(SessionRuntime runtime, int desiredUserTurns) => _vm.BackfillLoadedHistory(runtime, desiredUserTurns);

    public void AfterReplay(SessionRuntime runtime) => _vm.AfterReplay(runtime);

    public void RefreshQueued() => _vm.RefreshQueued();

    public Task<bool> SendQueuedAsync(SessionRuntime runtime, QueuedMessage message) => _vm.SendQueuedAsync(runtime, message);

    public void LogUpdateFlushError(SessionRuntime runtime, Exception ex) => _vm.LogUpdateFlushError(runtime, ex);

    public void LogBacklog(SessionRuntime runtime) => _vm.LogBacklog(runtime);

    public bool IsActive(SessionRuntime runtime) => _vm.IsActive(runtime);

    public bool ClaimLeaderSession(SessionRuntime runtime) => _vm.ClaimLeaderSession(runtime);

    public void ReleaseLeaderSession(SessionRuntime runtime) => _vm.ReleaseLeaderSession(runtime);

    public WorkspaceState Workspace => _vm.Workspace;

    public AgentPreset? CurrentAgentPreset => _vm.CurrentAgentPreset;

    public string AgentText => _vm.AgentText;

    public void OnSessionCapReached(bool showToast) => _vm.OnSessionCapReached(showToast);

    public Task<bool> EnforceSessionCapAsync(bool needSlot) => _vm.EnforceSessionCapAsync(needSlot);

    public GrokSessionOptions BuildLaunchProfile(WorkspaceState workspace, AgentPreset? preset) => _vm.BuildLaunchProfile(workspace, preset);

    public string NextSessionLocalId(WorkspaceState workspace) => _vm.NextSessionLocalId(workspace);

    public void RememberAgentPreset(WorkspaceState workspace, AgentPreset? preset) => _vm.RememberAgentPreset(workspace, preset);

    public int DetachReplacingRuntime(WorkspaceState workspace, SessionRuntime replacing) => _vm.DetachReplacingRuntime(workspace, replacing);

    public void RegisterRuntime(WorkspaceState workspace, SessionRuntime runtime) => _vm.RegisterRuntime(workspace, runtime);

    public void OnSessionStarting(WorkspaceState workspace, SessionRuntime runtime, SystemRow? replayNotice) => _vm.OnSessionStarting(workspace, runtime, replayNotice);

    public void BeginReplayBanner(WorkspaceState workspace, SessionRuntime runtime) => _vm.BeginReplayBanner(workspace, runtime);

    public void EnsureWireLog() => _vm.EnsureWireLog();

    public void HookSession(SessionRuntime runtime) => _vm.HookSession(runtime);

    public void UnhookSession(SessionRuntime runtime) => _vm.UnhookSession(runtime);

    public void QueueAgentAvailabilityRefresh() => _vm.QueueAgentAvailabilityRefresh();

    public Task EnsureServicesAsync(WorkspaceState workspace) => _vm.EnsureServicesAsync(workspace);

    public IReadOnlyList<JsonObject> BuildSessionMcpServers(WorkspaceState workspace, string role, AgentPreset? preset) => _vm.BuildSessionMcpServers(workspace, role, preset);

    public void SetMcpSessionSummary(WorkspaceState workspace, IReadOnlyList<JsonObject> servers) => _vm.SetMcpSessionSummary(workspace, servers);

    public Task ApplySessionReadyAsync(WorkspaceState workspace, SessionRuntime runtime, string? loadSessionId, string? loadFallback, string version, SystemRow? replayNotice) => _vm.ApplySessionReadyAsync(workspace, runtime, loadSessionId, loadFallback, version, replayNotice);

    public Task DetachFailedRuntimeAsync(WorkspaceState workspace, SessionRuntime runtime) => _vm.DetachFailedRuntimeAsync(workspace, runtime);

    public Task RestoreReclaimedRuntimeAsync(WorkspaceState workspace, SessionRuntime old, int index, Exception error) => _vm.RestoreReclaimedRuntimeAsync(workspace, old, index, error);

    public void OnSessionStartFailed(WorkspaceState workspace, SessionRuntime runtime, Exception ex, SystemRow? replayNotice) => _vm.OnSessionStartFailed(workspace, runtime, ex, replayNotice);

    public Task RetireReplacedRuntimeAsync(WorkspaceState workspace, SessionRuntime old, SessionRuntime fresh) => _vm.RetireReplacedRuntimeAsync(workspace, old, fresh);

    public Task RetireReplacedForNewSessionAsync(WorkspaceState workspace, SessionRuntime old, SessionRuntime fresh) => _vm.RetireReplacedForNewSessionAsync(workspace, old, fresh);

    public Task RestoreReplacedForNewSessionFailedAsync(WorkspaceState workspace, SessionRuntime old, int index, Exception error) => _vm.RestoreReplacedForNewSessionFailedAsync(workspace, old, index, error);

    public Task RefreshBillingAsync(GrokSession session) => _vm.RefreshBillingAsync(session);

    public Task RefreshHistoryIfOpenAsync(WorkspaceState workspace) => _vm.RefreshHistoryIfOpenAsync(workspace);

    public void InsertAttachedPathIfRequested() => _vm.InsertAttachedPathIfRequested();

    public void PostAgentLog(string message) => _vm.PostAgentLog(message);

    public void OnHostTransportFallback(string reason) => _vm.OnHostTransportFallback(reason);

    public void OnMessageQueued(SessionRuntime runtime, string text, IReadOnlyList<ImageAttachment> images, bool revisionEligible, bool reviewChain) => _vm.OnMessageQueued(runtime, text, images, revisionEligible, reviewChain);

    public void OnQueuedMessageStarted(SessionRuntime runtime, QueuedMessage message) => _vm.OnQueuedMessageStarted(runtime, message);

    public void OnImagesRejected(SessionRuntime runtime, string text, IReadOnlyList<ImageAttachment> images, long totalBytes, long limitBytes) => _vm.OnImagesRejected(runtime, text, images, totalBytes, limitBytes);

    public void OnSendBegin(SessionRuntime runtime, string text, IReadOnlyList<ImageAttachment> images, int userTurnSeq, bool revisionEligible,
        bool recordInput = true, bool pinBottom = true) =>
        _vm.OnSendBegin(runtime, text, images, userTurnSeq, revisionEligible, recordInput, pinBottom);

    public Task CaptureTurnBaselineAsync(SessionRuntime runtime, string text, bool userTurn) => _vm.CaptureTurnBaselineAsync(runtime, text, userTurn);

    public void OnTurnCompleted(SessionRuntime runtime, GrokPromptResult result) => _vm.OnTurnCompleted(runtime, result);

    public bool AutoContinueEnabled => _vm.AutoContinueEnabled;

    public AutoContinueDecision DecideAutoContinue(SessionRuntime runtime, string? stopReason, string turnText) =>
        _vm.DecideAutoContinue(runtime, stopReason, turnText);

    public void LogAutoContinue(AutoContinueDecision decision) => _vm.LogAutoContinue(decision);

    public void OnTurnFailed(SessionRuntime runtime, Exception ex) => _vm.OnTurnFailed(runtime, ex);

    public void OnTurnEnded(SessionRuntime runtime, bool reviewChain, int userTurnSeq, TurnEndedInfo info) => _vm.OnTurnEnded(runtime, reviewChain, userTurnSeq, info);

    public void OnTurnIdle(SessionRuntime runtime) => _vm.OnTurnIdle(runtime);

    public void OnTurnBusyChanged(SessionRuntime runtime) => _vm.OnTurnBusyChanged(runtime);

    public void OnPrimaryTurnCompleted(SessionRuntime runtime, string agentText, int userTurnSeq) =>
        _vm.OnPrimaryTurnCompleted(runtime, agentText, userTurnSeq);

    public void LogAutoContinueAttempt(int count, string prompt) => _vm.LogAutoContinueAttempt(count, prompt);

    public void OnLoadRejectedBusy() => _vm.OnLoadRejectedBusy();

    public void PrepareLoadState(SessionRuntime runtime) => _vm.PrepareLoadState(runtime);

    public void SetReplaySuppression(SessionRuntime runtime, bool suppress) => _vm.SetReplaySuppression(runtime, suppress);

    public void UpdateReplayBanner() => _vm.UpdateReplayBanner();

    public void ApplyRuntimeStatus(SessionRuntime runtime) => _vm.ApplyRuntimeStatus(runtime);

    public Task ApplyLoadCompletedAsync(SessionRuntime runtime, string sessionId, string title, bool replay, SystemRow notice) => _vm.ApplyLoadCompletedAsync(runtime, sessionId, title, replay, notice);

    public Task ApplyLoadFailedAsync(SessionRuntime runtime, Exception ex, SystemRow notice) => _vm.ApplyLoadFailedAsync(runtime, ex, notice);

}
