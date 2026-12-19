using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Services;

/// <summary>休眠候选判定结果（F7）：只做提示，不自动触发。</summary>
public sealed record HibernationCandidate(bool Candidate, string Reason, long PrivateMb, int IdleMinutes);

/// <summary>一次休眠保存的现场：活动会话、草稿、进入时的内存读数、释放的会话键与休眠代次。</summary>
public sealed record HibernationSnapshot(
    string? ActiveSessionId, string Draft, DateTimeOffset At, long PrivateMb,
    IReadOnlyList<string> ReleasedSessionKeys, long Generation)
{
    public HibernationSnapshot(string? activeSessionId, string draft, DateTimeOffset at, long privateMb)
        : this(activeSessionId, draft, at, privateMb, Array.Empty<string>(), 0)
    {
    }

    public HibernationSnapshot(string? activeSessionId, string draft, DateTimeOffset at, long privateMb,
        IReadOnlyList<string> releasedSessionKeys)
        : this(activeSessionId, draft, at, privateMb, releasedSessionKeys, 0)
    {
    }
}

/// <summary>
/// F7：可恢复休眠（对齐 Orca hibernation 的「默认关闭、判据全满足才休眠」）。
/// C-23：状态收敛到实例（窗口各持一份），避免多窗口静态串扰；无静态默认实例。
/// 桌面端做三件事：按内存与空闲判定候选；用户手动休眠时记住现场、释放所有驻留工作区会话流行并等待
/// 内存收尾完成后再采样；唤醒时按现场定位会话、成功重载后再恢复、把草稿放回对应会话。
/// 终端进程在独立宿主里，不随休眠销毁。
/// </summary>
public sealed class HibernationService
{
    /// <summary>候选门槛：私有提交超过这个量。</summary>
    public const long CandidatePrivateMb = 600;

    /// <summary>候选门槛：至少空闲这么久。</summary>
    public const int CandidateIdleMinutes = 5;


    private readonly object _gate = new();
    private bool _hibernating;
    private HibernationSnapshot? _lastSnapshot;
    private long _generation;

    public bool IsHibernating
    {
        get { lock (_gate) return _hibernating; }
    }

    public HibernationSnapshot? LastSnapshot
    {
        get { lock (_gate) return _lastSnapshot; }
    }

    /// <summary>判定休眠候选：忙、刚活动过、内存不高都不算候选。</summary>
    public HibernationCandidate Evaluate(bool busy, DateTimeOffset lastActivity,
        long privateMb = 0, DateTimeOffset? now = null)
    {
        var current = now ?? DateTimeOffset.Now;
        if (privateMb <= 0) privateMb = MemoryGuard.PrivateMb;
        var idle = Math.Max(0, (int)(current - lastActivity).TotalMinutes);
        if (busy) return new HibernationCandidate(false, "会话正在运行", privateMb, idle);
        if (idle < CandidateIdleMinutes)
            return new HibernationCandidate(false, $"空闲不足 {CandidateIdleMinutes} 分钟", privateMb, idle);
        if (privateMb < CandidatePrivateMb)
            return new HibernationCandidate(false,
                $"私有提交 {privateMb} MB 低于阈值 {CandidatePrivateMb} MB", privateMb, idle);
        return new HibernationCandidate(true,
            $"空闲 {idle} 分钟、私有提交 {privateMb} MB，可休眠", privateMb, idle);
    }

    /// <summary>
    /// 进入休眠：记现场（释放前专用字节读数 + 释放的会话键 + 休眠代次）。
    /// 内存收尾由调用方在释放行之后经 <see cref="MemoryGuard.RequestFinishCollectAsync"/> 等待完成再采样。
    /// </summary>
    public HibernationSnapshot Enter(string? activeSessionId, string draft,
        IReadOnlyList<string>? releasedSessionKeys = null)
    {
        lock (_gate)
        {
            var snapshot = new HibernationSnapshot(
                activeSessionId, draft, DateTimeOffset.Now, MemoryGuard.PrivateMb,
                releasedSessionKeys ?? Array.Empty<string>(), ++_generation);
            _lastSnapshot = snapshot;
            _hibernating = true;
            return snapshot;
        }
    }

    /// <summary>唤醒：返回休眠时保存的现场并清除休眠态；快照保留到 <see cref="CompleteWake"/> 或下次休眠。</summary>
    public HibernationSnapshot? Wake()
    {
        lock (_gate)
        {
            _hibernating = false;
            return _lastSnapshot;
        }
    }

    /// <summary>唤醒成功（或不可重试的跳过）：清除现场。失败时不调用，保留快照供再次唤醒重试。</summary>
    public void CompleteWake(long? generation = null)
    {
        lock (_gate)
        {
            if (generation is { } expected && _lastSnapshot is { } current && current.Generation != expected) return;
            _lastSnapshot = null;
            _hibernating = false;
        }
    }
}

/// <summary>
/// C-23：休眠草稿落点规则。等待重载期间用户可能切到别的会话，草稿只回到快照目标自己的输入框，
/// 其它会话永远不被覆盖；目标不在前台时挂起到切回目标再补写。
/// </summary>
internal static class HibernationDraftRouting
{
    public static bool TryApplyToActive(string? draft, SessionRuntime? target, SessionRuntime? active,
        string currentInput, Action<string> applyInput)
    {
        if (target is null || string.IsNullOrEmpty(draft) || !ReferenceEquals(target, active) ||
            currentInput.Length != 0)
            return false;
        applyInput(draft);
        return true;
    }

    public static bool ApplyPending(SessionRuntime target, IDictionary<string, string> pending)
    {
        if (!pending.Remove(target.SessionKey, out var draft)) return false;
        if (target.DraftText.Length != 0) return false;
        target.DraftText = draft;
        return true;
    }
}
