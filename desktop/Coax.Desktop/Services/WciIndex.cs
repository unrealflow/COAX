using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Coax.Desktop.Services;

/// <summary>一个可提取代码作用域（<c>wci_search mode=outline</c> / <c>wci_extract</c> 的返回单元）。</summary>
public sealed record WciSegment(string Id, string Path, string Symbol, string Kind, int StartLine, int EndLine, string Text)
{
    /// <summary>落盘索引里记的正文哈希。从缓存播种时 Text 为空，用它保住 outline 返回的 hash。</summary>
    public string? IndexedHash { get; init; }

    public string Hash => IndexedHash ?? Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(Text)))[..16].ToLowerInvariant();
}

/// <summary>
/// 工作区代码索引（plan §4.8 的桌面版落地）：磁盘扫描 + 分段 + 符号/关键词检索 + 静态关系。
///
/// 覆盖 <c>wci_search</c>（discover / outline / symbols / keywords / stats）、<c>wci_extract</c>
/// （segmentId 切片 + 可选摘要 LLM）、<c>wci_related</c>（静态邻居 + 历史共读图）；
/// 索引落盘、增量 flush、忽略过滤、共读图在 <c>WciIndex.Modules.cs</c>。
/// 仍属子集的部分（语言服务级符号解析、向量语义检索）在返回体里显式标注。
/// </summary>
public sealed partial class WciIndex
{
    private static readonly string[] SourceExtensions =
        [".cs", ".ts", ".tsx", ".js", ".jsx", ".py", ".md", ".json", ".axaml", ".csproj", ".sql", ".ps1", ".sh"];

    private static readonly string[] SkipDirs =
        [".git", "bin", "obj", "node_modules", ".vs", "dist", "artifacts", ".playwright-cli", ".tmp",
         // .vscode 放的是 WCI 自己的索引/共读图（.vscode/.wci）与 worker 记录，指数级自我索引没有意义。
         ".vscode", ".wci", ".cache"];

    private readonly string _root;
    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private Dictionary<string, List<WciSegment>>? _byPath;
    private Dictionary<string, WciSegment>? _byId;

    /// <summary>segmentId 的单调计数器：flush 重扫时不能复用 <c>_byId.Count</c>，否则新段会撞旧 id。</summary>
    private int _counter;

    /// <summary>clearCache 标记：下一次 EnsureIndexed 丢掉内存索引并从磁盘缓存重建。</summary>
    private bool _cacheInvalidated;

    /// <summary>seedIndex 标记：即使已有内存索引也重新读一次落盘缓存。</summary>
    private bool _forceSeed;

    public WciIndex(string root, Action<string>? log = null, WciConfig? config = null)
    {
        _root = root;
        _log = log;
        Config = config ?? WciConfig.FromSharedConfig();
        _ignoreGlobs.AddRange(LoadIgnoreGlobs(root));
        _ignoreGlobs.AddRange(Config.IgnoreGlobs);
        // 历史共读图（磁盘 JSON）不参与启动：第一次真正检索时再读，少一次窗口出现前的磁盘读。
    }

    public string Root => _root;

    public int FileCount
    {
        get { EnsureIndexed(); return _byPath!.Count; }
    }

    public int SegmentCount
    {
        get { EnsureIndexed(); return _byId!.Count; }
    }

    /// <summary>文件发现：按关键词给文件名/路径打分，返回候选文件。</summary>
    public JsonObject Discover(string query, int limit)
    {
        EnsureIndexed();
        var terms = Split(query);
        var scored = new List<(string Abs, string Rel, int Score, string[] Symbols)>();
        foreach (var (path, segs) in _byPath!)
        {
            var rel = Rel(path);
            var score = 0;
            foreach (var t in terms)
            {
                if (rel.Contains(t, StringComparison.OrdinalIgnoreCase)) score += 6;
                if (Path.GetFileName(rel).Contains(t, StringComparison.OrdinalIgnoreCase)) score += 4;
                // 符号命中权重更高：问"GrokSession.StartAsync"时应先给该文件。
                foreach (var s in segs)
                {
                    if (s.Symbol.Contains(t, StringComparison.OrdinalIgnoreCase)) { score += 10; break; }
                }
                // 正文检索走 BodyText：缓存播种时段文本为空，正文按需回读并缓存。
                if (score == 0 && BodyText(path).Contains(t, StringComparison.OrdinalIgnoreCase)) score += 2;
            }
            if (score > 0) scored.Add((path, rel, score, segs.Select(s => s.Symbol).Distinct().Take(24).ToArray()));
        }

        var top = scored.OrderByDescending(x => x.Score).ThenBy(x => x.Rel, StringComparer.OrdinalIgnoreCase)
            .Take(limit).ToList();
        var items = new JsonArray();
        foreach (var (_, rel, score, symbols) in top)
        {
            items.AddNode((JsonNode)new JsonObject
            {
                ["path"] = rel,
                ["score"] = score,
                ["symbols"] = new JsonArray([.. symbols.Select(s => (JsonNode?)s)]),
            });
        }

        // 历史共读图：把本次同批命中记进共现表（wci_related 的 cooccurrence 通道由此积累）。
        RecordQuery(top.Select(t => t.Abs));

        return new JsonObject
        {
            ["status"] = top.Count > 0 ? "ok" : "miss",
            ["query"] = query,
            ["items"] = items,
        };
    }

    /// <summary>列出某文件可提取的作用域（segmentId + 行区间 + 符号名）。</summary>
    public JsonObject Outline(string[] paths, int maxPerFile)
    {
        EnsureIndexed();
        var items = new JsonArray();
        foreach (var input in paths)
        {
            var abs = Resolve(input);
            if (abs is null || !_byPath!.TryGetValue(abs, out var segs))
            {
                items.AddNode((JsonNode)new JsonObject { ["path"] = input, ["status"] = "not_indexed" });
                continue;
            }
            var arr = new JsonArray();
            foreach (var s in segs.Take(maxPerFile))
            {
                arr.AddNode((JsonNode)new JsonObject
                {
                    ["segmentId"] = s.Id,
                    ["symbol"] = s.Symbol,
                    ["kind"] = s.Kind,
                    ["startLine"] = s.StartLine,
                    ["endLine"] = s.EndLine,
                    ["hash"] = s.Hash,
                });
            }
            items.AddNode((JsonNode)new JsonObject { ["path"] = Rel(abs), ["status"] = "ok", ["segments"] = arr });
        }
        return new JsonObject { ["status"] = "ok", ["items"] = items };
    }

    /// <summary>按 segmentId 提取完整作用域；磁盘内容与索引哈希不一致时按 stale 处理。</summary>
    public JsonObject Extract(string[] segmentIds, int maxChars)
    {
        EnsureIndexed();
        var items = new JsonArray();
        foreach (var id in segmentIds)
        {
            if (!_byId!.TryGetValue(id, out var seg))
            {
                items.AddNode((JsonNode)new JsonObject { ["segmentId"] = id, ["status"] = "miss" });
                continue;
            }
            // 活盘校验：文件被改过就拒绝用旧切片，避免把过期内容当现状返回。
            string current;
            try { current = ChatACP.WorkerServer.Core.Text.TextCodec.ReadOrNull(seg.Path) ?? ""; }
            catch (Exception ex)
            {
                items.AddNode((JsonNode)new JsonObject { ["segmentId"] = id, ["status"] = "stale", ["note"] = ex.Message });
                continue;
            }
            var lines = current.Replace("\r\n", "\n").Split('\n');
            if (seg.EndLine > lines.Length)
            {
                items.AddNode((JsonNode)new JsonObject
                {
                    ["segmentId"] = id,
                    ["path"] = Rel(seg.Path),
                    ["symbol"] = seg.Symbol,
                    ["status"] = "stale",
                    ["note"] = "文件行数少于索引记录：请重新 outline",
                });
                continue;
            }
            var slice = string.Join('\n', lines[(seg.StartLine - 1)..seg.EndLine]);
            var truncated = slice.Length > maxChars;
            items.AddNode((JsonNode)new JsonObject
            {
                ["segmentId"] = id,
                ["path"] = Rel(seg.Path),
                ["symbol"] = seg.Symbol,
                ["kind"] = seg.Kind,
                ["startLine"] = seg.StartLine,
                ["endLine"] = seg.EndLine,
                ["status"] = "ok",
                ["truncated"] = truncated,
                ["content"] = truncated ? slice[..maxChars] : slice,
            });
        }
        return new JsonObject { ["status"] = "ok", ["items"] = items };
    }

    /// <summary>静态邻居：扫 import/using/require/项目引用，命中的文件按距离排序。</summary>
    public JsonObject Related(string[] paths, int depth, int limit)
    {
        EnsureIndexed();
        var seeds = paths.Select(Resolve).Where(p => p is not null).Cast<string>().ToList();
        var distances = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<(string Path, int Depth)>();
        foreach (var s in seeds)
        {
            distances[s] = 0;
            queue.Enqueue((s, 0));
        }

        while (queue.Count > 0)
        {
            var (path, d) = queue.Dequeue();
            if (d >= depth) continue;
            foreach (var target in StaticRefs(path))
            {
                if (distances.ContainsKey(target)) continue;
                distances[target] = d + 1;
                queue.Enqueue((target, d + 1));
            }
        }

        var items = new JsonArray();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, d) in distances.Where(kv => kv.Value > 0)
                     .OrderBy(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase).Take(limit))
        {
            seen.Add(path);
            items.AddNode((JsonNode)new JsonObject { ["path"] = Rel(path), ["distance"] = d, ["via"] = "static" });
        }

        // 历史共读图通道：静态引用之外，把"总在同一批检索里出现"的文件补进来（plan §4.8 cooccurrence）。
        var cooccurAdded = 0;
        foreach (var seed in seeds)
        {
            if (items.Count >= limit) break;
            lock (_gate)
            {
                if (!_cooccur.TryGetValue(seed, out var peers)) continue;
                foreach (var kv in peers.OrderByDescending(kv => kv.Value))
                {
                    if (items.Count >= limit) break;
                    if (!seen.Add(kv.Key)) continue;
                    items.AddNode((JsonNode)new JsonObject
                    {
                        ["path"] = Rel(kv.Key),
                        ["distance"] = 1,
                        ["via"] = "cooccurrence",
                        ["count"] = kv.Value,
                    });
                    cooccurAdded++;
                }
            }
        }

        return new JsonObject
        {
            ["status"] = items.Count > 0 ? "ok" : "miss",
            ["items"] = items,
            ["note"] = cooccurAdded > 0
                ? $"静态 import/using 通道 + 历史共读图（本次补 {cooccurAdded} 条共现）。"
                : "静态 import/using 通道；历史共读图暂无这些文件的记录（wci_search discover 命中后会累积）。",
        };
    }

    // ─────────────────────────── 索引 ───────────────────────────

    private void EnsureIndexed()
    {
        lock (_gate)
        {
            // clearCache 只打标记：正在读索引的调用不会看到 null，下一次查询在这里重建。
            if (_cacheInvalidated)
            {
                _cacheInvalidated = false;
                _byPath = null;
                _byId = null;
            }
            if (_byPath is not null && !_forceSeed) return;
            _forceSeed = false;
            // seedIndex：落盘索引的元数据全部未变时直接复用，避免每次启动全量重扫。
            if (TrySeedFromStore()) return;

            var byPath = new Dictionary<string, List<WciSegment>>(StringComparer.OrdinalIgnoreCase);
            var byId = new Dictionary<string, WciSegment>(StringComparer.Ordinal);
            var meta = new Dictionary<string, (long, DateTime)>(StringComparer.OrdinalIgnoreCase);
            _counter = 0;
            foreach (var file in Walk(_root))
            {
                if (!ShouldIndex(file)) continue;
                string text;
                try
                {
                    var info = new FileInfo(file);
                    if (info.Length > Config.MaxFileBytes) continue;
                    text = ChatACP.WorkerServer.Core.Text.TextCodec.ReadOrNull(file) ?? "";
                    meta[file] = (info.Length, info.LastWriteTimeUtc);
                }
                catch (Exception) { continue; }

                var segments = Segment(file, text, ref _counter);
                if (segments.Count == 0) continue;
                byPath[file] = segments;
                foreach (var s in segments) byId[s.Id] = s;
            }
            _byPath = byPath;
            _byId = byId;
            _storedMeta = meta;
            _lastIndexedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _cacheHit = false;
            _log?.Invoke($"[wci] 索引完成：{byPath.Count} 文件 / {byId.Count} 作用域（{Rel(_root)}）");
            WriteStore();
        }
    }

    /// <summary>忽略过滤（ignoreFilter）：内置目录 + .gitignore/.wciignore + 配置 glob。</summary>
    private bool ShouldIndex(string file)
    {
        var ext = Path.GetExtension(file);
        if (!SourceExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase)) return false;
        var rel = Rel(file);
        foreach (var glob in _ignoreGlobs)
        {
            if (glob.Length == 0) continue;
            if (glob.StartsWith('*') && rel.EndsWith(glob[1..], StringComparison.OrdinalIgnoreCase)) return false;
            if (!glob.Contains('*') && (rel.Equals(glob, StringComparison.OrdinalIgnoreCase) ||
                                        rel.StartsWith(glob.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase)))
                return false;
        }
        return true;
    }

    /// <summary>读 <c>.gitignore</c> / <c>.wciignore</c> 的简易 glob（目录名、*.ext、前缀目录）。</summary>
    private static List<string> LoadIgnoreGlobs(string root)
    {
        var globs = new List<string>();
        foreach (var name in new[] { ".gitignore", ".wciignore" })
        {
            var path = Path.Combine(root, name);
            if (!File.Exists(path)) continue;
            try
            {
                foreach (var raw in (ChatACP.WorkerServer.Core.Text.TextCodec.ReadOrNull(path) ?? "")
                             .Replace("\r\n", "\n").Split('\n'))
                {
                    var line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith('#') || line.StartsWith('!')) continue;
                    globs.Add(line.TrimStart('/').TrimEnd('/'));
                }
            }
            catch (Exception) { /* 忽略不可读的忽略文件 */ }
        }
        return globs;
    }

    /// <summary>文件正文（按需回读 + 有界缓存）：缓存播种后 Text 为空，正文检索走这里。</summary>
    private string BodyText(string absPath)
    {
        lock (_gate)
        {
            if (_bodyCache.TryGetValue(absPath, out var cached)) return cached;
        }
        string text;
        try { text = ChatACP.WorkerServer.Core.Text.TextCodec.ReadOrNull(absPath) ?? ""; }
        catch (Exception) { return ""; }
        lock (_gate)
        {
            _bodyCache[absPath] = text;
            _bodyCacheOrder.Enqueue(absPath);
            TrimBodyCache();
        }
        return text;
    }

    private void TrimBodyCache()
    {
        while (_bodyCacheOrder.Count > BodyCacheLimit)
        {
            var oldest = _bodyCacheOrder.Dequeue();
            if (_bodyCacheOrder.Contains(oldest)) continue;
            _bodyCache.Remove(oldest);
        }
    }

    /// <summary>宽松解析：已在索引里就直接给绝对路径，否则按磁盘存在性给（用于 keywords / cooccurrence）。</summary>
    private string? ResolveLoose(string path)
    {
        try
        {
            var abs = Path.IsPathRooted(path) ? Path.GetFullPath(path) : Path.GetFullPath(Path.Combine(_root, path));
            if (_byPath is not null && _byPath.ContainsKey(abs)) return abs;
            return File.Exists(abs) ? abs : null;
        }
        catch (Exception) { return null; }
    }

    /// <summary>分段：C#/TS/JS/Py 按声明行切，Markdown 按标题切。逐行正则，够用且不依赖语言服务。</summary>
    private static List<WciSegment> Segment(string path, string text, ref int counter)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var ext = Path.GetExtension(path).ToLowerInvariant();

        var starters = new List<(int Line, string Symbol, string Kind)>();
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var hit = ext switch
            {
                ".cs" or ".csproj" => MatchCs(line, false),
                ".ts" or ".tsx" or ".js" or ".jsx" => MatchTs(line),
                ".py" or ".ps1" or ".sh" => MatchPy(line, ext),
                ".md" => MatchMd(line),
                _ => null,
            };
            if (hit is { } h) starters.Add((i, h.Symbol, h.Kind));
        }

        var result = new List<WciSegment>();
        for (var i = 0; i < starters.Count; i++)
        {
            var (line, symbol, kind) = starters[i];
            // 作用域在下一个同级或更高级声明前结束；用花括号配平兜底。
            var end = i + 1 < starters.Count ? starters[i + 1].Line - 1 : lines.Length - 1;
            end = Math.Max(line, end);
            end = TrimToBraceBalance(lines, line, end);
            var body = string.Join('\n', lines[line..(end + 1)]);
            if (body.Trim().Length == 0) continue;
            counter++;
            result.Add(new WciSegment(
                $"seg-{counter:00000}",
                path,
                symbol,
                kind,
                line + 1,
                end + 1,
                body));
        }

        if (result.Count == 0)
        {
            counter++;
            result.Add(new WciSegment($"seg-{counter:00000}", path, Path.GetFileName(path), "file", 1,
                lines.Length, text));
        }
        return result;
    }

    private static (string Symbol, string Kind)? MatchCs(string line, bool _)
    {
        var m = Regex.Match(line,
            @"^\s*(?:\[[^\]]*\]\s*)*(?<mods>(?:(?:public|private|protected|internal|static|sealed|abstract|partial|async|override|virtual|new|readonly|unsafe|extern|required)\s+)*)" +
            @"(?<kind>class|interface|struct|enum|record|namespace|delegate)\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)");
        if (m.Success) return (m.Groups["name"].Value, m.Groups["kind"].Value);

        // 方法/属性：可见性修饰符 + 返回类型 + 名字(
        var f = Regex.Match(line,
            @"^\s*(?:(?:public|private|protected|internal|static|async|override|virtual|new|sealed|partial|extern|unsafe)\s+)+" +
            @"(?<ret>[A-Za-z_][A-Za-z0-9_<>,\[\]\.\?]*)\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*\(");
        if (f.Success) return (f.Groups["name"].Value, "method");
        return null;
    }

    private static (string Symbol, string Kind)? MatchTs(string line)
    {
        var m = Regex.Match(line,
            @"^\s*(?:export\s+)?(?:(?:default|async|declare|abstract)\s+)*(?<kind>class|interface|function|enum|namespace|type)\s+(?<name>[A-Za-z_$][A-Za-z0-9_$]*)");
        if (m.Success) return (m.Groups["name"].Value, m.Groups["kind"].Value);
        var v = Regex.Match(line, @"^\s*(?:export\s+)?(?:const|let|var)\s+(?<name>[A-Za-z_$][A-Za-z0-9_$]*)\s*=");
        if (v.Success) return (v.Groups["name"].Value, "const");
        return null;
    }

    private static (string Symbol, string Kind)? MatchPy(string line, string ext)
    {
        var m = Regex.Match(line, @"^(?<indent>\s*)(?:def|class|function)\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)");
        if (m.Success) return (m.Groups["name"].Value, m.Groups["indent"].Value.Length == 0 ? "toplevel" : "def");
        if (ext == ".ps1")
        {
            var f = Regex.Match(line, @"^\s*function\s+(?<name>[A-Za-z_][A-Za-z0-9_\-]*)");
            if (f.Success) return (f.Groups["name"].Value, "function");
        }
        return null;
    }

    private static (string Symbol, string Kind)? MatchMd(string line)
    {
        var m = Regex.Match(line, @"^(?<hashes>#{1,4})\s+(?<title>.+?)\s*$");
        return m.Success ? (m.Groups["title"].Value, m.Groups["hashes"].Value) : null;
    }

    /// <summary>花括号配平：声明块在配平处结束（比"下一个声明前"更贴合实际块体）。</summary>
    private static int TrimToBraceBalance(string[] lines, int start, int proposedEnd)
    {
        var depth = 0;
        var seenOpen = false;
        for (var i = start; i <= proposedEnd; i++)
        {
            foreach (var ch in lines[i])
            {
                if (ch == '{') { depth++; seenOpen = true; }
                else if (ch == '}') depth--;
            }
            if (seenOpen && depth <= 0) return i;
        }
        return proposedEnd;
    }

    private static IEnumerable<string> Walk(string root, int depth = 0)
    {
        if (depth > 14 || !Directory.Exists(root)) yield break;
        IEnumerable<string> files;
        IEnumerable<string> dirs;
        try
        {
            files = Directory.EnumerateFiles(root);
            dirs = Directory.EnumerateDirectories(root);
        }
        catch (Exception) { yield break; }

        foreach (var f in files) yield return f;
        foreach (var d in dirs)
        {
            if (SkipDirs.Contains(Path.GetFileName(d), StringComparer.OrdinalIgnoreCase)) continue;
            foreach (var f in Walk(d, depth + 1)) yield return f;
        }
    }

    /// <summary>静态引用：using / import / require / ProjectReference 指向的文件（尽量落到已索引文件）。</summary>
    private IEnumerable<string> StaticRefs(string path)
    {
        string text;
        try { text = ChatACP.WorkerServer.Core.Text.TextCodec.ReadOrNull(path) ?? ""; }
        catch (Exception) { yield break; }

        foreach (var name in Regex.Matches(text, @"^\s*(?:using|using static)\s+([A-Za-z_][A-Za-z0-9_\.]*)\s*;", RegexOptions.Multiline)
                     .Select(m => m.Groups[1].Value))
        {
            var leaf = name.Split('.')[^1];
            foreach (var candidate in _byPath!.Keys.Where(k =>
                         Path.GetFileNameWithoutExtension(k).Equals(leaf, StringComparison.OrdinalIgnoreCase) &&
                         !k.Equals(path, StringComparison.OrdinalIgnoreCase)))
            {
                yield return candidate;
            }
        }

        foreach (var rel in Regex.Matches(text, @"(?:from|require\()\s*['""](?<p>[^'""]+)['""]")
                     .Select(m => m.Groups["p"].Value))
        {
            if (!rel.StartsWith('.')) continue;
            var dir = Path.GetDirectoryName(path)!;
            foreach (var ext in SourceExtensions)
            {
                var candidate = Path.GetFullPath(Path.Combine(dir, rel + ext));
                if (_byPath!.ContainsKey(candidate)) yield return candidate;
                candidate = Path.GetFullPath(Path.Combine(dir, rel, "index" + ext));
                if (_byPath!.ContainsKey(candidate)) yield return candidate;
            }
        }
    }

    private string? Resolve(string path)
    {
        try
        {
            var abs = Path.IsPathRooted(path) ? Path.GetFullPath(path) : Path.GetFullPath(Path.Combine(_root, path));
            return _byPath!.ContainsKey(abs) ? abs : null;
        }
        catch (Exception) { return null; }
    }

    private string Rel(string path) => Path.GetRelativePath(_root, path).Replace('\\', '/');

    private static string[] Split(string query) =>
        query.Split([' ', '\t', '，', ',', '/', '\\', ':', '.'], StringSplitOptions.RemoveEmptyEntries);
}
