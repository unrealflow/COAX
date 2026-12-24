using System.Globalization;
using System.Text;

namespace Coax.Acp;

/// <summary>子代理卡片的分组（对齐 ChatACP child listener 的 Input / Progress / Thought / Tools / Output / Result）。</summary>
public enum SubagentCardGroup
{
    Input = 0,
    Progress = 1,
    Thought = 2,
    Tools = 3,
    Output = 4,
    Result = 5,
}

/// <summary>卡片的一段：分组、标签、段类与已物化的正文。</summary>
public sealed record SubagentCardSection(SubagentCardGroup Group, string Label, string Kind, string Body);

/// <summary>子会话里的一条工具调用（卡片「子工具」段的条目，按 toolCallId 原位更新）。</summary>
public sealed record SubagentChildTool(string Id, string Label, string Status, string Detail);

/// <summary>
/// 子代理卡片的正文累积（C1）：子会话的输入 / 思考 / 子工具 / 输出 / 结果分组存放，与主会话流隔离。
/// <para>
/// 流式正文各用一份带上界的缓冲；桌面侧只在 ≤100 ms 的节奏上物化（<see cref="IsDirty"/> →
/// <see cref="SectionOf"/> → <see cref="MarkClean"/>），避免每个分片都把整段正文拷一遍。
/// </para>
/// </summary>
public sealed class SubagentCardModel
{
    /// <summary>单条流式正文的字符上限（与工具详情段同一预算来源）。</summary>
    public const int MaxStreamChars = SessionMemoryBudget.ToolBodyChars;

    /// <summary>子工具行里路径 / 说明的截断长度（对齐 ChatACP 的 200 字符）。</summary>
    public const int MaxToolDetailChars = 200;

    /// <summary>单张卡片保留的子工具条数上限（超出只保留先到的，避免常驻无界增长）。</summary>
    public const int MaxTools = 128;

    /// <summary>正文超限时追加一次的标记。</summary>
    public const string TruncatedMarker = "\n\n…（已截断：超过子代理正文上限）";

    private readonly StringBuilder _input = new();
    private readonly StringBuilder _thought = new();
    private readonly StringBuilder _output = new();
    private readonly List<SubagentChildTool> _tools = [];
    private readonly bool[] _textDirty = new bool[3];
    private bool _inputTruncated;
    private bool _thoughtTruncated;
    private bool _outputTruncated;
    private string _progress = "";
    private string _result = "";
    private bool _progressDirty;
    private bool _resultDirty;
    private bool _toolsDirty;

    /// <summary>子代理的原始任务描述（spawn 通知里的 description）。</summary>
    public string Description { get; set; } = "";

    /// <summary>子代理类型（general-purpose / explore …）。</summary>
    public string SubagentType { get; set; } = "";

    public bool AppendInput(string? chunk) => AppendText(_input, chunk, kind: 0, ref _inputTruncated);

    public bool AppendThought(string? chunk) => AppendText(_thought, chunk, kind: 1, ref _thoughtTruncated);

    public bool AppendOutput(string? chunk) => AppendText(_output, chunk, kind: 2, ref _outputTruncated);

    private bool AppendText(StringBuilder sink, string? chunk, int kind, ref bool truncated)
    {
        if (string.IsNullOrEmpty(chunk)) return false;
        if (truncated) return false;
        var room = MaxStreamChars - sink.Length;
        if (room <= 0)
        {
            truncated = true;
            sink.Append(TruncatedMarker);
            _textDirty[kind] = true;
            return true;
        }
        if (chunk.Length <= room)
        {
            sink.Append(chunk);
        }
        else
        {
            sink.Append(chunk, 0, room);
            truncated = true;
            sink.Append(TruncatedMarker);
        }
        _textDirty[kind] = true;
        return true;
    }

    /// <summary>子工具的 tool_call / tool_call_update：按 toolCallId 原位更新，位置保持到达顺序。</summary>
    public bool UpsertTool(GrokToolCall? call)
    {
        if (call is null) return false;
        var id = call.ToolCallId is { Length: > 0 } explicitId
            ? explicitId
            : "tool_" + (_tools.Count + 1).ToString(CultureInfo.InvariantCulture);
        // 空标签 / 空状态是 tool_call_update 的常态：合并时保留先前值，不能拿兜底串覆盖。
        var label = call.ToolName ?? call.Title ?? "";
        var status = StatusText(call.Status);
        var detail = DetailOf(call.Path);
        var index = _tools.FindIndex(t => string.Equals(t.Id, id, StringComparison.Ordinal));
        if (index >= 0)
        {
            var previous = _tools[index];
            _tools[index] = new SubagentChildTool(
                id,
                label.Length > 0 ? label : previous.Label,
                status.Length > 0 ? status : previous.Status,
                detail.Length > 0 ? detail : previous.Detail);
        }
        else
        {
            if (_tools.Count >= MaxTools) return false;
            _tools.Add(new SubagentChildTool(id, label.Length > 0 ? label : "tool", status, detail));
        }
        _toolsDirty = true;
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
        _progressDirty = true;
        return true;
    }

    /// <summary>完成通知里的最终结论（<c>output</c> 字段）；幂等替换。</summary>
    public bool SetResult(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var trimmed = text.Trim();
        if (trimmed.Length > MaxStreamChars)
            trimmed = string.Concat(trimmed.AsSpan(0, MaxStreamChars), TruncatedMarker);
        if (string.Equals(trimmed, _result, StringComparison.Ordinal)) return false;
        _result = trimmed;
        _resultDirty = true;
        return true;
    }

    /// <summary>该分组自上次 <see cref="MarkClean"/> 后是否有新内容。</summary>
    public bool IsDirty(SubagentCardGroup group) => group switch
    {
        SubagentCardGroup.Input => _textDirty[0],
        SubagentCardGroup.Progress => _progressDirty,
        SubagentCardGroup.Thought => _textDirty[1],
        SubagentCardGroup.Tools => _toolsDirty,
        SubagentCardGroup.Output => _textDirty[2],
        SubagentCardGroup.Result => _resultDirty,
        _ => false,
    };

    /// <summary>清空全部脏标记。</summary>
    public void MarkClean()
    {
        _textDirty[0] = _textDirty[1] = _textDirty[2] = false;
        _progressDirty = _resultDirty = _toolsDirty = false;
    }

    /// <summary>某分组的当前段；没有内容时返回 null（卡片不挂空段）。</summary>
    public SubagentCardSection? SectionOf(SubagentCardGroup group) => group switch
    {
        SubagentCardGroup.Input => TextSection(group, "输入", "input", _input),
        SubagentCardGroup.Progress => BodySection(group, "进度", "content", _progress),
        SubagentCardGroup.Thought => TextSection(group, "思考", "thought", _thought),
        SubagentCardGroup.Tools => BodySection(group, "子工具", "content", ToolsBody()),
        SubagentCardGroup.Output => TextSection(group, "输出", "output", _output),
        SubagentCardGroup.Result => BodySection(group, "结果", "output", _result),
        _ => null,
    };

    private static SubagentCardSection? TextSection(SubagentCardGroup group, string label, string kind,
        StringBuilder text) => text.Length == 0 ? null : new SubagentCardSection(group, label, kind, text.ToString());

    private static SubagentCardSection? BodySection(SubagentCardGroup group, string label, string kind, string body) =>
        body.Length == 0 ? null : new SubagentCardSection(group, label, kind, body);

    private string ToolsBody()
    {
        if (_tools.Count == 0) return "";
        var sb = new StringBuilder(_tools.Count * 40);
        foreach (var tool in _tools)
        {
            sb.Append("• ").Append(tool.Label);
            if (tool.Status.Length > 0) sb.Append(" · ").Append(tool.Status);
            if (tool.Detail.Length > 0) sb.Append('\n').Append("  ").Append(tool.Detail);
            sb.Append('\n');
        }
        return sb.ToString(0, sb.Length - 1);
    }

    private static string StatusText(string? status) => status switch
    {
        null or "" => "",
        "in_progress" or "running" or "pending" => "运行中",
        "completed" => "完成",
        "failed" => "失败",
        "cancelled" or "canceled" => "已取消",
        _ => status,
    };

    private static string DetailOf(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        var collapsed = path.Trim();
        if (collapsed.Length <= MaxToolDetailChars) return collapsed;
        return collapsed[..MaxToolDetailChars] + "…";
    }
}
