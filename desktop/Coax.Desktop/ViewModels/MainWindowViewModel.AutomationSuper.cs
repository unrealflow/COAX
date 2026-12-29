using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Superagent;
using Coax.Desktop.Services.Todo;
using Coax.Desktop.Services.Ui;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// 自动化目标 <c>@super</c> 的派发接线（设计文档 <c>docs/design/done/2026-12-16-automation-superagent-target.md</c>）：
/// 到点时 Super 空闲则立刻发一轮回合；忙则进持久化延迟队列，等 Super 回合结束且用户 / Super
/// 都空闲达到 <c>superagent.dispatchIdleMinutes</c> 再派发。只由 UI 线程改状态。
/// </summary>
public partial class MainWindowViewModel
{
    private const int SuperDispatchTickSeconds = 15;

    private SuperagentDispatchQueue? _superDispatchQueue;
    private IUiTimer? _superDispatchTimer;
    /// <summary>应用启动时刻：Super 还没跑过回合时当作「空闲起点」。</summary>
    private readonly DateTimeOffset _superDispatchBaseline = DateTimeOffset.UtcNow;
    private bool _superDispatchInFlight;

    /// <summary>
    /// 启动延迟派发队列与 cron 钩子。与 <c>superagent.enabled</c> 无关：目标为 Super 的作业
    /// 必须能在 Super 会话尚未打开时排队并等到空闲。构造期调用一次。
    /// </summary>
    internal void StartSuperDispatchQueue()
    {
        if (_superDispatchQueue is not null) return;
#if COAX_PROBE
        var store = _superStore ??= SuperagentProbeInjection.CreateStore();
#else
        var store = _superStore ??= new SuperagentStore();
#endif
        _superDispatchQueue = new SuperagentDispatchQueue(store.Root,
            log: line => AddLog(line, "automation"),
            onDrop: (item, reason) => AutomationService.ReportSuperSkip(item.JobId, reason));
        _superDispatchQueue.PurgeExpired();
        AutomationService.SuperTurn = DispatchSuperAutomationAsync;
        _superDispatchTimer = _scheduler.Create(TimeSpan.FromSeconds(SuperDispatchTickSeconds),
            () => _ = TryDispatchPendingSuperAsync(), UiDispatchPriority.Background);
        _superDispatchTimer.Start();
    }

    /// <summary>cron 到点 / 立即运行的 Super 目标入口：非 UI 线程先回 UI。</summary>
    private Task<CronSuperDispatch> DispatchSuperAutomationAsync(CronJob job, CancellationToken ct)
    {
        if (!_ui.CheckAccess()) return _ui.InvokeAsync(() => DispatchSuperAutomationOnUiAsync(job));
        return DispatchSuperAutomationOnUiAsync(job);
    }

    private async Task<CronSuperDispatch> DispatchSuperAutomationOnUiAsync(CronJob job)
    {
        var prompt = job.Prompt?.Trim() ?? "";
        if (prompt.Length == 0) return new CronSuperDispatch(CronSuperOutcome.Unavailable, "Empty prompt");

        EnsureSuperRuntime();
        if (_superSession is not { } session || !session.Available)
            return new CronSuperDispatch(CronSuperOutcome.Unavailable, "Super agent model not configured");
        if (_superRuntime is { Busy: true } || session.Busy)
            return EnqueueSuperDispatch(job, "Super agent is running a turn");

        var prepared = (job.Prompt ?? "").Trim();
        if (await session.SendAsync(prepared).ConfigureAwait(true))
        {
            AddLog($"cron {job.Id} 已派发给 Super agent（{prepared.Length} 字）", "automation");
            await PushSuperCardAsync(job).ConfigureAwait(true);
            return new CronSuperDispatch(CronSuperOutcome.Sent);
        }
        // SendAsync 也可能因刚开回合 / 模型装配失败返回 false：一律排队，下个 tick 或回合结束再试。
        return EnqueueSuperDispatch(job, "Super agent did not accept yet");
    }

    /// <summary>
    /// Super 回合结束按作业渠道推卡片：正文是模型回答段。
    /// 未配置渠道的 Super 作业保持「不推卡片」的旧行为。
    /// </summary>
    private async Task PushSuperCardAsync(CronJob job)
    {
        if (job.Channels is not { Count: > 0 }) return;
        var answer = _superRuntime is { } runtime ? TurnAnswerSegment.Of(runtime.Rows, "") : "";
        var body = answer;
        if (string.IsNullOrWhiteSpace(body)) body = "(the Super turn produced no text)";
        try
        {
            var result = await AutomationService.PushCardAsync(job, FeishuCardStatus.Info, body).ConfigureAwait(true);
            AddLog(result.Ok
                ? $"cron {job.Id} 飞书卡片已推送（{result.Via}）"
                : $"cron {job.Id} 飞书卡片未推送：{result.Error}", "automation");
        }
        catch (Exception ex)
        {
            AddLog($"cron {job.Id} 飞书卡片异常：{ex.GetType().Name}: {ex.Message}", "automation");
        }
    }

    private CronSuperDispatch EnqueueSuperDispatch(CronJob job, string reason)
    {
        if (_superDispatchQueue is not { } queue)
            return new CronSuperDispatch(CronSuperOutcome.Unavailable, "delayed queue not ready");
        queue.Enqueue(job.Id, job.Name, job.Prompt);
        AddLog($"cron {job.Id} {reason}，已排队等 Super 空闲（共 {queue.Count} 条）", "automation");
        return new CronSuperDispatch(CronSuperOutcome.Queued, reason);
    }

    /// <summary>Super 回合结束：立刻补一次出队尝试，省掉最长 15 s 的空转。</summary>
    private void OnSuperTurnEnded()
    {
        if (!_ui.CheckAccess())
        {
            _ui.Post(() =>
            {
                // 工具侧可能随回合被中止：未决审批卡不能在回合结束后还挂着。
                CancelPendingCommandApprovals("Turn ended — command not executed");
                _ = TryDispatchPendingSuperAsync();
            }, UiDispatchPriority.Background);
            return;
        }
        CancelPendingCommandApprovals("Turn ended — command not executed");
        _ = TryDispatchPendingSuperAsync();
    }

    private async Task TryDispatchPendingSuperAsync()
    {
        if (_superDispatchInFlight) return;
        if (_superDispatchQueue is not { } queue || queue.Count == 0) return;
        queue.PurgeExpired();
        // 重启后队列先于 Super 会话恢复：队列非空才按需拉起运行时，避免空载时白建。
        if (_superSession is null) EnsureSuperRuntime();
        if (_superSession is not { Available: true } session) return;
        if (_superRuntime is { Busy: true } || session.Busy) return;

        var lastTurnEndedAt = session.LastTurnEndedAt ?? _superDispatchBaseline;
        if (!SuperagentDispatchQueue.GatesOpen(DateTimeOffset.UtcNow, lastTurnEndedAt, UserActivityProbe.Shared.Idle))
            return;
        if (queue.Peek() is not { } item) return;

        _superDispatchInFlight = true;
        try
        {
            // 队列只存提示词快照；作业被删除时按快照派发。
            var job = AutomationService.AllJobs.FirstOrDefault(j => j.Id == item.JobId);
            var prompt = item.Prompt;
            if (job is not null) prompt = job.Prompt?.Trim() ?? prompt;
            if (!await session.SendAsync(prompt).ConfigureAwait(true))
            {
                AddLog($"延迟派发 {item.JobId} 未开始（会话忙或模型未就绪），下个 tick 重试", "automation");
                return;
            }
            queue.Remove(item.JobId);
            AddLog($"延迟派发 {item.JobId} 已发给 Super agent（队列剩余 {queue.Count} 条）", "automation");
            if (job is not null) await PushSuperCardAsync(job).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            // 调度计时器的回调不 await：异常吞掉并留日志，下一次 tick 继续。
            AddLog($"延迟派发 {item.JobId} 异常：{ex.GetType().Name}: {ex.Message}", "automation");
        }
        finally
        {
            _superDispatchInFlight = false;
        }
    }
}
