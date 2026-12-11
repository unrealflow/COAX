using System.Text;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Services;

/// <summary>
/// 会话流 → Markdown，版面冻结成与 ChatACP <c>shared/sessionExportMarkdown.ts</c> 相同的形状：
/// <c>## 👤 user</c> / <c>## 🤖 assistant</c> / <c>&gt; 💭 thought:</c> / <c>- 🔧 [status]</c> /
/// <c>### 📋 plan</c> / <c>&gt; ⚠️ error:</c>。工具行只留标签与状态。
/// </summary>
public static class TranscriptMarkdown
{
    public static void Append(StringBuilder sb, IEnumerable<TranscriptRow> rows, bool includeThoughts = true)
    {
        foreach (var row in rows)
        {
            switch (row)
            {
                case UserRow u:
                    sb.Append("## 👤 user\n\n").Append(u.Text).Append("\n\n");
                    break;
                case AssistantRow a:
                    sb.Append("## 🤖 assistant\n\n").Append(a.Text).Append("\n\n");
                    break;
                case ThoughtRow t when includeThoughts:
                    var first = t.Text.Length == 0 ? "" : t.Text.Split('\n')[0];
                    sb.Append("> 💭 thought: ").Append(first).Append("\n\n");
                    break;
                case ThoughtRow:
                    break;
                case ToolRow tool:
                    sb.Append("- 🔧 [").Append(StatusSlug(tool.Status)).Append("] ")
                      .Append(ToolLabel(tool)).Append('\n');
                    break;
                case PlanRow plan:
                    sb.Append("\n### 📋 plan\n\n");
                    foreach (var entry in plan.Entries)
                    {
                        sb.Append("- [").Append(entry.IsDone ? 'x' : ' ').Append("] ")
                          .Append(entry.Content).Append('\n');
                    }
                    sb.Append('\n');
                    break;
                case ErrorRow e:
                    sb.Append("> ⚠️ error: ").Append(e.Text).Append("\n\n");
                    break;
                case SystemRow s:
                    sb.Append("> ⚠️ error: ").Append(s.Text).Append("\n\n");
                    break;
            }
        }
    }

    /// <summary>工具状态归一成基准的短词（ok / run / error / pending）。</summary>
    private static string StatusSlug(string? status) => status?.ToLowerInvariant() switch
    {
        "completed" or "complete" or "success" or "ok" => "ok",
        "failed" or "error" => "error",
        "pending" or "waiting" => "pending",
        _ => "run",
    };

    /// <summary>工具行标签：标题里已经带路径时不重复拼（对齐 ChatACP 的 <c>Edit src/x.ts</c>）。</summary>
    private static string ToolLabel(ToolRow tool)
    {
        if (string.IsNullOrWhiteSpace(tool.Path)) return tool.Title;
        return tool.Title.Contains(tool.Path, StringComparison.Ordinal)
            ? tool.Title
            : tool.Title + " " + tool.Path;
    }
}
