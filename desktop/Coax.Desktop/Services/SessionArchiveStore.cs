using System.Text.Json.Nodes;

namespace Coax.Desktop.Services;

/// <summary>
/// 工作区级会话标记：置顶（pinned）与归档（archived）列表。
/// 2026-12-31 起存到 <c>&lt;workspace&gt;/.vscode/.wci/session-flags.json</c>（SSH 模式经远端工作区读写）；
/// 首次读取时兼容旧版本放在 <c>~/.chatacp/pinned-sessions.json</c> / <c>archived-sessions.json</c> 的分桶。
/// </summary>
public static class SessionArchiveStore
{
    public const string FileName = "session-flags.json";
    private const string PinnedKey = "pinned";
    private const string ArchivedKey = "archived";
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(2);

    private static string WorkspacePath(string cwd) => Path.Combine(cwd, ".vscode", ".wci", FileName);

    /// <summary>读取某工作区的归档集合；文件不存在或损坏时尝试旧全局分桶，仍为空返回空集。</summary>
    public static HashSet<string> Load(string home, string cwd)
    {
        var set = ReadSet(cwd, ArchivedKey);
        if (set is not null) return set;
        return ReadLegacy(home, "archived-sessions.json", cwd, ArchivedKey) ?? [];
    }

    /// <summary>读取某工作区的置顶集合。</summary>
    public static HashSet<string> LoadPinned(string home, string cwd)
    {
        var set = ReadSet(cwd, PinnedKey);
        if (set is not null) return set;
        return ReadLegacy(home, "pinned-sessions.json", cwd, null) ?? [];
    }

    public static int Add(string home, string cwd, IEnumerable<string> sessionIds,
        TimeSpan? lockTimeout = null)
    {
        var added = 0;
        Mutate(cwd, (root, _) =>
        {
            var bucket = ReadArray(root, ArchivedKey);
            added = 0;
            foreach (var id in sessionIds)
            {
                if (string.IsNullOrWhiteSpace(id)) continue;
                if (bucket.Contains(id, StringComparer.Ordinal)) continue;
                bucket.Add(id);
                added++;
            }
            if (added > 0) WriteArray(root, ArchivedKey, bucket);
            return added;
        });
        return added;
    }

    public static void Save(string home, string cwd, IEnumerable<string> sessionIds)
    {
        Mutate(cwd, (root, _) =>
        {
            WriteArray(root, ArchivedKey, sessionIds.Where(id => !string.IsNullOrWhiteSpace(id)).ToList());
            return 0;
        });
    }

    public static void SavePinned(string home, string cwd, IEnumerable<string> sessionIds)
    {
        Mutate(cwd, (root, _) =>
        {
            WriteArray(root, PinnedKey, sessionIds.Where(id => !string.IsNullOrWhiteSpace(id)).ToList());
            return 0;
        });
    }

    public static bool Remove(string home, string cwd, string sessionId, TimeSpan? lockTimeout = null)
    {
        var removed = false;
        Mutate(cwd, (root, _) =>
        {
            var bucket = ReadArray(root, ArchivedKey);
            removed = bucket.Remove(sessionId);
            if (removed) WriteArray(root, ArchivedKey, bucket);
            return 0;
        });
        return removed;
    }

    private static HashSet<string>? ReadSet(string cwd, string key)
    {
        try
        {
            var path = WorkspacePath(cwd);
            if (!WorkspaceStore.FileExists(path)) return null;
            var root = JsonNode.Parse(WorkspaceStore.ReadAllText(path) ?? "") as JsonObject;
            if (root is null) return [];
            return new HashSet<string>(ReadArray(root, key), StringComparer.Ordinal);
        }
        catch (Exception)
        {
            return [];
        }
    }

    private static void Mutate(string cwd, Func<JsonObject, string?, int> change)
    {
        var path = WorkspacePath(cwd);
        using var gate = WorkspaceStore.Acquire(path, LockTimeout);
        var root = new JsonObject { ["version"] = 1 };
        if (WorkspaceStore.FileExists(path))
        {
            try
            {
                if (JsonNode.Parse(WorkspaceStore.ReadAllText(path) ?? "") is JsonObject existing)
                    root = existing;
            }
            catch (Exception)
            {
                // 损坏文件按空标记重写（工作区级标记可重建，不做隔离文件噪音）。
            }
        }
        change(root, path);
        root["version"] = 1;
        WorkspaceStore.WriteAllText(path, root.ToJsonString());
    }

    private static List<string> ReadArray(JsonObject root, string key)
    {
        var list = new List<string>();
        if (root[key] is not JsonArray array) return list;
        foreach (var node in array)
        {
            if (node is JsonValue value && value.TryGetValue<string>(out var id) && !string.IsNullOrWhiteSpace(id))
                list.Add(id);
        }
        return list;
    }

    private static void WriteArray(JsonObject root, string key, IEnumerable<string> ids)
    {
        var array = new JsonArray();
        foreach (var id in ids.Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal))
            array.Add((JsonNode?)JsonValue.Create(id));
        root[key] = array;
    }

    private static HashSet<string>? ReadLegacy(string home, string fileName, string cwd, string? nestedKey)
    {
        try
        {
            var path = Path.Combine(home, fileName);
            if (!File.Exists(path)) return null;
            var root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            if (root is null) return null;
            JsonArray? array = null;
            if (nestedKey is null)
            {
                array = root[cwd] as JsonArray ?? root[LayoutStore.WorkspaceKey(cwd)] as JsonArray;
            }
            else
            {
                array = root[LayoutStore.WorkspaceKey(cwd)] as JsonArray ?? root[cwd] as JsonArray;
            }
            if (array is null) return null;
            var set = new HashSet<string>(StringComparer.Ordinal);
            foreach (var node in array)
            {
                if (node is JsonValue value && value.TryGetValue<string>(out var id) && !string.IsNullOrWhiteSpace(id))
                    set.Add(id);
            }
            return set;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
