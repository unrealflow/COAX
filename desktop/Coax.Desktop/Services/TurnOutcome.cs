namespace Coax.Desktop.Services;

/// <summary>一轮 ACP 回合的终态分类（stopReason → 客户端结算）。</summary>
public enum TurnOutcomeKind
{
    /// <summary>正常结束（<c>end_turn</c> 或缺省）。</summary>
    Completed,
    /// <summary>用户 / 宿主取消。</summary>
    Cancelled,
    /// <summary>agent 报错、拒答或显式失败。</summary>
    Failed,
}

/// <summary>
/// 把 ACP <c>stopReason</c> 统一成客户端结算语义：主任务回合与 worker 派发共用这一份判定，
/// 避免「正常 RPC 返回就 ok=true」把取消 / 报错当成功（ChatACP 的 stopReason 分支等价物）。
/// </summary>
public static class TurnOutcome
{
    public static TurnOutcomeKind Classify(string? stopReason)
    {
        var reason = (stopReason ?? "").Trim();
        if (reason.Length == 0) return TurnOutcomeKind.Completed;
        var lower = reason.ToLowerInvariant();
        if (lower is "end_turn" or "completed" or "success" or "stop") return TurnOutcomeKind.Completed;
        if (lower.Contains("cancel", StringComparison.Ordinal) || lower is "aborted" or "interrupted")
            return TurnOutcomeKind.Cancelled;
        if (lower.Contains("error", StringComparison.Ordinal)
            || lower.Contains("fail", StringComparison.Ordinal)
            || lower is "refusal" or "rejected")
            return TurnOutcomeKind.Failed;
        // 未知但非空的 stopReason（如 max_tokens）按正常结束处理：内容已产生，交由上层决定。
        return TurnOutcomeKind.Completed;
    }

    public static bool IsFailure(string? stopReason) => Classify(stopReason) == TurnOutcomeKind.Failed;
}
