using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Services.Agent;

/// <summary>写出的回报文档。<see cref="Path"/> 已规范化，可直接交给文件面板。</summary>
public sealed record AgentReport(string Path, string SessionId, int TurnSeq);

/// <summary>
/// 派发会话的最后一回合 Markdown（设计文档 §3.6 / §4.3）：复用 <see cref="TranscriptMarkdown"/>，
/// 行切片取最后一个 <see cref="UserRow"/> 到末尾；单文件上限 2 MB，旧文件按 50 份轮转。
/// </summary>
public sealed class AgentReportWriter
{
    public const long MaxBytes = 2L * 1024 * 1024;
    public const int MaxFiles = 50;

    /// <summary>把回合切片写成 <c>&lt;workspace&gt;/.vscode/.wci/agent/reports/&lt;sessionId&gt;-&lt;turnSeq&gt;.md</c>。</summary>
    public AgentReport Write(string workspace, DispatchedTurn turn, IReadOnlyList<TranscriptRow> rows)
    {
        var directory = Path.Combine(workspace, ".vscode", ".wci", "agent", "reports");
        var session = Sanitize(turn.SessionId.Length > 0 ? turn.SessionId : turn.LocalId);
        var path = Path.Combine(directory, $"{session}-{turn.TurnSeq}.md");

        var start = 0;
        for (var i = rows.Count - 1; i >= 0; i--)
        {
            if (rows[i] is not UserRow) continue;
            start = i;
            break;
        }

        var markdown = new StringBuilder();
        markdown.Append("# Coordinator · 会话结果回报\n\n");
        markdown.Append("- 工作区：").Append(workspace).Append('\n');
        markdown.Append("- 会话：").Append(turn.Title.Length > 0 ? turn.Title : turn.LocalId).Append('\n');
        if (turn.SessionId.Length > 0) markdown.Append("- sessionId：").Append(turn.SessionId).Append('\n');
        markdown.Append("- 回合：第 ").Append(turn.TurnSeq).Append(" 轮\n");
        markdown.Append("- 结束状态：").Append(StatusText(turn.Status)).Append('\n');
        markdown.Append("- 结束时间：").Append(turn.EndedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")).Append("\n\n");
        markdown.Append("## 最后一回合\n\n");
        TranscriptMarkdown.Append(markdown, rows.Skip(start));
        var text = CapBytes(markdown.ToString(), MaxBytes);

        WorkspaceStore.CreateDirectory(directory);
        Rotate(directory);
        WorkspaceStore.WriteAllText(path, text);
        return new AgentReport(Path.GetFullPath(path), turn.SessionId, turn.TurnSeq);
    }

    public static string StatusText(DispatchedTurnStatus status) => status switch
    {
        DispatchedTurnStatus.Completed => "完成",
        DispatchedTurnStatus.Cancelled => "取消",
        _ => "失败",
    };

    /// <summary>只保留最近 <see cref="MaxFiles"/> 份回报；旧的按写入时间删。</summary>
    private static void Rotate(string directory)
    {
        try
        {
            var files = WorkspaceStore.ListEntries(directory)
                .Where(entry => !entry.IsDir && entry.Name.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
                .OrderBy(entry => entry.LastWriteUtcTicks)
                .ToList();
            while (files.Count >= MaxFiles)
            {
                var oldest = files[0];
                files.RemoveAt(0);
                try { WorkspaceStore.Delete(oldest.FullPath); }
                catch (Exception) { /* 被占用：本轮少删一份，下次再轮转 */ }
            }
        }
        catch (Exception)
        {
            // 目录刚建 / 无枚举权限：轮转失败不影响本次写入。
        }
    }

    private static string Sanitize(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            builder.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.' ? ch : '_');
            if (builder.Length >= 80) break;
        }
        return builder.Length == 0 ? "session" : builder.ToString();
    }

    /// <summary>按 UTF-8 字节上限截断（不切在多字节序列中间）。</summary>
    internal static string CapBytes(string text, long maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(text) <= maxBytes) return text;
        const string suffix = "\n\n> 文档超过 2 MB，已截断。\n";
        var suffixBytes = Encoding.UTF8.GetByteCount(suffix);
        var lo = 0;
        var hi = text.Length;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (Encoding.UTF8.GetByteCount(text[..mid]) + suffixBytes <= maxBytes) lo = mid;
            else hi = mid - 1;
        }
        return text[..lo] + suffix;
    }
}
