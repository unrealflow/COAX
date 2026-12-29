using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Coax.Desktop.Services.Persistence;

namespace Coax.Desktop.Services;

/// <summary>
/// 会话归档（dsh 0.2.3-alpha.4「工作区菜单可归档该工作区全部会话」）：
/// 按工作区（cwd）分桶存 sessionId 列表，落 <c>&lt;home&gt;/archived-sessions.json</c>。
/// <para>
/// B1-4：读改写走统一 PersistStore（跨进程锁 + 锁内重读 + rev + 原子写）；损坏文件先隔离再重建，
/// 不再按「没有归档」静默覆盖。桶键统一为 <see cref="LayoutStore.WorkspaceKey"/>，
/// 读取兼容旧版本写入的原始 cwd 键（先归一键、再原始键）。
/// </para>
/// </summary>
public static class SessionArchiveStore
{
    /// <summary>归档清单文件名（与 pinned-sessions.json 同目录）。</summary>
    public const string FileName = "archived-sessions.json";

    private const string RevKey = "__rev";

    private static string PathOf(string home) => Path.Combine(home, FileName);

    private static JsonObject ParseRoot(string text) => PersistStore.ParseJsonObject(text);

    private static long GetRev(JsonObject root) =>
        root[RevKey] is JsonValue value && value.TryGetValue<long>(out var rev) ? rev : 0;

    private static string Serialize(JsonObject root, long rev)
    {
        root[RevKey] = rev;
        return root.ToJsonString();
    }

    private static void Log(string message) => System.Diagnostics.Trace.WriteLine(message);

    /// <summary>读取某个工作区的归档集合；文件 / 分桶不存在或损坏时返回空集。</summary>
    public static HashSet<string> Load(string home, string cwd)
    {
        var loaded = PersistStore.Load(PathOf(home), ParseRoot, static () => new JsonObject(), Log);
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (loaded.Status != PersistLoadStatus.Ok) return set;
        foreach (var id in ReadBucket(loaded.Value, cwd)) set.Add(id);
        return set;
    }

    /// <summary>把 <paramref name="sessionIds"/> 追加进该工作区的归档分桶（已存在的跳过）。</summary>
    /// <returns>实际新增的条数。</returns>
    public static int Add(string home, string cwd, IEnumerable<string> sessionIds,
        TimeSpan? lockTimeout = null)
    {
        var added = 0;
        var path = PathOf(home);
        PersistStore.Mutate(path, ParseRoot, static () => new JsonObject(), root =>
        {
            var bucket = ReadBucket(root, cwd);
            added = 0;
            foreach (var id in sessionIds)
            {
                if (string.IsNullOrWhiteSpace(id)) continue;
                if (bucket.Contains(id, StringComparer.Ordinal)) continue;
                bucket.Add(id);
                added++;
            }
            if (added > 0) WriteBucket(root, cwd, bucket);
            return root;
        }, Serialize, GetRev, log: Log, lockTimeout: lockTimeout);
        return added;
    }

    /// <summary>用给定集合整体覆盖该工作区的归档分桶（VM 侧维持内存集时用）。</summary>
    public static void Save(string home, string cwd, IEnumerable<string> sessionIds)
    {
        var list = sessionIds.Where(id => !string.IsNullOrWhiteSpace(id)).ToList();
        PersistStore.Mutate(PathOf(home), ParseRoot, static () => new JsonObject(), root =>
        {
            WriteBucket(root, cwd, list);
            return root;
        }, Serialize, GetRev, log: Log);
    }

    /// <summary>把会话从归档里取出（取消归档）。</summary>
    public static bool Remove(string home, string cwd, string sessionId, TimeSpan? lockTimeout = null)
    {
        var removed = false;
        PersistStore.Mutate(PathOf(home), ParseRoot, static () => new JsonObject(), root =>
        {
            var bucket = ReadBucket(root, cwd);
            removed = bucket.Remove(sessionId);
            if (removed) WriteBucket(root, cwd, bucket);
            return root;
        }, Serialize, GetRev, log: Log, lockTimeout: lockTimeout);
        return removed;
    }

    private static List<string> ReadBucket(JsonObject root, string cwd)
    {
        var result = new List<string>();
        JsonArray? list = null;
        var normalized = LayoutStore.WorkspaceKey(cwd);
        if (root[normalized] is JsonArray exact) list = exact;
        else if (!string.Equals(cwd, normalized, StringComparison.Ordinal) && root[cwd] is JsonArray legacy)
            list = legacy;
        if (list is null) return result;
        foreach (var node in list)
        {
            if (node is JsonValue value && value.TryGetValue<string>(out var id) && !string.IsNullOrWhiteSpace(id))
                result.Add(id);
        }
        return result;
    }

    private static void WriteBucket(JsonObject root, string cwd, IReadOnlyCollection<string> bucket)
    {
        var normalized = LayoutStore.WorkspaceKey(cwd);
        var list = new JsonArray();
        foreach (var id in bucket.OrderBy(id => id, StringComparer.Ordinal)) list.Add((JsonNode?)JsonValue.Create(id));
        root[normalized] = list;
        // 迁移：写入归一键后删掉旧版本留下的原始 cwd 键，避免旧桶在取消归档后「复活」。
        if (!string.Equals(cwd, normalized, StringComparison.Ordinal)) root.Remove(cwd);
    }
}
