using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace Coax.Desktop.Services;

/// <summary>
/// 会话归档（dsh 0.2.3-alpha.4「工作区菜单可归档该工作区全部会话」）：
/// 按工作区（cwd）分桶存 sessionId 列表，落 <c>&lt;home&gt;/archived-sessions.json</c>。
/// <para>
/// 归档是纯客户端视图状态：不删磁盘会话、不动 ACP。文件损坏 / 无权限一律按「没有归档」处理，
/// 与 <c>pinned-sessions.json</c> 同样的容错口径。
/// </para>
/// </summary>
public static class SessionArchiveStore
{
    /// <summary>归档清单文件名（与 pinned-sessions.json 同目录）。</summary>
    public const string FileName = "archived-sessions.json";

    /// <summary>读取某个工作区的归档集合；文件 / 分桶不存在或损坏时返回空集。</summary>
    public static HashSet<string> Load(string home, string cwd)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in ReadBucket(home, cwd)) set.Add(id);
        return set;
    }

    /// <summary>把 <paramref name="sessionIds"/> 追加进该工作区的归档分桶（已存在的跳过）。</summary>
    /// <returns>实际新增的条数。</returns>
    public static int Add(string home, string cwd, IEnumerable<string> sessionIds)
    {
        var bucket = ReadBucket(home, cwd);
        var added = 0;
        foreach (var id in sessionIds)
        {
            if (string.IsNullOrWhiteSpace(id)) continue;
            if (bucket.Contains(id, StringComparer.Ordinal)) continue;
            bucket.Add(id);
            added++;
        }
        if (added > 0) WriteBucket(home, cwd, bucket);
        return added;
    }

    /// <summary>用给定集合整体覆盖该工作区的归档分桶（VM 侧维持内存集时用）。</summary>
    public static void Save(string home, string cwd, IEnumerable<string> sessionIds)
        => WriteBucket(home, cwd, sessionIds.Where(id => !string.IsNullOrWhiteSpace(id)).ToList());

    /// <summary>把会话从归档里取出（取消归档）。</summary>
    public static bool Remove(string home, string cwd, string sessionId)
    {
        var bucket = ReadBucket(home, cwd);
        if (!bucket.Remove(sessionId)) return false;
        WriteBucket(home, cwd, bucket);
        return true;
    }

    private static List<string> ReadBucket(string home, string cwd)
    {
        var result = new List<string>();
        try
        {
            var path = Path.Combine(home, FileName);
            if (!File.Exists(path)) return result;
            if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject root) return result;
            if (root[cwd] is not JsonArray list) return result;
            foreach (var node in list)
            {
                if (node is JsonValue value && value.TryGetValue<string>(out var id) && !string.IsNullOrWhiteSpace(id))
                    result.Add(id);
            }
        }
        catch (Exception)
        {
            // 坏文件按「没有归档」处理：归档是可选视图状态，不能阻塞会话历史。
        }
        return result;
    }

    private static void WriteBucket(string home, string cwd, IReadOnlyCollection<string> bucket)
    {
        var path = Path.Combine(home, FileName);
        JsonObject root;
        try
        {
            root = File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject existing
                ? existing
                : new JsonObject();
        }
        catch (Exception)
        {
            root = new JsonObject();
        }
        var list = new JsonArray();
        foreach (var id in bucket.OrderBy(id => id, StringComparer.Ordinal)) list.AddValue(id);
        root[cwd] = list;
        Directory.CreateDirectory(home);
        AtomicFile.WriteAllText(path, root.ToJsonString());
    }
}
