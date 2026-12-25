using System.Text;
using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core;
using Coax.Acp;

namespace Coax.Desktop.Services;

/// <summary>复核回路阶段（对齐 ChatACP reviewLoopService 的 idle / armed / capture / review_wait）。</summary>
public enum ReviewLoopPhase
{
    Idle,
    Armed,
    Capturing,
    Waiting,
}

/// <summary>一次复核回路的对外状态（气泡 Goal 键、提示行与宿主快照的输入）。</summary>
public sealed record ReviewLoopState(
    bool HasCarrier, bool Active, ReviewLoopPhase Phase, int Round,
    string? CarrierId, string? Reason, string? LastVerdict, ReviewGoal? Goal)
{
    /// <summary>回路实际绑定的验收基准（目标缺失时为 null）。</summary>
    public string? GoalText => Goal?.Text;

    /// <summary>循环运行期的文案；非运行态从目标四态派生（Alignment §3.2）。</summary>
    public string Title => Active
        ? Phase switch
        {
            ReviewLoopPhase.Armed => $"复核中：等待交付（第 {Round + 1} 轮）",
            ReviewLoopPhase.Capturing => $"复核中：导出待审交付（第 {Round + 1} 轮）",
            _ => $"复核中：reviewer 正在出意见（第 {Round + 1} 轮）",
        }
        : Goal?.Status switch
        {
            ReviewGoalStatus.Active => HasCarrier ? "复核目标：等待下一回合交付" : "复核目标：当前没有 reviewer 载体",
            ReviewGoalStatus.Paused => "Review goal paused",
            ReviewGoalStatus.Done => "Review passed",
            ReviewGoalStatus.Cancelled => "Review goal cancelled",
            _ => "No review goal set",
        };
}

/// <summary>reviewer 回复末尾的验收 JSON（对照 ChatACP REVIEW_LOOP_VERDICT_SCHEMA）。</summary>
public sealed record ReviewVerdict(
    string Verdict, string? Summary, bool Degraded, string Raw,
    IReadOnlyList<ReviewRequirement> Requirements,
    IReadOnlyList<string> P0, IReadOnlyList<string> P1, IReadOnlyList<string> P2);

/// <summary>requirementCheck 的一条：met 只有显式 true 才算达成，缺证据按未达成处理。</summary>
public sealed record ReviewRequirement(string Item, string? Source, bool Met, string? Evidence);

/// <summary>
/// 一次复核开始时的不可变快照：在所属会话的 UI 线程上生成，之后后台任务只读它，
/// 不再枚举可能正在变化的会话集合，也不会因为用户切标签读到另一个会话。
/// </summary>
public sealed record ReviewSnapshot(string Transcript, string? LastUserText);

/// <summary>
/// 武装复核回路时绑定的执行目标：会话键 + 武装时的回合序号 + 快照来源 + 返工投递入口。
/// 键与回合序号一起校验「这次回合结束是否属于本回路」；返工显式投递给原会话，不经过「当前会话」。
/// </summary>
public sealed record ReviewTarget(
    string Key,
    int Turn,
    Func<ReviewSnapshot> Capture,
    Func<string?> LastUserText,
    Func<string, Task> Send,
    /// <summary>C-25 过渡期：目标武装时登记的旧 LocalId；所有构造点改传 SessionKey 后可移除。</summary>
    string? LegacyKey = null);

/// <summary>复核回路用到的最小 worker 视图；生产由 WorkerPool 投影，单测用脚本化替身。</summary>
public sealed record ReviewWorkerInfo(string WorkerId, string Duty, string Status);

/// <summary>
/// 复核回路对 worker 池的全部依赖。收成数据接缝后，服务级测试不需要起真实 worker 进程；
/// <see cref="Pool"/> 只给取证探针核对「回路用的是自己工作区的池」。
/// </summary>
public sealed record ReviewWorkerOps(
    Func<IReadOnlyList<ReviewWorkerInfo>> List,
    Func<string, string> ResolveDutyForRole,
    Func<string, string, CancellationToken, Task<ReviewWorkerInfo>> Create,
    Func<string, string, CancellationToken, Task<JsonObject>> Send,
    Func<string, Task> Remove,
    object? Pool);

/// <summary>
/// Primary ↔ Reviewer 复核回路（对照 ChatACP <c>workers/reviewLoopService.ts</c> 的最小闭环）：
/// 送审后捕获主会话交付 → 交 reviewer worker 出 <c>{verdict, requirementCheck, p0/p1/p2}</c> →
/// PASS（且逐条有证据、P0/P1 为空）结束；FAIL 写意见文件并注入主会话，进入下一轮。
/// 与 ChatACP 的差异：不做 transcript mirror 的滚动窗口裁剪，待审交付直接取当前会话流的导出文本。
/// <para>
/// 目标绑定：武装时固定工作区（本服务实例）、会话键与返工投递入口；回合结束只在键匹配时触发，
/// 后台捕获使用武装后生成的快照。用户切标签 / 切工作区不改变任务归属。
/// </para>
/// </summary>
public sealed class ReviewLoopService
{
    private const int MaxRounds = 4;
    private const string ReviewerDuty = WorkerDutyId.Reviewer;

    private readonly ReviewWorkerOps _workers;
    private readonly Func<ReviewTarget?> _targetFactory;
    private readonly Action<Action> _post;
    private readonly Action<string, string> _log;
    private readonly string _cwd;
    private readonly string _loopRoot;

    private ReviewLoopPhase _phase = ReviewLoopPhase.Idle;
    private readonly ReviewGoalMachine _goals = new();
    private int _round;
    private int _lastTurn = -1;
    private string? _goal;
    // 目标所属会话键：Done / Paused / Cancelled 等终态仍保留，供 ClearGoalIfSession 判定归属。
    private string? _goalKey;
    private string? _carrierId;
    private string? _reason;
    private string? _lastVerdict;
    private ReviewTarget? _target;
    private CancellationTokenSource? _cts;
    // 捕获任务持有的 CTS。RenewCts 只 Cancel，不抢在任务 finally 前 Dispose。
    private CancellationTokenSource? _ctsInTask;
    private readonly object _ctsGate = new();

    public ReviewLoopService(
        ReviewWorkerOps workers,
        Action<Action> post,
        Action<string, string> log,
        string cwd,
        string loopRoot,
        Func<ReviewTarget?> targetFactory)
    {
        _workers = workers;
        _post = post;
        _log = log;
        _cwd = cwd;
        _loopRoot = loopRoot;
        _targetFactory = targetFactory;
    }
    public event Action<ReviewLoopState>? Changed;

    public bool Active => _phase != ReviewLoopPhase.Idle;

    /// <summary>取证探针入口：回路绑定的 worker 池（断言后台回路用的是自己工作区的池）。</summary>
    internal object? WorkersForProbe => _workers.Pool;

    /// <summary>reviewer / designer+reviewer 职责的 worker 是否在场（送审键的唯一放行条件）。</summary>
    public bool HasCarrier()
    {
        try
        {
            return _workers.List().Any(w =>
                string.Equals(w.Duty, WorkerDutyId.Reviewer, StringComparison.Ordinal) ||
                string.Equals(w.Duty, WorkerDutyId.DesignerReviewer, StringComparison.Ordinal));
        }
        catch (Exception ex)
        {
            // 吞掉会让界面显示「没有 reviewer 载体」而看不出真实原因（审计 D-10）。
            _log("复核载体探测失败：" + ex.Message, "review");
            return false;
        }
    }

    public ReviewLoopState Snapshot() => new(
        HasCarrier(), Active, _phase, _round, _carrierId, _reason, _lastVerdict, _goals.Goal);

    /// <summary>当前复核目标（气泡状态投影与宿主快照的输入）。</summary>
    public ReviewGoal? Goal => _goals.Goal;

    /// <summary>目标代次（单测与取证回读）。</summary>
    public int GoalEpoch => _goals.Epoch;

    /// <summary>
    /// 唯一 UI 入口：按点击矩阵设置 / 取消 / 恢复目标，并解析目标会话后武装捕获。
    /// </summary>
    public void SetGoal(string? messageId, string text)
    {
        ReviewGoalTransition transition;
        lock (_ctsGate) transition = _goals.SetGoal(messageId, text);
        Apply(transition);
    }

    /// <summary>paused / cancelled → active，轮次从 0 开始。</summary>
    public void ResumeGoal()
    {
        ReviewGoalTransition transition;
        lock (_ctsGate) transition = _goals.ResumeGoal();
        Apply(transition);
    }

    /// <summary>active / done → cancelled，停止捕获并保留标记。</summary>
    public void CancelGoal()
    {
        ReviewGoalTransition transition;
        lock (_ctsGate) transition = _goals.CancelGoal();
        Apply(transition);
    }

    /// <summary>会话关闭 / 切换 agent：移除目标与标记。</summary>
    public void ClearGoal(string reason) => ClearGoalIf(static () => true, reason);

    /// <summary>reviewer PASS：active → done。</summary>
    public void MarkDone()
    {
        ReviewGoalTransition transition;
        lock (_ctsGate) transition = _goals.MarkDone();
        Apply(transition);
    }

    /// <summary>轮次用尽 / 被接管 / 发送失败 / 异常：active → paused，保留标记与原因。</summary>
    public void PauseGoal(string reason)
    {
        ReviewGoalTransition transition;
        lock (_ctsGate) transition = _goals.PauseGoal(reason);
        Apply(transition);
    }

    private void Apply(ReviewGoalTransition transition)
    {
        switch (transition.Action)
        {
            case ReviewGoalAction.Stop:
                StopGoal(transition.Goal?.Reason);
                break;
            case ReviewGoalAction.Arm:
                StartGoal(transition.Goal ?? _goals.Goal!);
                break;
        }
        Push();
    }

    /// <summary>
    /// 解析目标会话并在有 reviewer 载体时武装；无载体时目标保持 Active，
    /// 绑定留到下一次正常回合结束时重试（对齐 ChatACP 的「创建后重试」）。
    /// </summary>
    private void StartGoal(ReviewGoal goal)
    {
        // 旧捕获的取消源必须换掉：换目标 / 恢复时旧回执按 epoch 丢弃，CTS 同时兜住挂起的回合。
        RenewCts();
        var target = _targetFactory();
        lock (_ctsGate)
        {
            _goal = goal.Text;
            // 没有活动会话时仍按消息 id 记住归属：目标保持 Active 等重试，
            // 会话关闭 / 载入才能按这个键清除（留 null 会让 ClearGoalIfSession 永远匹配不上）。
            _goalKey = target?.Key ?? ReviewMessageIds.SessionOf(goal.MessageId);
            _target = target;
            if (target is null)
            {
                _goals.SetReason("NO_SESSION");
                _reason = "NO_SESSION";
                _phase = ReviewLoopPhase.Idle;
            }
        }
        if (target is null) return;
        if (!HasCarrier())
        {
            lock (_ctsGate)
            {
                _goals.SetReason("NO_CARRIER");
                _reason = "NO_CARRIER";
                _phase = ReviewLoopPhase.Idle;
            }
            return;
        }
        BeginArmed(target, goal.Text);
    }

    /// <summary>
    /// 绑定一个目标并进入等待交付：只接受该会话在武装之后完成的回合。
    /// 同一个回合序号最多触发一次捕获（重复的回合结束通知、续跑与排空交错都不会二次送审）。
    /// 返回 <see langword="true"/> 表示确实进入 Armed；编排的 Goal 回执读这个结果，
    /// 不能用 <see cref="HasCarrier"/> 代替（有载体不等于 Arm 成功）。
    /// </summary>
    /// <param name="keepUserGoal">
    /// 编排 FAIL 时已有用户目标：保留用户原话作为验收基准，只把状态置回 Active 并重新武装。
    /// </param>
    internal bool Arm(ReviewTarget target, string? goal = null, bool keepUserGoal = false)
    {
        string text;
        lock (_ctsGate)
        {
            if (keepUserGoal && _goals.Goal is { MessageId: not null } user)
            {
                _goals.ReopenUserGoal();
                text = user.Text;
            }
            else
            {
                text = (goal ?? target.LastUserText() ?? "").Trim();
                _goals.AttachExternalGoal(text);
            }
        }
        RenewCts();
        BeginArmed(target, text);
        return true;
    }

    /// <summary>
    /// 失效当前捕获（换目标 / 恢复 / 重新武装）：旧 CTS 只 Cancel，捕获任务自己 Dispose；
    /// 这里不预建下一代的取消源——每次接受的捕获在 <see cref="OnTurnEnd"/> 里独立分配。
    /// </summary>
    private void RenewCts()
    {
        CancellationTokenSource? previous;
        bool ownedByTask;
        lock (_ctsGate)
        {
            previous = _cts;
            _cts = null;
            ownedByTask = ReferenceEquals(_ctsInTask, previous);
        }
        if (previous is null) return;
        try { previous.Cancel(); } catch (ObjectDisposedException) { /* 已由任务释放 */ }
        // 捕获任务持有自己的 CTS 并负责 Dispose；没有任务接手时在这里释放。
        if (!ownedByTask) previous.Dispose();
    }

    private void BeginArmed(ReviewTarget target, string goalText)
    {
        lock (_ctsGate)
        {
            _round = 0;
            _target = target;
            _goalKey = target.Key;
            _lastTurn = -1;
            _goal = goalText.Trim();
            _goals.SetRound(0);
            _goals.SetReason(null);
            _lastVerdict = null;
            _reason = null;
            _phase = ReviewLoopPhase.Armed;
        }
        _log($"复核回路已武装（{target.Key} · 回合 {target.Turn}）：" +
             $"基准 = {(string.IsNullOrEmpty(_goal) ? "（见待审文件首条用户输入）" : GoalPreview())}", "review");
        Push();
    }

    /// <summary>
    /// 该会话的这次回合结束是否属于本回路：目标 Active + 键匹配 + 回合比武装时更新 + 未捕获过。
    /// 无载体时目标仍然是 Active（phase 留在 Idle），下一次正常回合结束会再试。
    /// </summary>
    public bool WantsTurnEnd(string key, int turn) =>
        _phase is ReviewLoopPhase.Armed or ReviewLoopPhase.Idle
        && _goals.Goal is { Status: ReviewGoalStatus.Active }
        && _target is { } target
        && KeyMatches(target, _goalKey, key)
        && turn > target.Turn && turn > _lastTurn;

    /// <summary>C-25 过渡期双匹配：新键（SessionKey）与目标登记的 LegacyKey 任一命中即可。</summary>
    private static bool KeyMatches(ReviewTarget? target, string? goalKey, string key) =>
        string.Equals(target?.Key, key, StringComparison.Ordinal) ||
        string.Equals(target?.LegacyKey, key, StringComparison.Ordinal) ||
        string.Equals(goalKey, key, StringComparison.Ordinal);

    /// <summary>
    /// 会话被回收 / 关闭时移除绑定它的目标：返工入口指向的是已停止的运行时，继续跑只会注入到死会话。
    /// </summary>
    public void AbortIfSession(string key, string reason) => ClearGoalIfSession(key, reason);

    /// <summary>目标绑定在 <paramref name="key"/> 会话上时清除；别的会话收尾不动它。</summary>
    /// <returns>确实清除了目标时返回 true（用于同步清掉工作区的行级投影）。</returns>
    public bool ClearGoalIfSession(string key, string reason) =>
        ClearGoalIf(
            () => KeyMatches(_target, _goalKey, key),
            reason);

    /// <summary>条件清除：归属判断、目标失效与捕获失效在同一临界区完成。</summary>
    private bool ClearGoalIf(Func<bool> match, string reason)
    {
        CancellationTokenSource? cts;
        bool ownedByTask;
        lock (_ctsGate)
        {
            if (!match()) return false;
            _goals.ClearGoal();
            _goalKey = null;
            InvalidateCaptureLocked();
            _reason = reason;
            cts = _cts;
            _cts = null;
            ownedByTask = ReferenceEquals(_ctsInTask, cts);
        }
        CancelAndRelease(cts, ownedByTask);
        Push();
        return true;
    }

    /// <summary>
    /// 登记「这一回合已送审」并进入捕获阶段；返回 false 表示这次回合结束不属于本回路
    /// （另一个会话、武装之前的回合、或同一回合的重复通知）。
    /// 目标 Active 但暂时没有载体时不消费这一回合：只更新原因，下一次正常回合再试。
    /// </summary>
    internal bool TryBeginTurn(string key, int turn)
    {
        if (!WantsTurnEnd(key, turn)) return false;
        if (_phase == ReviewLoopPhase.Idle && !HasCarrier())
        {
            _goals.SetReason("NO_CARRIER");
            _reason = "NO_CARRIER";
            return false;
        }
        _lastTurn = turn;
        _phase = ReviewLoopPhase.Capturing;
        return true;
    }

    /// <summary>单次捕获的不可变上下文：epoch / 基准 / 轮次 / 目标 / CTS 在调度前固定。</summary>
    private sealed record CaptureContext(
        int Epoch, string? GoalText, int Round, ReviewTarget Target, CancellationTokenSource Cts);

    /// <summary>这份上下文是否仍是回路当前的那次捕获（换目标 / 取消 / 重启都会让它过期）。</summary>
    private bool IsCurrent(CaptureContext context)
    {
        lock (_ctsGate) return IsCurrentLocked(context);
    }

    private bool IsCurrentLocked(CaptureContext context)
    {
        if (!_goals.Matches(context.Epoch)) return false;
        // 终态（PASS / 取消 / 暂停 / 清除）后捕获一律过期，避免 PauseGoal 与写目标之间的缝隙。
        if (_goals.Goal is not { Status: ReviewGoalStatus.Active }) return false;
        if (!ReferenceEquals(_target, context.Target)) return false;
        return ReferenceEquals(_cts, context.Cts);
    }

    /// <summary>
    /// 在锁内复核上下文并执行一次状态写入：检查与写入原子，过期任务不落任何状态。
    /// 返回 false 表示上下文已过期，调用方只能做只读收尾。
    /// </summary>
    private bool MutateIfCurrent(CaptureContext context, Action mutate)
    {
        lock (_ctsGate)
        {
            if (!IsCurrentLocked(context)) return false;
            mutate();
            return true;
        }
    }

    /// <summary>
    /// 会话回合结束后由宿主调用；只有武装时绑定的那个会话、且回合序号前进时才捕获。
    /// <paramref name="snapshot"/> 由宿主在会话自己的 UI 线程生成，后台任务不再读界面集合。
    /// </summary>
    public void OnTurnEnd(string key, int turn, ReviewSnapshot snapshot)
    {
        CaptureContext? context = null;
        lock (_ctsGate)
        {
            // 先登记再投递：捕获任务启动前又收到同一个回合的通知时不会二次送审。
            // 每次接受的捕获独立分配 CTS：返工回合可能在上一任务 finally 前就走到这里，
            // 旧任务只能释放自己的实例，不能轮换或失效下一代上下文。
            if (TryBeginTurn(key, turn) && _target is { } target)
            {
                var cts = new CancellationTokenSource();
                _cts = cts;
                _ctsInTask = cts;
                context = new CaptureContext(_goals.Epoch, _goal, _round, target, cts);
            }
        }
        Push();
        if (context is null) return;
        // 不把 token 传给 Task.Run：即使捕获在启动前被取消，任务也要跑进 finally 释放自己的 CTS。
        CaptureTask = Task.Run(() => CaptureAndReviewAsync(context, snapshot));
    }

    /// <summary>最近一次捕获任务（服务级测试用来确定性等待任务收尾）。</summary>
    internal Task? CaptureTask { get; private set; }
    /// <summary>外部停止（被接管 / 取消编排）：跑着的目标落到 paused，保留标记。</summary>
    public void Stop(string reason)
    {
        CancellationTokenSource? cts;
        bool ownedByTask;
        lock (_ctsGate)
        {
            _goals.PauseGoal(reason);
            InvalidateCaptureLocked();
            _reason = reason;
            cts = _cts;
            _cts = null;
            ownedByTask = ReferenceEquals(_ctsInTask, cts);
        }
        CancelAndRelease(cts, ownedByTask);
        Push();
    }

    /// <summary>终态迁移（PASS / 取消 / 停止）：失效捕获与写原因同一临界区，旧任务不能再穿透。</summary>
    private void StopGoal(string? reason)
    {
        CancellationTokenSource? cts;
        bool ownedByTask;
        lock (_ctsGate)
        {
            InvalidateCaptureLocked();
            _reason = reason;
            cts = _cts;
            _cts = null;
            ownedByTask = ReferenceEquals(_ctsInTask, cts);
        }
        CancelAndRelease(cts, ownedByTask);
    }

    private void InvalidateCaptureLocked()
    {
        _phase = ReviewLoopPhase.Idle;
        _target = null;
    }

    private static void CancelAndRelease(CancellationTokenSource? cts, bool ownedByTask)
    {
        // Cancel 放在锁外：取消回调可能同步跑完捕获任务，不能让它等这把锁。
        try { cts?.Cancel(); } catch (ObjectDisposedException) { /* 已由任务释放 */ }
        // 武装后还没收到回合结束就没有捕获任务，CTS 在这里释放；捕获中的任务在 finally 释放自己的实例。
        if (!ownedByTask) cts?.Dispose();
    }
    private string GoalPreview() => _goal is { Length: > 40 } g ? g[..40] + "…" : _goal ?? "";

    private void Push()
    {
        // 快照在 post 的线程上算：HasCarrier() 会读 worker 池，跨线程在调用方算会读到半更新状态（审计 D-08）。
        _post(() => Changed?.Invoke(Snapshot()));
    }

    private async Task CaptureAndReviewAsync(CaptureContext context, ReviewSnapshot snapshot)
    {
        var cts = context.Cts;
        var ct = cts.Token;
        string? reviewerId = null;
        var reviewerLeased = false;
        try
        {
            // 任务入队前目标可能已被换掉 / 取消：这份上下文过期就什么都不写。
            if (!IsCurrent(context))
            {
                _log("复核捕获已过期（目标已切换），跳过本次送审", "review");
                return;
            }
            var transcript = snapshot.Transcript;
            if (string.IsNullOrWhiteSpace(transcript))
            {
                if (MutateIfCurrent(context, () =>
                {
                    _goals.PauseGoal("NO_PRIMARY");
                    _phase = ReviewLoopPhase.Idle;
                    _target = null;
                    _reason = "NO_PRIMARY";
                })) Push();
                return;
            }
            var dir = Path.Combine(_loopRoot, "review-loop", DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            Directory.CreateDirectory(dir);
            var round = context.Round + 1;
            var subject = Path.Combine(dir, $"round-{round:D2}-subject.md");
            var sb = new StringBuilder();
            sb.Append("# 复核对象（Primary 会话交付）\n\n");
            if (!string.IsNullOrWhiteSpace(context.GoalText))
                sb.Append("## 用户设定目标（验收基准）\n\n").Append(context.GoalText).Append("\n\n");
            sb.Append(transcript);
            await File.WriteAllTextAsync(subject, sb.ToString(), ct).ConfigureAwait(false);

            if (!MutateIfCurrent(context, () => _phase = ReviewLoopPhase.Waiting)) return;
            Push();

            var prompt = BuildReviewerPrompt(subject, context.GoalText);
            string? reply;
            (reply, reviewerId, reviewerLeased) = await AskReviewerAsync(prompt, ct).ConfigureAwait(false);
            if (reviewerId is not null && MutateIfCurrent(context, () => _carrierId = reviewerId)) Push();
            if (reply is null)
            {
                if (MutateIfCurrent(context, () =>
                {
                    var failReason = ct.IsCancellationRequested ? "STOPPED" : "SEND_FAILED";
                    _goals.PauseGoal(failReason);
                    _phase = ReviewLoopPhase.Idle;
                    _target = null;
                    _reason = failReason;
                })) Push();
                return;
            }

            var verdict = ParseVerdict(reply);
            if (verdict is null && reviewerId is not null)
            {
                // One explicit "JSON only" resend on the same reviewer session (ChatACP F-ORC-3).
                var retry = await AskReviewerAsync(BuildVerdictRetryPrompt(subject), ct, reviewerId)
                    .ConfigureAwait(false);
                if (retry.Reply is not null)
                {
                    reply = retry.Reply;
                    verdict = ParseVerdict(reply);
                }
            }
            var rejection = verdict is null ? null : PassRejection(verdict);
            if (verdict is null)
            {
                verdict = new ReviewVerdict("FAIL", "reviewer 未在末尾给出可解析的验收 JSON（fail-closed）",
                    true, reply, [], [], [], []);
            }
            else if (rejection is not null)
            {
                verdict = verdict with
                {
                    Verdict = "FAIL",
                    Summary = $"PASS 被机械门拒收：{rejection}",
                    Degraded = true,
                };
            }

            // 旧任务的裁决只读：检查与写入在同一临界区；过期任务不推进轮次、不写意见、不改绑定。
            string? advice = null;
            Task? rework = null;
            var applied = MutateIfCurrent(context, () =>
            {
                _lastVerdict = verdict.Verdict;
                if (string.Equals(verdict.Verdict, "PASS", StringComparison.Ordinal))
                {
                    _goals.MarkDone();
                    _phase = ReviewLoopPhase.Idle;
                    _target = null;
                    _reason = "PASS";
                    _log($"复核通过（第 {round} 轮）：{verdict.Summary ?? "无摘要"}；文件 {subject}", "review");
                    return;
                }

                // 意见文件与轮次推进同属一个临界区：过期任务不会留下属于旧目标的意见。
                advice = WriteAdviceFile(dir, verdict, round);
                _log($"复核未通过（第 {round} 轮）：见 {advice}", "review");
                _round = round;
                _goals.SetRound(_round);
                if (_round >= MaxRounds)
                {
                    _goals.PauseGoal("MAX_ROUNDS");
                    _phase = ReviewLoopPhase.Idle;
                    _target = null;
                    _reason = "MAX_ROUNDS";
                    _log($"复核回路达到 {MaxRounds} 轮上限，停止：最后意见见 {advice}", "review");
                    return;
                }

                _phase = ReviewLoopPhase.Armed;
                // 检查与发送启动在同一临界区：用户在这个窗口换目标时，不能等锁释放后再把意见注入旧会话。
                rework = context.Target.Send(BuildRevisePrompt(advice, _round));
            });
            if (!applied)
            {
                _log("复核回执已过期（目标已切换），丢弃本次裁决", "review");
                return;
            }
            Push();
            if (rework is null) return;
            try
            {
                await rework.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log("复核意见注入主会话失败：" + ex.Message, "review");
                if (MutateIfCurrent(context, () =>
                {
                    _goals.PauseGoal("SEND_FAILED");
                    _phase = ReviewLoopPhase.Idle;
                    _target = null;
                    _reason = "SEND_FAILED";
                })) Push();
            }
        }
        catch (OperationCanceledException)
        {
            // 取消 / 换目标后旧任务收尾：只处理仍是当前上下文的情况。
            if (MutateIfCurrent(context, () =>
            {
                if (_goals.Goal is { Status: ReviewGoalStatus.Active }) _goals.PauseGoal("STOPPED");
                _phase = ReviewLoopPhase.Idle;
                _target = null;
                _reason = "STOPPED";
            })) Push();
        }
        catch (Exception ex)
        {
            _log("复核回路异常：" + ex.Message, "review");
            if (MutateIfCurrent(context, () =>
            {
                _goals.PauseGoal("ERROR");
                _phase = ReviewLoopPhase.Idle;
                _target = null;
                _reason = "ERROR";
            })) Push();
        }
        finally
        {
            // Lease release: the loop only removes the reviewer slot it created itself.
            if (reviewerLeased && reviewerId is { Length: > 0 } leased)
            {
                try { await _workers.Remove(leased).ConfigureAwait(false); }
                catch (Exception ex) { _log("复核 reviewer 释放失败：" + ex.Message, "review"); }
            }
            // 任务持有并释放自己的 CTS（Stop / 重新 Arm 只 Cancel，不抢先 Dispose）。
            // 只摘掉仍指向自己的字段；下一代捕获已有独立实例，不能被这里轮换或失效。
            lock (_ctsGate)
            {
                if (ReferenceEquals(_ctsInTask, cts)) _ctsInTask = null;
                if (ReferenceEquals(_cts, cts)) _cts = null;
            }
            try { cts.Dispose(); } catch (ObjectDisposedException) { /* 已释放 */ }
        }
    }

    /// <summary>
    /// 派发一次 reviewer 回合。首次按角色解析职责（合并 duty <c>designer+reviewer</c> 也服务 reviewer），
    /// 同一次复核的 JSON-only 重试复用同一个 worker；只有本回路新建的槽位会在 finally 释放。
    /// </summary>
    private async Task<(string? Reply, string? WorkerId, bool Leased)> AskReviewerAsync(
        string prompt, CancellationToken ct, string? workerId = null)
    {
        var leased = false;
        try
        {
            if (workerId is null)
            {
                var duty = _workers.ResolveDutyForRole(ReviewerDuty);
                var before = _workers.List().Select(w => w.WorkerId).ToHashSet(StringComparer.Ordinal);
                var worker = await _workers.Create(duty, "复核 reviewer", ct).ConfigureAwait(false);
                workerId = worker.WorkerId;
                leased = !before.Contains(workerId);
            }
            var result = await _workers.Send(workerId, prompt, ct).ConfigureAwait(false);
            if (result["ok"]?.GetValue<bool>() != true)
            {
                _log("reviewer 回合失败：" + (result["error"]?.GetValue<string>() ?? "unknown"), "review");
                return (null, workerId, leased);
            }
            return (result["assistantText"]?.GetValue<string>() ?? "", workerId, leased);
        }
        catch (OperationCanceledException)
        {
            // 取消发生在 reviewer 回合内：把已创建的租约交回调用方，由 finally 释放（不能直接抛掉）。
            return (null, workerId, leased);
        }
        catch (Exception ex)
        {
            _log("reviewer 派遣失败：" + ex.Message, "review");
            return (null, workerId, leased);
        }
    }

    /// <summary>同一 reviewer 会话上的「只输出 JSON」重发（ChatACP <c>buildVerdictRetryPrompt</c>）。</summary>
    private string BuildVerdictRetryPrompt(string subjectPath) => $"""
        上一次回包没有可解析的复核结论。请只输出一个 JSON 对象（不要解释、不要代码围栏）：
        {VerdictSchemaLine}
        待审对象：{subjectPath}
        """;

    private string WriteAdviceFile(string dir, ReviewVerdict verdict, int round)
    {
        var path = Path.Combine(dir, $"round-{round:D2}-for-primary.md");
        var sb = new StringBuilder();
        sb.Append("# 复核意见（第 ").Append(round).Append(" 轮）\n\n");
        sb.Append("- verdict: ").Append(verdict.Verdict).Append('\n');
        if (!string.IsNullOrWhiteSpace(verdict.Summary)) sb.Append("- summary: ").Append(verdict.Summary).Append('\n');
        if (verdict.Degraded) sb.Append("- degraded: true（reviewer 回复缺规范 JSON，按 fail-closed 处理）\n");
        sb.Append('\n');
        if (verdict.Requirements.Count > 0)
        {
            sb.Append("## 逐条验收\n\n");
            foreach (var item in verdict.Requirements)
            {
                sb.Append("- [").Append(item.Met ? 'x' : ' ').Append("] ").Append(item.Item);
                if (!string.IsNullOrWhiteSpace(item.Source)) sb.Append("（").Append(item.Source).Append('）');
                if (!string.IsNullOrWhiteSpace(item.Evidence)) sb.Append(" — ").Append(item.Evidence);
                sb.Append('\n');
            }
            sb.Append('\n');
        }
        AppendList(sb, "P0", verdict.P0);
        AppendList(sb, "P1", verdict.P1);
        AppendList(sb, "P2", verdict.P2);
        sb.Append("## reviewer 原文\n\n").Append(verdict.Raw);
        File.WriteAllText(path, sb.ToString());
        return path;
    }

    private static void AppendList(StringBuilder sb, string title, IReadOnlyList<string> items)
    {
        if (items.Count == 0) return;
        sb.Append("## ").Append(title).Append("\n\n");
        foreach (var item in items) sb.Append("- ").Append(item).Append('\n');
        sb.Append('\n');
    }

    private static string BuildRevisePrompt(string advicePath, int round) =>
        $"""
        【复核未通过 · 第 {round} 轮】
        请按复核意见修改，修改完成后继续说明结果。意见文件：
        {advicePath}
        验收要求：逐条落实 met=false 的条目，并处理 p0/p1；不要只回「已修复」，要给出可核对的落点。
        """;

    private string BuildReviewerPrompt(string subjectPath, string? goalText) => $"""
        Review执行逻辑：
        工作区：{_cwd}　待审对象：{subjectPath}
        用户设定目标（本次送审的验收基准）：
        {(string.IsNullOrWhiteSpace(goalText) ? "（见待审文件首条用户输入）" : goalText)}

        要求：
        1. 以用户设定目标为验收基准拆成可判定条目；目标含糊时读切片提到的方案/设计文档具体化，并标注来源（user / plan:<path>）。
        2. 逐条自行验证（读代码、跑只读命令、看产物）；met=true 须附证据（文件:行 或 命令+输出），无证据视为未达成；报告自述「未开始/后续阶段」的模块必须计入且 met=false，不得以「部分完成/后续轮次/阶段 X」放行，也不得把需求未达成降级为 p1/p2 后 PASS。
        3. 只读，不改文件。

        回复末尾另起一行，只输出：
        {VerdictSchemaLine}
        （PASS 仅当 requirementCheck 非空、全部 met=true 且有证据、p0 与 p1 为空；否则 FAIL）
        """;

    /// <summary>验收 JSON 的示例行（放在普通常量里，避免插值原始字符串的花括号转义）。</summary>
    private const string VerdictSchemaLine =
        "{\"verdict\":\"PASS\"|\"FAIL\",\"summary\":\"一句话结论\"," +
        "\"requirementCheck\":[{\"item\":\"…\",\"source\":\"user|plan:<path>\",\"met\":true,\"evidence\":\"…\"}]," +
        "\"p0\":[],\"p1\":[],\"p2\":[]}";

    /// <summary>从回复末尾抓最后一个 JSON 对象；asks 的正文里即使有代码块也不影响。</summary>
    internal static ReviewVerdict? ParseVerdict(string text)
    {
        var end = text.LastIndexOf('}');
        while (end >= 0)
        {
            for (var start = text.LastIndexOf('{', end); start >= 0; start = start > 0 ? text.LastIndexOf('{', start - 1) : -1)
            {
                if (start > end) continue;
                JsonObject? node;
                try
                {
                    node = JsonNode.Parse(text[start..(end + 1)]) as JsonObject;
                }
                catch
                {
                    continue;
                }
                if (node is null) continue;
                var verdict = Json.StrOf(node, "verdict");
                if (verdict is not ("PASS" or "FAIL")) continue;
                return new ReviewVerdict(
                    verdict,
                    Json.StrOf(node, "summary"),
                    false,
                    text,
                    ParseRequirements(node["requirementCheck"]),
                    ParseList(node["p0"]),
                    ParseList(node["p1"]),
                    ParseList(node["p2"]));
            }
            end = text.LastIndexOf('}', end - 1);
        }
        return null;
    }

    private static IReadOnlyList<ReviewRequirement> ParseRequirements(JsonNode? node)
    {
        if (node is not JsonArray array) return [];
        var list = new List<ReviewRequirement>();
        foreach (var item in array)
        {
            if (item is not JsonObject obj) continue;
            // reviewer 有时把条目键写成 requirement（编排复核门没有钉死键名）；两个都接受。
            var name = Json.StrOf(obj, "item") ?? Json.StrOf(obj, "requirement");
            if (string.IsNullOrWhiteSpace(name)) continue;
            list.Add(new ReviewRequirement(name!, Json.StrOf(obj, "source"),
                obj["met"]?.GetValue<bool>() == true, Json.StrOf(obj, "evidence")));
        }
        return list;
    }

    /// <summary>
    /// 读 p0 / p1 / p2 建议桶。reviewer 可能给纯字符串，也可能给对象
    /// （<c>{file, lines, issue, fix}</c>）；对象归一成一行可读文本，而不是整条丢掉。
    /// </summary>
    private static IReadOnlyList<string> ParseList(JsonNode? node)
    {
        if (node is not JsonArray array) return [];
        var list = new List<string>();
        foreach (var item in array)
        {
            if (Json.Str(item) is { } text)
            {
                if (!string.IsNullOrWhiteSpace(text)) list.Add(text);
                continue;
            }
            if (item is not JsonObject obj) continue;
            var where = string.Join(':', new[] { Json.StrOf(obj, "file"), Json.StrOf(obj, "lines") ?? Json.StrOf(obj, "line") }
                .Where(s => !string.IsNullOrWhiteSpace(s)));
            var issue = Json.StrOf(obj, "issue") ?? Json.StrOf(obj, "problem") ?? Json.StrOf(obj, "summary") ?? "";
            var fix = Json.StrOf(obj, "fix") ?? "";
            var body = string.Join('；', new[] { issue, fix.Length > 0 ? "修复：" + fix : "" }
                .Where(s => s.Length > 0));
            var line = string.Join(' ', new[] { where, body }.Where(s => s.Length > 0));
            if (line.Length > 0) list.Add(line);
        }
        return list;
    }

    /// <summary>机械 PASS 门：verdict 字符串不作数，逐条有证据且 P0/P1 为空才认。</summary>
    internal static string? PassRejection(ReviewVerdict verdict)
    {
        if (!string.Equals(verdict.Verdict, "PASS", StringComparison.Ordinal)) return null;
        if (verdict.Requirements.Count == 0) return "PASS 未附 requirementCheck（未逐条对照用户原话）";
        var unmet = verdict.Requirements.Count(r => !r.Met);
        if (unmet > 0) return $"requirementCheck 有 {unmet} 条 met=false";
        var unverified = verdict.Requirements.Count(r => string.IsNullOrWhiteSpace(r.Evidence));
        if (unverified > 0) return $"requirementCheck 有 {unverified} 条 met=true 但缺证据";
        if (verdict.P0.Count > 0) return "P0 非空";
        if (verdict.P1.Count > 0) return "P1 非空";
        return null;
    }
}
