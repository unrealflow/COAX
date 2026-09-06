using System.Text.Json;
using System.Text.Json.Nodes;

namespace ChatACP.WorkerServer.Core.Acp;

/// <summary>R6-P0-1：DSH 磁盘历史 rename/delete（partial）。</summary>
public static partial class DshSessionDisk
{
    /// <summary>按 sessionId 查找会话目录（cwd group 优先，否则全量扫描）。</summary>
    public static string? FindSessionDir(string sessionId, string? cwd = null, string? home = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return null;
        var root = GetDshSessionsRoot(home);
        List<string> dirs;
        if (!string.IsNullOrEmpty(cwd))
        {
            dirs = SessionDirsUnder(root, Path.Combine(root, DshGroupNameOf(cwd)));
            if (dirs.Count == 0) dirs = SessionDirsUnder(root);
        }
        else
        {
            dirs = SessionDirsUnder(root);
        }
        foreach (var dir in dirs)
        {
            // 目录名常即 id；亦用摘要比对（sidecar / 首帧）。
            if (Path.GetFileName(dir) == sessionId) return dir;
            var s = SummarizeDshDiskSession(dir);
            if (s?.SessionId == sessionId) return dir;
        }
        return null;
    }

    /// <summary>重命名磁盘历史标题：写 sidecar title（best-effort）；找不到返回 false。</summary>
    public static bool RenameSession(string sessionId, string title, string? cwd = null, string? home = null)
    {
        var dir = FindSessionDir(sessionId, cwd, home);
        if (dir is null) return false;
        try
        {
            var t = (title ?? "").Trim();
            var summary = SummarizeDshDiskSession(dir) ?? new DshDiskSession { SessionId = sessionId };
            summary.Title = t.Length > 0 ? t : summary.Title;
            summary.UpdatedAt = DateTime.UtcNow.ToString("o");
            WriteSidecarBestEffort(dir, summary);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>删除磁盘历史会话目录；找不到返回 false。</summary>
    public static bool DeleteSession(string sessionId, string? cwd = null, string? home = null)
    {
        var dir = FindSessionDir(sessionId, cwd, home);
        if (dir is null) return false;
        try
        {
            Directory.Delete(dir, recursive: true);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
