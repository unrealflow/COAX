using ChatACP.WorkerServer.Core.Acp;
using Coax.Desktop.Services.MasterWorker;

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

    /// <summary>一批磁盘摘要：本批新增 / 更新的会话（从新到旧）+ 读取进度。</summary>
    public sealed record SessionBatch(
        IReadOnlyList<GrokDiskSession> Items, int FilesRead, int FilesTotal, bool Done, int StartFile);

    /// <summary>每批读取的 summary.json 文件数：128 条 ≈ 一屏 100 条再多一批余量。</summary>
    public const int DefaultBatchFiles = 128;

    /// <summary>整盘从新到旧分批读（<paramref name="startFile"/> 之后由续读重载指定起点）。</summary>
    public static IEnumerable<SessionBatch> ReadBatches(string? cwd, CancellationToken cancellationToken = default) =>
        ReadBatches(cwd, DefaultBatchFiles, 0, cancellationToken);

    /// <summary>自定义批大小，从第一个文件读起。</summary>
    public static IEnumerable<SessionBatch> ReadBatches(string? cwd, int filesPerBatch,
        CancellationToken cancellationToken = default) =>
        ReadBatches(cwd, filesPerBatch, 0, cancellationToken);

    /// <summary>
    /// 从新到旧分批读会话摘要：各 home 根的 summary.json 按文件 mtime 倒序排在一起，
    /// 每 <paramref name="filesPerBatch"/> 个文件解析完就产出一批，不等整盘读完。
    /// 跨根同 sessionId 只保留 <c>updated_at</c> 最新的一条；本批更新过它才出现在批里。
    /// <paramref name="startFile"/> 是续读起点（Load More），文件序仍是同一个全局从新到旧序列。
    /// </summary>
    public static IEnumerable<SessionBatch> ReadBatches(string? cwd, int filesPerBatch, int startFile,
        CancellationToken cancellationToken = default)
    {
        if (filesPerBatch <= 0) throw new ArgumentOutOfRangeException(nameof(filesPerBatch));

        // SSH 远端模式：远端主机没有可直读的本地 ~/.grok/sessions，列表经远端 PowerShell 扫描拉回。
        if (RemoteFs.IsRemote)
        {
            var remoteSessions = RemoteSessions.List(cwd);
            var totalRemote = remoteSessions.Count;
            var firstRemote = Math.Clamp(startFile, 0, totalRemote);
            if (firstRemote >= totalRemote)
            {
                yield return new SessionBatch([], totalRemote, totalRemote, true, totalRemote);
                yield break;
            }
            for (var start = firstRemote; start < totalRemote; start += filesPerBatch)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var end = Math.Min(start + filesPerBatch, totalRemote);
                var chunk = remoteSessions.GetRange(start, end - start);
                yield return new SessionBatch(chunk, end, totalRemote, end >= totalRemote, start);
            }
            yield break;
        }

        var entries = new List<GrokSessionDisk.SummaryFileEntry>();
        var cwds = ExpandCwds(cwd);
        if (!string.IsNullOrEmpty(cwd))
        {
            // cwd 的编码候选按 home 根探测；主从工作区同时纳入 .vscode/.wci/worktrees 槽位目录。
            // 所有根都没有候选目录时才退回整根扫描（非常规编码的旧档案）。
            foreach (var home in HomeCandidates())
                foreach (var candidate in cwds)
                    entries.AddRange(GrokSessionDisk.SummaryFileEntries(candidate, home, fallbackToAll: false));
            if (entries.Count == 0)
                foreach (var home in HomeCandidates())
                    entries.AddRange(GrokSessionDisk.SummaryFileEntries(null, home));
        }
        else
        {
            foreach (var home in HomeCandidates())
                entries.AddRange(GrokSessionDisk.SummaryFileEntries(null, home));
        }
        entries.Sort((a, b) => b.MtimeMs.CompareTo(a.MtimeMs));

        var total = entries.Count;
        var first = Math.Clamp(startFile, 0, total);
        if (first >= total)
        {
            // 续读起点已经越过盘上的全部文件（期间有历史被删）：这一轮到头，别让 Load More 空转。
            yield return new SessionBatch([], total, total, true, total);
            yield break;
        }
        var merged = new Dictionary<string, GrokDiskSession>(StringComparer.OrdinalIgnoreCase);
        for (var start = first; start < total; start += filesPerBatch)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var end = Math.Min(start + filesPerBatch, total);
            var changed = new Dictionary<string, GrokDiskSession>(StringComparer.OrdinalIgnoreCase);
            for (var i = start; i < end; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (GrokSessionDisk.ReadSummary(entries[i].Path, entries[i].MtimeMs, entries[i].Size)
                    is not { } session) continue;
                if (string.IsNullOrEmpty(session.SessionId)) continue;
                if (!string.IsNullOrEmpty(cwd) && !string.IsNullOrEmpty(session.Cwd) &&
                    !cwds.Any(candidate => GrokSessionDisk.SameSessionCwd(session.Cwd, candidate)))
                    continue;
                var before = merged.TryGetValue(session.SessionId, out var existing) ? existing : null;
                var hadTitle = before is not null && !string.IsNullOrWhiteSpace(before.Title);
                MergeOne(merged, session);
                var current = merged[session.SessionId];
                // 这批换掉了最新副本，或给先前缺标题的条目补上了标题，才发这一条；
                // 更旧根的副本不改结果，重复发只会让增量插入多走一遍。
                if (!ReferenceEquals(current, before) || (!hadTitle && !string.IsNullOrWhiteSpace(current.Title)))
                    changed[session.SessionId] = current;
            }
            var items = changed.Values.ToList();
            items.Sort(CompareNewestFirst);
            yield return new SessionBatch(items, end, total, end >= total, start);
        }
    }

    /// <summary>合并后的会话列表：跨根去重，按更新时间倒序，游标分页 100/页。</summary>
    public static GrokSessionListResult ListSessions(string? cwd, string? cursor)
    {
        var sessions = ReadAll(cwd);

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

    /// <summary>整盘读一遍并合并（等价于分页加载补满后的全集）；内容命中缓存时基本只剩 stat。</summary>
    public static List<GrokDiskSession> ReadAll(string? cwd, CancellationToken cancellationToken = default)
    {
        var merged = new Dictionary<string, GrokDiskSession>(StringComparer.OrdinalIgnoreCase);
        foreach (var batch in ReadBatches(cwd, DefaultBatchFiles, 0, cancellationToken))
        {
            foreach (var session in batch.Items) MergeOne(merged, session);
        }
        var sessions = merged.Values.ToList();
        sessions.Sort(CompareNewestFirst);
        return sessions;
    }

    /// <summary>主从工作区：发现 / 打开会话时把 .vscode/.wci/worktrees 槽位目录一并纳入；其它情况原样返回。</summary>
    public static IReadOnlyList<string?> ExpandCwds(string? cwd)
    {
        if (string.IsNullOrEmpty(cwd)) return [cwd];
        var list = new List<string?> { cwd };
        foreach (var extra in MasterWorkerStore.SlotDirectories(cwd))
        {
            if (!list.Contains(extra, StringComparer.OrdinalIgnoreCase)) list.Add(extra);
        }
        return list;
    }

    /// <summary>按 id 找会话（跨根）；找不到返回 null。</summary>
    public static GrokDiskSession? FindSession(string sessionId, string? cwd = null)
    {
        if (string.IsNullOrEmpty(sessionId)) return null;
        if (RemoteFs.IsRemote)
        {
            // SSH 远端模式：会话档案在远端主机，经 RemoteSessions（含主从槽位目录）查找。
            var remoteSessions = RemoteSessions.List(cwd);
            return remoteSessions.FirstOrDefault(s =>
                string.Equals(s.SessionId, sessionId, StringComparison.OrdinalIgnoreCase));
        }
        GrokDiskSession? best = null;
        foreach (var home in HomeCandidates())
        {
            foreach (var candidate in ExpandCwds(cwd))
            {
                var hit = GrokSessionDisk.FindSession(sessionId, candidate, home);
                if (hit is null) continue;
                if (best is null || UpdatedMs(hit) > UpdatedMs(best)) best = hit;
            }
        }
        return best;
    }

    /// <summary>按 id 找会话目录（updates.jsonl 所在目录），跨根取更新时间最新的一份。</summary>
    public static string? FindSessionDirectory(string sessionId, string? cwd = null)
    {
        if (string.IsNullOrEmpty(sessionId)) return null;
        // SSH 远端模式下 ~/.grok/sessions 在远端主机，本机没有可直读的 updates.jsonl；
        // 历史回放依赖远端 leader 的 session/load 重放（见 2026-12-31-ssh-mode-fixes.md）。
        if (RemoteFs.IsRemote) return null;
        string? bestDir = null;
        long bestMs = long.MinValue;
        foreach (var home in HomeCandidates())
        {
            foreach (var candidate in ExpandCwds(cwd))
            {
                var dir = GrokSessionDisk.FindSessionDirectory(sessionId, candidate, home);
                if (dir is null) continue;
                var ms = DirectoryUpdatedMs(dir);
                if (bestDir is null || ms > bestMs)
                {
                    bestDir = dir;
                    bestMs = ms;
                }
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
        list.Sort(CompareNewestFirst);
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

    /// <summary>summary 里的时间戳 → Unix ms（缺字段 / 坏格式按 0）。</summary>
    public static long TimestampMs(string? iso) => ParseMs(iso);

    /// <summary>从新到旧；同一时间戳按 sessionId 升序，保证增量插入与全量排序得到同一顺序。</summary>
    private static int CompareNewestFirst(GrokDiskSession a, GrokDiskSession b)
    {
        var byTime = UpdatedMs(b).CompareTo(UpdatedMs(a));
        return byTime != 0 ? byTime : string.CompareOrdinal(a.SessionId, b.SessionId);
    }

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
