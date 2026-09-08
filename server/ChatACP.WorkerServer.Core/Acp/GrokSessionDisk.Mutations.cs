using System.Text.Json;
using System.Text.Json.Nodes;

namespace ChatACP.WorkerServer.Core.Acp;

public static partial class GrokSessionDisk
{
    /// <summary>按 sessionId 查找 summary.json 路径（cwd 优先，否则全量扫描）。</summary>
    public static string? FindSummaryPath(string sessionId, string? cwd = null, string? home = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return null;
        var root = GetGrokSessionsRoot(home);
        List<string> files;
        if (!string.IsNullOrEmpty(cwd))
            files = SummaryFilesForCwd(root, cwd);
        else
            files = [];
        if (files.Count == 0) files = CachedSummaryFiles(root) ?? [];
        foreach (var f in files)
        {
            var s = ReadSummary(f);
            if (s?.SessionId == sessionId) return f;
        }
        return null;
    }

    /// <summary>重命名磁盘历史标题：写回 summary.json 的 session_summary（并刷新 updated_at）；找不到返回 false。</summary>
    public static bool RenameSession(string sessionId, string title, string? cwd = null, string? home = null)
    {
        var path = FindSummaryPath(sessionId, cwd, home);
        if (path is null) return false;
        try
        {
            var node = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            if (node is null) return false;
            var t = (title ?? "").Trim();
            node["session_summary"] = t;
            node["updated_at"] = DateTime.UtcNow.ToString("o");
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, path, true);
            ResetCacheForTests();
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>删除磁盘历史会话目录（summary.json 所在目录）；找不到返回 false。</summary>
    public static bool DeleteSession(string sessionId, string? cwd = null, string? home = null)
    {
        var path = FindSummaryPath(sessionId, cwd, home);
        if (path is null) return false;
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return false;
            Directory.Delete(dir, recursive: true);
            ResetCacheForTests();
            return true;
        }
        catch
        {
            return false;
        }
    }

}
