using ChatACP.WorkerServer.Core.Acp;

namespace Coax.Desktop.Services;

/// <summary>
/// F4：Grok 会话历史的跨来源扫描。主机侧既有 <c>~/.grok/sessions</c>，也可能有
/// agent host daemon 的副本根；同一会话出现在多处时按 <c>updated_at</c> 取最新一条，
/// 列表里只显示一次，载入 / 续会（resume）仍按 sessionId 找得到目录。
/// </summary>
public static class SessionDiscovery
{
    /// <summary>候选 home：默认用户目录 + daemon 专用根（存在才用）。</summary>
    public static IReadOnlyList<string> HomeCandidates()
    {
        var homes = new List<string>(4);
        void Push(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            string full;
            try { full = Path.GetFullPath(path); }
            catch (Exception) { return; }
            if (!homes.Contains(full, StringComparer.OrdinalIgnoreCase)) homes.Add(full);
        }

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        // 取证 / Spike 用 HomeOverride 把会话根指向隔离目录；候选必须包含它，
        // 否则显式 home 参数会绕过覆盖，journal 场景打不开临时档案。
        Push(GrokSessionDisk.HomeOverride);
        Push(profile);
        Push(Environment.GetEnvironmentVariable("GROK_AGENT_HOST_HOME"));
        Push(Environment.GetEnvironmentVariable("GROK_DAEMON_HOME"));
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Push(string.IsNullOrEmpty(local) ? null : Path.Combine(local, "grok-agent-host-daemon"));
        Push(string.IsNullOrEmpty(local) ? null : Path.Combine(local, "grok", "agent-host-daemon"));
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        Push(string.IsNullOrEmpty(roaming) ? null : Path.Combine(roaming, "grok-agent-host-daemon"));
        if (!string.IsNullOrEmpty(profile)) Push(Path.Combine(profile, ".grok-agent-host-daemon"));

        return homes
            .Where(home => Directory.Exists(GrokSessionDisk.GetGrokSessionsRoot(home)))
            .ToList();
    }

    /// <summary>合并后的会话列表：跨根去重，按更新时间倒序，游标分页 100/页。</summary>
    public static GrokSessionListResult ListSessions(string? cwd, string? cursor)
    {
        var merged = new Dictionary<string, GrokDiskSession>(StringComparer.OrdinalIgnoreCase);
        foreach (var home in HomeCandidates())
        {
            foreach (var session in GrokSessionDisk.ListSessions(cwd, null, home).Sessions)
            {
                if (string.IsNullOrEmpty(session.SessionId)) continue;
                MergeOne(merged, session);
            }
        }
        var sessions = merged.Values.ToList();
        sessions.Sort((a, b) => UpdatedMs(b).CompareTo(UpdatedMs(a)));

        var offset = Math.Max(0, int.TryParse(cursor, out var parsed) ? parsed : 0);
        var page = sessions.Skip(offset).Take(GrokSessionDisk.DefaultPage).ToList();
        var next = offset + page.Count;
        var result = new GrokSessionListResult
        {
            NextCursor = next < sessions.Count ? next.ToString() : null,
        };
        result.Sessions.AddRange(page);
        return result;
    }

    /// <summary>按 id 找会话（跨根）；找不到返回 null。</summary>
    public static GrokDiskSession? FindSession(string sessionId, string? cwd = null)
    {
        if (string.IsNullOrEmpty(sessionId)) return null;
        GrokDiskSession? best = null;
        foreach (var home in HomeCandidates())
        {
            var hit = GrokSessionDisk.FindSession(sessionId, cwd, home);
            if (hit is null) continue;
            if (best is null || UpdatedMs(hit) > UpdatedMs(best)) best = hit;
        }
        return best;
    }

    /// <summary>按 id 找会话目录（updates.jsonl 所在目录），跨根取更新时间最新的一份。</summary>
    public static string? FindSessionDirectory(string sessionId, string? cwd = null)
    {
        if (string.IsNullOrEmpty(sessionId)) return null;
        string? bestDir = null;
        long bestMs = long.MinValue;
        foreach (var home in HomeCandidates())
        {
            var dir = GrokSessionDisk.FindSessionDirectory(sessionId, cwd, home);
            if (dir is null) continue;
            var ms = DirectoryUpdatedMs(dir);
            if (bestDir is null || ms > bestMs)
            {
                bestDir = dir;
                bestMs = ms;
            }
        }
        return bestDir;
    }

    /// <summary>纯合并（可单测）：同 id 保留 <c>updated_at</c> 更新的一条。</summary>
    public static List<GrokDiskSession> Merge(IEnumerable<GrokDiskSession> sessions)
    {
        var map = new Dictionary<string, GrokDiskSession>(StringComparer.OrdinalIgnoreCase);
        foreach (var session in sessions)
        {
            if (string.IsNullOrEmpty(session.SessionId)) continue;
            MergeOne(map, session);
        }
        var list = map.Values.ToList();
        list.Sort((a, b) => UpdatedMs(b).CompareTo(UpdatedMs(a)));
        return list;
    }

    private static void MergeOne(Dictionary<string, GrokDiskSession> map, GrokDiskSession session)
    {
        if (!map.TryGetValue(session.SessionId, out var existing))
        {
            map[session.SessionId] = session;
            return;
        }
        if (UpdatedMs(session) > UpdatedMs(existing))
        {
            // 新版条目缺标题时沿用旧条目的标题，避免跨根合并把可读标题抹掉。
            if (string.IsNullOrWhiteSpace(session.Title) && !string.IsNullOrWhiteSpace(existing.Title))
                session.Title = existing.Title;
            map[session.SessionId] = session;
        }
        else if (string.IsNullOrWhiteSpace(existing.Title) && !string.IsNullOrWhiteSpace(session.Title))
        {
            existing.Title = session.Title;
        }
    }

    private static long UpdatedMs(GrokDiskSession session) => ParseMs(session.UpdatedAt ?? session.CreatedAt);

    private static long DirectoryUpdatedMs(string dir)
    {
        long ms = 0;
        foreach (var name in new[] { "updates.jsonl", "summary.json" })
        {
            try
            {
                var info = new FileInfo(Path.Combine(dir, name));
                if (info.Exists) ms = Math.Max(ms, new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds());
            }
            catch (Exception) { /* 权限 / 竞态：按 0 处理 */ }
        }
        return ms;
    }

    private static long ParseMs(string? iso)
    {
        if (string.IsNullOrEmpty(iso)) return 0;
        return DateTimeOffset.TryParse(iso, null, System.Globalization.DateTimeStyles.AssumeUniversal,
            out var when) ? when.ToUnixTimeMilliseconds() : 0;
    }
}
