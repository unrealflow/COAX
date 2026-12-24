namespace Coax.Acp;

/// <summary>
/// 一条报文的会话路由输入。网络层（<see cref="GrokSession"/>）与视图模型共用同一份判定，
/// 避免两侧各自推导「载入在飞」「多会话已知集合」的语义。
/// </summary>
public readonly record struct SessionRouteState(
    string? CurrentId,
    string? LoadingId,
    string? LiveId,
    IReadOnlyCollection<string>? KnownIds = null)
{
    /// <summary>这条会话是否已经有任何身份（当前 / 在飞目标 / agent 回传的 live id / 已知集合）。</summary>
    public bool HasIdentity =>
        !string.IsNullOrEmpty(CurrentId)
        || !string.IsNullOrEmpty(LoadingId)
        || !string.IsNullOrEmpty(LiveId)
        || KnownIds is { Count: > 0 };
}

/// <summary>按会话路由的单一规则（网络层与 VM 共用；规则矩阵见 <see cref="Accepts"/>）。</summary>
public static class SessionRouting
{
    /// <summary>
    /// 报文是否属于该会话。规则表：
    /// <list type="number">
    /// <item>空 <paramref name="messageSessionId"/> 放行（兼容不带 id 的 mock / 测试）；</item>
    /// <item>载入在飞（<paramref name="state"/>.<see cref="SessionRouteState.LoadingId"/> 非空）：
    /// 只放行载入目标、agent 回传的 live id 与已知集合；旧 CurrentId 的迟到更新一律拦截；</item>
    /// <item>不在载入：放行 CurrentId、live id 与已知集合；</item>
    /// <item>其余：会话尚没有任何身份时按 <paramref name="allowWhenUnbound"/> 放行（VM 的直接注入路径），
    /// 已有身份但 id 不认识则丢弃。</item>
    /// </list>
    /// </summary>
    public static bool Accepts(string? messageSessionId, in SessionRouteState state, bool allowWhenUnbound)
    {
        if (string.IsNullOrEmpty(messageSessionId)) return true;
        if (state.LoadingId is { Length: > 0 } loading)
        {
            if (string.Equals(loading, messageSessionId, StringComparison.Ordinal)) return true;
            if (state.LiveId is { Length: > 0 } live && string.Equals(live, messageSessionId, StringComparison.Ordinal))
                return true;
            return Contains(state.KnownIds, messageSessionId);
        }
        if (state.CurrentId is { Length: > 0 } current && string.Equals(current, messageSessionId, StringComparison.Ordinal))
            return true;
        if (state.LiveId is { Length: > 0 } liveId && string.Equals(liveId, messageSessionId, StringComparison.Ordinal))
            return true;
        if (Contains(state.KnownIds, messageSessionId)) return true;
        return allowWhenUnbound && !state.HasIdentity;
    }

    private static bool Contains(IReadOnlyCollection<string>? ids, string sessionId)
    {
        if (ids is not { Count: > 0 }) return false;
        foreach (var id in ids)
        {
            if (string.Equals(id, sessionId, StringComparison.Ordinal)) return true;
        }
        return false;
    }
}
