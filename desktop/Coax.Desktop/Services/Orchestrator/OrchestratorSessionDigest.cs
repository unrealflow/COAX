using System.Text;

namespace Coax.Desktop.Services.Orchestrator;

/// <summary>
/// 会话摘录的一行（由宿主从会话流行映射，服务层不依赖界面类型）：
/// <c>Kind</c> 取 user / assistant / tool / plan / error / thought。
/// </summary>
public sealed record SessionDigestRecord(
    string Kind,
    string Text,
    string? Label = null,
    string? Path = null,
    string? Status = null,
    bool HostAuthored = false);

/// <summary>
/// Primary 会话的有界摘录（对齐 ChatACP <c>orchestrator/sessionContext.ts</c>）：
/// 规划器、次要任务与复核材料据此延续本会话已进行的工作，而不是只看触发时的一句话。
/// 预算覆盖整段；记录从最新往回取，单条超长按头 70% / 尾 30% 收口，避免一条长回复挤掉其余。
/// </summary>
public static class OrchestratorSessionDigest
{
    /// <summary>整段摘录的默认字符预算。</summary>
    public const int MaxChars = 6000;

    /// <summary>单条记录的字符上限。</summary>
    private const int PerRecordChars = 900;

    public static string Build(IReadOnlyList<SessionDigestRecord> records, int maxChars = MaxChars)
    {
        var budget = Math.Max(0, maxChars);
        if (budget == 0 || records.Count == 0) return "";
        var picked = new List<string>();
        var used = 0;
        for (var i = records.Count - 1; i >= 0; i--)
        {
            var line = Render(records[i]);
            if (line.Length == 0) continue;
            if (used + line.Length + 1 > budget) break;
            picked.Add(line);
            used += line.Length + 1;
        }
        picked.Reverse();
        return string.Join('\n', picked);
    }

    /// <summary>规划提示词 / 复核材料共用的分节标题；空摘录返回空串。</summary>
    public static string Block(string? digest)
    {
        var text = (digest ?? "").Trim();
        return text.Length == 0
            ? ""
            : "## 当前会话上下文（节选，供延续本会话已进行的工作）\n" + text;
    }

    private static string Render(SessionDigestRecord record)
    {
        var text = Flatten(record.Text);
        switch (record.Kind)
        {
            case "user":
                return text.Length == 0
                    ? ""
                    : "- " + (record.HostAuthored ? "宿主提示" : "用户") + "：" + ClampText(text);
            case "assistant":
                return text.Length == 0 ? "" : "- 助手：" + ClampText(text);
            case "tool":
            {
                var label = text.Length > 0 ? text : record.Label ?? "";
                if (label.Length == 0) return "";
                var sb = new StringBuilder("- 工具：").Append(label);
                if (!string.IsNullOrWhiteSpace(record.Status)) sb.Append('（').Append(record.Status).Append('）');
                if (!string.IsNullOrWhiteSpace(record.Path)) sb.Append(' ').Append(record.Path);
                return sb.ToString();
            }
            case "plan":
                return text.Length == 0 ? "" : "- 计划：" + ClampText(text);
            case "error":
                return text.Length == 0 ? "" : "- 错误：" + ClampText(text);
            default:
                // 思考块对规划与执行都是噪声。
                return "";
        }
    }

    private static string Flatten(string text) =>
        System.Text.RegularExpressions.Regex.Replace(text ?? "", @"\s+", " ").Trim();

    private static string ClampText(string text)
    {
        if (text.Length <= PerRecordChars) return text;
        var head = (int)(PerRecordChars * 0.7);
        var tail = PerRecordChars - head;
        return text[..head] + "…（中段省略）…" + text[^tail..];
    }
}
