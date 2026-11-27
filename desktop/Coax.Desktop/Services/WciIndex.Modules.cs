using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Coax.Acp;

namespace Coax.Desktop.Services;

/// <summary>WCI 配置（<c>~/.chatacp/agents.json</c> 的 <c>wci</c> 块，只读）。</summary>
public sealed class WciConfig
{
    public bool Enabled { get; init; } = true;

    public int MaxFileBytes { get; init; } = 2_000_000;

    /// <summary>额外忽略的 glob（目录名或 <c>*.ext</c>）。</summary>
    public string[] IgnoreGlobs { get; init; } = [];

    public bool SummaryEnabled { get; init; }

    public string? SummaryBaseUrl { get; init; }

    public string? SummaryApiKey { get; init; }

    public string? SummaryModelId { get; init; }

    public static WciConfig FromSharedConfig()
    {
        try
        {
            var config = SharedConfig.Agents;
            return new WciConfig
            {
                Enabled = config.GetBool("wci", "enabled") ?? true,
                MaxFileBytes = config.GetInt("wci", "maxFileBytes") ?? 2_000_000,
                IgnoreGlobs = config.GetStrings("wci", "ignore"),
                SummaryEnabled = config.GetBool("wci", "llm", "enabled") ?? false,
                SummaryBaseUrl = config.GetString("wci", "llm", "baseUrl"),
                SummaryApiKey = config.GetString("wci", "llm", "apiKey"),
                SummaryModelId = config.GetString("wci", "llm", "modelId"),
            };
        }
        catch (Exception)
        {
            return new WciConfig();
        }
    }
}

/// <summary>
/// WCI 的其余模块（plan §4.8 的 19 文件对应面）：
/// <c>store</c> / <c>flush</c> / <c>seedIndex</c>（落盘 + 增量重扫）、<c>ignoreFilter</c>（.gitignore/.wciignore + 配置 glob）、
/// <c>symbols</c>、<c>keywords</c>、<c>cooccurrence</c>（历史共读图）、<c>stats</c>、<c>config</c>、<c>summaryLlm</c>（直接 HTTP）。
/// 与 <see cref="WciIndex"/> 同类型（partial），共用索引字典与锁。
/// </summary>
public sealed partial class WciIndex
{
    private readonly Dictionary<string, string> _bodyCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _bodyCacheOrder = new();
    private readonly Dictionary<string, Dictionary<string, int>> _cooccur = new(StringComparer.OrdinalIgnoreCase);
    private bool _coocLoaded;
    private readonly List<string> _ignoreGlobs = [];
    private Dictionary<string, (long Size, DateTime Mtime)> _storedMeta = new(StringComparer.OrdinalIgnoreCase);
    private long _lastIndexedAt;
    private bool _cacheHit;
    private bool _storeDirty;

    private const int BodyCacheLimit = 400;

    /// <summary>索引落盘路径（与 ChatACP 的 <c>.vscode/.wci</c> 目录同源）。</summary>
    public string StorePath => Path.Combine(_root, ".vscode", ".wci", "index.json");

    /// <summary>历史共读图落盘路径。</summary>
    public string CooccurPath => Path.Combine(_root, ".vscode", ".wci", "cooccur.json");

    /// <summary>本次索引是否来自缓存（<c>seedIndex</c> 的判定结果，供 stats 展示）。</summary>
    public bool LoadedFromCache => _cacheHit;

    public WciConfig Config { get; private set; } = new();

    public long LastIndexedAt => _lastIndexedAt;

    // ─────────────────────────── stats ───────────────────────────

    public JsonObject Stats()
    {
        EnsureIndexed();
        EnsureCooccurrence();
        long bytes = 0;
        lock (_gate)
        {
            foreach (var path in _byPath!.Keys)
            {
                try { bytes += new FileInfo(path).Length; } catch (Exception) { /* 文件已被删 */ }
            }
            return new JsonObject
            {
                ["status"] = "ok",
                ["root"] = _root,
                ["files"] = _byPath.Count,
                ["segments"] = _byId!.Count,
                ["bytes"] = bytes,
                ["loadedFromCache"] = _cacheHit,
                ["lastIndexedAt"] = _lastIndexedAt,
                ["storePath"] = StorePath,
                ["ignoreGlobs"] = new JsonArray([.. _ignoreGlobs.Select(g => (JsonNode?)g)]),
                ["maxFileBytes"] = Config.MaxFileBytes,
                ["cooccurPairs"] = _cooccur.Count,
                ["summaryLlm"] = new JsonObject
                {
                    ["enabled"] = Config.SummaryEnabled,
                    ["modelId"] = Config.SummaryModelId,
                    ["baseUrl"] = Redact(Config.SummaryBaseUrl),
                },
            };
        }
    }

    // ─────────────────────────── symbols ───────────────────────────

    /// <summary>符号检索：按名字命中索引里的作用域（比全文发现更精确）。</summary>
    public JsonObject Symbols(string query, int limit)
    {
        EnsureIndexed();
        var terms = Split(query);
        lock (_gate)
        {
            var hits = new List<(string Symbol, WciSegment Seg, int Score)>();
            foreach (var seg in _byId!.Values)
            {
                var score = 0;
                foreach (var term in terms)
                {
                    if (seg.Symbol.Equals(term, StringComparison.OrdinalIgnoreCase)) score += 20;
                    else if (seg.Symbol.Contains(term, StringComparison.OrdinalIgnoreCase)) score += 8;
                    else if (seg.Kind.Equals(term, StringComparison.OrdinalIgnoreCase)) score += 3;
                }
                if (score > 0) hits.Add((seg.Symbol, seg, score));
            }

            var items = new JsonArray();
            foreach (var hit in hits.OrderByDescending(h => h.Score).ThenBy(h => h.Symbol, StringComparer.OrdinalIgnoreCase).Take(limit))
            {
                items.AddNode((JsonNode)new JsonObject
                {
                    ["segmentId"] = hit.Seg.Id,
                    ["symbol"] = hit.Symbol,
                    ["kind"] = hit.Seg.Kind,
                    ["path"] = Rel(hit.Seg.Path),
                    ["startLine"] = hit.Seg.StartLine,
                    ["endLine"] = hit.Seg.EndLine,
                });
            }
            return new JsonObject { ["status"] = items.Count > 0 ? "ok" : "miss", ["query"] = query, ["items"] = items };
        }
    }

    // ─────────────────────────── keywords ───────────────────────────

    /// <summary>关键词：对某文件做标识符词频统计（跳过语言关键字与短词）。</summary>
    public JsonObject Keywords(string path, int limit)
    {
        EnsureIndexed();
        var abs = ResolveLoose(path);
        if (abs is null || !File.Exists(abs)) return new JsonObject { ["status"] = "miss", ["path"] = path };

        var text = BodyText(abs);
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (Match m in Regex.Matches(text, @"[A-Za-z_][A-Za-z0-9_]{2,}"))
        {
            var word = m.Value;
            if (StopWords.Contains(word)) continue;
            counts[word] = counts.TryGetValue(word, out var n) ? n + 1 : 1;
        }

        var items = new JsonArray();
        foreach (var kv in counts.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal).Take(limit))
        {
            items.AddNode((JsonNode)new JsonObject { ["keyword"] = kv.Key, ["count"] = kv.Value });
        }
        return new JsonObject { ["status"] = "ok", ["path"] = Rel(abs), ["items"] = items };
    }

    // ─────────────────────────── cooccurrence ───────────────────────────

    /// <summary>历史共读图：与给定文件在同一批检索结果里反复共同出现的文件。</summary>
    public JsonObject Cooccurrence(string path, int limit)
    {
        EnsureIndexed();
        EnsureCooccurrence();
        var abs = ResolveLoose(path);
        if (abs is null) return new JsonObject { ["status"] = "miss", ["path"] = path };

        var items = new JsonArray();
        lock (_gate)
        {
            if (!_cooccur.TryGetValue(abs, out var peers))
                return new JsonObject
                {
                    ["status"] = "miss",
                    ["path"] = Rel(abs),
                    ["items"] = items,
                    ["note"] = "历史共读图尚无该文件的记录（wci_search discover 命中会累积）",
                };

            foreach (var kv in peers.OrderByDescending(kv => kv.Value).Take(limit))
            {
                items.AddNode((JsonNode)new JsonObject { ["path"] = Rel(kv.Key), ["count"] = kv.Value, ["via"] = "cooccurrence" });
            }
        }
        return new JsonObject { ["status"] = items.Count > 0 ? "ok" : "miss", ["path"] = Rel(abs), ["items"] = items };
    }

    /// <summary>记一批检索命中，作为历史共读图的输入（discover 每次调用都会记）。</summary>
    public void RecordQuery(IEnumerable<string> hits)
    {
        var list = hits.Distinct(StringComparer.OrdinalIgnoreCase).Take(12).ToList();
        if (list.Count < 2) return;
        EnsureCooccurrence();
        lock (_gate)
        {
            foreach (var a in list)
            {
                if (!_cooccur.TryGetValue(a, out var peers))
                {
                    peers = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    _cooccur[a] = peers;
                }
                foreach (var b in list)
                {
                    if (ReferenceEquals(a, b) || string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) continue;
                    peers[b] = peers.TryGetValue(b, out var n) ? n + 1 : 1;
                }
            }
            _storeDirty = true;
            SaveCooccurrence();
        }
    }

    // ─────────────────────────── store / flush / seedIndex ───────────────────────────

    /// <summary>从落盘索引播种：文件元数据全部未变时直接复用（<c>seedIndex</c>）。</summary>
    private bool TrySeedFromStore()
    {
        if (!File.Exists(StorePath)) return false;
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(StorePath)) as JsonObject;
            if (root is null) return false;
            if (Json.StrOf(root, "root") is { } storedRoot &&
                !string.Equals(Path.GetFullPath(storedRoot), Path.GetFullPath(_root), StringComparison.OrdinalIgnoreCase))
                return false;

            var files = Json.Arr(root["files"]);
            if (files is null || files.Count == 0) return false;

            var byPath = new Dictionary<string, List<WciSegment>>(StringComparer.OrdinalIgnoreCase);
            var byId = new Dictionary<string, WciSegment>(StringComparer.Ordinal);
            var meta = new Dictionary<string, (long, DateTime)>(StringComparer.OrdinalIgnoreCase);

            foreach (var node in files.OfType<JsonObject>())
            {
                var path = Json.StrOf(node, "path");
                if (path is null || !File.Exists(path)) return false;
                var info = new FileInfo(path);
                if (info.Length != (Json.Long(node["size"]) ?? -1)) return false;
                if (Math.Abs(info.LastWriteTimeUtc.Ticks - (Json.Long(node["mtimeUtc"]) ?? -1)) > TimeSpan.TicksPerSecond)
                    return false;

                var segments = new List<WciSegment>();
                foreach (var segNode in (Json.Arr(node["segments"]) ?? []).OfType<JsonObject>())
                {
                    var id = Json.StrOf(segNode, "id") ?? "";
                    var symbol = Json.StrOf(segNode, "symbol") ?? Path.GetFileName(path);
                    var kind = Json.StrOf(segNode, "kind") ?? "file";
                    var start = Json.IntOf(segNode, "startLine") ?? 1;
                    var end = Json.IntOf(segNode, "endLine") ?? start;
                    // Text 不落盘：正文按需回读（BodyText 有缓存），Hash 用落盘值，避免大索引膨胀。
                    segments.Add(new WciSegment(id, path, symbol, kind, start, end, "")
                    {
                        IndexedHash = Json.StrOf(segNode, "hash"),
                    });
                }
                if (segments.Count == 0) return false;
                byPath[path] = segments;
                foreach (var seg in segments)
                {
                    byId[seg.Id] = seg;
                    // 计数器要越过已落盘的 id 上界，后续 flush 新段才不会与旧 id 相撞。
                    if (seg.Id.StartsWith("seg-", StringComparison.Ordinal) &&
                        int.TryParse(seg.Id.AsSpan(4), out var n) && n > _counter) _counter = n;
                }
                meta[path] = (info.Length, info.LastWriteTimeUtc);
            }

            _byPath = byPath;
            _byId = byId;
            _storedMeta = meta;
            _lastIndexedAt = Json.Long(root["savedAt"]) ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _cacheHit = true;
            _log?.Invoke($"[wci] 从缓存播种：{byPath.Count} 文件 / {byId.Count} 作用域（{Rel(StorePath)}）");
            return true;
        }
        catch (Exception ex)
        {
            _log?.Invoke("[wci] 缓存载入失败，回退全量扫描：" + ex.Message);
            _byPath = null;
            _byId = null;
            return false;
        }
    }

    /// <summary>
    /// 清缓存（<c>wci.clearCache</c>）：删掉落盘索引与共读图，内存索引打标记，下次查询重建。
    /// 返回 <c>{removed[], storePath, cooccurPath}</c>。
    /// </summary>
    public JsonObject ClearCache()
    {
        var removed = new JsonArray();
        foreach (var path in new[] { StorePath, CooccurPath })
        {
            try
            {
                if (!File.Exists(path)) continue;
                File.Delete(path);
                removed.AddValue(path);
            }
            catch (Exception ex)
            {
                _log?.Invoke("[wci] clearCache 删除失败：" + ex.Message);
            }
        }

        lock (_gate)
        {
            _cacheInvalidated = true;
            _storedMeta = new(StringComparer.OrdinalIgnoreCase);
            _lastIndexedAt = 0;
            _cacheHit = false;
            _cooccur.Clear();
            _bodyCache.Clear();
            _bodyCacheOrder.Clear();
        }

        _log?.Invoke($"[wci] clearCache：删除 {removed.Count} 个索引文件，下次查询重建");
        return new JsonObject
        {
            ["removed"] = removed,
            ["storePath"] = StorePath,
            ["cooccurPath"] = CooccurPath,
        };
    }

    /// <summary>强制从落盘索引播种（<c>wci.seedIndex</c>）；返回统计。</summary>
    public JsonObject SeedIndex()
    {
        lock (_gate) _forceSeed = true;
        var stats = Stats();
        stats["seeded"] = LoadedFromCache;
        stats["storePath"] = StorePath;
        return stats;
    }

    /// <summary>
    /// 增量重扫（<c>flush</c>）：只重扫 size/mtime 变了的文件，其余沿用现值；随后原子落盘。
    /// 返回 <c>{scanned, refreshed, removed, files, segments, storePath}</c>。
    /// </summary>
    public JsonObject Flush()
    {
        EnsureIndexed();
        lock (_gate)
        {
            var scanned = 0;
            var refreshed = 0;
            var removed = 0;

            // 1) 已消失的文件：摘掉。
            foreach (var path in _byPath!.Keys.ToList())
            {
                if (File.Exists(path)) continue;
                foreach (var seg in _byPath[path]) _byId!.Remove(seg.Id);
                _byPath.Remove(path);
                removed++;
            }

            // 2) 变了或新增的文件：重扫。segmentId 用实例级单调计数器，不按段数递增（否则会撞现存 id）。
            foreach (var file in Walk(_root))
            {
                if (!ShouldIndex(file)) continue;
                scanned++;
                FileInfo info;
                try { info = new FileInfo(file); } catch (Exception) { continue; }
                if (_storedMeta.TryGetValue(file, out var meta) &&
                    meta.Size == info.Length &&
                    Math.Abs(meta.Mtime.Ticks - info.LastWriteTimeUtc.Ticks) <= TimeSpan.TicksPerSecond)
                    continue;

                string text;
                try { text = ChatACP.WorkerServer.Core.Text.TextCodec.ReadOrNull(file) ?? ""; }
                catch (Exception) { continue; }

                if (_byPath.TryGetValue(file, out var old))
                {
                    foreach (var seg in old) _byId.Remove(seg.Id);
                }
                var segments = Segment(file, text, ref _counter);
                if (segments.Count == 0)
                {
                    _byPath.Remove(file);
                    continue;
                }
                _byPath[file] = segments;
                foreach (var seg in segments) _byId[seg.Id] = seg;
                _storedMeta[file] = (info.Length, info.LastWriteTimeUtc);
                _bodyCache[file] = text;
                _bodyCacheOrder.Enqueue(file);
                TrimBodyCache();
                refreshed++;
            }

            _cacheHit = false;
            _lastIndexedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var written = WriteStore();
            var result = new JsonObject
            {
                ["status"] = "ok",
                ["scanned"] = scanned,
                ["refreshed"] = refreshed,
                ["removed"] = removed,
                ["files"] = _byPath.Count,
                ["segments"] = _byId.Count,
                ["storePath"] = StorePath,
                ["storeWritten"] = written,
            };
            _log?.Invoke($"[wci] flush：{refreshed} 文件刷新 / {removed} 移除 / 共 {_byPath.Count} 文件");
            return result;
        }
    }

    private bool WriteStore()
    {
        try
        {
            var files = new JsonArray();
            foreach (var (path, segments) in _byPath!)
            {
                var stat = _storedMeta.TryGetValue(path, out var meta)
                    ? meta
                    : (new FileInfo(path).Length, new FileInfo(path).LastWriteTimeUtc);
                var segs = new JsonArray();
                foreach (var seg in segments)
                {
                    segs.AddNode((JsonNode)new JsonObject
                    {
                        ["id"] = seg.Id,
                        ["symbol"] = seg.Symbol,
                        ["kind"] = seg.Kind,
                        ["startLine"] = seg.StartLine,
                        ["endLine"] = seg.EndLine,
                        ["hash"] = seg.Hash,
                    });
                }
                files.AddNode((JsonNode)new JsonObject
                {
                    ["path"] = path,
                    ["size"] = stat.Item1,
                    ["mtimeUtc"] = stat.Item2.Ticks,
                    ["segments"] = segs,
                });
            }

            var payload = new JsonObject
            {
                ["version"] = 1,
                ["root"] = _root,
                ["savedAt"] = _lastIndexedAt,
                ["files"] = files,
            };

            var dir = Path.GetDirectoryName(StorePath)!;
            Directory.CreateDirectory(dir);
            var temp = StorePath + ".tmp";
            File.WriteAllText(temp, payload.ToJsonString());
            File.Move(temp, StorePath, overwrite: true);
            _storeDirty = false;
            return true;
        }
        catch (Exception ex)
        {
            _log?.Invoke("[wci] 索引落盘失败：" + ex.Message);
            return false;
        }
    }

    /// <summary>第一次用到共读图时才读磁盘（启动路径不再等这次 JSON 解析）。</summary>
    private void EnsureCooccurrence()
    {
        if (_coocLoaded) return;
        lock (_gate)
        {
            if (_coocLoaded) return;
            LoadCooccurrence();
            _coocLoaded = true;
        }
    }

    private void LoadCooccurrence()
    {
        if (!File.Exists(CooccurPath)) return;
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(CooccurPath)) as JsonObject;
            var pairs = Json.Obj(root?["pairs"]);
            if (pairs is null) return;
            foreach (var kv in pairs)
            {
                if (kv.Value is not JsonObject peers) continue;
                var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var peer in peers)
                {
                    if (Json.Int(peer.Value) is { } n) map[peer.Key] = n;
                }
                if (map.Count > 0) _cooccur[kv.Key] = map;
            }
        }
        catch (Exception ex)
        {
            _log?.Invoke("[wci] 共读图载入失败：" + ex.Message);
        }
    }

    private void SaveCooccurrence()
    {
        try
        {
            var pairs = new JsonObject();
            foreach (var (path, peers) in _cooccur)
            {
                var map = new JsonObject();
                foreach (var kv in peers.OrderByDescending(kv => kv.Value).Take(20)) map[kv.Key] = kv.Value;
                pairs[path] = map;
            }
            var payload = new JsonObject { ["version"] = 1, ["savedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ["pairs"] = pairs };
            var dir = Path.GetDirectoryName(CooccurPath)!;
            Directory.CreateDirectory(dir);
            File.WriteAllText(CooccurPath, payload.ToJsonString());
        }
        catch (Exception ex)
        {
            _log?.Invoke("[wci] 共读图落盘失败：" + ex.Message);
        }
    }

    // ─────────────────────────── summaryLlm ───────────────────────────

    /// <summary>摘要 LLM：直接 HTTP（baseUrl + apiKey + modelId），不经过 ACP agent。</summary>
    public async Task<JsonObject> SummarizeAsync(string segmentId, CancellationToken ct)
    {
        EnsureIndexed();
        if (!Config.SummaryEnabled || string.IsNullOrWhiteSpace(Config.SummaryBaseUrl) ||
            string.IsNullOrWhiteSpace(Config.SummaryModelId))
        {
            return new JsonObject
            {
                ["error"] = "summary-llm-not-configured",
                ["message"] = "wci.llm 未配置（需要 enabled + baseUrl + modelId；apiKey 可选）",
            };
        }

        WciSegment? seg;
        lock (_gate) seg = _byId!.TryGetValue(segmentId, out var found) ? found : null;
        if (seg is null) return new JsonObject { ["error"] = "WCI_UNKNOWN_SEGMENT", ["message"] = segmentId };

        var body = seg.Text.Length > 0 ? seg.Text : BodyText(seg.Path);
        var lines = body.Replace("\r\n", "\n").Split('\n');
        var slice = seg.EndLine <= lines.Length && seg.StartLine >= 1
            ? string.Join('\n', lines[(seg.StartLine - 1)..Math.Min(seg.EndLine, lines.Length)])
            : body;

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
            var url = Config.SummaryBaseUrl!.TrimEnd('/');
            if (!url.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
                url += "/chat/completions";
            var request = new JsonObject
            {
                ["model"] = Config.SummaryModelId,
                ["messages"] = new JsonArray
                {
                    (JsonNode)new JsonObject
                    {
                        ["role"] = "system",
                        ["content"] = "你是代码索引摘要器：用 3 行以内的中文说明这段代码的职责、输入输出与副作用。",
                    },
                    (JsonNode)new JsonObject
                    {
                        ["role"] = "user",
                        ["content"] = $"{Rel(seg.Path)} · {seg.Symbol}（{seg.Kind}）\n\n{Truncate(slice, 6000)}",
                    },
                },
                ["temperature"] = 0.2,
            };
            using var message = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(request.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            if (!string.IsNullOrWhiteSpace(Config.SummaryApiKey))
                message.Headers.TryAddWithoutValidation("Authorization", "Bearer " + Config.SummaryApiKey);

            using var response = await http.SendAsync(message, ct).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return new JsonObject { ["error"] = "summary-llm-http-" + (int)response.StatusCode, ["message"] = Truncate(text, 400) };

            var parsed = JsonNode.Parse(text) as JsonObject;
            var choice = Json.Obj(Json.Arr(parsed?["choices"])?.FirstOrDefault());
            var summary = Json.StrOf(choice ?? new JsonObject(), "text")
                          ?? Json.StrOf(Json.Obj(choice?["message"]) ?? new JsonObject(), "content")
                          ?? "";
            return new JsonObject
            {
                ["ok"] = true,
                ["segmentId"] = segmentId,
                ["path"] = Rel(seg.Path),
                ["symbol"] = seg.Symbol,
                ["summary"] = summary.Trim(),
                ["modelId"] = Config.SummaryModelId,
            };
        }
        catch (Exception ex)
        {
            return new JsonObject { ["error"] = "summary-llm-failed", ["message"] = ex.Message };
        }
    }

    private static string Redact(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "";
        try
        {
            var uri = new Uri(url);
            return uri.GetLeftPart(UriPartial.Authority) + uri.AbsolutePath.TrimEnd('/');
        }
        catch (Exception)
        {
            return "(invalid)";
        }
    }

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";

    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "var", "new", "return", "public", "private", "protected", "internal", "static",
        "class", "void", "string", "int", "bool", "true", "false", "null", "this", "base",
        "using", "namespace", "async", "await", "task", "override", "readonly", "const",
        "get", "set", "if", "else", "for", "foreach", "while", "switch", "case", "break",
        "import", "export", "from", "def", "function", "the", "and", "for", "not", "with",
        "the", "that", "http", "https", "com", "org", "www", "json", "xml",
    };
}
