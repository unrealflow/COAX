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
        if (runtime is null) return CronAgentResult.Skipped("会话未就绪（agent 启动失败）");
        if (runtime.Busy) return CronAgentResult.Skipped("session busy（该会话正在跑回合）");

        var label = "cron: " + request.JobId;
        AddLog($"cron {request.JobId} 交给 agent 分析日志（超时 {request.TimeoutMs / 1000}s）", "automation");
        var turn = await runtime.Controller!
            .SendHostAsync(label, request.Prompt, hideOutput: false, ct)
            .ConfigureAwait(true);
        // 卡片正文取回答段（最后一个工具之后的正文），整回合过程叙述不进飞书。
        var text = TurnAnswerSegment.Of(runtime.Rows, turn.Text ?? "");
        if (turn.Cancelled) return new CronAgentResult(false, text, turn.Error ?? "agent timeout", true);
        if (!turn.Ok) return new CronAgentResult(false, text, turn.Error ?? "回合失败", false);
        return new CronAgentResult(true, text, null, false);
    }
}
