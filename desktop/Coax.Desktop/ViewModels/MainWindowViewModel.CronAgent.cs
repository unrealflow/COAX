using System;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// cron 作业的 agent 段接线（ChatACP cronScheduler <c>runAgentPrompt</c> 通道，54a7c14）。
/// <para>
/// 调度线程把 <see cref="CronAgentRequest"/> 交进来，这里回到 UI 线程，在本工作区的会话里跑一个
/// 宿主回合（标签 <c>cron:&lt;jobId&gt;</c>），回合结束后取「回答段」作为卡片正文。
/// 会话正在跑回合时不排队硬塞（那会把用户回合的顺序搅乱），直接按 <c>skipped: session busy</c> 结算。
/// </para>
/// </summary>
public partial class MainWindowViewModel
{
    /// <summary>注入到 <see cref="AutomationService.RunAgentPrompt"/>（每个工作区一份）。</summary>
    private void WireCronAgent(WorkspaceState state) =>
        state.Automation.RunAgentPrompt = (request, ct) => RunCronAgentTurnAsync(state, request, ct);

    /// <summary>
    /// 共享 cron 表里的每个真实工作区都要有驻留状态（<see cref="AutomationService"/> 是实例级的）：
    /// 否则到点的作业会被 <c>OwnerFor</c> 当成「目标工作区未驻留」跳过。
    /// 这里只建状态，不建运行时、不切当前视图。
    /// </summary>
    private void EnsureCronWorkspaceStates()
    {
        foreach (var job in AutomationService.AllJobs)
        {
            var workspace = job.Workspace;
            if (string.IsNullOrWhiteSpace(workspace) || AutomationService.IsCrossWorkspaceTarget(workspace))
                continue;
            if (WorkspaceLauncher.Normalize(workspace) is not { } path) continue;
            // 当前工作区直接命中 _state；已驻留复用；其余只建状态（WorkspaceStateFor 内部处理）。
            WorkspaceStateFor(path, create: true);
        }
    }

    /// <summary>
    /// 注入到 <see cref="AutomationService.TurnFixPrompt"/>：turn 校验失败后回到原会话修一轮
    /// （对齐 ChatACP ValidationOracle 的 validation_fix，恢复路径的宿主回合不触发 turn 作业）。
    /// </summary>
    private void WireTurnFix(WorkspaceState state) =>
        state.Automation.TurnFixPrompt = (request, ct) => RunTurnFixAsync(state, request, ct);

    private async Task<CronAgentResult> RunTurnFixAsync(WorkspaceState state,
        AutomationService.TurnFixRequest request, CancellationToken ct)
    {
        try
        {
            return await _ui.InvokeAsync(() => RunTurnFixOnUiAsync(state, request, ct),
                UiDispatchPriority.Background).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new CronAgentResult(false, null, "agent timeout", true);
        }
        catch (Exception ex)
        {
            return new CronAgentResult(false, null, ex.GetType().Name + ": " + ex.Message, false);
        }
    }

    private async Task<CronAgentResult> RunTurnFixOnUiAsync(WorkspaceState state,
        AutomationService.TurnFixRequest request, CancellationToken ct)
    {
        // 必须回到发起作业的那条会话，而不是「当前」会话：用户可能已经切走了。
        var runtime = state.Sessions.FirstOrDefault(s =>
            string.Equals(s.SessionId, request.SessionId, StringComparison.Ordinal));
        if (runtime is null) return CronAgentResult.Skipped("Original session closed");
        if (runtime.Reclaimed) return CronAgentResult.Skipped("Original session reclaimed");
        if (runtime.Busy) return CronAgentResult.Skipped("session busy (the original session is running a turn)");

        AddLog($"校验作业 {request.JobId} 失败，回传原会话自动修复 1 轮", "automation");
        // 发送前记下当前快照任务：SendHostAsync 早退（连接不可用等）不会排新快照，
        // 此时绝不能 await 旧任务——它正是正在等这次修复返回的 turn 作业。
        var before = runtime.SnapshotTask;
        var turn = await runtime.Controller!.SendHostAsync("validation: " + request.JobId, request.Prompt,
            hideOutput: false, ct, promptVisible: true).ConfigureAwait(true);
        // 复检要读修复回合的影子快照 end ref：只等这次宿主回合新排下的快照任务。
        if (runtime.SnapshotTask is { } snapshot && !ReferenceEquals(snapshot, before))
        {
            try { await snapshot.ConfigureAwait(true); }
            catch (Exception) { /* 快照失败不拦修复结算；复检按最新可见 ref 走 */ }
        }

        var text = TurnAnswerSegment.Of(runtime.Rows, turn.Text ?? "");
        if (turn.Cancelled) return new CronAgentResult(false, text, turn.Error ?? "agent timeout", true);
        if (!turn.Ok) return new CronAgentResult(false, text, turn.Error ?? "Turn failed", false);
        return new CronAgentResult(true, text, null, false);
    }

    private async Task<CronAgentResult> RunCronAgentTurnAsync(WorkspaceState state, CronAgentRequest request,
        CancellationToken ct)
    {
        try
        {
            return await _ui.InvokeAsync(() => RunCronAgentOnUiAsync(state, request, ct),
                UiDispatchPriority.Background).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new CronAgentResult(false, null, "agent timeout", true);
        }
        catch (Exception ex)
        {
            return new CronAgentResult(false, null, ex.GetType().Name + ": " + ex.Message, false);
        }
    }

    private async Task<CronAgentResult> RunCronAgentOnUiAsync(WorkspaceState state, CronAgentRequest request,
        CancellationToken ct)
    {
        var runtime = state.ActiveSession;
        // 定时任务要跑在真实会话里（回合、日志、快照都留痕）；空工作区就地起一个 agent。
        if (runtime is null)
        {
            await CreateSessionAsync(null, workspace: state).ConfigureAwait(true);
            runtime = state.ActiveSession;
        }
        if (runtime is null) return CronAgentResult.Skipped("Session not ready (agent failed to start)");
        if (runtime.Busy) return CronAgentResult.Skipped("session busy (that session is running a turn)");

        var label = "cron: " + request.JobId;
        AddLog($"cron {request.JobId} 交给 agent 分析日志（超时 {request.TimeoutMs / 1000}s）", "automation");
        var turn = await runtime.Controller!
            .SendHostAsync(label, request.Prompt, hideOutput: false, ct)
            .ConfigureAwait(true);
        // 卡片正文取回答段（最后一个工具之后的正文），整回合过程叙述不进飞书。
        var text = TurnAnswerSegment.Of(runtime.Rows, turn.Text ?? "");
        if (turn.Cancelled) return new CronAgentResult(false, text, turn.Error ?? "agent timeout", true);
        if (!turn.Ok) return new CronAgentResult(false, text, turn.Error ?? "Turn failed", false);
        return new CronAgentResult(true, text, null, false);
    }

    /// <summary>自动化运行事件写进会话流（UI 线程；对齐 ChatACP validationEvent 行）。</summary>
    private void ApplyAutomationEvent(WorkspaceState state, AutomationEvent evt)
    {
        var runtime = FindAutomationSession(state, evt.SessionId);
        if (runtime is null) return;
        runtime.Rows.Add(new AutomationEventRow(evt.Message, evt.Level));
    }

    /// <summary>事件目标会话：优先按 turn 带来的 SessionId 定位（兼容 LocalId），找不到回落当前会话。</summary>
    private static SessionRuntime? FindAutomationSession(WorkspaceState state, string? sessionId)
    {
        if (!string.IsNullOrEmpty(sessionId))
        {
            var matched = state.Sessions.FirstOrDefault(s =>
                string.Equals(s.SessionId, sessionId, StringComparison.Ordinal)
                || string.Equals(s.LocalId, sessionId, StringComparison.Ordinal));
            if (matched is not null) return matched;
        }
        return state.ActiveSession;
    }
}
