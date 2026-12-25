namespace Coax.Desktop.Services;

/// <summary>
/// 复核目标状态（对齐 ChatACP reviewLoopService 的 idle / active / paused / done / cancelled）。
/// <see cref="None"/> 表示这条消息不是目标；其余四态是气泡 Goal 键的可见状态。
/// </summary>
public enum ReviewGoalStatus
{
    None,
    Active,
    Paused,
    Done,
    Cancelled,
}

/// <summary>
/// 绑在某条用户消息上的复核目标：验收基准就是 <see cref="Text"/>（用户原话），
/// <see cref="MessageId"/> 为 null 的是编排 Goal（没有对应的用户消息）。
/// </summary>
public sealed record ReviewGoal(
    string? MessageId, string Text, ReviewGoalStatus Status, int Round, string? Reason);

/// <summary>四态的中文标签与点击提示（气泡 Goal 键、浮层 Goal 行、胶囊共用一套文案）。</summary>
public static class ReviewGoalText
{
    /// <summary>状态丸文案（对齐 ChatACP goalStateLabel）。</summary>
    public static string StateLabel(ReviewGoalStatus status) => status switch
    {
        ReviewGoalStatus.Active => "Active",
        ReviewGoalStatus.Paused => "Paused",
        ReviewGoalStatus.Done => "Done",
        ReviewGoalStatus.Cancelled => "Cancelled",
        _ => "Not set",
    };

    /// <summary>点击提示（对齐 ChatACP goalToggleTitle）。</summary>
    public static string Tip(ReviewGoalStatus status) => status switch
    {
        ReviewGoalStatus.Active => "Goal active (click to cancel)",
        ReviewGoalStatus.Paused => "Goal paused (click to resume)",
        ReviewGoalStatus.Done => "Goal done (click to cancel)",
        ReviewGoalStatus.Cancelled => "Goal cancelled (click to re-enable)",
        _ => "Set as review goal (this message becomes the acceptance baseline for later turns)",
    };

    /// <summary>暂停原因 → 提示行（气泡下方与浮层 Goal 行共用）。</summary>
    public static string PausedHint(string? reason) => reason switch
    {
        "MAX_ROUNDS" => "Goal paused (round limit reached): click the goal toggle to resume",
        "TAKEN_OVER" => "Goal paused (taken over): click the goal toggle to resume",
        _ => "Goal paused (stopped on error): click the goal toggle to resume",
    };
}

/// <summary>一次点击 / 状态迁移要让回路做的动作。</summary>
public enum ReviewGoalAction
{
    /// <summary>无变化（重复点击不在矩阵里的组合）。</summary>
    None,

    /// <summary>解析目标并武装捕获。</summary>
    Arm,

    /// <summary>停止捕获；目标标记按新状态保留。</summary>
    Stop,
}

/// <summary>状态迁移结果：迁移后的目标 + 回路该做的动作。</summary>
public readonly record struct ReviewGoalTransition(ReviewGoal? Goal, ReviewGoalAction Action);

/// <summary>
/// 复核目标的状态机（纯 BCL，无 Avalonia 依赖，单测直接挂它）。
/// <para>
/// 点击矩阵（ChatACP reviewLoopService.setGoal）：
/// 无目标 → Active；Active / Done 再点同一个 → Cancelled；Paused / Cancelled 再点同一个 → Active（轮次归 0）；
/// 点另一条消息 → 旧目标清除、新目标 Active。
/// </para>
/// <para>
/// epoch 在每次换目标 / 恢复 / 取消 / 清除 / 重新武装时递增：捕获任务带创建时的 epoch，
/// reviewer 回执与 FAIL 注入落状态前比对，取消晚到时不落到新目标上。
/// </para>
/// </summary>
public sealed class ReviewGoalMachine
{
    /// <summary>当前目标；null = 没有目标。</summary>
    public ReviewGoal? Goal { get; private set; }

    /// <summary>目标代次：每次目标绑定变化递增。</summary>
    public int Epoch { get; private set; }

    /// <summary>捕获到的回执是否仍属于当前目标。</summary>
    public bool Matches(int epoch) => epoch == Epoch;

    /// <summary>唯一 UI 入口：按点击矩阵切换目标。</summary>
    public ReviewGoalTransition SetGoal(string? messageId, string text)
    {
        text = text.Trim();
        if (Goal is { } current && SameMessage(current.MessageId, messageId))
        {
            return current.Status switch
            {
                ReviewGoalStatus.Active or ReviewGoalStatus.Done => CancelGoal(),
                // Paused / Cancelled：同一个目标重新开始，轮次归 0。
                _ => Reactivate(current, text),
            };
        }
        // 换目标：旧目标直接让位（标记由投影清掉），新目标 Active。
        Epoch++;
        Goal = new ReviewGoal(messageId, text, ReviewGoalStatus.Active, 0, null);
        return new ReviewGoalTransition(Goal, ReviewGoalAction.Arm);
    }

    /// <summary>paused / cancelled → active；轮次归 0，重新武装。</summary>
    public ReviewGoalTransition ResumeGoal()
    {
        if (Goal is not { } current || current.Status is ReviewGoalStatus.Active or ReviewGoalStatus.None)
            return new ReviewGoalTransition(Goal, ReviewGoalAction.None);
        return Reactivate(current, current.Text);
    }

    /// <summary>active / done → cancelled；停止捕获，保留灰色标记。</summary>
    public ReviewGoalTransition CancelGoal()
    {
        if (Goal is not { } current || current.Status is not (ReviewGoalStatus.Active or ReviewGoalStatus.Done))
            return new ReviewGoalTransition(Goal, ReviewGoalAction.None);
        Epoch++;
        Goal = current with { Status = ReviewGoalStatus.Cancelled, Reason = null };
        return new ReviewGoalTransition(Goal, ReviewGoalAction.Stop);
    }

    /// <summary>reviewer PASS：active → done。</summary>
    public ReviewGoalTransition MarkDone()
    {
        if (Goal is not { } current || current.Status != ReviewGoalStatus.Active)
            return new ReviewGoalTransition(Goal, ReviewGoalAction.None);
        Goal = current with { Status = ReviewGoalStatus.Done, Reason = "PASS" };
        return new ReviewGoalTransition(Goal, ReviewGoalAction.Stop);
    }

    /// <summary>轮次用尽 / 被接管 / 发送失败 / 异常：active → paused，保留标记与原因。</summary>
    public ReviewGoalTransition PauseGoal(string reason)
    {
        if (Goal is not { } current || current.Status != ReviewGoalStatus.Active)
            return new ReviewGoalTransition(Goal, ReviewGoalAction.None);
        Goal = current with { Status = ReviewGoalStatus.Paused, Reason = reason };
        return new ReviewGoalTransition(Goal, ReviewGoalAction.Stop);
    }

    /// <summary>会话关闭 / 切换 agent：移除目标与标记。</summary>
    public ReviewGoalTransition ClearGoal()
    {
        if (Goal is null) return new ReviewGoalTransition(null, ReviewGoalAction.None);
        Epoch++;
        Goal = null;
        return new ReviewGoalTransition(null, ReviewGoalAction.Stop);
    }

    /// <summary>编排 Goal 在还没有用户目标时建立基准（messageId 为 null）。</summary>
    public ReviewGoalTransition AttachExternalGoal(string text)
    {
        Epoch++;
        Goal = new ReviewGoal(null, text.Trim(), ReviewGoalStatus.Active, 0, null);
        return new ReviewGoalTransition(Goal, ReviewGoalAction.Arm);
    }

    /// <summary>
    /// 编排 Goal 遇到已有用户目标：保留用户原话，只把状态置回 Active 并重新武装。
    /// 已经是 Active 时同样刷新代次（旧捕获作废）。
    /// </summary>
    public ReviewGoalTransition ReopenUserGoal()
    {
        if (Goal is not { MessageId: not null } current)
            return new ReviewGoalTransition(Goal, ReviewGoalAction.None);
        Epoch++;
        Goal = current with { Status = ReviewGoalStatus.Active, Round = 0, Reason = null };
        return new ReviewGoalTransition(Goal, ReviewGoalAction.Arm);
    }

    /// <summary>失败 / 被接管时的非运行态原因（不改变状态，只补快照）。</summary>
    public void SetReason(string? reason)
    {
        if (Goal is { } current) Goal = current with { Reason = reason };
    }

    /// <summary>轮次前进时同步到目标（供暂停快照与界面展示）。</summary>
    public void SetRound(int round)
    {
        if (Goal is { } current && current.Round != round) Goal = current with { Round = round };
    }

    private ReviewGoalTransition Reactivate(ReviewGoal current, string text)
    {
        Epoch++;
        Goal = current with
        {
            Text = text,
            Status = ReviewGoalStatus.Active,
            Round = 0,
            Reason = null,
        };
        return new ReviewGoalTransition(Goal, ReviewGoalAction.Arm);
    }

    private static bool SameMessage(string? a, string? b) => string.Equals(a, b, StringComparison.Ordinal);
}

/// <summary>
/// 用户行消息标识的生成规则。用户回合序号按 <c>SessionController</c> 各自自增，
/// 只用 <c>u{turn}</c> 时同一工作区两个会话的第一条消息都会叫 <c>u1</c>：
/// 复核目标按 id 找行、按 id 判断「同一条消息」，撞 id 会让目标亮在别的会话的气泡上。
/// C-25：id 带进程内唯一 <see cref="ViewModels.SessionRuntime.SessionKey"/>（不含冒号）后跨工作区唯一。
/// </summary>
public static class ReviewMessageIds
{
    /// <summary>真实用户回合：<c>u:{SessionKey}:{turnSeq}</c>。</summary>
    public static string ForUser(string sessionKey, int turnSeq) => $"u:{sessionKey}:{turnSeq}";

    /// <summary>宿主注入回合：<c>h:{SessionKey}:{seq}</c>（不可设为目标，只需可读且不撞）。</summary>
    public static string ForHost(string sessionKey, int seq) => $"h:{sessionKey}:{seq}";

    /// <summary>
    /// 从消息 id 反解所属会话标识；不符合本格式时返回 <see langword="null"/>。
    /// 目标在没有活动会话时武装，也要能按这个键在会话关闭 / 载入时清除。
    /// </summary>
    public static string? SessionOf(string? messageId)
    {
        if (messageId is null) return null;
        var parts = messageId.Split(':');
        return parts.Length == 3 && parts[0] is "u" or "h" && parts[1].Length > 0 && parts[2].Length > 0
            ? parts[1]
            : null;
    }
}

/// <summary>
/// 发送链的复核捕获判定。用户回合与回路自己注入的返工回合算数；
/// auto-continue 的中间续跑沿用链首的判定，捕获只在链尾结算。
/// </summary>
public static class ReviewChainPolicy
{
    /// <summary>这一回合是否开启（或沿用）一条可复核的发送链。</summary>
    public static bool CapturesReview(bool autoContinue, bool revisionEligible, bool reviewChain) =>
        !autoContinue && (revisionEligible || reviewChain);
}
