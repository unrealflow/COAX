using System.Text.Json;
using System.Text.Json.Nodes;

namespace Coax.Desktop.Services;

/// <summary>一条记忆检查点（对齐 ChatACP 的 host 记忆存储条目形状）。</summary>
public sealed record MemoryEntry(string Id, string Summary, string At, string SessionId, string[] Next, string[] Blocked);

/// <summary>
/// 会话记忆存储（`store.json`）。
/// <para>
/// 已退役（2026-12-08，对齐 ChatACP）：<c>host_context</c> 不再暴露记忆动作，<c>ChangeTracker</c> 不再写检查点；
/// 记忆检索改走工具 <c>memory_search</c>（直接扫 <c>.wci/memory</c>，旧 <c>.vscode/.wci/memory</c> 首次访问自动迁移）。类型保留用于读取旧文件。
/// </para>
/// <para>
/// 共享文件的两条约束：读取按磁盘时间戳 / 长度判新鲜（其他写入者追加的条目立即可见）；
/// 写入走「先合并磁盘条目、再原子替换」，进程中断不会留下半截 JSON，损坏文件移出隔离而不是被空表覆盖。
/// </para>
/// </summary>
public sealed class MemoryStore
{
    private const int MaxEntries = 500;

    private readonly string _path;
    private readonly object _gate = new();
    private List<MemoryEntry>? _cache;
    private DateTime _stampUtc;
    private long _length = -1;

    public MemoryStore(string cwd)
    {
        WorkspaceMemory.EnsureMigrated(cwd);
        _path = WorkspaceMemory.StorePath(cwd);
    }

    public string Path0 => _path;

    /// <summary>最近一次因无法解析而被隔离的文件（没有则为空）。</summary>
    public string? QuarantinedPath { get; private set; }

    public IReadOnlyList<MemoryEntry> All()
    {
        lock (_gate)
        {
            EnsureFresh();
            return _cache!.ToArray();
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
            EnsureFresh();
            var entry = new MemoryEntry(
                Guid.NewGuid().ToString("n")[..12],
                summary,
                DateTimeOffset.UtcNow.ToString("o"),
                sessionId,
                [.. next],
                [.. blocked]);
            _cache!.Add(entry);
            try
            {
                Save(_cache);
            }
            catch (Exception)
            {
                // 写盘失败（锁超时 / IO）：内存表回滚，避免下次保存把一条没落盘的条目带上。
                _cache.Remove(entry);
                throw;
            }
            return entry;
        }
    }

    /// <summary>磁盘时间戳 / 长度变了就重读：其他进程（ChatACP 扩展）的追加不再不可见。</summary>
    private void EnsureFresh()
    {
        var exists = WorkspaceStore.FileExists(_path);
        var stat = exists ? WorkspaceStore.Stat(_path) : default;
        var stampUtc = exists ? new DateTime(stat.LastWriteUtcTicks, DateTimeKind.Utc) : default;
        if (_cache is null)
        {
            _cache = ReadOrQuarantine();
            Remember(stampUtc, stat.Length, exists);
            return;
        }
        if (!exists)
        {
            if (_cache.Count > 0) _cache = [];
            _length = -1;
            _stampUtc = default;
            return;
        }
        if (stampUtc == _stampUtc && stat.Length == _length) return;
        _cache = ReadOrQuarantine();
        Remember(stampUtc, stat.Length, exists);
    }

    private void Remember(DateTime stampUtc, long length, bool exists)
    {
        _stampUtc = stampUtc;
        _length = exists ? length : -1;
    }

    private List<MemoryEntry> ReadOrQuarantine()
    {
        if (!WorkspaceStore.FileExists(_path)) return [];
        try
        {
            var text = WorkspaceStore.ReadAllText(_path) ?? "";
            _rev = ReadRev(text);
            return ReadEntries(text);
        }
        catch (Exception ex)
        {
            // 保留损坏证据：原文件改名隔离，后续写入落到新文件，不覆盖原始字节。
            QuarantinedPath = WorkspaceStore.TryQuarantine(_path) ?? QuarantinedPath;
            StartTrace.Mark($"memory.corrupt quarantine='{QuarantinedPath}' err={ex.GetType().Name}");
            return [];
        }
    }

    private static List<MemoryEntry> ReadEntries(string text)
    {
        var list = new List<MemoryEntry>();
        var node = JsonNode.Parse(text);
        var array = node is JsonArray arr ? arr : (node as JsonObject)?["entries"] as JsonArray;
        if (array is null) return list;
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

    /// <summary>
    /// 写入前先合并磁盘上的条目：另一个写入者新增的条目不会因整表覆盖而丢失。
    /// «读盘 → 合并 → 原子替换» 整段持有跨进程写锁（ChatACP 扩展也写这个文件），
    /// 拿不到锁就放弃本次写入；换名后再读版次，被非协作写入者覆盖时重新合并重试。
    /// </summary>
    private void Save(List<MemoryEntry> entries)
    {
        const int maxAttempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            using var gate = WorkspaceStore.Acquire(_path, TimeSpan.FromSeconds(2));
            var byId = new Dictionary<string, MemoryEntry>(StringComparer.Ordinal);
            long diskRev = 0;
            try
            {
                if (WorkspaceStore.FileExists(_path))
                {
                    var text = WorkspaceStore.ReadAllText(_path) ?? "";
                    foreach (var e in ReadEntries(text)) byId[e.Id] = e;
                    diskRev = ReadRev(text);
                }
            }
            catch (Exception)
            {
                // 磁盘内容不可读：本次写入以内存表为准（损坏证据已在 EnsureFresh 里隔离过）。
            }
            if (diskRev != _rev) StartTrace.Mark($"memory.concurrent diskRev={diskRev} seen={_rev}");
            foreach (var e in entries) byId[e.Id] = e;

            var merged = byId.Values
                .OrderBy(e => e.At, StringComparer.Ordinal)
                .ToList();
            if (merged.Count > MaxEntries) merged = merged.Skip(merged.Count - MaxEntries).ToList();

            var array = new JsonArray();
            foreach (var e in merged)
            {
                array.AddNode((JsonNode)new JsonObject
                {
                    ["id"] = e.Id,
                    ["summary"] = e.Summary,
                    ["at"] = e.At,
                    ["sessionId"] = e.SessionId,
                    ["next"] = new JsonArray([.. e.Next.Select(n => (JsonNode?)n)]),
                    ["blocked"] = new JsonArray([.. e.Blocked.Select(b => (JsonNode?)b)]),
                });
            }
            var rev = Math.Max(diskRev, _rev) + 1;
            WorkspaceStore.WriteAllText(_path, new JsonObject { ["version"] = 1, ["rev"] = rev, ["entries"] = array }
                .ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            _rev = rev;
            _cache = merged;
            var savedStat = WorkspaceStore.Stat(_path);
            Remember(new DateTime(savedStat.LastWriteUtcTicks, DateTimeKind.Utc), savedStat.Length, true);

            // 换名完成后再读一次盘：非协作写入者覆盖成无 rev / 删除文件也算冲突，重新合并。
            var after = ReadDiskRevOrNull();
            if (after == rev) return;
            if (attempt >= maxAttempts)
            {
                StartTrace.Mark($"memory.conflict diskRev={after?.ToString() ?? "missing"} expected={rev}");
                return;
            }
            StartTrace.Mark($"memory.retry attempt={attempt} diskRev={after?.ToString() ?? "missing"} expected={rev}");
        }
    }

    private long? ReadDiskRevOrNull()
    {
        try { return WorkspaceStore.FileExists(_path) ? ReadRev(WorkspaceStore.ReadAllText(_path) ?? "") : null; }
        catch (Exception) { return null; }
    }

    /// <summary>共享文件的版次（每次写入 +1）；用于判断「读盘之后是否被别的进程改过」。</summary>
    private long _rev;

    private static long ReadRev(string text)
    {
        try
        {
            if (JsonNode.Parse(text) is not JsonObject o) return 0;
            return o["rev"] is JsonValue value && value.TryGetValue<long>(out var rev) ? rev : 0;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static string? Str(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;

    private static string[] Strings(JsonNode? node) =>
        node is JsonArray arr
            ? [.. arr.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : "").Where(s => s.Length > 0)]
            : [];
}
