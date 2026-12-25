using System.Globalization;
using System.Text;

namespace Coax.Acp;

/// <summary>子代理时间线的条目种类（对齐 ChatACP child listener 的 timeline）。</summary>
public enum SubagentTimelineKind
{
    Input = 0,
    Thought = 1,
    Message = 2,
    Tool = 3,
}

/// <summary>
/// 时间线的一条：连续同类分片合并进同一条，工具按 toolCallId 原位更新。
/// 正文只在发布时物化（<see cref="Text"/>），分片累积期间不复制整段。
/// </summary>
public sealed class SubagentTimelineEntry
{
    private readonly StringBuilder _text = new();
    private bool _truncated;

    internal SubagentTimelineEntry(SubagentTimelineKind kind) => Kind = kind;

    public SubagentTimelineKind Kind { get; }

    /// <summary>工具条目：toolCallId（没有显式 id 时按到达序号兜底）。</summary>
    public string Id { get; internal set; } = "";

    /// <summary>
    /// 这条工具调用的合并帧（首帧 rawInput + 末帧 content / title / status）。
    /// 旁观会话流按它与主 Chat / worker 面板共用同一套工具行投影；缺失时退回 Label / Detail。
    /// </summary>
    public GrokToolCall? Call { get; internal set; }

    public string Label { get; internal set; } = "";

    /// <summary>工具种类原样（<c>read</c> / <c>search</c> / <c>execute</c> …），行模板按它取图标与折叠档。</summary>
    public string ToolKind { get; internal set; } = "";

    /// <summary>工具状态原样（<c>in_progress</c> / <c>completed</c> …），由行模板翻译。</summary>
    public string Status { get; internal set; } = "";

    public string Detail { get; internal set; } = "";

    public string Text => _text.ToString();

    internal bool Append(string chunk, int maxChars)
    {
        if (chunk.Length == 0) return false;
        if (_truncated) return false;
        var room = maxChars - _text.Length;
        if (room <= 0)
        {
            _truncated = true;
            _text.Append(SubagentTimelineModel.TruncatedMarker);
            return true;
        }
        if (chunk.Length <= room)
        {
            _text.Append(chunk);
            return true;
        }
        _text.Append(chunk, 0, room);
        _truncated = true;
        _text.Append(SubagentTimelineModel.TruncatedMarker);
        return true;
    }
}

/// <summary>旁观条目的一条消息（工作台按 <c>WorkerMessageRecord</c> 映射后交给会话流模板）。</summary>
public sealed record SubagentSpectatorMessage(
    string Id,
    string Role,
    string? Kind,
    string Text,
    string? Label = null,
    string? Status = null,
    string? Detail = null,
    string? ToolKind = null);

/// <summary>
/// 子代理时间线（C1）：子会话的输入 / 思考 / 正文 / 工具分片按真实到达顺序累积，
/// 供工作台的「旁观」会话渲染。正文按段计上界，条目数也有上界，长回合不常驻无界内存。
/// </summary>
public sealed class SubagentTimelineModel
{
    /// <summary>单段流式正文的字符上限（与工具详情段同一预算来源）。</summary>
    public const int MaxTextChars = SessionMemoryBudget.ToolBodyChars;

    /// <summary>旁观消息单条上限（对齐 ChatACP 的 50 000）。</summary>
    public const int MaxMessageChars = 50_000;

    /// <summary>子工具条数上限（超出只保留先到的，避免常驻无界增长）。</summary>
    public const int MaxTools = 128;

    /// <summary>时间线条目上限（纯文本块与工具混排的总上界）。</summary>
    public const int MaxEntries = 200;

    /// <summary>旁观消息条数上限（对齐 ChatACP；超限只丢历史，当前回合保留完整）。</summary>
    public const int MaxMessages = 200;

    /// <summary>子工具行里路径 / 说明的截断长度（对齐 ChatACP 的 200 字符）。</summary>
    public const int MaxToolDetailChars = 200;

    /// <summary>正文超限时追加一次的标记。</summary>
    public const string TruncatedMarker = "\n\n…（已截断：超过子代理正文上限）";

    private readonly List<SubagentTimelineEntry> _timeline = [];
    private int _toolCount;
    private string _progress = "";
    private string _result = "";

    /// <summary>子代理的原始任务描述（spawn 通知 / spawn 工具帧里的 description）。</summary>
    public string Description { get; private set; } = "";

    /// <summary>子代理类型（general-purpose / explore …）。</summary>
    public string SubagentType { get; set; } = "";

    public IReadOnlyList<SubagentTimelineEntry> Timeline => _timeline;

    /// <summary>生命周期计数的一行摘要（进度段）。</summary>
    public string Progress => _progress;

    /// <summary>完成通知里的最终结论。</summary>
    public string Result => _result;

    /// <summary>每次内容变化自增；工作台按它决定要不要重建旁观快照。</summary>
    public int Revision { get; private set; }

    public bool AppendInput(string? chunk) => AppendText(SubagentTimelineKind.Input, chunk);

    /// <summary>补写 / 修正描述；有变化才自增 <see cref="Revision"/>，旁观列表标签随之重建。</summary>
    public bool SetDescription(string? text)
    {
        var trimmed = (text ?? "").Trim();
        if (trimmed.Length == 0 || string.Equals(trimmed, Description, StringComparison.Ordinal)) return false;
        Description = trimmed;
        Revision++;
        return true;
    }

    public bool AppendThought(string? chunk) => AppendText(SubagentTimelineKind.Thought, chunk);

    public bool AppendMessage(string? chunk) => AppendText(SubagentTimelineKind.Message, chunk);

    private bool AppendText(SubagentTimelineKind kind, string? chunk)
    {
        if (string.IsNullOrEmpty(chunk)) return false;
        // 连续同类分片合并进同一条；切换种类才开新条，保住真实交错顺序。
        var last = _timeline.Count > 0 ? _timeline[^1] : null;
        SubagentTimelineEntry entry;
        if (last is not null && last.Kind == kind)
        {
            entry = last;
        }
        else
        {
            if (_timeline.Count >= MaxEntries) return false;
            entry = new SubagentTimelineEntry(kind);
            _timeline.Add(entry);
        }
        if (!entry.Append(chunk, MaxTextChars)) return false;
        Revision++;
        return true;
    }

    /// <summary>子工具的 tool_call / tool_call_update：按 toolCallId 原位更新，位置保持到达顺序。</summary>
    public bool UpsertTool(GrokToolCall? call)
    {
        if (call is null) return false;
        var id = call.ToolCallId is { Length: > 0 } explicitId
            ? explicitId
            : "tool_" + (_toolCount + 1).ToString(CultureInfo.InvariantCulture);
        // 空标签 / 空状态是 tool_call_update 的常态：合并时保留先前值，不能拿兜底串覆盖。
        var label = call.ToolName ?? call.Title ?? "";
        var toolKind = call.Kind ?? "";
        var status = call.Status ?? "";
        var detail = DetailOf(call.Path);
        var index = _timeline.FindIndex(e =>
            e.Kind == SubagentTimelineKind.Tool && string.Equals(e.Id, id, StringComparison.Ordinal));
        if (index >= 0)
        {
            var entry = _timeline[index];
            // 合并帧让旁观工具行拿得到输入段与结果段；只留末帧会丢掉首帧的 rawInput。
            entry.Call = entry.Call is { } previous ? GrokToolCallMerge.Combine(previous, call) : call;
            var changed = (label.Length > 0 && label != entry.Label)
                          || (toolKind.Length > 0 && toolKind != entry.ToolKind)
                          || (status.Length > 0 && status != entry.Status)
                          || (detail.Length > 0 && detail != entry.Detail)
                          // 结果帧（content / rawOutput）即使状态与标题不变，也要让旁观快照重建。
                          || call.Raw["content"] is not null
                          || call.Raw["rawOutput"] is not null;
            if (label.Length > 0) entry.Label = label;
            if (toolKind.Length > 0) entry.ToolKind = toolKind;
            if (status.Length > 0) entry.Status = status;
            if (detail.Length > 0) entry.Detail = detail;
            if (!changed) return false;
            Revision++;
            return true;
        }
        if (_toolCount >= MaxTools || _timeline.Count >= MaxEntries) return false;
        _toolCount++;
        _timeline.Add(new SubagentTimelineEntry(SubagentTimelineKind.Tool)
        {
            Id = id,
            Label = label.Length > 0 ? label : "tool",
            ToolKind = toolKind,
            Status = status,
            Detail = detail,
            Call = call,
        });
        Revision++;
        return true;
    }

    /// <summary>生命周期通知里的计数（progress 与 finished 都带最终值）。</summary>
    public bool SetProgress(SubagentEvent evt)
    {
        if (evt.Kind == SubagentEventKind.Spawned) return false;
        var parts = new List<string>(5);
        if (evt.DurationMs > 0) parts.Add("时长 " + SubagentLifecycle.FormatDuration(evt.DurationMs));
        if (evt.ToolCallCount > 0) parts.Add($"子工具 {evt.ToolCallCount} 次");
        if (evt.TokensUsed > 0) parts.Add(evt.TokensUsed.ToString("N0", CultureInfo.InvariantCulture) + " tokens");
        if (evt.TurnCount > 0) parts.Add($"回合 {evt.TurnCount}");
        if (evt.ToolsUsed.Count > 0)
        {
            var used = evt.ToolsUsed.Count > 12 ? evt.ToolsUsed.Take(12) : evt.ToolsUsed;
            parts.Add("使用 " + string.Join(", ", used));
        }
        var text = string.Join(" · ", parts);
        if (text.Length == 0 || string.Equals(text, _progress, StringComparison.Ordinal)) return false;
        _progress = text;
        Revision++;
        return true;
    }

    /// <summary>完成通知里的最终结论（<c>output</c> 字段）；幂等替换。</summary>
    public bool SetResult(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var trimmed = text.Trim();
        if (trimmed.Length > MaxMessageChars)
            trimmed = string.Concat(trimmed.AsSpan(0, MaxMessageChars), "\n…（已截断）");
        if (string.Equals(trimmed, _result, StringComparison.Ordinal)) return false;
        _result = trimmed;
        Revision++;
        return true;
    }

    /// <summary>
    /// 旁观消息：时间线按到达顺序展开，进度行插在结果之前，结果固定收尾。
    /// 空正文的分片条目不出消息；工具条目始终带标签与状态。
    /// </summary>
    public IReadOnlyList<SubagentSpectatorMessage> BuildMessages()
    {
        var messages = new List<SubagentSpectatorMessage>(_timeline.Count + 2);
        for (var i = 0; i < _timeline.Count; i++)
        {
            var entry = _timeline[i];
            var text = Clip(entry.Text);
            switch (entry.Kind)
            {
                case SubagentTimelineKind.Input when text.Length > 0:
                    messages.Add(new SubagentSpectatorMessage($"spec_in{i}", "user", "message", text));
                    break;
                case SubagentTimelineKind.Thought when text.Length > 0:
                    messages.Add(new SubagentSpectatorMessage($"spec_th{i}", "system", "thought", text));
                    break;
                case SubagentTimelineKind.Message when text.Length > 0:
                    messages.Add(new SubagentSpectatorMessage($"spec_msg{i}", "assistant", "message", text));
                    break;
                case SubagentTimelineKind.Tool:
                    messages.Add(new SubagentSpectatorMessage(
                        "spec_tool_" + entry.Id,
                        "system",
                        "tool",
                        "",
                        entry.Label,
                        entry.Status.Length > 0 ? entry.Status : "in_progress",
                        entry.Detail.Length > 0 ? Clip(entry.Detail) : null,
                        entry.ToolKind.Length > 0 ? entry.ToolKind : null));
                    break;
            }
        }
        if (_progress.Length > 0)
            messages.Add(new SubagentSpectatorMessage("spec_progress", "system", "message", _progress));
        // Grok 的 subagent_finished.output 常常就是最后一段正文（同一份结论走了两条通道）：
        // 已经作为 assistant 消息出现过的结论不再重复成「Result」。
        if (_result.Length > 0 && !ResultEchoesMessage())
            messages.Add(new SubagentSpectatorMessage("spec_res", "assistant", "message", "**Result**\n\n" + _result));
        if (messages.Count > MaxMessages) messages.RemoveRange(0, messages.Count - MaxMessages);
        return messages;
    }

    /// <summary>完成通知里的结论是否已经在最后一段正文里出现过（相同或以它为尾）。</summary>
    private bool ResultEchoesMessage()
    {
        var result = _result.Trim();
        if (result.Length == 0) return false;
        for (var i = _timeline.Count - 1; i >= 0; i--)
        {
            if (_timeline[i].Kind != SubagentTimelineKind.Message) continue;
            var text = _timeline[i].Text.Trim();
            return text.Length > 0
                   && (string.Equals(text, result, StringComparison.Ordinal)
                       || text.EndsWith(result, StringComparison.Ordinal));
        }
        return false;
    }

    /// <summary>工作台列表里的条目名（ChatACP 同口径：描述优先，其次类型）。</summary>
    public static string LabelOf(string? description, string? subagentType)
    {
        if (!string.IsNullOrWhiteSpace(description)) return "Subagent · " + description.Trim();
        if (!string.IsNullOrWhiteSpace(subagentType)) return "Subagent · " + subagentType.Trim();
        return "Subagent";
    }

    private static string Clip(string text) =>
        text.Length <= MaxMessageChars
            ? text
            : string.Concat(text.AsSpan(0, MaxMessageChars), "\n…（已截断）");

    private static string DetailOf(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        var collapsed = path.Trim();
        if (collapsed.Length <= MaxToolDetailChars) return collapsed;
        return collapsed[..MaxToolDetailChars] + "…";
    }
}
