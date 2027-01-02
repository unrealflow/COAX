using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Coax.Desktop.Services;

namespace Coax.Desktop.Services.Agent;

/// <summary>
/// <c>automation.logs</c> 的纯逻辑：按作业过滤 <see cref="CronSkipRecord"/>（precheck 非零、
/// 错过宽限、Agent 未就绪等），再取该作业最近一次执行日志的尾部。
/// 日志由 <c>TaskRunner</c> 写到 <c>&lt;workspace&gt;/.vscode/.wci/validation/cron-&lt;id&gt;-&lt;stamp&gt;.log</c>
/// （SSH 模式经 <see cref="WorkspaceStore"/> 落到远端工作区）。
/// </summary>
internal static class AgentAutomationLogs
{
    public const int DefaultLimit = 20;
    public const int MaxLimit = 200;
    public const int DefaultLogBytes = 16 * 1024;

    public static JsonObject Rows(CronJob job, IEnumerable<CronSkipRecord> skips,
        IEnumerable<string>? workspaces, int limit, int logBytes = DefaultLogBytes)
    {
        var cap = Math.Clamp(limit, 1, MaxLimit);
        var array = new JsonArray();
        foreach (var record in skips
                     .Where(r => string.Equals(r.JobId, job.Id, StringComparison.OrdinalIgnoreCase))
                     .OrderByDescending(r => r.At)
                     .Take(cap))
        {
            array.Add((JsonNode)new JsonObject
            {
                ["reason"] = record.Reason,
                ["at"] = record.At.ToString("O"),
                ["workspace"] = record.Workspace,
            });
        }

        var latest = LatestRunLog(workspaces ?? [], job.Id, logBytes);
        return new JsonObject
        {
            ["id"] = job.Id,
            ["workspace"] = job.Workspace,
            ["enabled"] = job.Enabled,
            ["lastRun"] = job.LastRun?.ToString("O"),
            ["nextRun"] = job.NextRun?.ToString("O"),
            ["skips"] = array,
            ["logPath"] = latest?.Path,
            ["logTail"] = latest?.Tail,
            ["truncated"] = latest?.Truncated ?? false,
        };
    }

    /// <summary>在给定工作区里找最新的 <c>cron-&lt;id&gt;-*.log</c>；多个工作区取文件名（时间戳）最大的一份。</summary>
    public static (string Path, string Tail, bool Truncated)? LatestRunLog(IEnumerable<string> workspaces,
        string jobId, int maxBytes)
    {
        if (string.IsNullOrWhiteSpace(jobId)) return null;
        var label = "cron-" + jobId;
        var cap = Math.Max(1024, maxBytes);
        string? best = null;
        foreach (var root in workspaces.Where(Path.IsPathRooted))
        {
            var dir = Path.Combine(root, ".vscode", ".wci", "validation");
            if (!WorkspaceStore.DirectoryExists(dir)) continue;
            IReadOnlyList<WorkspaceItem> entries;
            try { entries = WorkspaceStore.ListEntries(dir); }
            catch (Exception) { continue; }
            foreach (var entry in entries)
            {
                if (entry.IsDir) continue;
                var name = entry.Name;
                if (!name.StartsWith(label + "-", StringComparison.OrdinalIgnoreCase) ||
                    !name.EndsWith(".log", StringComparison.OrdinalIgnoreCase)) continue;
                if (best is null ||
                    string.CompareOrdinal(name, Path.GetFileName(best)) > 0)
                    best = entry.FullPath;
            }
        }
        if (best is null) return null;
        try
        {
            var text = WorkspaceStore.ReadAllText(best) ?? "";
            var truncated = text.Length > cap;
            return (best, truncated ? text[^cap..] : text, truncated);
        }
        catch (Exception)
        {
            return (best, "", false);
        }
    }
}
