using System.Text.Json;
using System.Text.Json.Nodes;

namespace Coax.Desktop.Services;

/// <summary>一条快速打开结果（相对路径 + 展示分段 + 是否最近使用）。</summary>
public sealed record QuickOpenHit(string AbsolutePath, string RelativePath, string Name, string Directory, int Score, bool Recent);

/// <summary>
/// Ctrl+P 的文件索引：只扫路径、不读正文；扫描在后台线程，最近打开 / agent 读写过的文件
/// 即时可搜并加权。持久化只存相对路径（每工作区最多 200 条），换机器 / 换盘符不受影响。
/// </summary>
public sealed class QuickOpenService
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, WorkspaceIndex> Indexes = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>已建成文件索引的工作区（最近使用在前）；超过 <see cref="MaxBuiltIndexes"/> 时丢最旧的表。</summary>
    private static readonly List<WorkspaceIndex> BuiltOrder = [];
    private static bool _persistDirty;
    private static bool _shutdown;
    private static Timer PersistTimer = new(_ => FlushPersist(), null, Timeout.Infinite, Timeout.Infinite);

    /// <summary>测试缝：实际执行写盘的次数（Shutdown 幂等 / 停用后排程不再落盘的证据）。</summary>
    internal static int FlushCountForTest;

    /// <summary>测试缝：是否已进入退出收尾。</summary>
    internal static bool ShutdownForTest => _shutdown;

    /// <summary>测试缝：是否还有待写盘的脏标记（收尾后 Touch 不再排程写盘的确定性证据）。</summary>
    internal static bool PersistDirtyForTest => _persistDirty;

    /// <summary>单个工作区最多扫这么多文件；再大的仓库（UE 源码）用最近文件 + 前缀匹配仍然可用。</summary>
    private const int MaxFiles = 120_000;

    private const int MaxRecentPerWorkspace = 200;

    private const int RecentBonus = 1500;

    /// <summary>同时保留完整文件索引的工作区数；超出的只留最近列表，下次打开再扫。</summary>
    private const int MaxBuiltIndexes = 2;

    /// <summary>搜索时累积到这么多命中就先折半，避免宽查询在大仓库上分配几十万条记录。</summary>
    private const int GatherCap = 256;

    private static readonly HashSet<string> SkipDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".svn", ".hg", "bin", "obj", "node_modules", "dist", "build", "out", "target",
        ".vs", ".idea", ".vscode", ".cache", ".tmp", ".next", ".nuxt", "coverage",
        "artifacts", "packages", "library", "temp", "saved", "intermediate", "derivedatacache",
        "intermediate", "binaries", "cmake-build-debug", "cmake-build-release",
    };

    /// <summary>索引里的相对路径（正斜杠归一）。启动扫描完成前为 null。</summary>
    private sealed class WorkspaceIndex
    {
        /// <summary>规范化的工作区键（索引字典键）。</summary>
        public required string Root { get; init; }
        /// <summary>写回 <c>&lt;workspace&gt;/.vscode/.wci/quick-open.json</c> 时用的原始工作区路径。</summary>
        public required string SourceRoot { get; init; }
        public volatile string[]? Files;
        public volatile bool Building;
        public long BuiltAtTicks;
        public bool PersistDirty;
        public readonly List<string> Recent = [];
        public readonly HashSet<string> RecentSet = new(StringComparer.OrdinalIgnoreCase);
    }

    static QuickOpenService()
    {
        PersistTimer.Change(Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>取最近列表（相对路径，最新在前）。</summary>
    public static IReadOnlyList<string> Recent(string root)
    {
        var index = GetIndex(root);
        lock (index.Recent)
        {
            return index.Recent.ToArray();
        }
    }

    /// <summary>记录一次用户打开或 agent 读写；相同路径提到最前。</summary>
    public static void Touch(string root, string absoluteOrRelative)
    {
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(absoluteOrRelative)) return;
        var rel = ToRelative(root, absoluteOrRelative);
        if (rel.Length == 0) return;
        var index = GetIndex(root);
        lock (index.Recent)
        {
            if (index.RecentSet.Contains(rel))
            {
                index.Recent.RemoveAll(p => string.Equals(p, rel, StringComparison.OrdinalIgnoreCase));
            }
            else
            {
                index.RecentSet.Add(rel);
            }
            index.Recent.Insert(0, rel);
            while (index.Recent.Count > MaxRecentPerWorkspace)
            {
                var dropped = index.Recent[^1];
                index.Recent.RemoveAt(index.Recent.Count - 1);
                index.RecentSet.Remove(dropped);
            }
        }
        SavePersisted(root, index);
    }

    /// <summary>启动（或复用）后台扫描；扫描完成时回调一次（在后台线程）。</summary>
    public static void EnsureBuilt(string root, Action? ready = null)
    {
        if (string.IsNullOrWhiteSpace(root)) return;
        var index = GetIndex(root);
        bool built, start;
        lock (index)
        {
            built = index.Files is not null;
            start = !built && !index.Building;
            if (start) index.Building = true;
        }
        if (built)
        {
            MarkBuilt(index);
            ready?.Invoke();
            return;
        }
        if (!start) return;
        _ = Task.Run(() =>
        {
            try
            {
                var files = Scan(root);
                lock (index)
                {
                    index.Files = files;
                    index.BuiltAtTicks = Environment.TickCount64;
                    index.Building = false;
                }
                MarkBuilt(index);
                StartTrace.Mark($"quickopen.built files={files.Length}");
            }
            catch (Exception ex)
            {
                lock (index) index.Building = false;
                StartTrace.Mark($"quickopen.build.fail {ex.GetType().Name}");
            }
            try { ready?.Invoke(); } catch (Exception) { /* 订阅方已关闭 */ }
        });
    }

    /// <summary>记录工作区索引的使用顺序；超出上限时把最旧那张文件表丢掉（最近列表保留）。</summary>
    private static void MarkBuilt(WorkspaceIndex index)
    {
        lock (Gate)
        {
            var at = BuiltOrder.IndexOf(index);
            if (at >= 0) BuiltOrder.RemoveAt(at);
            BuiltOrder.Insert(0, index);
            while (BuiltOrder.Count > MaxBuiltIndexes)
            {
                var old = BuiltOrder[^1];
                BuiltOrder.RemoveAt(BuiltOrder.Count - 1);
                lock (old) old.Files = null;
            }
        }
    }

    /// <summary>
    /// 文件引用回退搜索（对齐 ChatACP 的 Go to File 分支）：直接路径不存在时按「路径后缀 →
    /// 文件名」在索引里找。索引尚未建好时做一次有预算的定向扫描，避免第一次点击静默失败。
    /// 返回绝对路径；找不到返回 null。
    /// </summary>
    public static Task<string?> ResolveAsync(string root, string reference)
    {
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(reference))
            return Task.FromResult<string?>(null);

        return Task.Run(() =>
        {
            try
            {
                var absolute = Path.IsPathRooted(reference)
                    ? Path.GetFullPath(reference)
                    : Path.GetFullPath(Path.Combine(root, reference));
                if (RemoteFs.FileExists(absolute)) return absolute;
            }
            catch (Exception)
            {
                // 非法路径继续走索引。
            }

            var normalized = reference.Replace('\\', '/').TrimStart('.', '/');
            if (normalized.Length == 0) return null;
            var baseline = NameSpan(normalized).ToString();
            if (baseline.Length == 0) return null;

            var index = GetIndex(root);
            var files = index.Files;
            var best = files is not null
                ? BestMatch(files, normalized, baseline)
                : null;
            if (best is not null) return ToAbsolute(root, best);

            if (RemoteFs.IsRemote)
            {
                var remoteFiles = RemoteFs.WalkFilesCached(root, MaxFiles);
                var remoteBest = BestMatch(remoteFiles, normalized, baseline);
                return remoteBest is null ? null : ToAbsolute(root, remoteBest);
            }
            // 索引没建好：只按文件名做一次限时扫描（跳过 SkipDirs），最多 1 秒。
            return ScanForReference(root, normalized, baseline, TimeSpan.FromMilliseconds(1000));
        });
    }

    private static string? BestMatch(string[] files, string normalized, string baseline)
    {
        var best = "";
        var bestScore = int.MinValue;
        foreach (var rel in files)
        {
            var score = Rank(rel, normalized, baseline);
            if (score < 0) continue;
            // 完全等于引用、或以「/引用」结尾：直接命中，不必再比。
            if (score >= RankExact) return rel;
            if (score > bestScore)
            {
                bestScore = score;
                best = rel;
            }
        }
        return best.Length > 0 ? best : null;
    }

    private const int RankExact = 1_000_000;

    /// <summary>
    /// 回退搜索的排名（设计文档 §2.2「路径段顺序 + basename」）：
    /// 先按文件名相等筛选，再按从尾部开始的连续路径段匹配数计分，同分取更短的相对路径。
    /// </summary>
    private static int Rank(string rel, string normalized, string baseline)
    {
        if (!NameSpan(rel).Equals(baseline, StringComparison.OrdinalIgnoreCase)) return -1;
        if (rel.Equals(normalized, StringComparison.OrdinalIgnoreCase)) return RankExact;
        if (rel.EndsWith("/" + normalized, StringComparison.OrdinalIgnoreCase)) return RankExact - 1;

        string[] want = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        string[] have = rel.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var matched = 0;
        for (int i = want.Length - 1, j = have.Length - 1; i >= 0 && j >= 0; i--, j--)
        {
            if (!want[i].Equals(have[j], StringComparison.OrdinalIgnoreCase)) break;
            matched++;
        }
        // 段匹配优先，其次更短的路径（同名的深层副本更可能是噪声）。
        return matched * 1000 - rel.Length;
    }

    private static string ToAbsolute(string root, string relative) =>
        Path.IsPathRooted(relative)
            ? relative
            : Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));

    private static string? ScanForReference(string root, string normalized, string baseline, TimeSpan budget)
    {
        var started = Environment.TickCount64;
        var best = "";
        var bestScore = int.MinValue;
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            if (Environment.TickCount64 - started > budget.TotalMilliseconds) break;
            var dir = stack.Pop();
            try
            {
                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    var name = Path.GetFileName(sub);
                    if (SkipDirs.Contains(name) || name.StartsWith('.')) continue;
                    stack.Push(sub);
                }
                foreach (var file in Directory.EnumerateFiles(dir))
                {
                    if (!string.Equals(Path.GetFileName(file), baseline, StringComparison.OrdinalIgnoreCase)) continue;
                    var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
                    var score = Rank(rel, normalized, baseline);
                    if (score >= RankExact) return file;
                    if (score <= bestScore) continue;
                    bestScore = score;
                    best = file;
                }
            }
            catch (Exception)
            {
                // 权限 / 已删除的目录：跳过这一支。
            }
        }
        return best.Length > 0 ? best : null;
    }

    /// <summary>查询（后台线程安全）：空查询返回最近文件；否则按文件名 / 路径 + 最近使用加权排序。</summary>
    public static IReadOnlyList<QuickOpenHit> Search(string root, string query, int limit = 40)
    {
        var index = GetIndex(root);
        string[] recent;
        lock (index.Recent) recent = index.Recent.ToArray();
        var recentRank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < recent.Length; i++) recentRank[recent[i]] = i;

        var files = index.Files;
        var terms = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var hits = new List<QuickOpenHit>(Math.Min(limit * 4, 200));

        if (terms.Length == 0)
        {
            // 空查询只列最近（用户刚打开 / agent 读写过）；没有记录时才给索引起点的前 N 条。
            foreach (var rel in recent.Take(limit))
                hits.Add(Make(root, rel, RecentBonus, true));
            if (hits.Count == 0 && files is not null)
            {
                foreach (var rel in files.Take(limit))
                    hits.Add(Make(root, rel, 0, false));
            }
            return hits;
        }

        if (files is not null)
        {
            // 只收集 (分数, 下标)：命中的每个文件都不建字符串 / QuickOpenHit，避免宽查询分配几十 MB。
            // 最近文件用「文件下标 → 名次」表示：200 条二分查找比 10 万次字符串哈希便宜得多。
            Dictionary<int, int>? recentIndices = null;
            if (recent.Length > 0)
            {
                recentIndices = new Dictionary<int, int>(recent.Length);
                for (var r = 0; r < recent.Length; r++)
                {
                    var at = Array.BinarySearch(files, recent[r], StringComparer.OrdinalIgnoreCase);
                    if (at >= 0) recentIndices[at] = r;
                }
            }

            // 大仓库按核分块并行扫；每块只留自己的前 128，合并后再取前 40（128 ≥ 40，结果与全量排序一致）。
            var candidates = files.Length >= 20_000
                ? GatherParallel(files, terms, recentIndices)
                : Gather(files, terms, recentIndices, 0, files.Length);
            candidates.Sort((a, b) => CompareCandidates(a, b, files));
            foreach (var (score, i) in candidates.Take(limit))
                hits.Add(Make(root, files[i], score, recentIndices?.ContainsKey(i) == true));
        }
        // 扫描未完成（或仓库太大）时也保证最近文件可命中。
        foreach (var rel in recent)
        {
            if (hits.Any(h => string.Equals(h.RelativePath, rel, StringComparison.OrdinalIgnoreCase))) continue;
            var score = Score(rel, terms, out var matched);
            if (!matched) continue;
            if (recentRank.TryGetValue(rel, out var rank)) score += RecentBonus - Math.Min(rank * 5, 400);
            hits.Add(Make(root, rel, score, true));
        }

        hits.Sort(CompareHits);
        return hits.Take(limit).ToList();
    }

    private static List<(int Score, int Index)> GatherParallel(string[] files, string[] terms,
        Dictionary<int, int>? recentIndices)
    {
        var parts = Math.Clamp(Environment.ProcessorCount, 2, 16);
        var chunk = (files.Length + parts - 1) / parts;
        var partial = new List<(int Score, int Index)>[parts];
        Parallel.For(0, parts, p =>
        {
            var start = p * chunk;
            var end = Math.Min(files.Length, start + chunk);
            partial[p] = start < end ? Gather(files, terms, recentIndices, start, end) : [];
        });
        var all = new List<(int Score, int Index)>(parts * (GatherCap / 2));
        foreach (var part in partial) all.AddRange(part);
        return all;
    }

    /// <summary>在 [start, end) 上打分，块内只保留分数最高的一批（阈值剪枝 + 一次折半）。</summary>
    private static List<(int Score, int Index)> Gather(string[] files, string[] terms,
        Dictionary<int, int>? recentIndices, int start, int end)
    {
        var list = new List<(int Score, int Index)>(GatherCap + 1);
        var minKept = 0;
        for (var i = start; i < end; i++)
        {
            var score = Score(files[i], terms, out var matched);
            if (!matched) continue;
            var rank = -1;
            var isRecent = recentIndices is not null && recentIndices.TryGetValue(i, out rank);
            // 候选已满：连最近加权都追不上当前末位就直接跳过，大仓库上的宽查询不再进候选表。
            if (list.Count >= GatherCap && score + (isRecent ? RecentBonus : 0) < minKept) continue;
            if (isRecent) score += RecentBonus - Math.Min(rank * 5, 400);
            if (score <= 0) continue;
            list.Add((score, i));
            if (list.Count >= GatherCap)
            {
                TrimCandidates(list, files);
                minKept = list[^1].Score;
            }
        }
        return list;
    }

    /// <summary>宽查询的累积上限：命中过多时只留分数最高的半批，最终排序口径与这里一致。</summary>
    private static void TrimCandidates(List<(int Score, int Index)> candidates, string[] files)
    {
        candidates.Sort((a, b) => CompareCandidates(a, b, files));
        candidates.RemoveRange(GatherCap / 2, candidates.Count - GatherCap / 2);
    }

    private static int CompareCandidates((int Score, int Index) a, (int Score, int Index) b, string[] files)
    {
        var byScore = b.Score.CompareTo(a.Score);
        if (byScore != 0) return byScore;
        var pa = files[a.Index];
        var pb = files[b.Index];
        var byLength = pa.Length.CompareTo(pb.Length);
        return byLength != 0 ? byLength : string.Compare(pa, pb, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>排序口径：分数降序 → 短路径优先 → 路径字典序。</summary>
    private static int CompareHits(QuickOpenHit a, QuickOpenHit b)
    {
        var byScore = b.Score.CompareTo(a.Score);
        if (byScore != 0) return byScore;
        var byLength = a.RelativePath.Length.CompareTo(b.RelativePath.Length);
        return byLength != 0 ? byLength : string.Compare(a.RelativePath, b.RelativePath, StringComparison.OrdinalIgnoreCase);
    }

    private static QuickOpenHit Make(string root, string rel, int score, bool recent)
    {
        var name = Path.GetFileName(rel);
        var dir = Path.GetDirectoryName(rel)?.Replace('\\', '/') ?? "";
        var abs = Path.IsPathRooted(rel) ? rel : Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
        return new QuickOpenHit(abs, rel.Replace('\\', '/'), name, dir, score, recent);
    }

    /// <summary>打分：文件名命中 > 路径命中；多词按全部命中计；文件名子序列匹配兜底。
    /// 直接在 span 上比较，避免每个文件每次查询都分配文件名 / 小写副本。</summary>
    private static int Score(ReadOnlySpan<char> rel, string[] terms, out bool matched)
    {
        matched = true;
        var name = NameSpan(rel);
        var score = 0;
        foreach (var term in terms)
        {
            var t = term.AsSpan();
            int termScore;
            if (name.Equals(t, StringComparison.OrdinalIgnoreCase)) termScore = 1200;
            else if (name.StartsWith(t, StringComparison.OrdinalIgnoreCase)) termScore = 900;
            else if (name.Contains(t, StringComparison.OrdinalIgnoreCase)) termScore = 700;
            else if (rel.Contains(t, StringComparison.OrdinalIgnoreCase)) termScore = 320;
            else if (Fuzzy(name, t)) termScore = 120;
            else
            {
                matched = false;
                return 0;
            }
            score += termScore;
        }
        // 短路径优先（同名文件在浅层目录更可能是目标）。
        score += Math.Max(0, 80 - rel.Length / 3);
        return score;
    }

    private static ReadOnlySpan<char> NameSpan(ReadOnlySpan<char> rel)
    {
        var slash = rel.LastIndexOf('/');
        return slash < 0 ? rel : rel[(slash + 1)..];
    }

    /// <summary>子序列匹配（大小写不敏感），只对文件名做，成本 O(name)。</summary>
    private static bool Fuzzy(ReadOnlySpan<char> name, ReadOnlySpan<char> term)
    {
        var i = 0;
        foreach (var ch in name)
        {
            if (char.ToLowerInvariant(ch) != char.ToLowerInvariant(term[i])) continue;
            if (++i == term.Length) return true;
        }
        return i == term.Length;
    }

    private static string[] Scan(string root)
    {
        if (RemoteFs.IsRemote)
        {
            var remoteFiles = RemoteFs.WalkFilesCached(root, MaxFiles);
            var sorted = (string[])remoteFiles.Clone();
            Array.Sort(sorted, StringComparer.OrdinalIgnoreCase);
            return sorted;
        }
        var files = new List<string>(4096);
        var stack = new Stack<string>();
        stack.Push(root);
        // 枚举出来的就是绝对路径：直接截掉根前缀 + 一次分配做分隔符归一，
        // 比每个文件都调 Path.GetRelativePath + Replace 快一个量级。
        var rootLen = root.TrimEnd('\\', '/').Length + 1;
        while (stack.Count > 0 && files.Count < MaxFiles)
        {
            var dir = stack.Pop();
            try
            {
                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    var name = Path.GetFileName(sub);
                    if (SkipDirs.Contains(name) || name.StartsWith('.')) continue;
                    stack.Push(sub);
                }
                foreach (var file in Directory.EnumerateFiles(dir))
                {
                    if (file.Length <= rootLen) continue;
                    files.Add(string.Create(file.Length - rootLen, (File: file, RootLen: rootLen), static (span, s) =>
                    {
                        var src = s.File.AsSpan(s.RootLen);
                        for (var i = 0; i < span.Length; i++) span[i] = src[i] == '\\' ? '/' : src[i];
                    }));
                    if (files.Count >= MaxFiles) break;
                }
            }
            catch (Exception)
            {
                // 权限 / 已删除的目录：跳过这一支。
            }
        }
        files.Sort(StringComparer.OrdinalIgnoreCase);
        return files.ToArray();
    }

    private static WorkspaceIndex GetIndex(string root)
    {
        var key = Normalize(root);
        lock (Gate)
        {
            if (Indexes.TryGetValue(key, out var index)) return index;
            index = new WorkspaceIndex { Root = key, SourceRoot = root };
            try
            {
                // 最近文件跟着工作区走：<workspace>/.vscode/.wci/quick-open.json（SSH 模式经远端读写）。
                var text = WorkspaceStore.ReadAllText(QuickOpenStorePath(root));
                JsonArray? saved = null;
                if (!string.IsNullOrWhiteSpace(text))
                {
                    var node = JsonNode.Parse(text);
                    saved = node as JsonArray ?? (node as JsonObject)?["recent"] as JsonArray;
                }
                if (saved is not null)
                {
                    foreach (var node in saved)
                    {
                        if (node is not JsonValue value || !value.TryGetValue<string>(out var rel)) continue;
                        if (string.IsNullOrWhiteSpace(rel) || !index.RecentSet.Add(rel)) continue;
                        index.Recent.Add(rel);
                        if (index.Recent.Count >= MaxRecentPerWorkspace) break;
                    }
                }
            }
            catch (Exception)
            {
                // 损坏 / 不可读按空最近列表处理。
            }
            Indexes[key] = index;
            return index;
        }
    }

    private static string QuickOpenStorePath(string root) =>
        Path.Combine(root, ".vscode", ".wci", "quick-open.json");

    private static string Normalize(string root)
    {
        try { return Path.GetFullPath(root).TrimEnd('\\', '/'); }
        catch { return root.TrimEnd('\\', '/'); }
    }

    private static string ToRelative(string root, string path)
    {
        try
        {
            var abs = Path.IsPathRooted(path) ? Path.GetFullPath(path) : Path.GetFullPath(Path.Combine(root, path));
            var rel = Path.GetRelativePath(root, abs);
            if (rel.StartsWith("..", StringComparison.Ordinal)) return "";
            return rel.Replace('\\', '/');
        }
        catch { return ""; }
    }

    private static void SavePersisted(string root, WorkspaceIndex index)
    {
        lock (Gate)
        {
            if (_shutdown) return;
            index.PersistDirty = true;
            _persistDirty = true;
            PersistTimer.Change(1500, Timeout.Infinite);
        }
    }

    private static void FlushPersist()
    {
        List<WorkspaceIndex> pending;
        lock (Gate)
        {
            if (!_persistDirty) return;
            _persistDirty = false;
            pending = Indexes.Values.Where(index => index.PersistDirty).ToList();
            foreach (var index in pending) index.PersistDirty = false;
        }
        if (pending.Count == 0) return;
        FlushCountForTest++;
        foreach (var index in pending)
        {
            try
            {
                var array = new JsonArray();
                lock (index.Recent)
                {
                    foreach (var rel in index.Recent) array.Add((JsonNode?)JsonValue.Create(rel));
                }
                var payload = new JsonObject { ["version"] = 1, ["recent"] = array };
                WorkspaceStore.WriteAllText(QuickOpenStorePath(index.SourceRoot),
                    payload.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception ex)
            {
                StartTrace.Mark($"quickopen.persist.fail {ex.GetType().Name}");
            }
        }
    }

    /// <summary>
    /// C-13：进程退出前收尾（幂等）：把待写盘内容落盘一次并释放静态持久化计时器；
    /// 收尾之后 <see cref="Touch"/> 只更新内存最近列表，不再排程写盘。
    /// </summary>
    public static void Shutdown()
    {
        lock (Gate)
        {
            if (_shutdown) return;
            _shutdown = true;
            FlushPersist();
            PersistTimer.Dispose();
        }
    }

    /// <summary>B4-2：组合根启动时显式初始化索引与持久化（幂等；最近列表改为按工作区懒加载）。</summary>
    public static void EnsureInitialized()
    {
    }

    /// <summary>测试缝：恢复未收尾状态并重建持久化计时器（仅测试用，避免静态状态串扰）。</summary>
    internal static void ResetForTest()
    {
        lock (Gate)
        {
            PersistTimer.Dispose();
            PersistTimer = new Timer(_ => FlushPersist(), null, Timeout.Infinite, Timeout.Infinite);
            _shutdown = false;
            _persistDirty = false;
            FlushCountForTest = 0;
        }
    }
}
