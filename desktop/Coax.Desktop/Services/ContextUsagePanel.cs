using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Coax.Desktop.Services;

/// <summary>
/// Chat 输入栏上下文用量 hover 面板的视图快照（对标 ChatACP
/// <c>webview-ui/src/chat/components/ContextDonut.tsx</c> 的 <c>context-popover</c>）。
/// <para>
/// 字段顺序固定：标题 → 回合用量（模型 / Cache 命中率 / 输入 / 输出 / 推理）→
/// 会话累计（Cache 命中率 / 总 / 缓存创建 / 轮次 / 模型调用）→ 按模型。
/// 后端没给的字段（<c>null</c> / 0 的有意义可选项）不显示，不用占位符冒充数值；
/// 例外是 Cache 命中率：有回合用量时固定显示，网关未上报显示 <c>–</c>。
/// </para>
/// </summary>
public static class ContextUsagePanel
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    /// <summary>网关没有上报时的占位符（不能用 0.0% 冒充真实命中率）。</summary>
    private const string Unknown = "–";

    public static ContextUsagePanelSnapshot Build(ContextUsage? usage, int windowTokens)
    {
        var used = ContextBudget.ContextTokens(usage) ?? 0;
        var window = ContextBudget.ResolveWindow(windowTokens);
        var percent = ContextBudget.Percent(used, window);
        var title = $"Context 用量 · {N(used)} / {N(window)} ({percent:0}%)";

        if (usage is null) return ContextUsagePanelSnapshot.Empty(title);

        var turnCache = CacheRate(usage.InputTokens, usage.CachedReadTokens);
        var inputText = usage.InputTokens is { } input
            ? usage.CachedReadTokens is { } cached && cached >= 0
                ? $"{N(input)}（缓存读取 {N(cached)}）"
                : N(input)
            : "";

        var session = usage.Session;
        var sessionCache = session is null
            ? null
            : CacheRate(session.InputTokens, session.CachedReadTokens);

        IReadOnlyList<ContextUsagePanelModelRow> models = session?.ModelUsage is { Count: > 0 } map
            ? map.Select(pair => new ContextUsagePanelModelRow(pair.Key, ModelValue(pair.Value))).ToList()
            : [];

        return new ContextUsagePanelSnapshot(
            title,
            HasTurn: true,
            ShowModel: !string.IsNullOrWhiteSpace(usage.ModelId),
            ModelText: usage.ModelId ?? "",
            // 有回合用量就固定显示 Cache 行：网关未上报时显示 –，不能靠隐藏行让用户猜。
            ShowTurnCache: true,
            TurnCacheText: Rate(turnCache) ?? Unknown,
            ShowTurnInput: usage.InputTokens is not null,
            TurnInputText: inputText,
            ShowTurnOutput: usage.OutputTokens is not null,
            TurnOutputText: N(usage.OutputTokens),
            ShowTurnReasoning: usage.ReasoningTokens is { } reasoning && reasoning > 0,
            TurnReasoningText: N(usage.ReasoningTokens),
            HasSession: session is not null,
            ShowSessionCache: session is not null,
            SessionCacheText: Rate(sessionCache) ?? Unknown,
            ShowSessionTotal: session is not null &&
                              (session.TotalTokens is not null || session.InputTokens is not null ||
                               session.OutputTokens is not null),
            SessionTotalText: SessionTotal(session),
            ShowSessionCacheCreation: session?.CacheCreationTokens is { } creation && creation > 0,
            SessionCacheCreationText: N(session?.CacheCreationTokens),
            ShowSessionTurns: session?.NumTurns is not null,
            SessionTurnsText: N(session?.NumTurns),
            ShowSessionCalls: session?.ModelCalls is not null,
            SessionCallsText: SessionCalls(session),
            HasModels: models.Count > 0,
            Models: models);
    }

    private static string SessionTotal(ContextSessionUsage? session)
    {
        if (session is null) return "";
        var head = session.TotalTokens is { } total ? N(total) : "";
        var parts = new List<string>(2);
        if (session.InputTokens is not null) parts.Add($"输入 {N(session.InputTokens)}");
        if (session.OutputTokens is not null) parts.Add($"输出 {N(session.OutputTokens)}");
        if (parts.Count == 0) return head;
        var detail = string.Join(" / ", parts);
        return head.Length > 0 ? $"{head}（{detail}）" : detail;
    }

    private static string SessionCalls(ContextSessionUsage? session)
    {
        if (session?.ModelCalls is not { } calls) return "";
        return session.ApiDurationMs is { } ms
            ? $"{N(calls)} · API 耗时 {Duration(ms)}"
            : N(calls);
    }

    private static string ModelValue(ContextModelUsage usage)
    {
        var parts = new List<string>(4);
        if (usage.InputTokens is not null) parts.Add($"输入 {N(usage.InputTokens)}");
        if (usage.OutputTokens is not null) parts.Add($"输出 {N(usage.OutputTokens)}");
        if (usage.ModelCalls is not null) parts.Add($"调用 {N(usage.ModelCalls)}");
        if (usage.ApiDurationMs is { } ms) parts.Add(Duration(ms));
        return string.Join(" · ", parts);
    }

    private static string N(long? value) =>
        value is { } number ? number.ToString("N0", Invariant) : "";

    private static string N(int? value) =>
        value is { } number ? number.ToString("N0", Invariant) : "";

    private static string? Rate(double? rate) =>
        rate is { } number ? (number * 100).ToString("0.0", Invariant) + "%" : null;

    /// <summary>
    /// Cache 命中率：输入已知但缓存读取未上报时返回 <see langword="null"/>（显示 –），
    /// 不能沿用 <see cref="ContextBudget.CacheHitRate"/> 把未知折成 0%。
    /// </summary>
    private static double? CacheRate(long? inputTokens, long? cachedReadTokens) =>
        inputTokens is { } input && input > 0 && cachedReadTokens is { } cached && cached >= 0
            ? Math.Min(1, cached / (double)input)
            : null;

    /// <summary>ChatACP <c>fmtDur</c>：≥60s 用 min、≥1s 用 s、其余 ms（一位小数）。</summary>
    private static string Duration(int milliseconds) => milliseconds switch
    {
        >= 60_000 => (milliseconds / 60_000.0).ToString("0.0", Invariant) + "min",
        >= 1_000 => (milliseconds / 1_000.0).ToString("0.0", Invariant) + "s",
        _ => milliseconds.ToString(Invariant) + "ms",
    };
}

/// <summary>上下文用量 hover 面板的一帧数据；<see cref="Empty"/> 用于还没有用量时。</summary>
public sealed record ContextUsagePanelSnapshot(
    string Title,
    bool HasTurn,
    bool ShowModel,
    string ModelText,
    bool ShowTurnCache,
    string TurnCacheText,
    bool ShowTurnInput,
    string TurnInputText,
    bool ShowTurnOutput,
    string TurnOutputText,
    bool ShowTurnReasoning,
    string TurnReasoningText,
    bool HasSession,
    bool ShowSessionCache,
    string SessionCacheText,
    bool ShowSessionTotal,
    string SessionTotalText,
    bool ShowSessionCacheCreation,
    string SessionCacheCreationText,
    bool ShowSessionTurns,
    string SessionTurnsText,
    bool ShowSessionCalls,
    string SessionCallsText,
    bool HasModels,
    IReadOnlyList<ContextUsagePanelModelRow> Models)
{
    public static ContextUsagePanelSnapshot Empty(string title) => new(
        title, false, false, "", false, "", false, "", false, "", false, "", false,
        false, "", false, "", false, "", false, "", false, "", false, []);
}

/// <summary>「按模型」一行：左侧模型名，右侧输入 / 输出 / 调用 / 耗时。</summary>
public sealed record ContextUsagePanelModelRow(string Name, string Value);
