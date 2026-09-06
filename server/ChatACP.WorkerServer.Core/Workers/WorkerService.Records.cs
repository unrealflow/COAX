using System.Text.Json.Nodes;

namespace ChatACP.WorkerServer.Core.Workers;

// ─────────────────────────────────────────────────────────────────────────────
// 消息记录（IAgentManager.OnUpdate → WorkerMessageRecord）、tail 窗口、usage 合并、
// compact 导出（workerService.ts 230-308 / 1102-1134 / 2205-2345(update 映射) /
// 3114-3170 移植）。
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>Tail-window for the worker transcript（uiMessages.ts 逐字移植）。</summary>
internal static class UiMessages
{
    public const int MaxUiSessionMessages = 200;

    public static (List<WorkerMessageRecord> Messages, bool Truncated) Limit(List<WorkerMessageRecord> all, int limit = MaxUiSessionMessages)
    {
        if (all.Count == 0) return (all, false);
        if (limit <= 0 || all.Count <= limit) return (all, false);
        var lastUserIdx = -1;
        for (var i = all.Count - 1; i >= 0; i--)
        {
            if (all[i].Role == "user") { lastUserIdx = i; break; }
        }
        if (lastUserIdx < 0) return (all.TakeLast(limit).ToList(), true);
        // The cap trims history only. The current turn (last user and after) is
        // kept whole even past the cap.
        var tail = all.GetRange(lastUserIdx, all.Count - lastUserIdx);
        var head = all.GetRange(0, lastUserIdx);
        var keepHead = Math.Max(0, limit - tail.Count);
        var trimmedHead = keepHead == 0 ? [] : head.Count <= keepHead ? head : head.TakeLast(keepHead).ToList();
        return (trimmedHead.Concat(tail).ToList(), head.Count > trimmedHead.Count);
    }
}

public partial class WorkerService
{
    // ───────────────────────────── 文本/消息工具 ─────────────────────────────

    internal static string ExtractText(JsonNode? content)
    {
        if (content is null) return "";
        if (content is JsonValue v && v.TryGetValue<string>(out var s)) return s ?? "";
        if (content is JsonObject o && o["text"] is JsonValue tv && tv.TryGetValue<string>(out var t)) return t ?? "";
        if (content is JsonArray arr)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var n in arr) sb.Append(ExtractText(n));
            return sb.ToString();
        }
        return "";
    }

    internal static string? ExtractUpdateString(JsonObject update, params string[] keys)
    {
        foreach (var k in keys)
            if (update[k] is JsonValue v && v.TryGetValue<string>(out var s)) return s;
        return null;
    }

    internal static string NormalizeToolStatus(string? status)
    {
        var s = (status ?? "").ToLowerInvariant();
        return s switch
        {
            "" or "in_progress" or "running" or "pending" => "running",
            "completed" or "complete" or "success" or "ok" => "completed",
            "failed" or "error" or "cancelled" or "canceled" => "failed",
            _ => s,
        };
    }

    /// <summary>MCP tool transcript strips thoughts by default.</summary>
    private static List<WorkerMessageRecord> ForToolTranscript(List<WorkerMessageRecord> messages, bool? includeThoughts) =>
        includeThoughts == true ? messages : messages.Where(m => m.Kind != "thought").ToList();

    /// <summary>Join all assistant reply segments into one text（joinAssistantText 移植）。</summary>
    internal static string? JoinAssistantText(List<WorkerMessageRecord> messages)
    {
        var joined = string.Join("",
            messages.Where(m => m.Role == "assistant" && m.Kind != "thought").Select(m => m.Text));
        return joined.Length > 0 ? joined : null;
    }

    /// <summary>Timeout snapshot: only the newest complete assistant message.</summary>
    internal static List<WorkerMessageRecord> NewestAssistantMessage(List<WorkerMessageRecord> messages)
    {
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            var m = messages[i];
            if (m.Role == "assistant" && m.Kind != "thought" && m.Text.Length > 0) return [m];
        }
        return [];
    }

    /// <summary>Records after the last user message — the latest turn window.</summary>
    internal static List<WorkerMessageRecord> LatestTurnMessages(List<WorkerMessageRecord> messages)
    {
        var start = 0;
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            if (messages[i].Role == "user") { start = i + 1; break; }
        }
        return messages.Skip(start).ToList();
    }

    internal static string? LatestTurnAssistantText(List<WorkerMessageRecord> messages) =>
        JoinAssistantText(LatestTurnMessages(messages));

    private void BumpMessagesRevision(WorkerSession sess)
    {
        sess.MessagesRevision++;
    }

    // ───────────────────────────── OnUpdate 映射 ─────────────────────────────

    /// <summary>
    /// IAgentManager.OnUpdate 原始 session/update params → WorkerMessageRecord
    /// （message/thought 流式 upsert、tool_call id → id、tool_call_update 合并
    /// status/detailSections、plan 行、_meta.totalTokens 里程碑合并）。
    /// </summary>
    private void HandleUpdate(WorkerSlot slot, WorkerSession sess, AgentUpdateEvent ev)
    {
        // generation/finished 守卫：cancel/stop 之后到达的事件直接丢弃。
        lock (_stateLock)
        {
            if (sess.Generation != sess.TurnGeneration) return;
            if (!sess.Busy && !sess.Replaying) return;
        }
        var update = ev.Params["update"] as JsonObject;
        if (update is null) return;
        var kind = ExtractUpdateString(update, "sessionUpdate", "session_update") ?? "";

        switch (kind)
        {
            case "agent_message_chunk":
                HandleTextChunk(slot, sess, update, isThought: false);
                break;
            case "agent_thought_chunk":
                HandleTextChunk(slot, sess, update, isThought: true);
                break;
            case "tool_call":
            case "tool_call_update":
                HandleToolCall(slot, sess, update);
                break;
            case "plan":
                HandlePlan(slot, sess, update);
                break;
            case "user_message_chunk":
                if (sess.Replaying) HandleReplayUserChunk(slot, sess, update);
                break;
            case "available_commands_update":
                HandleAvailableCommands(sess, update);
                break;
        }

        // usage 里程碑（_meta.totalTokens 变化合并，camel/snake 双形态）。
        var meta = ev.Params["_meta"] as JsonObject ?? ev.Params["meta"] as JsonObject;
        var live = MetaParse.ParsePromptMeta(meta);
        if (live?.TotalTokens is { } total)
        {
            lock (_stateLock)
            {
                if (sess.Usage is null || sess.Usage.TotalTokens != total)
                {
                    sess.Usage = new TurnUsage
                    {
                        TotalTokens = total,
                        InputTokens = sess.Usage?.InputTokens,
                        OutputTokens = sess.Usage?.OutputTokens,
                        CacheReadTokens = sess.Usage?.CacheReadTokens,
                        CacheWriteTokens = sess.Usage?.CacheWriteTokens,
                    };
                }
            }
        }
    }

    /// <summary>
    /// available_commands_update 捕获（agent 斜杠命令）：存会话，随快照下发 composer
    /// 内联命令面板。空数组 = agent 撤销（清空）；字段缺省保持原值。
    /// </summary>
    private void HandleAvailableCommands(WorkerSession sess, JsonObject update)
    {
        if (update["availableCommands"] is not JsonArray arr && update["available_commands"] is not JsonArray)
            return;
        var raw = (JsonArray?)update["availableCommands"] ?? (JsonArray?)update["available_commands"];
        var list = new List<AgentCommandInfo>();
        foreach (var n in raw!)
        {
            if (n is not JsonObject o) continue;
            var name = ExtractUpdateString(o, "name") ?? "";
            if (name.Length == 0) continue;
            list.Add(new AgentCommandInfo
            {
                Name = name,
                Description = ExtractUpdateString(o, "description"),
            });
        }
        lock (_stateLock)
        {
            sess.AvailableCommands = list;
        }
    }

    private void HandleTextChunk(WorkerSlot slot, WorkerSession sess, JsonObject update, bool isThought)
    {
        var t = ExtractText(update["content"]);
        if (t.Length == 0) return;
        WorkerMessageRecord record;
        lock (_stateLock)
        {
            if (isThought)
            {
                // Segment-opening whitespace dropped: a blank thought segment would
                // render as an empty collapsed Thinking node.
                if (sess.StreamThoughtId is null && t.Trim().Length == 0) return;
                sess.StreamMessageId = null;
                var tail = sess.Messages.Count > 0 ? sess.Messages[^1] : null;
                var thought =
                    sess.StreamThoughtId is not null && tail is { Kind: "thought" } && tail.Id == sess.StreamThoughtId
                        ? tail
                        : sess.Messages.FirstOrDefault(m => m.Id == sess.StreamThoughtId);
                if (thought is null)
                {
                    thought = new WorkerMessageRecord
                    {
                        Id = NewId("th"),
                        Role = "system",
                        Text = "",
                        Kind = "thought",
                        Source = "system",
                    };
                    sess.Messages.Add(thought);
                    BumpMessagesRevision(sess);
                    sess.StreamThoughtId = thought.Id;
                }
                thought.Text += t;
                record = thought;
            }
            else
            {
                if (sess.StreamMessageId is null && t.Trim().Length == 0) return;
                sess.StreamThoughtId = null;
                var tail = sess.Messages.Count > 0 ? sess.Messages[^1] : null;
                var message =
                    sess.StreamMessageId is not null && tail is { Kind: "message" } && tail.Id == sess.StreamMessageId
                        ? tail
                        : sess.Messages.FirstOrDefault(m => m.Id == sess.StreamMessageId);
                if (message is null)
                {
                    message = new WorkerMessageRecord
                    {
                        Id = NewId("a"),
                        Role = "assistant",
                        Text = "",
                        Kind = "message",
                    };
                    sess.Messages.Add(message);
                    BumpMessagesRevision(sess);
                    sess.StreamMessageId = message.Id;
                }
                message.Text += t;
                record = message;
            }
            BumpMessagesRevision(sess);
        }
        _sink.WorkerChunk(slot.WorkspaceId, slot.WorkerId, sess.LocalId, record, sess.MessagesRevision);
    }

    private void HandleToolCall(WorkerSlot slot, WorkerSession sess, JsonObject update)
    {
        var label = ExtractUpdateString(update, "title", "label", "name") ?? "tool";
        var status = NormalizeToolStatus(ExtractUpdateString(update, "status") ?? "running");
        var toolKind = ExtractUpdateString(update, "kind", "toolKind");
        var actionPath = ExtractUpdateString(update, "path", "locations0path");
        var detail = ExtractUpdateString(update, "detail");
        var sections = new List<WorkerMessageDetailSection>();
        if (update["detailSections"] is JsonArray dsa)
        {
            foreach (var n in dsa)
            {
                if (n is JsonObject so)
                {
                    var sec = new WorkerMessageDetailSection
                    {
                        Kind = ExtractUpdateString(so, "kind"),
                        Label = ExtractUpdateString(so, "label", "title"),
                        Body = ExtractUpdateString(so, "body", "content", "text"),
                    };
                    // agent 自带结构化字段行时透传（ChatACP ToolDetailField 同形）
                    if (so["fields"] is JsonArray fa)
                    {
                        var fields = new List<ToolDetailFieldInfo>();
                        foreach (var f in fa)
                        {
                            if (f is not JsonObject fo) continue;
                            var fkey = ExtractUpdateString(fo, "key", "name") ?? "";
                            if (fkey.Length == 0) continue;
                            fields.Add(new ToolDetailFieldInfo
                            {
                                Key = fkey,
                                Value = ExtractUpdateString(fo, "value", "text") ?? "",
                                Mono = fo["mono"] is JsonValue mv && mv.TryGetValue<bool>(out var mb) && mb,
                            });
                        }
                        if (fields.Count > 0) sec.Fields = fields;
                    }
                    sections.Add(sec);
                }
            }
        }
        // agent 未携带结构化 sections → 本地构建（ChatACP buildToolDetailSections 移植）：
        // rawInput → Input 字段行；locations → Locations；content[] → Content/Diff/Terminal；
        // rawOutput → 人类优先剥离（returnDisplay/stdout/exitCode/FileContent/残余浅字段）。
        // 面板展开显示 key-value 行而非原始 JSON。
        if (sections.Count == 0)
        {
            try { sections.AddRange(ToolDetailSections.Build(update, toolKind)); }
            catch { /* 构建失败不吞工具行本身 */ }
        }
        var toolId = ExtractUpdateString(update, "toolCallId", "id", "callId") ?? NewId("t");
        WorkerMessageRecord record;
        lock (_stateLock)
        {
            sess.StreamMessageId = null;
            sess.StreamThoughtId = null;
            WorkerMessageRecord? existing = null;
            for (var i = sess.Messages.Count - 1; i >= 0; i--)
            {
                var m = sess.Messages[i];
                if (m.Id == toolId && m.Kind == "tool") { existing = m; break; }
            }
            if (existing is not null)
            {
                existing.Status = status;
                if (toolKind is not null && toolKind != "other") existing.ToolKind = toolKind;
                if (detail is not null) existing.Detail = detail;
                if (sections.Count > 0)
                {
                    // rawInput 只随首个 tool_call 到达：后续 update 重建 sections 时
                    // 保留已捕获的 Input 段（ChatACP 同语义：Input+Diff+Content 共存）。
                    var prevInput = existing.DetailSections?.FirstOrDefault(s => s.Kind == "input");
                    if (prevInput is not null && !sections.Any(s => s.Kind == "input"))
                        sections.Insert(0, prevInput);
                    existing.DetailSections = sections;
                    existing.Detail = string.Join("\n", sections.Select(s => s.Body ?? ""));
                }
                if (actionPath is not null) existing.Path = actionPath;
                // Updates often omit the title — never overwrite a good label with a generic one.
                if (label != "tool") existing.Label = label;
                record = existing;
            }
            else
            {
                record = new WorkerMessageRecord
                {
                    Id = toolId,
                    Role = "system",
                    Text = "",
                    Kind = "tool",
                    Label = label,
                    Status = status,
                    ToolKind = toolKind is not null && toolKind != "other" ? toolKind : null,
                    Detail = detail,
                    Path = actionPath,
                    Source = "system",
                };
                if (sections.Count > 0)
                {
                    record.DetailSections = sections;
                    record.Detail = string.Join("\n", sections.Select(s => s.Body ?? ""));
                }
                sess.Messages.Add(record);
            }
            BumpMessagesRevision(sess);
        }
        _sink.WorkerChunk(slot.WorkspaceId, slot.WorkerId, sess.LocalId, record, sess.MessagesRevision);
    }

    private void HandlePlan(WorkerSlot slot, WorkerSession sess, JsonObject update)
    {
        var lines = new List<string>();
        if (update["entries"] is JsonArray arr)
        {
            foreach (var n in arr)
            {
                if (n is not JsonObject e) continue;
                var status = ExtractUpdateString(e, "status", "priority") ?? "";
                var content = ExtractUpdateString(e, "content", "text", "title") ?? "";
                lines.Add(string.IsNullOrEmpty(status) ? content : $"[{status}] {content}");
            }
        }
        var planText = string.Join("\n", lines);
        WorkerMessageRecord record;
        lock (_stateLock)
        {
            var existing = sess.Messages.FirstOrDefault(m => m.Kind == "plan" && m.Id == "plan");
            if (existing is null)
            {
                existing = new WorkerMessageRecord
                {
                    Id = "plan",
                    Role = "system",
                    Text = planText,
                    Kind = "plan",
                    Source = "system",
                };
                sess.Messages.Add(existing);
            }
            else
            {
                existing.Text = planText;
            }
            // plan 更新到达 → 视为待审批（approve/reject/edit）；已有审批结果（approved/
            // rejected/edited）则保留原状态，仅刷新文本。
            if (existing.Status is null or "requested" or "pending")
            {
                existing.Status = "requested";
                RecordPlanApprovalRequest(slot, sess, planText);
            }
            record = existing;
            BumpMessagesRevision(sess);
        }
        _sink.WorkerChunk(slot.WorkspaceId, slot.WorkerId, sess.LocalId, record, sess.MessagesRevision);
    }

    /// <summary>
    /// plan 事件 → plan/requested pending（§A2 审批闭环）。无面板连接时直接 deny：
    /// 不挂 pending，plan 状态落 rejected，审批权交给下一条面板消息。
    /// </summary>
    private void RecordPlanApprovalRequest(WorkerSlot slot, WorkerSession sess, string planText)
    {
        var planMsg = sess.Messages.FirstOrDefault(m => m.Kind == "plan" && m.Id == "plan");
        if (!HasAnyClient())
        {
            if (planMsg is not null) planMsg.Status = "rejected";
            return;
        }
        // 同一会话同一 plan 只挂一个 pending（新 plan 更新复用 requestId 刷新文本）。
        PendingPlanEntry? active = null;
        lock (_stateLock)
        {
            foreach (var p in _pendingPlans.Values)
            {
                if (p.Info.WorkerId == slot.WorkerId && p.Info.LocalId == sess.LocalId)
                {
                    active = p;
                    break;
                }
            }
        }
        if (active is not null)
        {
            active.Info.PlanText = planText;
            _sink.PlanRequested(slot.WorkspaceId, active.Info);
            return;
        }
        var requestId = NewId("plan");
        var info = new PendingPlanInfo
        {
            WorkspaceId = slot.WorkspaceId,
            WorkerId = slot.WorkerId,
            LocalId = sess.LocalId,
            RequestId = requestId,
            PlanText = planText,
        };
        lock (_stateLock) _pendingPlans[requestId] = new PendingPlanEntry
        {
            Info = info,
            Tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        _sink.PlanRequested(slot.WorkspaceId, info);
    }

    private void HandleReplayUserChunk(WorkerSlot slot, WorkerSession sess, JsonObject update)
    {
        var t = ExtractText(update["content"]).Trim();
        if (t.Length == 0) return;
        WorkerMessageRecord record;
        lock (_stateLock)
        {
            var last = sess.Messages.Count > 0 ? sess.Messages[^1] : null;
            if (last is { Role: "user" } && last.Id.StartsWith("ru", StringComparison.Ordinal))
            {
                last.Text += t;
                record = last;
            }
            else
            {
                record = new WorkerMessageRecord
                {
                    Id = $"ru{sess.Messages.Count}",
                    Role = "user",
                    Text = t,
                    Source = "system",
                };
                sess.Messages.Add(record);
            }
            BumpMessagesRevision(sess);
        }
        _sink.WorkerChunk(slot.WorkspaceId, slot.WorkerId, sess.LocalId, record, sess.MessagesRevision);
    }

    // ───────────────────────────── compact 导出 ─────────────────────────────

    /// <summary>
    /// Normalize an inline message body for the compact session export: CRLF→LF,
    /// strip per-line trailing whitespace, collapse 2+ blank lines into one,
    /// trim leading/trailing blank lines（compactBody 移植）。
    /// </summary>
    internal static string CompactBody(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n')
            .Select(line => line.TrimEnd(' ', '\t'));
        var joined = string.Join("\n", lines);
        while (joined.Contains("\n\n\n"))
            joined = joined.Replace("\n\n\n", "\n\n");
        return joined.Trim('\n');
    }

    /// <summary>Filesystem-safe, fixed-width UTC stamp（dutyExportStamp 移植）。</summary>
    internal static string DutyExportStamp(long ms)
    {
        var iso = DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        return iso.Replace(":", "-").Replace(".", "-").Replace("T", "-");
    }

    /// <summary>
    /// Compact session markdown（buildCompactWorkerSessionMarkdown 268-308 逐字移植；
    /// server 模式文件名带 -sv- 段）。
    /// </summary>
    internal static string BuildCompactWorkerSessionMarkdown(
        string duty, string workerId, string agentName, string status, string? lastError,
        string? modelId, long exportedAt, IReadOnlyList<WorkerWriteRecord>? writtenFiles,
        IReadOnlyList<WorkerMessageRecord> messages)
    {
        var lines = new List<string>
        {
            $"# ChatACP Worker Session — {WorkerDuty.GetPreset(duty).Label}",
            "",
            $"- duty: {duty}",
            $"- workerId: {workerId}",
            $"- agentName: {agentName}",
            $"- status: {status}",
            $"- modelId: {modelId ?? "unknown"}",
            $"- exportedAt: {DateTimeOffset.FromUnixTimeMilliseconds(exportedAt).UtcDateTime:yyyy-MM-ddTHH:mm:ss.fffZ}",
        };
        var rounds = new List<(string UserText, List<string> AssistantSegments)>();
        (string UserText, List<string> AssistantSegments)? current = null;
        foreach (var m in messages)
        {
            if (m.Role == "user")
            {
                current = (m.Text, []);
                rounds.Add(current.Value);
            }
            else if (m.Role == "assistant" && m.Kind != "thought" && m.Text.Length > 0 && current is not null)
            {
                current.Value.AssistantSegments.Add(m.Text);
            }
        }
        lines.Add($"- turns: {rounds.Count}");
        if (lastError is not null) lines.Add($"- lastError: {lastError}");
        if (writtenFiles is { Count: > 0 })
        {
            lines.Add("");
            lines.Add("## Written files");
            foreach (var w in writtenFiles) lines.Add($"- {w.Path}");
        }
        foreach (var round in rounds)
        {
            // No separator means composed === pure duty inject (empty user prompt).
            var hasBody = round.UserText.Contains("\n\n---\n\n", StringComparison.Ordinal);
            var userText = hasBody ? CompactBody(WorkerDuty.StripDutyInjectPrefix(round.UserText)) : "(empty prompt)";
            lines.Add("");
            lines.Add("## User");
            lines.Add("");
            lines.Add(userText);
            if (round.AssistantSegments.Count > 0)
            {
                lines.Add("");
                lines.Add("## Assistant");
                lines.Add("");
                lines.Add(CompactBody(string.Join("\n", round.AssistantSegments)));
            }
        }
        return string.Join("\n", lines) + "\n";
    }

    /// <summary>
    /// Write the compact session markdown to &lt;workspace&gt;/.vscode/workers/
    /// &lt;duty&gt;-sv-&lt;stamp&gt;.md after a completed turn. Keep newest 5 per duty
    /// counting **only** -sv- files（两版互不越界，§6.8）。Best-effort。
    /// </summary>
    private (string Path, long ExportedAt)? ExportCompactSession(WorkerSlot slot, WorkerSession sess)
    {
        try
        {
            var root = slot.WorkspacePath;
            if (string.IsNullOrWhiteSpace(root)) return null;
            var dir = Path.Combine(root, ".vscode", "workers");
            Directory.CreateDirectory(dir);
            string status;
            string? lastError;
            List<WorkerMessageRecord> messages;
            List<WorkerWriteRecord> writtenFiles;
            lock (_stateLock)
            {
                status = sess.Status;
                lastError = sess.LastError ?? slot.LastError;
                messages = sess.Messages.ToList();
                writtenFiles = [.. slot.WrittenFiles];
            }
            var modelId = CurrentModelId(sess) ?? slot.PreferredModelId;
            var exportedAt = Now;
            var exportPath = Path.Combine(dir, $"{slot.Duty}-sv-{DutyExportStamp(exportedAt)}.md");
            while (File.Exists(exportPath))
            {
                exportedAt += 1; // 毫秒冲突 +1ms 到唯一
                exportPath = Path.Combine(dir, $"{slot.Duty}-sv-{DutyExportStamp(exportedAt)}.md");
            }
            var md = BuildCompactWorkerSessionMarkdown(slot.Duty, slot.WorkerId, slot.AgentName,
                status, lastError, modelId, exportedAt, writtenFiles, messages);
            File.WriteAllText(exportPath, md);
            PruneDutyExports(dir, slot.Duty);
            lock (_stateLock) sess.LastExport = (exportPath, exportedAt);
            return (exportPath, exportedAt);
        }
        catch (Exception err)
        {
            _sink.Log("warn", $"[workers] compact session export failed: {err.Message}");
            return null;
        }
    }

    /// <summary>
    /// Keep only the newest MaxDutyExports export files for one duty — server
    /// 版只数 -sv- 文件（插件侧 prune 忽略 -sv-，两版互不越界）。
    /// </summary>
    private static void PruneDutyExports(string dir, string duty)
    {
        try
        {
            var prefix = $"{duty}-sv-";
            var names = Directory.GetFiles(dir, $"{duty}-sv-*.md")
                .Select(Path.GetFileName)
                .Where(n => n is not null && n.StartsWith(prefix, StringComparison.Ordinal))
                .OrderBy(n => n, StringComparer.Ordinal) // oldest first (fixed-width stamp)
                .ToList();
            var staleCount = names.Count - MaxDutyExports;
            for (var i = 0; i < Math.Max(0, staleCount); i++)
            {
                try { File.Delete(Path.Combine(dir, names[i]!)); } catch { /* ignore */ }
            }
        }
        catch
        {
            // best-effort prune
        }
    }
}
