using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Coax.Desktop.Services.Superagent;

/// <summary>一个工作区在巡检时的会话快照（只含元数据，不读正文）。</summary>
public sealed record SuperagentPatrolWorkspace(string Label, IReadOnlyList<SuperagentRecentSessionInfo> Sessions);

/// <summary>
/// 「全部工作区巡检」卡片正文（2026-12-16）：按工作区分节列出运行中 / 已完成未查看会话
/// （标题 + id + updatedAt）与无活动工作区。纯函数，便于单测与探针对照。
/// </summary>
public static class SuperagentWorkspacePatrol
{
    public static string Build(IReadOnlyList<SuperagentPatrolWorkspace> workspaces, DateTimeOffset now)
    {
        var active = new List<string>();
        var idle = new List<string>();
        foreach (var workspace in workspaces)
        {
            var running = workspace.Sessions.Where(s => s.Busy).ToList();
            var unread = workspace.Sessions.Where(s => !s.Busy && s.Unread > 0).ToList();
            if (running.Count == 0 && unread.Count == 0)
            {
                idle.Add(workspace.Label);
                continue;
            }
            var sb = new StringBuilder();
            sb.Append("### ").Append(workspace.Label)
                .Append("（运行中 ").Append(running.Count)
                .Append(" / 已完成未查看 ").Append(unread.Count).AppendLine("）");
            if (running.Count > 0)
            {
                sb.AppendLine("运行中：");
                foreach (var session in running) AppendSessionLine(sb, session);
            }
            if (unread.Count > 0)
            {
                sb.AppendLine("已完成未查看：");
                foreach (var session in unread) AppendSessionLine(sb, session);
            }
            active.Add(sb.ToString().TrimEnd());
        }

        var report = new StringBuilder();
        report.Append("## 工作区巡检 ").AppendLine(now.ToString("yyyy-MM-dd HH:mm"));
        if (active.Count == 0) report.AppendLine("没有正在运行或已完成未查看的会话。");
        if (idle.Count > 0) report.Append("无活动工作区：").AppendLine(string.Join("、", idle));
        if (active.Count > 0) report.AppendLine().AppendLine(string.Join("\n\n", active));
        return report.ToString().TrimEnd();
    }

    private static void AppendSessionLine(StringBuilder sb, SuperagentRecentSessionInfo session)
    {
        var updated = session.UpdatedAt == DateTimeOffset.MinValue
            ? "未知时间"
            : session.UpdatedAt.ToLocalTime().ToString("MM-dd HH:mm");
        sb.Append("- ").Append(session.Title).Append("（").Append(session.Id)
            .Append("，").Append(updated).AppendLine("）");
    }
}
