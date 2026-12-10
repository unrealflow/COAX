namespace Coax.Desktop.Services;

/// <summary>休眠候选判定结果（F7）：只做提示，不自动触发。</summary>
public sealed record HibernationCandidate(bool Candidate, string Reason, long PrivateMb, int IdleMinutes);

/// <summary>一次休眠保存的现场：活动会话、草稿与进入时的内存读数。</summary>
public sealed record HibernationSnapshot(string? ActiveSessionId, string Draft, DateTimeOffset At, long PrivateMb);

/// <summary>
/// F7：可恢复休眠（对齐 Orca hibernation 的「默认关闭、判据全满足才休眠」）。
/// 桌面端做三件事：按内存与空闲判定候选；用户手动休眠时收一轮内存、释放会话流行并记住现场；
/// 唤醒时把草稿放回，并由窗口从磁盘档案重载会话流。终端进程在独立宿主里，不随休眠销毁。
/// </summary>
public static class HibernationService
{
    /// <summary>候选门槛：私有提交超过这个量。</summary>
    public const long CandidatePrivateMb = 600;

    /// <summary>候选门槛：至少空闲这么久。</summary>
    public const int CandidateIdleMinutes = 5;

    public static bool IsHibernating { get; private set; }

    public static HibernationSnapshot? LastSnapshot { get; private set; }

    /// <summary>判定休眠候选：忙、刚活动过、内存不高都不算候选。</summary>
    public static HibernationCandidate Evaluate(bool busy, DateTimeOffset lastActivity,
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

    /// <summary>进入休眠：记现场并收一轮内存。返回进入前的读数，用于核对 RSS 下降。</summary>
    public static HibernationSnapshot Enter(string? activeSessionId, string draft)
    {
        var snapshot = new HibernationSnapshot(activeSessionId, draft, DateTimeOffset.Now, MemoryGuard.PrivateMb);
        LastSnapshot = snapshot;
        IsHibernating = true;
        MemoryGuard.Trim(force: true);
        MemoryGuard.TrimWorkingSetNow("hibernate");
        MemoryGuard.RequestFinishCollect();
        return snapshot;
    }

    /// <summary>唤醒：返回休眠时保存的现场（草稿由调用方决定如何放回）。</summary>
    public static HibernationSnapshot? Wake()
    {
        IsHibernating = false;
        return LastSnapshot;
    }
}
