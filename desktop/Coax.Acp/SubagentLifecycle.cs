using System.Globalization;
using System.Text.Json.Nodes;

namespace Coax.Acp;

/// <summary>
/// 子代理生命周期通知（Grok 的 <c>SubagentSpawned</c> / <c>SubagentProgress</c> /
/// <c>SubagentFinished</c>，走 <c>_x.ai/session_notification</c> 的父会话通道）。
/// <para>
/// 子代理不是工具调用：ACP 的 tool_call 流里没有它，客户端必须按这三条通知建立 /
/// 推进 / 结束同一条子代理行。字段名与 Grok 的 wire 结构一致（snake_case）。
/// </para>
/// </summary>
public enum SubagentEventKind
{
    Unknown = 0,
    Spawned,
    Progress,
    Finished,
}

/// <summary>一条子代理通知的归一化形态；<see cref="Description"/> 只在 spawn 通知里出现。</summary>
public sealed record SubagentEvent(
    SubagentEventKind Kind,
    string SubagentId,
    string? AttemptId,
    long? EventSeq,
    string? ParentSessionId,
    string? ChildSessionId,
    string? SubagentType,
    string? Description,
    string? Status,
    string? Error,
    long DurationMs,
    int TurnCount,
    int ToolCallCount,
    long TokensUsed,
    IReadOnlyList<string> ToolsUsed,
    string? Output = null)
{
    /// <summary>
    /// 从 <c>_x.ai/session_notification</c> 的 params 解析；不是子代理事件时返回 null。
    /// </summary>
    public static SubagentEvent? Parse(JsonObject parameters)
    {
        var update = Json.Obj(parameters["update"]);
        if (update is null) return null;
        var kind = Json.StrOf(update, "sessionUpdate") switch
        {
            "subagent_spawned" => SubagentEventKind.Spawned,
            "subagent_progress" => SubagentEventKind.Progress,
            "subagent_finished" => SubagentEventKind.Finished,
            _ => SubagentEventKind.Unknown,
        };
        if (kind == SubagentEventKind.Unknown) return null;

        var id = Json.StrOf(update, "subagent_id") ?? Json.StrOf(update, "subagentId") ?? "";
        var tools = new List<string>(4);
        if (kind == SubagentEventKind.Progress && Json.Arr(update["tools_used"]) is { } used)
        {
            foreach (var item in used)
            {
                if (Json.Str(item) is { Length: > 0 } name) tools.Add(name);
            }
        }

        return new SubagentEvent(
            kind,
            id,
            Json.StrOf(update, "attempt_id") ?? Json.StrOf(update, "attemptId"),
            EventSeqOf(parameters),
            Json.StrOf(update, "parent_session_id") ?? Json.StrOf(update, "parentSessionId"),
            Json.StrOf(update, "child_session_id") ?? Json.StrOf(update, "childSessionId"),
            Json.StrOf(update, "subagent_type") ?? Json.StrOf(update, "subagentType"),
            Json.StrOf(update, "description"),
            Json.StrOf(update, "status"),
            Json.StrOf(update, "error"),
            DurationOf(update),
            (Json.IntOf(update, "turn_count") ?? Json.IntOf(update, "turnCount") ??
                Json.IntOf(update, "turns") ?? 0),
            (Json.IntOf(update, "tool_call_count") ?? Json.IntOf(update, "toolCallCount") ??
                Json.IntOf(update, "tool_calls") ?? 0),
            Json.LongOf(update, "tokens_used") ?? Json.LongOf(update, "tokensUsed") ?? 0,
            tools,
            // 完成通知里的最终结论：ChatACP 把它作为卡片的 Result 段（Grok 的 output 字段）。
            Json.StrOf(update, "output") ?? Json.StrOf(update, "result"));
    }

    private static long DurationOf(JsonObject update) =>
        Json.LongOf(update, "duration_ms") ?? Json.LongOf(update, "durationMs") ?? 0;

    /// <summary>
    /// 通知的单调序号：Grok 的 <c>_meta.eventId</c>（格式 <c>"{sessionId}-{counter}"</c>）。
    /// 缺省时退回 <c>_meta.event_seq</c> / <c>update.sequence</c>；都没有则不参与去重。
    /// </summary>
    private static long? EventSeqOf(JsonObject parameters)
    {
        var meta = Json.Obj(parameters["_meta"]) ?? Json.Obj(Json.Obj(parameters["params"])?["_meta"]);
        if (meta is not null)
        {
            if ((Json.LongOf(meta, "event_seq") ?? Json.LongOf(meta, "eventSeq")) is { } direct)
                return direct;
            if (Json.StrOf(meta, "eventId") is { Length: > 0 } eventId)
            {
                var dash = eventId.LastIndexOf('-');
                if (dash >= 0 && long.TryParse(eventId[(dash + 1)..], out var seq)) return seq;
            }
        }
        var update = Json.Obj(parameters["update"]);
        return update is null
            ? null
            : Json.LongOf(update, "sequence") ?? Json.LongOf(update, "event_seq");
    }

    /// <summary>进度通知里的活动词：Grok 从子会话工具轨迹取当前工具；这里用最新一个工具名。</summary>
    public string? Activity => Kind == SubagentEventKind.Progress && ToolsUsed.Count > 0
        ? ToolsUsed[^1]
        : null;
}

/// <summary>
/// 子代理行的文案与时长格式（Grok <c>subagent.rs</c> 的单行 BlockOutput：
/// running / completed / failed / cancelled 四种动词 + 引号描述）。
/// 纯字符串逻辑，桌面行模型与单测共用。
/// </summary>
public static class SubagentLifecycle
{
    /// <summary>运行中：<c>子代理运行中："描述" · 活动</c>。</summary>
    public static string RunningTitle(string? description, string? activity)
    {
        var line = $"子代理运行中：{Quote(description)}";
        return string.IsNullOrWhiteSpace(activity) ? line : $"{line} · {activity}";
    }

    /// <summary>结束：按 <paramref name="status"/> 取 completed / failed / cancelled 文案。</summary>
    public static string FinishedTitle(string? status, long durationMs, string? description, string? error)
    {
        var elapsed = FormatDuration(durationMs);
        var desc = Quote(description);
        return status switch
        {
            "completed" => $"子代理完成（{elapsed}）：{desc}",
            "cancelled" or "canceled" => $"子代理已取消（{elapsed}）：{desc}",
            "failed" => string.IsNullOrWhiteSpace(error)
                ? $"子代理失败（{elapsed}）：{desc}"
                : $"子代理失败（{elapsed}，{error}）：{desc}",
            _ => $"子代理结束（{elapsed}）：{desc}",
        };
    }

    /// <summary>
    /// Grok 的 <c>format_duration</c>（xai-grok-pager-render/src/util.rs:89-105）：
    /// 不足 10 秒保留一位小数（<c>0.5s</c> / <c>5.2s</c>），不足 1 分钟取整秒（<c>12s</c>），
    /// 再往上按 <c>2m5s</c> / <c>1h2m</c> 折叠，秒 / 分后缀始终保留。
    /// </summary>
    public static string FormatDuration(long milliseconds)
    {
        var totalSeconds = Math.Max(0, milliseconds) / 1000;
        if (totalSeconds < 10)
        {
            return (Math.Max(0, milliseconds) / 1000.0)
                .ToString("0.0", CultureInfo.InvariantCulture) + "s";
        }
        if (totalSeconds < 60) return totalSeconds.ToString(CultureInfo.InvariantCulture) + "s";
        var minutes = totalSeconds / 60;
        var seconds = totalSeconds % 60;
        if (minutes < 60) return $"{minutes}m{seconds}s";
        return $"{minutes / 60}h{minutes % 60}m";
    }

    private static string Quote(string? description) =>
        string.IsNullOrWhiteSpace(description) ? "\"\"" : $"\"{description}\"";
}
