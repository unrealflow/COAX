using System.Text.Json;
using System.Text.Json.Nodes;

namespace ChatACP.WorkerServer.Core.Acp;

/// <summary>
/// R6-P0-1：DSH 磁盘历史 rename/delete（独立助手；不改 DshSessionDisk 私有实现）。
/// 目录布局与 DshSessionDisk 一致：<root>/<group>/<id>/ + summary.json sidecar。
/// </summary>
public static class DshHistoryMutations
{
    private const string SidecarName = "summary.json";

    /// <summary>按 sessionId 查找会话目录（cwd group 优先，否则全量扫描）。</summary>
    public static string? FindSessionDir(string sessionId, string? cwd = null, string? home = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return null;
        var root = DshSessionDisk.GetDshSessionsRoot(home);
        if (!Directory.Exists(root)) return null;

        IEnumerable<string> Groups()
        {
            if (!string.IsNullOrEmpty(cwd))
            {
                var group = Path.Combine(root, DshGroupNameOf(cwd));
                if (Directory.Exists(group)) yield return group;
            }
            string[] all;
            try { all = Directory.GetDirectories(root); }
            catch { yield break; }
            foreach (var g in all) yield return g;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var gp in Groups())
        {
            if (!seen.Add(gp)) continue;
            string[] ids;
            try { ids = Directory.GetDirectories(gp); }
            catch { continue; }
            foreach (var dir in ids)
            {
                if (Path.GetFileName(dir) == sessionId) return dir;
                // sidecar sessionId 兜底
                try
                {
                    var side = Path.Combine(dir, SidecarName);
                    if (!File.Exists(side)) continue;
                    var j = JsonNode.Parse(File.ReadAllText(side)) as JsonObject;
                    if (j?["sessionId"]?.GetValue<string>() == sessionId) return dir;
                }
                catch { /* skip */ }
            }
        }
        return null;
    }

    /// <summary>重命名：写 sidecar title + updatedAt（best-effort）；找不到返回 false。</summary>
    public static bool RenameSession(string sessionId, string title, string? cwd = null, string? home = null)
    {
        var dir = FindSessionDir(sessionId, cwd, home);
        if (dir is null) return false;
        try
        {
            var t = (title ?? "").Trim();
            var side = Path.Combine(dir, SidecarName);
            JsonObject node;
            if (File.Exists(side))
            {
                node = JsonNode.Parse(File.ReadAllText(side)) as JsonObject ?? new JsonObject();
            }
            else
            {
                node = new JsonObject();
            }
            node["sessionId"] = sessionId;
            if (t.Length > 0) node["title"] = t;
            node["updatedAt"] = DateTime.UtcNow.ToString("o");
            // 尽量保留 cwd/createdAt
            var tmp = side + ".tmp";
            File.WriteAllText(tmp, node.ToJsonString());
            File.Move(tmp, side, true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>删除会话目录；找不到返回 false。</summary>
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

    /// <summary>与 DshSessionDisk group 编码同构（cwd → --D-SDK-…--）。</summary>
    private static string DshGroupNameOf(string cwd)
    {
        var sb = new System.Text.StringBuilder("--");
        var prevDash = false;
        foreach (var ch in cwd)
        {
            if (ch == '\\' || ch == ':')
            {
                if (!prevDash) sb.Append('-');
                prevDash = true;
            }
            else
            {
                sb.Append(ch);
                prevDash = false;
            }
        }
        sb.Append("--");
        return sb.ToString();
    }
}
