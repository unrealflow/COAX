namespace Coax.Acp;

/// <summary>Grok 的 <c>AttemptPhase</c>：运行中 / 已收到完成待 spawn / 已结束。</summary>
public enum SubagentAttemptPhase
{
    Running = 0,
    PendingFinish,
    Finished,
}

/// <summary>一条子代理通知的归并结论。</summary>
public enum SubagentLifecycleEffect
{
    /// <summary>重复 / 过期 / 无主事件，丢弃。</summary>
    Drop = 0,

    /// <summary>当前 attempt 的推进，按事件渲染。</summary>
    Apply,

    /// <summary>新 attempt 的 spawn：建新行并渲染。</summary>
    ApplyNewAttempt,

    /// <summary>spawn 补齐了此前的迟到完成：建行后立刻套用 <see cref="SubagentDecision.PendingFinish"/>。</summary>
    ApplyWithPendingFinish,

    /// <summary>完成先到、spawn 未到：保留，等 spawn 补齐。</summary>
    AwaitSpawn,

    /// <summary>旧 attempt 的记录，不改变当前行。</summary>
    RecordOnly,
}

/// <summary>
/// 归并结果：要渲染的事件、（可选）此前缓存的完成事件，以及被新 attempt 接管的旧 attempt 键。
/// <see cref="RetiredAttempt"/> 非空表示旧 attempt 的运行行要收尾（Grok 的 <c>finish_running</c>）；
/// 空串代表无 attempt_id 的 legacy 行。
/// </summary>
public sealed record SubagentDecision(
    SubagentLifecycleEffect Effect,
    SubagentEvent? Event,
    SubagentEvent? PendingFinish,
    string? RetiredAttempt = null)
{
    public static readonly SubagentDecision Dropped = new(SubagentLifecycleEffect.Drop, null, null);
}

/// <summary>
/// 子代理生命周期归并（Grok <c>app/subagent/lifecycle.rs</c>）：
/// 以 <c>(subagent_id, attempt_id)</c> 为键、用通知的单调序号去重；
/// 完成先到会挂成 <see cref="SubagentAttemptPhase.PendingFinish"/> 等 spawn，
/// 旧 attempt 的完成只记账，不会覆盖新 attempt 的运行态。
/// <para>
/// attempt 缺省时退回 Grok 的 <c>Legacy</c> 键；每个子代理保留最近 8 个 attempt。
/// 纯状态机，桌面行模型与单测共用。
/// </para>
/// </summary>
public sealed class SubagentAttemptTracker
{
    /// <summary>每个子代理保留的 attempt 数上限（Grok 的 <c>SUBAGENT_ATTEMPT_HISTORY_LIMIT</c>）。</summary>
    public const int AttemptHistoryLimit = 8;

    private readonly Dictionary<string, ChildState> _children = new(StringComparer.Ordinal);

    /// <summary>归并一条通知。返回的 <see cref="SubagentDecision.Event"/> 为空表示无需建行 / 改行。</summary>
    public SubagentDecision Reduce(SubagentEvent evt)
    {
        if (string.IsNullOrEmpty(evt.SubagentId)) return SubagentDecision.Dropped;
        if (!_children.TryGetValue(evt.SubagentId, out var child))
        {
            child = new ChildState();
            _children[evt.SubagentId] = child;
        }

        var key = evt.AttemptId ?? "";
        return evt.Kind switch
        {
            SubagentEventKind.Spawned => ReduceSpawn(child, key, evt),
            SubagentEventKind.Progress => ReduceProgress(child, key, evt),
            SubagentEventKind.Finished => ReduceFinish(child, key, evt),
            _ => SubagentDecision.Dropped,
        };
    }

    /// <summary>当前 attempt 键（诊断：探针据此核对新 attempt 是否接管）。</summary>
    public string? CurrentAttempt(string subagentId) =>
        _children.TryGetValue(subagentId, out var child) ? child.Current : null;

    /// <summary>清空全部归并状态（换会话载入 / 释放行时，事件序号与 attempt 不再有跨会话含义）。</summary>
    public void Reset() => _children.Clear();

    /// <summary>某个 attempt 的阶段（诊断 / 单测）。</summary>
    public SubagentAttemptPhase? PhaseOf(string subagentId, string attemptId)
    {
        if (!_children.TryGetValue(subagentId, out var child)) return null;
        return child.Attempts.TryGetValue(attemptId, out var attempt) ? attempt.Phase : null;
    }

    private static SubagentDecision ReduceSpawn(ChildState child, string key, SubagentEvent evt)
    {
        // 出现过带序号的 spawn 后，无序号的新键视为重放（无法与新一轮 attempt 区分）。
        if (child.LastSpawnSeq is not null && evt.EventSeq is null &&
            (key.Length > 0 || !child.Attempts.ContainsKey(key)))
        {
            return SubagentDecision.Dropped;
        }
        if (IsStale(evt.EventSeq, child.LastSpawnSeq)) return SubagentDecision.Dropped;

        if (child.Attempts.TryGetValue(key, out var existing))
        {
            // legacy 当前 attempt 已结束、序号更新：重新打开为运行态。
            if (key.Length == 0 && child.Current == key &&
                existing.Phase == SubagentAttemptPhase.Finished &&
                evt.EventSeq is not null && IsNewer(evt.EventSeq, existing.LastSeq))
            {
                existing.Phase = SubagentAttemptPhase.Running;
                existing.LastSeq = MaxSeq(existing.LastSeq, evt.EventSeq);
                child.LastSpawnSeq = MaxSeq(child.LastSpawnSeq, evt.EventSeq);
                return new SubagentDecision(SubagentLifecycleEffect.ApplyNewAttempt, evt, null);
            }

            // 完成先到：spawn 补齐后直接落终态。
            if (existing.Phase == SubagentAttemptPhase.PendingFinish)
            {
                var pending = existing.PendingFinish;
                existing.Phase = SubagentAttemptPhase.Finished;
                existing.PendingFinish = null;
                existing.LastSeq = MaxSeq(existing.LastSeq, evt.EventSeq);
                child.Current = key;
                child.LastSpawnSeq = MaxSeq(child.LastSpawnSeq, evt.EventSeq);
                Touch(child, key);
                return new SubagentDecision(SubagentLifecycleEffect.ApplyWithPendingFinish, evt, pending);
            }

            return SubagentDecision.Dropped;
        }

        // 带 attempt_id 的 spawn 会消费 legacy 的迟到完成（Grok 的 legacy_pending）。
        if (key.Length > 0 && child.Attempts.TryGetValue("", out var legacy) &&
            legacy.Phase == SubagentAttemptPhase.PendingFinish)
        {
            var retired = child.Current is { } previous && previous != key ? previous : null;
            child.Attempts.Remove("");
            child.Order.Remove("");
            child.Attempts[key] = new AttemptState
            {
                Phase = SubagentAttemptPhase.Finished,
                LastSeq = MaxSeq(legacy.LastSeq, evt.EventSeq),
            };
            child.Current = key;
            child.LastSpawnSeq = MaxSeq(child.LastSpawnSeq, evt.EventSeq);
            Touch(child, key);
            Trim(child);
            return new SubagentDecision(
                SubagentLifecycleEffect.ApplyWithPendingFinish, evt, legacy.PendingFinish, retired);
        }

        var previousAttempt = child.Current;
        var isNewAttempt = previousAttempt is not null;
        child.Current = key;
        child.Attempts[key] = new AttemptState
        {
            Phase = SubagentAttemptPhase.Running,
            LastSeq = evt.EventSeq,
        };
        child.LastSpawnSeq = MaxSeq(child.LastSpawnSeq, evt.EventSeq);
        Touch(child, key);
        Trim(child);
        return new SubagentDecision(
            isNewAttempt ? SubagentLifecycleEffect.ApplyNewAttempt : SubagentLifecycleEffect.Apply,
            evt,
            null,
            isNewAttempt && previousAttempt != key ? previousAttempt : null);
    }

    private static SubagentDecision ReduceProgress(ChildState child, string key, SubagentEvent evt)
    {
        // 进度是瞬态，终态会带最终计数：没有 attempt 就不缓冲，避免乱序的旧 attempt 顶掉当前行。
        if (!child.Attempts.TryGetValue(key, out var attempt)) return SubagentDecision.Dropped;
        if (child.Current != key || attempt.Phase != SubagentAttemptPhase.Running ||
            !IsNewer(evt.EventSeq, attempt.LastSeq))
        {
            return SubagentDecision.Dropped;
        }

        attempt.LastSeq = MaxSeq(attempt.LastSeq, evt.EventSeq);
        return new SubagentDecision(SubagentLifecycleEffect.Apply, evt, null);
    }

    private static SubagentDecision ReduceFinish(ChildState child, string key, SubagentEvent evt)
    {
        // 无 attempt_id 的完成落到当前的有序 attempt 上。
        if (key.Length == 0 && child.Current is { Length: > 0 } typed)
        {
            if (!child.Attempts.TryGetValue(typed, out var typedAttempt) ||
                typedAttempt.Phase != SubagentAttemptPhase.Running)
            {
                return SubagentDecision.Dropped;
            }
            key = typed;
        }

        if (child.Attempts.TryGetValue(key, out var attempt))
        {
            if (attempt.Phase != SubagentAttemptPhase.Running ||
                !IsNewer(evt.EventSeq, attempt.LastSeq))
            {
                return SubagentDecision.Dropped;
            }

            attempt.Phase = SubagentAttemptPhase.Finished;
            attempt.LastSeq = MaxSeq(attempt.LastSeq, evt.EventSeq);
            return child.Current == key
                ? new SubagentDecision(SubagentLifecycleEffect.Apply, evt, null)
                : new SubagentDecision(SubagentLifecycleEffect.RecordOnly, null, null);
        }

        if (IsStale(evt.EventSeq, child.LastSpawnSeq)) return SubagentDecision.Dropped;

        child.Attempts[key] = new AttemptState
        {
            Phase = SubagentAttemptPhase.PendingFinish,
            LastSeq = evt.EventSeq,
            PendingFinish = evt,
        };
        Touch(child, key);
        Trim(child);
        return new SubagentDecision(SubagentLifecycleEffect.AwaitSpawn, null, null);
    }

    private static bool IsStale(long? incoming, long? highWater) =>
        incoming is { } seq && highWater is { } high && seq <= high;

    private static bool IsNewer(long? incoming, long? current) =>
        incoming is not { } seq || current is not { } last || seq > last;

    private static long? MaxSeq(long? current, long? incoming) =>
        current is { } a && incoming is { } b ? Math.Max(a, b) : current ?? incoming;

    private static void Touch(ChildState child, string key)
    {
        child.Order.Remove(key);
        child.Order.Add(key);
    }

    private static void Trim(ChildState child)
    {
        while (child.Attempts.Count > AttemptHistoryLimit)
        {
            var victim = child.Order.FirstOrDefault(candidate => candidate != child.Current);
            if (victim is null) break;
            child.Order.Remove(victim);
            child.Attempts.Remove(victim);
        }
    }

    private sealed class ChildState
    {
        public string? Current;
        public long? LastSpawnSeq;
        public readonly Dictionary<string, AttemptState> Attempts = new(StringComparer.Ordinal);
        public readonly List<string> Order = [];
    }

    private sealed class AttemptState
    {
        public SubagentAttemptPhase Phase;
        public long? LastSeq;
        public SubagentEvent? PendingFinish;
    }
}
