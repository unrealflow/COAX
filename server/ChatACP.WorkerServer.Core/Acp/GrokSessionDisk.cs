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
public static partial class GrokSessionDisk
{
    /// <summary>与 TS 版一致的 summary 文件列表缓存（目录 mtime 失效）。</summary>
    private static readonly Dictionary<string, (long MtimeMs, List<string> Files)> SummaryFileCache = new();

    /// <summary>
    /// summary.json 解析结果缓存：键是文件路径，mtime 或 size 变了才重读。
    /// 首屏只解析最近的一批，二次打开 / 切回面板直接命中，不再整盘 `ReadAllText` + `JsonNode.Parse`。
    /// </summary>
    private static readonly Dictionary<string, (long MtimeMs, long Size, GrokDiskSession Session)> SummaryContentCache = new();

    /// <summary>
    /// 内容缓存上限（条）。本机 1500 条历史约 1.5 MB 源文件，缓存对象上限同一量级；
    /// 超出后整表清空（失效口径只按文件 mtime + size，不做 LRU 记账）。
    /// </summary>
    private const int SummaryContentCacheCapacity = 4096;

    private static long _summaryParses;
    private static long _summaryBytesRead;
    private static long _summaryCacheHits;

    /// <summary>实际读盘解析的 summary.json 条数（分批加载取证：首屏解析量）。</summary>
    public static long SummaryParseCount => Interlocked.Read(ref _summaryParses);

    /// <summary>实际读盘的 summary.json 字节数。</summary>
    public static long SummaryBytesRead => Interlocked.Read(ref _summaryBytesRead);

    /// <summary>命中内容缓存、没有读盘的次数。</summary>
    public static long SummaryCacheHitCount => Interlocked.Read(ref _summaryCacheHits);

    /// <summary>清零读盘统计（取证前后各调一次）。</summary>
    public static void ResetReadStats()
    {
        Interlocked.Exchange(ref _summaryParses, 0);
        Interlocked.Exchange(ref _summaryBytesRead, 0);
        Interlocked.Exchange(ref _summaryCacheHits, 0);
    }

    public const int DefaultPage = 100;

    /// <summary>
    /// 会话根覆盖：取证把 <c>~/.grok/sessions</c> 指向隔离目录，避免探针在真实历史里
    /// 重命名 / 删除条目。生产路径为 null。
    /// </summary>
    public static string? HomeOverride { get; set; }

    public static string GetGrokSessionsRoot(string? home = null)
    {
        home ??= HomeOverride;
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

    /// <summary>测试专用：清空进程内 summary 文件路径缓存与内容缓存。</summary>
    public static void ResetCacheForTests()
    {
        lock (SummaryFileCache) SummaryFileCache.Clear();
        lock (SummaryContentCache) SummaryContentCache.Clear();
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

    /// <summary>
    /// 收集 <paramref name="dir"/> 下的 summary.json。Grok 的布局固定是
    /// <c>sessions/&lt;urlencoded-cwd&gt;/&lt;id&gt;/summary.json</c>：先按层直取（每层一次枚举 + Exists），
    /// 只对「这一层没有 summary.json」的目录继续往下翻（深度 ≤ 5），兼容非常规旧布局。
    /// 旧实现无条件递归到每个 session 目录的全部文件，本机 1500 条历史要 4 s，首屏因此被拖慢。
    /// </summary>
    private static void WalkSummaryFiles(string dir, List<string> outList, int depth)
    {
        if (depth > 5) return;
        // 目录本身也可能就是一个 session 目录（旧布局）：收下它，但照样往下翻。
        var own = Path.Combine(dir, "summary.json");
        if (File.Exists(own)) outList.Add(own);
        string[] dirs;
        try
        {
            dirs = Directory.GetDirectories(dir);
        }
        catch
        {
            return;
        }
        foreach (var sub in dirs)
        {
            try
            {
                var summary = Path.Combine(sub, "summary.json");
                if (File.Exists(summary))
                {
                    outList.Add(summary);
                    continue;
                }
                WalkSummaryFiles(sub, outList, depth + 1);
            }
            catch
            {
                // 单条目不可读跳过。
            }
        }
    }


    /// <summary>一条 summary.json 的文件快照：路径 + 修改时间 + 字节数（分批加载按 mtime 从新到旧读）。</summary>
    public readonly record struct SummaryFileEntry(string Path, long MtimeMs, long Size);

    /// <summary>
    /// cwd 范围的 summary 文件快照，按 mtime 倒序。路径列表走目录 mtime 缓存，
    /// 这里只对命中路径做一次 stat；分批加载靠它把「最新的一批」排到最前面先解析。
    /// <paramref name="fallbackToAll"/> 为 false 时只用 cwd 的 urlencoded 候选目录，
    /// 由调用方决定「候选全部落空才退回整根扫描」（跨 home 根时不必为一条编码反复扫整盘）。
    /// </summary>
    public static List<SummaryFileEntry> SummaryFileEntries(string? cwd, string? home = null,
        bool fallbackToAll = true)
    {
        var root = GetGrokSessionsRoot(home);
        List<string> files;
        if (!string.IsNullOrEmpty(cwd))
        {
            files = SummaryFilesForCwd(root, cwd);
            if (files.Count == 0 && fallbackToAll) files = CachedSummaryFiles(root) ?? [];
        }
        else
        {
            files = CachedSummaryFiles(root) ?? [];
        }

        var entries = new List<SummaryFileEntry>(files.Count);
        foreach (var file in files)
        {
            try
            {
                var info = new FileInfo(file);
                if (!info.Exists) continue;
                entries.Add(new SummaryFileEntry(file,
                    new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds(), info.Length));
            }
            catch
            {
                // 权限 / 竞态：这一条当不存在，不影响其余历史。
            }
        }
        entries.Sort((a, b) => b.MtimeMs.CompareTo(a.MtimeMs));
        return entries;
    }

    public static GrokDiskSession? ReadSummary(string file)
    {
        try
        {
            var info = new FileInfo(file);
            if (!info.Exists) return null;
            return ReadSummary(file,
                new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds(), info.Length);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>按调用方已 stat 过的时间 / 大小读摘要（分批加载的索引阶段已经拿过一次，省第二次 stat）。</summary>
    public static GrokDiskSession? ReadSummary(string file, long mtimeMs, long size)
    {
        lock (SummaryContentCache)
        {
            if (SummaryContentCache.TryGetValue(file, out var hit) && hit.MtimeMs == mtimeMs && hit.Size == size)
            {
                Interlocked.Increment(ref _summaryCacheHits);
                // 缓存实例只读共享，调用方拿到副本：合并逻辑会补标题（MergeOne 会改写 Title）。
                return Clone(hit.Session);
            }
        }

        var parsed = ParseSummary(file, size);
        if (parsed is null) return null;
        lock (SummaryContentCache)
        {
            if (SummaryContentCache.Count >= SummaryContentCacheCapacity) SummaryContentCache.Clear();
            SummaryContentCache[file] = (mtimeMs, size, parsed);
        }
        return Clone(parsed);
    }

    /// <summary>真正读盘 + 解析一次；返回的对象归调用方。</summary>
    private static GrokDiskSession? ParseSummary(string file, long size)
    {
        try
        {
            var raw = File.ReadAllText(file);
            Interlocked.Increment(ref _summaryParses);
            Interlocked.Add(ref _summaryBytesRead, size);
            var j = JsonNode.Parse(raw) as JsonObject;
            if (j is null) return null;
            var info = j["info"] as JsonObject;
            var sessionId = info?["id"]?.GetValue<string>();
            if (string.IsNullOrEmpty(sessionId))
                sessionId = Path.GetFileName(Path.GetDirectoryName(file) ?? "");
            if (string.IsNullOrEmpty(sessionId)) return null;
            var title = (j["session_summary"]?.GetValue<string>() ?? "").Trim();
            return new GrokDiskSession
            {
                SessionId = sessionId,
                Cwd = info?["cwd"]?.GetValue<string>(),
                LoadCwd = info?["cwd"]?.GetValue<string>(),
                Title = title.Length > 0 ? title : null,
                CreatedAt = j["created_at"]?.GetValue<string>(),
                UpdatedAt = j["updated_at"]?.GetValue<string>(),
                ModelId = j["current_model_id"]?.GetValue<string>(),
                NumMessages = j["num_chat_messages"]?.GetValue<int>() ?? j["num_messages"]?.GetValue<int>(),
            };
        }
        catch
        {
            return null;
        }
    }

    private static GrokDiskSession Clone(GrokDiskSession s) => new()
    {
        SessionId = s.SessionId,
        Cwd = s.Cwd,
        LoadCwd = s.LoadCwd,
        Title = s.Title,
        CreatedAt = s.CreatedAt,
        UpdatedAt = s.UpdatedAt,
        ModelId = s.ModelId,
        NumMessages = s.NumMessages,
    };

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
                LoadCwd = s.LoadCwd,
                Title = s.Title,
                CreatedAt = s.CreatedAt,
                UpdatedAt = s.UpdatedAt,
                ModelId = s.ModelId,
                NumMessages = s.NumMessages,
            });
        }
        return result;
    }

    /// <summary>按 sessionId 查找一个会话（用于 session/load 的 cwd 解析）。</summary>
    public static GrokDiskSession? FindSession(string sessionId, string? cwd = null, string? home = null)
    {
        var root = GetGrokSessionsRoot(home);
        var files = !string.IsNullOrEmpty(cwd) ? SummaryFilesForCwd(root, cwd) : [];
        if (FindInFiles(files, sessionId) is { } scoped) return scoped;
        var all = CachedSummaryFiles(root);
        if (all is null || ReferenceEquals(all, files)) return null;
        return FindInFiles(all, sessionId);
    }

    /// <summary>
    /// 在候选 summary 里找一条会话：目录名即会话 id（<c>sessions/&lt;cwd&gt;/&lt;id&gt;/summary.json</c>），
    /// 先按路径命中，免去逐条读盘 + 反序列化全部 summary（本机上千条时这段要数秒）；
    /// 非常规布局再逐条读内容比对。
    /// </summary>
    private static GrokDiskSession? FindInFiles(List<string> files, string sessionId) =>
        FindFileIn(files, sessionId) is { } file ? ReadSummary(file) : null;

    /// <summary>
    /// 按 sessionId 找到会话目录（<c>summary.json</c> 所在目录），供读取 <c>updates.jsonl</c>。
    /// 与 <see cref="FindSession"/> 同样的作用域优先、全量回退。
    /// </summary>
    public static string? FindSessionDirectory(string sessionId, string? cwd = null, string? home = null)
    {
        var root = GetGrokSessionsRoot(home);
        var scoped = !string.IsNullOrEmpty(cwd) ? SummaryFilesForCwd(root, cwd) : [];
        if (FindFileIn(scoped, sessionId) is { } scopedFile) return Path.GetDirectoryName(scopedFile);
        var all = CachedSummaryFiles(root);
        if (all is null || ReferenceEquals(all, scoped)) return null;
        return FindFileIn(all, sessionId) is { } file ? Path.GetDirectoryName(file) : null;
    }

    private static string? FindFileIn(List<string> files, string sessionId)
    {
        foreach (var f in files)
        {
            if (!string.Equals(Path.GetFileName(Path.GetDirectoryName(f)), sessionId, StringComparison.OrdinalIgnoreCase))
                continue;
            if (ReadSummary(f) is { } hit && string.Equals(hit.SessionId, sessionId, StringComparison.OrdinalIgnoreCase))
                return f;
        }
        foreach (var f in files)
        {
            if (ReadSummary(f) is { } s && string.Equals(s.SessionId, sessionId, StringComparison.OrdinalIgnoreCase))
                return f;
        }
        return null;
    }

    /// <summary>
    /// session/load 时优先用 summary.json 里 Grok 写入的 Windows 风格 cwd；
    /// 正斜杠 cwd 在 Grok 下常 FS_NOT_FOUND。
    /// </summary>
    public static string ResolveLoadCwd(string sessionId, string fallbackCwd, string? home = null)
    {
        // 先用调用方 cwd 缩小范围，跨工作区（记录 cwd 不同）再落到全量查找。
        var disk = FindSession(sessionId, fallbackCwd, home);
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
