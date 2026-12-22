using System.Collections.Generic;
using System.Text.Json.Nodes;
using Coax.Acp;

namespace Coax.Desktop.Services;

/// <summary>
/// Chat 输入栏「上下文用量」（ContextDonut）的唯一口径，对标 ChatACP 0.24.6 / HEAD 49ea2a0。
///
/// 口径来源（逐条可在 ChatACP 仓库核对）：
/// <list type="bullet">
/// <item><c>src/acp-module/usage/usageStats.ts</c> 的 <c>turnUsedTokens</c> / <c>toUsageDisplay</c>：
///   环的分子是本回合已用上下文，即 ACP <c>_meta.totalTokens</c>，缺失时才退回 <c>_meta.inputTokens</c>；
///   会话累计（<c>_meta.usage.totalTokens</c>）只进弹层「会话累计」，不进环。
///   Super 回合内 MAF 会连续请求（工具循环），分子取<b>最后一次</b>调用的 prompt，见 <see cref="ContextTokens"/>；
///   每次调用的累加和（成本口径）只进弹层的回合输入 / 输出。</item>
/// <item><c>src/shared/config.ts</c> 的 <c>getContextWindow</c>：分母是配置项
///   <c>chatacp.contextWindow</c>，缺省 250000，四舍五入、非正数回落 250000。</item>
/// <item><c>webview-ui/src/chat/components/ContextDonut.tsx</c>：
///   <c>pct = used &gt; 0 ? clamp(Math.round(used / max * 100), 0, 100) : 0</c>；
///   JS 的 <c>Math.round</c> 是半值向 +∞，与 .NET 默认（银行家舍入）不同。</item>
/// <item><c>src/acp-module/chat/sessionController.ts</c> 的 <c>maybeUpdateLiveUsage</c>：
///   回合中的实时值只读 <c>session/update</c> 通知根上的 <c>_meta.totalTokens</c>，
///   只认 <c>agent_thought_chunk</c> / <c>tool_call</c> / <c>plan</c> / <c>agent_message_chunk</c>，
///   值变化 + 最小间隔 1500 ms 才推一次；回合结束以 prompt 结果 <c>_meta</c> 为准。</item>
/// </list>
///
/// 客户端**不做**字符→token 折算，也不给 markdown / 图片占位加权：
/// system prompt、历史消息、工具结果、附件、当前输入全部由 agent 侧计入它上报的数字。
/// 因此本类不读 <c>Rows</c> 的正文；<see cref="TallyChars"/> 只保留字数诊断，
/// 用于证明「会话流长短不参与这个数字」，<b>不得</b>接到输入栏展示上。
///
/// 纯函数、无 UI / 无时钟依赖（时间由调用方传入），可直接单测。
/// </summary>
public static class ContextBudget
{
    /// <summary>ChatACP 配置缺省值：<c>chatacp.contextWindow</c> 未设置时的分母。</summary>
    public const int DefaultContextWindowTokens = 250_000;

    /// <summary>实时用量两次推送之间的最小间隔（ChatACP <c>LIVE_USAGE_MIN_INTERVAL_MS</c>）。</summary>
    public const int LiveUsageMinIntervalMs = 1500;

    /// <summary>允许刷新实时用量的 <c>session/update</c> 节点（ChatACP <c>LIVE_USAGE_UPDATE_NODES</c>）。</summary>
    private static readonly HashSet<string> LiveNodes = new(StringComparer.Ordinal)
    {
        "agent_thought_chunk",
        "tool_call",
        "plan",
        "agent_message_chunk",
    };

    /// <summary>会话累计里的按模型拆分（仅弹层展示，不参与百分比）。</summary>
    public static bool IsLiveUsageNode(string? sessionUpdate) =>
        sessionUpdate is not null && LiveNodes.Contains(sessionUpdate);

    /// <summary>
    /// 分母优先级（对齐 ChatACP 0.24.6 WIP 的 <c>contextWindowForUi</c>）：
    /// agent 上报的会话窗口（<c>session/new</c> 模型 <c>_meta</c> 或 <c>_x.ai/session/info</c>）
    /// → 配置项 <c>chatacp.contextWindow</c> → 缺省 250000。Coax 没有这个配置项，传 null 即缺省。
    /// </summary>
    public static int ResolveWindow(int? configuredTokens, int? reportedTokens = null) =>
        reportedTokens is { } reported && reported > 0
            ? reported
            : configuredTokens is { } n && n > 0
                ? n
                : DefaultContextWindowTokens;

    /// <summary>
    /// 模型 catalog 的窗口（tokens）：<c>_meta.contextWindows</c> 最大值，其次 <c>totalContextTokens</c>；
    /// 都没有返回 null。与 <c>Coax.Acp.GrokSession.ModelContextWindow</c> 同一口径的纯函数版本（可单测）。
    /// </summary>
    public static int? ModelWindow(IReadOnlyList<int>? contextWindows, int? totalContextTokens)
    {
        if (contextWindows is { Count: > 0 })
        {
            var max = contextWindows.Max();
            if (max > 0) return max;
        }
        return totalContextTokens is { } total && total > 0 ? total : null;
    }

    /// <summary>
    /// 本回合 token 总数（成本口径）：ACP <c>_meta.totalTokens</c>，缺失时退回 <c>inputTokens</c>。
    /// 环 / 标题的分子请用 <see cref="ContextTokens"/>；两者在 ACP 路径上取同一个字段，
    /// Super 路径的输入 / 输出累加只走本方法，不进上下文占用。
    /// </summary>
    public static long? TurnUsed(ContextUsage? usage) => usage?.TotalTokens ?? usage?.InputTokens;

    /// <summary>
    /// 环 / 标题的分子：上下文占用量 = <b>最近一次</b> API 调用的 prompt tokens。
    /// 回合内工具循环会多次请求，Super 把「最后一次」口径写进 <c>TotalTokens</c>
    /// （成本累加留在 <c>InputTokens</c> / <c>OutputTokens</c>）；ACP 的 <c>_meta.totalTokens</c>
    /// 本来就是上下文口径，两路同义。都缺失时返回 null（保持 0%、不画弧）。
    /// </summary>
    public static long? ContextTokens(ContextUsage? usage) => usage?.TotalTokens ?? usage?.InputTokens;

    /// <summary>
    /// 百分比：<c>used &gt; 0 ? clamp(round(used / max * 100), 0, 100) : 0</c>。
    /// 舍入按 JS <c>Math.round</c>（<c>floor(x + 0.5)</c>），与 .NET 默认的银行家舍入不同：
    /// <c>Percent(1250, 250000)</c> 在 ChatACP 里是 1%，用 <see cref="Math.Round(double)"/> 会得到 0%。
    /// </summary>
    public static double Percent(long? used, int windowTokens)
    {
        if (used is not { } n || n <= 0) return 0;
        var max = ResolveWindow(windowTokens);
        var raw = Math.Floor(n * 100.0 / max + 0.5);
        return Math.Clamp(raw, 0, 100);
    }

    /// <summary>Cache 命中率 0..1：输入未知时 null；缓存读取未知/负数按 0；上限 1。</summary>
    public static double? CacheHitRate(long? inputTokens, long? cachedReadTokens)
    {
        if (inputTokens is not { } input || input <= 0) return null;
        if (cachedReadTokens is not { } cached || cached < 0) return 0;
        return Math.Min(1, cached / (double)input);
    }

    /// <summary>ChatACP <c>toUsageDisplay</c> 的等价：宿主算好的三个环/弹层数字。</summary>
    public static UsageDisplay Display(ContextUsage? usage) => usage is null
        ? default
        : new UsageDisplay(
            TurnUsed(usage) ?? 0,
            CacheHitRate(usage.InputTokens, usage.CachedReadTokens),
            CacheHitRate(usage.Session?.InputTokens, usage.Session?.CachedReadTokens));

    /// <summary>
    /// 回合结束的权威值：prompt 结果对象（JSON-RPC result）根上的 <c>_meta</c>。
    /// 对应 ChatACP <c>parsePromptMeta(result)</c>：<c>usage</c> 子对象是会话累计，
    /// 顶层的四个 token 字段才是本回合。
    /// </summary>
    public static ContextUsage? FromPromptResult(JsonObject? result) =>
        ParsePromptMeta(Json.Obj(Json.Obj(result)?["_meta"]));

    /// <summary>
    /// 解析 <c>_meta</c>（prompt 结果或通知根均可）。<c>_meta</c> 存在却没有任何 token 字段时
    /// 返回一个空用量（与 ChatACP 一致：仍算「本轮有 usage 消息」），<c>_meta</c> 不是对象时返回 null。
    /// </summary>
    public static ContextUsage? ParsePromptMeta(JsonObject? meta)
    {
        if (meta is null) return null;

        var cumulative = Json.Obj(meta["usage"]);
        var modelUsage = ParseModelUsage(cumulative is null ? null : Json.Obj(cumulative["modelUsage"]));

        var session = cumulative is { } cum
            ? new ContextSessionUsage(
                LongAny(cum, "inputTokens", "input_tokens"),
                LongAny(cum, "outputTokens", "output_tokens"),
                Json.LongOf(cum, "totalTokens"),
                LongAny(cum, "cachedReadTokens", "cache_read_input_tokens"),
                Json.LongOf(cum, "cacheCreationTokens"),
                LongAny(cum, "reasoningTokens", "reasoning_tokens"),
                Json.IntOf(cum, "modelCalls"),
                Json.IntOf(cum, "apiDurationMs"),
                Json.IntOf(cum, "numTurns"),
                modelUsage)
            : null;

        return new ContextUsage(
            Json.StrOf(meta, "modelId"),
            LongAny(meta, "inputTokens", "input_tokens"),
            LongAny(meta, "outputTokens", "output_tokens"),
            Json.LongOf(meta, "totalTokens"),
            LongAny(meta, "cachedReadTokens", "cache_read_input_tokens"),
            LongAny(meta, "reasoningTokens", "reasoning_tokens"),
            session);
    }

    /// <summary>
    /// 回合中的实时值：只读通知根上的 <c>_meta.totalTokens</c>（ChatACP <c>parseLiveUsageMeta</c>）。
    /// 注意位置：字段在 <c>session/update</c> 的参数 <c>_meta</c> 上，不在 <c>update</c> 里面。
    /// </summary>
    public static long? LiveTotalOf(JsonObject? notificationMeta) =>
        notificationMeta is null ? null : Json.LongOf(notificationMeta, "totalTokens");

    /// <summary>
    /// 合并实时值：只换 <c>TotalTokens</c>，会话累计、Cache 输入、模型名保持上一次的值
    /// （ChatACP <c>mergeLiveUsage</c>）。
    /// </summary>
    public static ContextUsage? MergeLive(ContextUsage? previous, long? totalTokens, long? atUnixMs = null)
    {
        if (totalTokens is not { } total) return previous;
        var basis = previous ?? new ContextUsage(null, null, null, null, null, null, null);
        return basis with { TotalTokens = total, AtUnixMs = atUnixMs ?? basis.AtUnixMs };
    }

    /// <summary>输入栏那一行悬浮文案；数值与 <see cref="Percent"/> 同源，不会被 UI 二次舍入。</summary>
    public static string Title(ContextUsage? usage, int windowTokens)
    {
        var used = ContextTokens(usage);
        if (used is not { } n || n <= 0) return "上下文用量：本回合尚未产生用量";
        return $"上下文：本回合 {n:N0} / {ResolveWindow(windowTokens):N0} tokens（{Percent(n, windowTokens):0}%）";
    }

    /// <summary>
    /// 会话流字数诊断（<b>不参与</b>上下文统计）。映射与 Rows 一致：
    /// <c>UserRow.Text</c> / <c>AssistantRow.Text</c> / <c>ThoughtRow.Text</c> /
    /// <c>ToolRow.Sections[].Body</c>（工具输出，含 <c>OutputSection</c>）/ 工具入参 JSON。
    /// 附件按 ChatACP 一样不计占位：图片由 agent 计入它自己的输入 token。
    /// </summary>
    public static ContextCharTally TallyChars(IEnumerable<ContextTextSample> samples)
    {
        long user = 0, assistant = 0, thought = 0, toolIn = 0, toolOut = 0;
        foreach (var sample in samples)
        {
            var len = sample.Text?.Length ?? 0;
            switch (sample.Kind)
            {
                case ContextTextKind.UserPrompt: user += len; break;
                case ContextTextKind.AssistantText: assistant += len; break;
                case ContextTextKind.Thought: thought += len; break;
                case ContextTextKind.ToolInput: toolIn += len; break;
                case ContextTextKind.ToolOutput: toolOut += len; break;
            }
        }
        return new ContextCharTally(user, assistant, thought, toolIn, toolOut);
    }

    /// <summary>
    /// 4 字符 ≈ 1 token 的粗估。<b>仅用于诊断对比</b>：ChatACP 从不用它算环，
    /// 接进输入栏就会与 ChatACP 的数字分叉（中英混排、代码、JSON 的偏差远大于展示精度）。
    /// </summary>
    public static long ApproximateTokensFromChars(long chars) => chars <= 0 ? 0 : (chars + 3) / 4;

    /// <summary>会话累计里的按模型拆分（<c>_meta.usage.modelUsage</c>）；没有任何数值时返回 null。</summary>
    private static IReadOnlyDictionary<string, ContextModelUsage>? ParseModelUsage(JsonObject? raw)
    {
        if (raw is null) return null;
        var map = new Dictionary<string, ContextModelUsage>(raw.Count, StringComparer.Ordinal);
        foreach (var (key, node) in raw)
        {
            if (Json.Obj(node) is not { } model) continue;
            var parsed = new ContextModelUsage(
                LongAny(model, "inputTokens", "input_tokens"),
                LongAny(model, "outputTokens", "output_tokens"),
                Json.LongOf(model, "totalTokens"),
                LongAny(model, "cachedReadTokens", "cache_read_input_tokens"),
                Json.LongOf(model, "cacheCreationTokens"),
                LongAny(model, "reasoningTokens", "reasoning_tokens"),
                Json.IntOf(model, "modelCalls"),
                Json.IntOf(model, "apiDurationMs"));
            if (parsed.HasAny) map[key] = parsed;
        }
        return map.Count > 0 ? map : null;
    }

    private static long? LongAny(JsonObject o, string camel, string snake) =>
        Json.LongOf(o, camel) ?? Json.LongOf(o, snake);

    /// <summary>
    /// 实时刷新的节流门（ChatACP <c>maybeUpdateLiveUsage</c> 的判定顺序）：
    /// 节点白名单 → 最小间隔 → 值去重。回合开始 <see cref="ResetForTurn"/>，
    /// 回合结束 <see cref="ObserveFinal"/> 把去重基线对齐到权威值，避免迟到的实时值再推一次。
    /// </summary>
    public sealed class LiveUsageGate
    {
        private long? _lastTotal;
        private long? _lastAtMs;

        /// <summary>新一轮开始：清空去重基线与间隔起点（ChatACP 在 send 里做同样的事）。</summary>
        public void ResetForTurn()
        {
            _lastTotal = null;
            _lastAtMs = null;
        }

        /// <summary>回合结束：把基线对齐到 prompt 结果的权威 <c>totalTokens</c>。</summary>
        public void ObserveFinal(long? totalTokens, long nowMs)
        {
            if (totalTokens is not { } total) return;
            _lastTotal = total;
            _lastAtMs = nowMs;
        }

        /// <summary>
        /// 这条通知能不能刷新环。接受时内部记账（值 + 时刻），调用方只管
        /// <see cref="MergeLive"/> + 通知 UI。
        /// </summary>
        public bool TryAccept(string? sessionUpdate, long? totalTokens, long nowMs)
        {
            if (!IsLiveUsageNode(sessionUpdate)) return false;
            if (totalTokens is not { } total) return false;
            if (_lastAtMs is { } lastAt && nowMs - lastAt < LiveUsageMinIntervalMs) return false;
            if (_lastTotal == total) return false;
            _lastTotal = total;
            _lastAtMs = nowMs;
            return true;
        }
    }
}

/// <summary>
/// 一条会话的上下文用量（ChatACP <c>TurnUsage</c> 的等价）。
/// <see cref="TotalTokens"/> / <see cref="InputTokens"/> 是<b>本回合</b>；<see cref="Session"/> 是会话累计。
/// </summary>
public sealed record ContextUsage(
    string? ModelId,
    long? InputTokens,
    long? OutputTokens,
    long? TotalTokens,
    long? CachedReadTokens,
    long? ReasoningTokens,
    ContextSessionUsage? Session,
    long? AtUnixMs = null);

/// <summary>会话累计用量（<c>_meta.usage</c>）；只进弹层，不进环。</summary>
public sealed record ContextSessionUsage(
    long? InputTokens,
    long? OutputTokens,
    long? TotalTokens,
    long? CachedReadTokens,
    long? CacheCreationTokens,
    long? ReasoningTokens,
    int? ModelCalls,
    int? ApiDurationMs,
    int? NumTurns,
    IReadOnlyDictionary<string, ContextModelUsage>? ModelUsage = null);

/// <summary>按模型拆分的累计用量（<c>_meta.usage.modelUsage[]</c>）。全部字段缺失时 <see cref="HasAny"/> 为 false。</summary>
public sealed record ContextModelUsage(
    long? InputTokens,
    long? OutputTokens,
    long? TotalTokens,
    long? CachedReadTokens,
    long? CacheCreationTokens,
    long? ReasoningTokens,
    int? ModelCalls,
    int? ApiDurationMs)
{
    public bool HasAny => InputTokens is not null || OutputTokens is not null || TotalTokens is not null ||
                          CachedReadTokens is not null || CacheCreationTokens is not null ||
                          ReasoningTokens is not null || ModelCalls is not null || ApiDurationMs is not null;
}

/// <summary>宿主算好、webview 直接用的三个数（ChatACP <c>UsageDisplay</c>）。</summary>
public readonly record struct UsageDisplay(
    long TurnUsed,
    double? TurnCacheHitRate,
    double? SessionCacheHitRate);

/// <summary>会话流正文分类，仅 <see cref="ContextBudget.TallyChars"/> 诊断用。</summary>
public enum ContextTextKind
{
    UserPrompt,
    AssistantText,
    Thought,
    ToolInput,
    ToolOutput,
}

/// <summary>一段待统计的正文（取自对应的 Rows 行）。</summary>
public readonly record struct ContextTextSample(ContextTextKind Kind, string? Text);

/// <summary>按分类累计的字符数。</summary>
public sealed record ContextCharTally(
    long UserPrompt,
    long AssistantText,
    long Thought,
    long ToolInput,
    long ToolOutput)
{
    public long Total => UserPrompt + AssistantText + Thought + ToolInput + ToolOutput;
}
