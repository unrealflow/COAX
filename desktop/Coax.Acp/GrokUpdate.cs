using System.Text.Json.Nodes;

namespace Coax.Acp;

public enum GrokUpdateKind
{
    Unknown = 0,
    AgentMessageChunk,
    AgentThoughtChunk,
    UserMessageChunk,
    ToolCall,
    ToolCallUpdate,
    Plan,
    AvailableCommandsUpdate,
    UsageUpdate,
    CurrentModeUpdate,
    ConfigOptionUpdate,
    SessionInfoUpdate,
    /// <summary>Leader 广播：这条 tool call 的交互已被别的订阅者应答（本地关闭卡片，不再回包）。</summary>
    InteractionResolved,
    /// <summary>上下文压缩完成（tokens_before / tokens_after / elapsed_ms）。摘要不在 wire 上。</summary>
    AutoCompactCompleted,
    /// <summary>压缩检查点标记（checkpoint_id / checkpoint_file）：磁盘摘要的定位锚。</summary>
    CompactionCheckpoint,
    /// <summary>子代理生命周期（<c>subagent_spawned</c> / <c>subagent_progress</c> / <c>subagent_finished</c>）。</summary>
    SubagentLifecycle,
}

/// <summary>
/// 上下文压缩事件（<c>auto_compact_completed</c> / <c>compaction_checkpoint</c>）。
/// 摘要正文不走 wire：completed 只带 token 数，checkpoint 只带文件路径，二者配对后读磁盘。
/// </summary>
public sealed record GrokCompaction(
    long? TokensBefore,
    long? TokensAfter,
    long? ElapsedMs,
    string? CheckpointId,
    string? CheckpointFile,
    JsonObject Payload);

/// <summary>工具行（ChatACP 的 toolUi 依赖 <c>_meta["x.ai/tool"]</c> 做分类，实测该字段存在）。
/// <see cref="Path"/> 是 nx <c>Lue()</c> 的结果：有它且未失败的工具行在 nx 里整行是按钮
/// （点击开文件 / Diff），没有它就退回可展开行。</summary>
public sealed record GrokToolCall(
    string? ToolCallId,
    string? Title,
    string? Kind,
    string? Status,
    string? ToolName,
    string? InputJson,
    string? Path,
    JsonObject Raw);

/// <summary>归一化后的 session/update 条目。</summary>
public sealed record GrokUpdate(
    GrokUpdateKind Kind,
    string RawKind,
    string? SessionId,
    string? Text,
    GrokToolCall? ToolCall,
    IReadOnlyList<JsonObject> Commands,
    JsonObject Payload,
    JsonObject Meta,
    GrokCompaction? Compaction = null,
    SubagentEvent? Subagent = null)
{
    public static GrokUpdate Parse(JsonObject parameters)
    {
        var sessionId = Json.StrOf(parameters, "sessionId");
        var update = Json.Obj(parameters["update"]) ?? new JsonObject();
        var meta = Json.Obj(parameters["_meta"]) ?? new JsonObject();
        var raw = Json.StrOf(update, "sessionUpdate") ?? "";

        string? text = null;
        if (Json.Obj(update["content"]) is { } content)
        {
            // content 可能是单块 {type:"text",text} 或块数组。
            if (Json.StrOf(content, "type") == "text") text = Json.StrOf(content, "text");
            else if (Json.Str(content["text"]) is { } t2) text = t2;
        }
        else if (Json.Str(update["text"]) is { } t3)
        {
            text = t3;
        }

        var commands = new List<JsonObject>();
        if (Json.Arr(update["availableCommands"]) is { } cmdArr)
        {
            foreach (var item in cmdArr)
            {
                if (item is JsonObject c) commands.Add(c);
            }
        }

        GrokToolCall? tool = null;
        if (raw is GrokProtocol.UpdateKind.ToolCall or GrokProtocol.UpdateKind.ToolCallUpdate)
        {
            // 实测形状：tool_call 的分类在 update._meta["x.ai/tool"]（name/kind/label），
            // 外层 _meta["x.ai/tool"] 是同一份来源。plan §4.1 的工具行分类依赖它。
            var toolMeta = Json.Obj(Json.Obj(update["_meta"])?["x.ai/tool"])
                ?? Json.Obj(meta["x.ai/tool"])
                ?? Json.Obj(update["tool"])
                ?? new JsonObject();
            tool = new GrokToolCall(
                Json.StrOf(update, "toolCallId"),
                Json.StrOf(update, "title"),
                Json.StrOf(update, "kind") ?? Json.StrOf(toolMeta, "kind"),
                Json.StrOf(update, "status"),
                Json.StrOf(toolMeta, "name") ?? Json.StrOf(toolMeta, "toolName") ?? Json.Str(toolMeta),
                (update["rawInput"] ?? update["input"])?.ToDisplayJson(),
                ToolPath.Of(update),
                update);
        }

        GrokCompaction? compaction = null;
        // 子代理生命周期走在会话更新通道（磁盘档案实测方法名为 `_x.ai/session/update`）：
        // 归一成事件后交给会话层，历史回放才能重建链接行与旁观条目。
        SubagentEvent? subagent = raw is "subagent_spawned" or "subagent_progress" or "subagent_finished"
            ? SubagentEvent.Parse(parameters)
            : null;
        var kind = subagent is not null ? GrokUpdateKind.SubagentLifecycle : ToKind(raw);
        if (kind is GrokUpdateKind.AutoCompactCompleted or GrokUpdateKind.CompactionCheckpoint)
        {
            compaction = new GrokCompaction(
                Json.LongOf(update, "tokens_before"),
                Json.LongOf(update, "tokens_after"),
                Json.LongOf(update, "elapsed_ms"),
                Json.StrOf(update, "checkpoint_id"),
                Json.StrOf(update, "checkpoint_file"),
                update);
        }

        return new GrokUpdate(kind, raw, sessionId, text, tool, commands, update, meta, compaction, subagent);
    }

    /// <summary>
    /// 把 <c>_x.ai/session_notification</c> 承载的压缩事件归一成更新（live 与磁盘档案的方法名不同）：
    /// Grok 协议文档标明 <c>x.ai/session_notification</c> 负责 auto-compact，落盘后
    /// <c>updates.jsonl</c> 记为 <c>_x.ai/session/update</c>。其它通知返回 null。
    /// </summary>
    public static GrokUpdate? ParseCompactionNotification(JsonObject parameters)
    {
        var update = Json.Obj(parameters["update"]) ?? new JsonObject();
        var raw = Json.StrOf(update, "sessionUpdate") ?? Json.StrOf(parameters, "sessionUpdate");
        if (raw is not (GrokProtocol.UpdateKind.AutoCompactCompleted
            or GrokProtocol.UpdateKind.CompactionCheckpoint))
            return null;
        var parsed = Parse(parameters);
        return parsed.Kind is GrokUpdateKind.AutoCompactCompleted or GrokUpdateKind.CompactionCheckpoint
            ? parsed
            : null;
    }

    public static GrokUpdateKind ToKind(string raw) => raw switch
    {
        GrokProtocol.UpdateKind.AgentMessageChunk => GrokUpdateKind.AgentMessageChunk,
        GrokProtocol.UpdateKind.AgentThoughtChunk => GrokUpdateKind.AgentThoughtChunk,
        GrokProtocol.UpdateKind.UserMessageChunk => GrokUpdateKind.UserMessageChunk,
        GrokProtocol.UpdateKind.ToolCall => GrokUpdateKind.ToolCall,
        GrokProtocol.UpdateKind.ToolCallUpdate => GrokUpdateKind.ToolCallUpdate,
        GrokProtocol.UpdateKind.Plan => GrokUpdateKind.Plan,
        GrokProtocol.UpdateKind.AvailableCommandsUpdate => GrokUpdateKind.AvailableCommandsUpdate,
        GrokProtocol.UpdateKind.UsageUpdate => GrokUpdateKind.UsageUpdate,
        GrokProtocol.UpdateKind.CurrentModeUpdate => GrokUpdateKind.CurrentModeUpdate,
        GrokProtocol.UpdateKind.ConfigOptionUpdate => GrokUpdateKind.ConfigOptionUpdate,
        GrokProtocol.UpdateKind.SessionInfoUpdate => GrokUpdateKind.SessionInfoUpdate,
        GrokProtocol.UpdateKind.AutoCompactCompleted => GrokUpdateKind.AutoCompactCompleted,
        GrokProtocol.UpdateKind.CompactionCheckpoint => GrokUpdateKind.CompactionCheckpoint,
        GrokProtocol.NotificationKind.InteractionResolved => GrokUpdateKind.InteractionResolved,
        _ => GrokUpdateKind.Unknown,
    };
}

/// <summary><c>_x.ai/session_notification</c> 的归一化形态（回合生命周期、用量、模型切换、子代理）。</summary>
public sealed record GrokSessionNotification(string Kind, string? SessionId, string? PromptId,
    string? StopReason, GrokUsage? Usage, JsonObject Payload, SubagentEvent? Subagent = null)
{
    public static GrokSessionNotification Parse(JsonObject parameters)
    {
        var sessionId = Json.StrOf(parameters, "sessionId");
        var update = Json.Obj(parameters["update"]) ?? new JsonObject();
        var kind = Json.StrOf(update, "sessionUpdate") ?? Json.StrOf(parameters, "sessionUpdate") ?? "";
        return new GrokSessionNotification(
            kind,
            sessionId,
            Json.StrOf(update, "prompt_id") ?? Json.StrOf(update, "promptId"),
            Json.StrOf(update, "stop_reason") ?? Json.StrOf(update, "stopReason"),
            GrokUsage.Parse(update["usage"]),
            parameters,
            SubagentEvent.Parse(parameters));
    }
}

/// <summary><c>_x.ai/sessions/changed</c> 的会话条目（会话列表的在线来源之一）。</summary>
public sealed record GrokLiveSession(
    string SessionId,
    string? Title,
    string? Cwd,
    string? ModelId,
    string? ReasoningEffort,
    string? Activity,
    bool Resident,
    long? LastChangeUnixMs)
{
    public static IReadOnlyList<GrokLiveSession> ParseUpserted(JsonObject parameters)
    {
        var list = new List<GrokLiveSession>();
        if (Json.Arr(parameters["upserted"]) is { } arr)
        {
            foreach (var item in arr)
            {
                if (item is not JsonObject o) continue;
                var id = Json.StrOf(o, "sessionId");
                if (string.IsNullOrEmpty(id)) continue;
                list.Add(new GrokLiveSession(
                    id!,
                    Json.StrOf(o, "title"),
                    Json.StrOf(o, "cwd"),
                    Json.StrOf(o, "modelId"),
                    Json.StrOf(o, "reasoningEffort"),
                    Json.StrOf(o, "activity"),
                    Json.BoolOf(o, "resident") ?? false,
                    Json.Long(o["lastChangeUnixMs"])));
            }
        }
        return list;
    }
}
