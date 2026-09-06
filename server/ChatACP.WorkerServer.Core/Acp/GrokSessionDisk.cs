using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ChatACP.WorkerServer.Core.Acp;

/// <summary>
/// Grok CLI 的会话持久化在 ~/.grok/sessions/<urlencoded-cwd>/<id>/ 下。
/// Grok 的 ACP session/list 在 Windows 上 cwd 过滤是大小写敏感的精确匹配，
/// 即使工作区匹配也可能返回 0 行；因此列表历史从磁盘 summary.json 读取
/// （grokSessionDisk.ts 的 C# 移植，语义同构）。
/// </summary>
public static class GrokSessionDisk
{
    /// <summary>与 TS 版一致的 summary 文件列表缓存（目录 mtime 失效）。</summary>
    private static readonly Dictionary<string, (long MtimeMs, List<string> Files)> SummaryFileCache = new();

    public const int DefaultPage = 100;

    public static string GetGrokSessionsRoot(string? home = null)
    {
        home ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, ".grok", "sessions");
    }

    /// <summary>路径规范化（Windows 驱动字母大写 + 正斜杠 + 去尾斜杠 + 小写）。</summary>
    public static string NormalizeSessionCwd(string? p)
    {
        if (string.IsNullOrEmpty(p)) return "";
        try
        {
            var n = Path.GetFullPath(p);
            if (OperatingSystem.IsWindows() && n.Length >= 2 && char.IsLetter(n[0]) && n[1] == ':')
                n = char.ToUpperInvariant(n[0]) + n[1..];
            return n.Replace('\\', '/').TrimEnd('/').ToLowerInvariant();
        }
        catch
        {
            return p.Replace('\\', '/').TrimEnd('/').ToLowerInvariant();
        }
    }

    public static bool SameSessionCwd(string? a, string? b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return string.IsNullOrEmpty(a) && string.IsNullOrEmpty(b);
        return NormalizeSessionCwd(a) == NormalizeSessionCwd(b);
    }

    /// <summary>
    /// Grok 磁盘目录名编码是 escape()/%-风格（反斜杠 → %5C、冒号 → %3A、斜杠 → %2F）。
    /// encodeURIComponent 不编码 `\\`，与真实磁盘目录不匹配——必须逐字符编码。
    /// </summary>
    public static string GrokEncodeDirName(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
        {
            if (ch == '%')
            {
                sb.Append("%25");
            }
            else if (char.IsAsciiLetterOrDigit(ch) || "-_.!~*'()".Contains(ch))
            {
                sb.Append(ch);
            }
            else
            {
                sb.Append('%').Append(((int)ch).ToString("X2"));
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// 工作区 cwd 的 URL 编码目录名候选。Grok 存
    /// `~/.grok/sessions/<urlencoded-cwd>/<id>/summary.json`；磁盘编码随 cwd
    /// 传入 Grok 的方式变化（正/反斜杠、驱动字母大小写），列表/查找先探测这些
    /// 候选，命中为空再全量扫描回退。
    /// </summary>
    public static List<string> EncodeGrokSessionCwdCandidates(string cwd)
    {
        var outList = new List<string>();
        void Push(string s)
        {
            var t = s.Trim();
            if (t.Length > 0 && !outList.Contains(t)) outList.Add(t);
        }
        Push(GrokEncodeDirName(cwd));
        Push(GrokEncodeDirName(cwd.Replace('/', '\\')));
        Push(GrokEncodeDirName(cwd.Replace('\\', '/')));
        if (OperatingSystem.IsWindows() && cwd.Length >= 2 && char.IsLetter(cwd[0]) && cwd[1] == ':')
        {
            var lower = char.ToLowerInvariant(cwd[0]) + cwd[1..];
            var upper = char.ToUpperInvariant(cwd[0]) + cwd[1..];
            foreach (var v in new[] { lower, upper })
            {
                Push(GrokEncodeDirName(v));
                Push(GrokEncodeDirName(v.Replace('/', '\\')));
                Push(GrokEncodeDirName(v.Replace('\\', '/')));
            }
        }
        return outList;
    }

    /// <summary>测试专用：清空进程内 summary 文件路径缓存。</summary>
    public static void ResetCacheForTests()
    {
        lock (SummaryFileCache) SummaryFileCache.Clear();
    }

    /// <summary>目录的 summary.json 路径列表（按目录 mtime 缓存；内容总是重读）。</summary>
    private static List<string>? CachedSummaryFiles(string dir)
    {
        long mtime;
        try
        {
            mtime = new DateTimeOffset(Directory.GetLastWriteTimeUtc(dir)).ToUnixTimeMilliseconds();
        }
        catch
        {
            return null;
        }
        lock (SummaryFileCache)
        {
            if (SummaryFileCache.TryGetValue(dir, out var hit) && hit.MtimeMs == mtime)
                return hit.Files;
        }
        var files = new List<string>();
        WalkSummaryFiles(dir, files, 0);
        lock (SummaryFileCache)
        {
            SummaryFileCache[dir] = (mtime, files);
        }
        return files;
    }

    /// <summary>cwd 候选目录的 summary 文件（去重；Windows 大小写不敏感）。</summary>
    private static List<string> SummaryFilesForCwd(string root, string cwd)
    {
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var files = new List<string>();
        foreach (var enc in EncodeGrokSessionCwdCandidates(cwd))
        {
            var list = CachedSummaryFiles(Path.Combine(root, enc));
            if (list is null) continue;
            foreach (var f in list)
            {
                var key = OperatingSystem.IsWindows() ? f.Replace('\\', '/').ToLowerInvariant() : f;
                if (seen.Add(key)) files.Add(f);
            }
        }
        return files;
    }

    private static void WalkSummaryFiles(string dir, List<string> outList, int depth)
    {
        if (depth > 5) return;
        string[] entries;
        try
        {
            entries = Directory.GetFileSystemEntries(dir);
        }
        catch
        {
            return;
        }
        foreach (var full in entries)
        {
            try
            {
                if (Directory.Exists(full))
                {
                    WalkSummaryFiles(full, outList, depth + 1);
                }
                else if (Path.GetFileName(full) == "summary.json")
                {
                    outList.Add(full);
                }
            }
            catch
            {
                // 单条目不可读跳过。
            }
        }
    }

    private sealed class SummaryJson
    {
        public InfoJson? info { get; set; }
        public string? session_summary { get; set; }
        public string? created_at { get; set; }
        public string? updated_at { get; set; }
        public string? current_model_id { get; set; }
        public int? num_chat_messages { get; set; }
        public int? num_messages { get; set; }
    }

    private sealed class InfoJson
    {
        public string? id { get; set; }
        public string? cwd { get; set; }
    }

    public static GrokDiskSession? ReadSummary(string file)
    {
        try
        {
            var raw = File.ReadAllText(file);
            var j = JsonSerializer.Deserialize<SummaryJson>(raw);
            if (j is null) return null;
            var sessionId = j.info?.id;
            if (string.IsNullOrEmpty(sessionId))
                sessionId = Path.GetFileName(Path.GetDirectoryName(file) ?? "");
            if (string.IsNullOrEmpty(sessionId)) return null;
            var title = (j.session_summary ?? "").Trim();
            return new GrokDiskSession
            {
                SessionId = sessionId,
                Cwd = j.info?.cwd,
                LoadCwd = j.info?.cwd,
                Title = title.Length > 0 ? title : null,
                CreatedAt = j.created_at,
                UpdatedAt = j.updated_at,
                ModelId = j.current_model_id,
                NumMessages = j.num_chat_messages ?? j.num_messages,
            };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 从磁盘列 Grok 会话。可选按工作区 cwd 过滤 + 数字 offset 游标分页（100/页）。
    /// 带 cwd 时直跳 urlencoded 候选目录（候选为空则全量扫描回退，兼容旧/非常规编码）。
    /// </summary>
    public static GrokSessionListResult ListSessions(string? cwd, string? cursor, string? home = null)
    {
        var root = GetGrokSessionsRoot(home);

        List<string> files;
        if (!string.IsNullOrEmpty(cwd))
        {
            files = SummaryFilesForCwd(root, cwd);
            if (files.Count == 0) files = CachedSummaryFiles(root) ?? [];
        }
        else
        {
            files = CachedSummaryFiles(root) ?? [];
        }
        if (files.Count == 0) return new GrokSessionListResult();

        var sessions = new List<GrokDiskSession>(files.Count);
        foreach (var f in files)
        {
            var s = ReadSummary(f);
            if (s is not null) sessions.Add(s);
        }

        if (!string.IsNullOrEmpty(cwd))
            sessions = sessions.Where(s => string.IsNullOrEmpty(s.Cwd) || SameSessionCwd(s.Cwd, cwd)).ToList();

        sessions.Sort((a, b) =>
        {
            var ta = ParseMs(a.UpdatedAt ?? a.CreatedAt);
            var tb = ParseMs(b.UpdatedAt ?? b.CreatedAt);
            return tb.CompareTo(ta);
        });

        var pageSize = DefaultPage;
        var offset = Math.Max(0, int.TryParse(cursor, out var c) ? c : 0);
        var page = sessions.Skip(offset).Take(pageSize).ToList();
        var nextOffset = offset + page.Count;
        var nextCursor = nextOffset < sessions.Count ? nextOffset.ToString() : null;

        var result = new GrokSessionListResult
        {
            NextCursor = nextCursor,
        };
        foreach (var s in page)
        {
            result.Sessions.Add(new GrokDiskSession
            {
                SessionId = s.SessionId,
                Cwd = s.Cwd,
                Title = s.Title,
                CreatedAt = s.CreatedAt,
                UpdatedAt = s.UpdatedAt,
                ModelId = s.ModelId,
                NumMessages = s.NumMessages,
            });
        }
        return result;
    }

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

    /// <summary>按 sessionId 查找一个会话（用于 session/load 的 cwd 解析）。</summary>
    public static GrokDiskSession? FindSession(string sessionId, string? cwd = null, string? home = null)
    {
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
            if (s?.SessionId == sessionId) return s;
        }
        return null;
    }

    /// <summary>
    /// session/load 时优先用 summary.json 里 Grok 写入的 Windows 风格 cwd；
    /// 正斜杠 cwd 在 Grok 下常 FS_NOT_FOUND。
    /// </summary>
    public static string ResolveLoadCwd(string sessionId, string fallbackCwd, string? home = null)
    {
        var disk = FindSession(sessionId, home: home);
        if (!string.IsNullOrEmpty(disk?.LoadCwd)) return disk!.LoadCwd;
        if (OperatingSystem.IsWindows()) return Path.GetFullPath(fallbackCwd);
        return fallbackCwd;
    }

    private static long ParseMs(string? iso)
    {
        if (string.IsNullOrEmpty(iso)) return 0;
        return DateTimeOffset.TryParse(iso, null, System.Globalization.DateTimeStyles.AssumeUniversal, out var dt)
            ? dt.ToUnixTimeMilliseconds()
            : 0;
    }
}

/// <summary>Grok 磁盘会话条目（grokSessionDisk.ts GrokDiskSession 同构）。</summary>
public sealed class GrokDiskSession
{
    public string SessionId { get; set; } = "";
    public string? Cwd { get; set; }
    public string? Title { get; set; }
    public string? CreatedAt { get; set; }
    public string? UpdatedAt { get; set; }
    public string? ModelId { get; set; }
    public int? NumMessages { get; set; }
    /// <summary>summary.json 里存储的精确 cwd（session/load 优先用）。</summary>
    public string? LoadCwd { get; set; }
}

/// <summary>Grok 磁盘会话列表结果（SessionListResult 同构子集）。</summary>
public sealed class GrokSessionListResult
{
    public List<GrokDiskSession> Sessions { get; } = [];
    public string? NextCursor { get; set; }
}
