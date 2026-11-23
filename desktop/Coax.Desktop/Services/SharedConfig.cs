using System.Text.Json;
using System.Text.Json.Nodes;

namespace Coax.Desktop.Services;

/// <summary>
/// 与 ChatACP 共用的配置来源（决策 §11-8）：直接读写 <c>~/.chatacp</c> 下的
/// <c>agents.json</c> / <c>auto-continue.json</c>，不另建平行配置。
///
/// 写入口径：只改自己拥有的键，未识别的字段原样保留；写前备份一份
/// <c>*.bak</c>，避免两边互相覆盖时无法回退（风险 §9-13）。
/// </summary>
public sealed class SharedConfig
{
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    private SharedConfig(string path, JsonObject root)
    {
        FilePath = path;
        Root = root;
    }

    public string FilePath { get; }

    public JsonObject Root { get; }

    public static string Home => ThemePackService.ChatAcpHome;

    public static SharedConfig Load(string fileName)
    {
        var path = Path.Combine(Home, fileName);
        JsonObject root;
        if (File.Exists(path))
        {
            try { root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? new JsonObject(); }
            catch { root = new JsonObject(); }
        }
        else
        {
            root = new JsonObject();
        }
        return new SharedConfig(path, root);
    }

    public static SharedConfig Agents => Load("agents.json");

    private static int _revision;

    /// <summary>配置写入代数：任何一处 Save 都自增，供切换工作区后核对「没有重读 / 重置」。</summary>
    public static int Revision => System.Threading.Volatile.Read(ref _revision);

    /// <summary>agents.json 的内容哈希（缺文件时为 missing）；同一进程内两个工作区应完全一致。</summary>
    public static string AgentsHash
    {
        get
        {
            try
            {
                var path = Path.Combine(Home, "agents.json");
                if (!File.Exists(path)) return "missing";
                var bytes = System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path));
                return Convert.ToHexString(bytes)[..16].ToLowerInvariant();
            }
            catch
            {
                return "unreadable";
            }
        }
    }


    public static SharedConfig AutoContinue => Load("auto-continue.json");

    /// <summary>按路径读字符串（<c>Get("theme","pack")</c> → <c>theme.pack</c>）。</summary>
    public string? GetString(params string[] path)
    {
        var node = Walk(path);
        if (node is JsonValue v && v.TryGetValue<string>(out var s)) return s;
        return null;
    }

    public bool? GetBool(params string[] path)
    {
        var node = Walk(path);
        if (node is JsonValue v && v.TryGetValue<bool>(out var b)) return b;
        return null;
    }

    public int? GetInt(params string[] path)
    {
        var node = Walk(path);
        if (node is JsonValue v)
        {
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<long>(out var l)) return (int)l;
        }
        return null;
    }

    /// <summary>
    /// 读小数（<code>imageWeight</code> 这类 0–1 权重在 agents.json 里是 double，
    /// 用 <see cref="GetInt"/> 会读不到）。JSON 里写成整数也接受。
    /// </summary>
    public double? GetDouble(params string[] path)
    {
        var node = Walk(path);
        if (node is JsonValue v)
        {
            if (v.TryGetValue<double>(out var d)) return d;
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<long>(out var l)) return l;
        }
        return null;
    }

    public string[] GetStrings(params string[] path)
    {
        var node = Walk(path);
        if (node is JsonArray arr)
        {
            return arr.OfType<JsonValue>()
                .Select(v => v.TryGetValue<string>(out var s) ? s : null)
                .Where(s => s is not null)
                .Select(s => s!)
                .ToArray();
        }
        return [];
    }

    /// <summary>只写自己拥有的键：中间对象缺失时补齐，其余原样保留。</summary>
    public void Set(JsonNode? value, params string[] path)
    {
        if (path.Length == 0) return;
        var node = Root;
        for (var i = 0; i < path.Length - 1; i++)
        {
            if (node[path[i]] is not JsonObject next)
            {
                next = new JsonObject();
                node[path[i]] = next;
            }
            node = next;
        }
        node[path[^1]] = value;
    }

    public void Save()
    {
        Directory.CreateDirectory(Home);
        if (File.Exists(FilePath))
        {
            try { File.Copy(FilePath, FilePath + ".bak", overwrite: true); }
            catch { /* 备份失败不阻塞写入 */ }
        }
        File.WriteAllText(FilePath, Root.ToJsonString(WriteOptions));
        System.Threading.Interlocked.Increment(ref _revision);
    }

    private JsonNode? Walk(string[] path)
    {
        JsonNode? node = Root;
        foreach (var key in path)
        {
            if (node is not JsonObject o) return null;
            node = o[key];
        }
        return node;
    }
}
