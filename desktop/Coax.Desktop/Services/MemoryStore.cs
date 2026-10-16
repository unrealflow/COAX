using System.Text.Json;
using System.Text.Json.Nodes;

namespace Coax.Desktop.Services;

/// <summary>一条记忆检查点（对齐 ChatACP 的 host 记忆存储条目形状）。</summary>
public sealed record MemoryEntry(string Id, string Summary, string At, string SessionId, string[] Next, string[] Blocked);

/// <summary>
/// 会话记忆存储（plan §4.6：<c>host_context</c> 的 memory_search / memory_checkpoint）。
/// ChatACP 把它放在工作区 <c>.vscode/.wci/memory/store.json</c>；桌面版读写同一文件以保持互换。
/// </summary>
public sealed class MemoryStore
{
    private const int MaxEntries = 500;

    private readonly string _path;
    private readonly object _gate = new();
    private List<MemoryEntry>? _cache;

    public MemoryStore(string cwd)
    {
        _path = Path.Combine(cwd, ".vscode", ".wci", "memory", "store.json");
    }

    public string Path0 => _path;

    public IReadOnlyList<MemoryEntry> All()
    {
        lock (_gate)
        {
            _cache ??= Load();
            return _cache;
        }
    }

    /// <summary>关键词检索：命中 summary / next / blocked 任一字段即算命中，按时间倒序。</summary>
    public IReadOnlyList<MemoryEntry> Search(string query, int limit)
    {
        var terms = query.Split([' ', '，', ',', '\t'], StringSplitOptions.RemoveEmptyEntries);
        IEnumerable<MemoryEntry> hits = All();
        if (terms.Length > 0)
        {
            hits = hits.Where(e => terms.Any(t =>
                e.Summary.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                e.Next.Any(n => n.Contains(t, StringComparison.OrdinalIgnoreCase)) ||
                e.Blocked.Any(b => b.Contains(t, StringComparison.OrdinalIgnoreCase))));
        }
        return hits.OrderByDescending(e => e.At, StringComparer.Ordinal).Take(limit).ToList();
    }

    public MemoryEntry Append(string summary, string sessionId, IReadOnlyList<string> next, IReadOnlyList<string> blocked)
    {
        lock (_gate)
        {
            _cache ??= Load();
            var entry = new MemoryEntry(
                Guid.NewGuid().ToString("n")[..12],
                summary,
                DateTimeOffset.UtcNow.ToString("o"),
                sessionId,
                [.. next],
                [.. blocked]);
            _cache.Add(entry);
            if (_cache.Count > MaxEntries) _cache.RemoveRange(0, _cache.Count - MaxEntries);
            Save(_cache);
            return entry;
        }
    }

    private List<MemoryEntry> Load()
    {
        try
        {
            if (!File.Exists(_path)) return [];
            var node = JsonNode.Parse(File.ReadAllText(_path));
            var array = node is JsonArray arr ? arr : (node as JsonObject)?["entries"] as JsonArray;
            if (array is null) return [];
            var list = new List<MemoryEntry>();
            foreach (var item in array)
            {
                if (item is not JsonObject o) continue;
                list.Add(new MemoryEntry(
                    Str(o, "id") ?? "",
                    Str(o, "summary") ?? "",
                    Str(o, "at") ?? "",
                    Str(o, "sessionId") ?? "",
                    Strings(o["next"]),
                    Strings(o["blocked"])));
            }
            return list;
        }
        catch (Exception)
        {
            // 损坏的记忆文件不应影响会话：当作空库，后续写入会覆盖。
            return [];
        }
    }

    private void Save(List<MemoryEntry> entries)
    {
        var array = new JsonArray();
        foreach (var e in entries)
        {
            array.Add(new JsonObject
            {
                ["id"] = e.Id,
                ["summary"] = e.Summary,
                ["at"] = e.At,
                ["sessionId"] = e.SessionId,
                ["next"] = new JsonArray([.. e.Next.Select(n => (JsonNode?)n)]),
                ["blocked"] = new JsonArray([.. e.Blocked.Select(b => (JsonNode?)b)]),
            });
        }
        var dir = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(dir);
        File.WriteAllText(_path, new JsonObject { ["version"] = 1, ["entries"] = array }
            .ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    private static string? Str(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;

    private static string[] Strings(JsonNode? node) =>
        node is JsonArray arr
            ? [.. arr.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : "").Where(s => s.Length > 0)]
            : [];
}
