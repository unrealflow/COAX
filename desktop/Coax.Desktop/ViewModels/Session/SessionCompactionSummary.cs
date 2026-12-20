namespace Coax.Desktop.ViewModels;

/// <summary>被行预算裁掉的历史摘要（U-06 自 SessionRuntime 拆出的计数与文本构造，行为等价）。</summary>
internal sealed class SessionCompactionSummary
{
    /// <summary>摘要正文上限：只留早期请求片段与工具计数，不随历史长度增长。</summary>
    public const int MaxChars = Coax.Acp.SessionMemoryBudget.SummaryChars;

    public int Turns { get; private set; }
    public int Tools { get; private set; }
    public long Chars { get; private set; }
    public string Text { get; private set; } = "";

    private readonly List<string> _prompts = [];
    private readonly Dictionary<string, int> _tools = new(StringComparer.Ordinal);

    public void Note(TranscriptRow row)
    {
        Chars += row.EstimatedChars;
        switch (row)
        {
            case UserRow user:
                Turns++;
                if (_prompts.Count < 4 && user.Text.Length > 0)
                    _prompts.Add(Snippet(user.Text, 60));
                break;
            case ToolRow tool:
                Tools++;
                var name = tool.Name.Length > 0 ? tool.Name : tool.Title;
                if (name.Length > 0)
                    _tools[name] = _tools.GetValueOrDefault(name) + 1;
                break;
        }
        Text = BuildText();
    }

    public void Reset()
    {
        Turns = 0;
        Tools = 0;
        Chars = 0;
        Text = "";
        _prompts.Clear();
        _tools.Clear();
    }

    internal void Restore(int turns, string text)
    {
        Turns = turns;
        Text = text;
    }

    private string BuildText()
    {
        if (Turns == 0 && Tools == 0) return "";
        var parts = new List<string>();
        if (Turns > 0) parts.Add($"{Turns} 轮");
        if (Tools > 0) parts.Add($"{Tools} 个工具调用");
        if (Chars > 0) parts.Add($"{FormatChars(Chars)} 文本");
        var text = "已压缩 " + string.Join(" · ", parts);
        if (_prompts.Count > 0)
            text += "；早期请求：" + string.Join(" / ", _prompts);
        var tools = _tools
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Take(4)
            .Select(kv => kv.Value > 1 ? $"{kv.Key}×{kv.Value}" : kv.Key)
            .ToList();
        if (tools.Count > 0) text += "；工具：" + string.Join(", ", tools);
        return text.Length <= MaxChars ? text : text[..MaxChars] + "…";
    }

    private static string Snippet(string text, int max)
    {
        var flat = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (flat.Length == 0) return "";
        return flat.Length <= max ? flat : flat[..max] + "…";
    }

    private static string FormatChars(long chars) => chars >= 1_000_000
        ? $"{chars / 1_000_000.0:0.0}M"
        : chars >= 1_000 ? $"{chars / 1_000.0:0.0}K" : chars.ToString();
}