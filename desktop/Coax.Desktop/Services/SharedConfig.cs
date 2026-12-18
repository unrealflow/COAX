using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Coax.Desktop.Services;

/// <summary>
/// 与 ChatACP 共用的配置来源（决策 §11-8）：直接读写 <c>~/.chatacp</c> 下的
/// <c>agents.json</c> / <c>auto-continue.json</c>，不另建平行配置。
///
/// 写入口径：只改自己拥有的键，未识别的字段原样保留；写前备份一份
/// <c>*.bak</c>，避免两边互相覆盖时无法回退（风险 §9-13）。
/// 写入走跨进程锁 + 锁内重读磁盘 + 重放本实例的 Set / Remove / Update 操作 + 原子替换；
/// 加载到损坏文件时先隔离并拒绝覆盖。
/// </summary>
public sealed class SharedConfig
{
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };
    private static readonly TimeSpan SaveLockTimeout = TimeSpan.FromSeconds(2);

    private readonly List<Action<JsonObject>> _operations = [];

    private SharedConfig(string path, JsonObject root, bool isCorrupt, string? quarantinedPath)
    {
        FilePath = path;
        Root = root;
        IsCorrupt = isCorrupt;
        QuarantinedPath = quarantinedPath;
    }

    public string FilePath { get; }

    public JsonObject Root { get; }

    /// <summary>加载时文件损坏（解析失败 / 非对象 / 读取失败）：Root 仅供只读，Save 拒绝写盘。</summary>
    public bool IsCorrupt { get; }

    /// <summary>损坏文件的隔离副本路径；未隔离（或无需隔离）时为 null。</summary>
    public string? QuarantinedPath { get; }

    /// <summary>最近一次 <see cref="Save"/> 失败的可读原因（成功为 null），供界面提示 / 日志展示。</summary>
    public string? LastSaveError { get; private set; }

    /// <summary>失败原因的可读文本：调用方不需要解析日志即可展示。</summary>
    public string SaveFailureText =>
        LastSaveError ?? (IsCorrupt ? "配置文件损坏，拒绝覆盖" : "配置未写盘");

    public static string Home => ThemePackService.ChatAcpHome;

    public static SharedConfig Load(string fileName)
    {
        var path = Path.Combine(Home, fileName);
        if (!File.Exists(path))
            return new SharedConfig(path, new JsonObject(), isCorrupt: false, quarantinedPath: null);

        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"SharedConfig: 读取失败 {path}：{ex.Message}");
            return new SharedConfig(path, new JsonObject(), isCorrupt: true, quarantinedPath: null);
        }

        try
        {
            if (JsonNode.Parse(text) is JsonObject root)
                return new SharedConfig(path, root, isCorrupt: false, quarantinedPath: null);
        }
        catch (JsonException)
        {
            // 落到下面的隔离路径。
        }

        var quarantined = AtomicFile.TryQuarantine(path);
        Trace.WriteLine(quarantined is null
            ? $"SharedConfig: 配置损坏且隔离失败 {path}"
            : $"SharedConfig: 配置损坏已隔离 {path} → {quarantined}");
        return new SharedConfig(path, new JsonObject(), isCorrupt: true, quarantinedPath: quarantined);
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
        var pathCopy = path.ToArray();
        var saved = value?.DeepClone();
        ApplySet(Root, pathCopy, saved);
        _operations.Add(root => ApplySet(root, pathCopy, saved?.DeepClone()));
    }

    /// <summary>删除自己拥有的键（写盘时同样在锁内重放）。</summary>
    public void Remove(params string[] path)
    {
        if (path.Length == 0) return;
        var pathCopy = path.ToArray();
        ApplyRemove(Root, pathCopy);
        _operations.Add(root => ApplyRemove(root, pathCopy));
    }

    /// <summary>就地修改 Root 的结构化编辑（操作同样在 Save 时于锁内重放；闭包必须幂等且每次新建节点）。</summary>
    public void Update(Action<JsonObject> mutate)
    {
        mutate(Root);
        _operations.Add(mutate);
    }

    /// <summary>锁内重读磁盘根、重放本次操作并原子写回；损坏 / 隔离失败 / 锁超时返回 false，不抛出。</summary>
    public bool Save()
    {
        LastSaveError = null;
        if (IsCorrupt)
        {
            LastSaveError = QuarantinedPath is not null
                ? "配置文件损坏，已隔离到 " + QuarantinedPath
                : "配置文件损坏且隔离失败，未写盘";
            Trace.WriteLine($"SharedConfig: 拒绝写回损坏配置 {FilePath}（{LastSaveError}）");
            return false;
        }

        try
        {
            var dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            using var _ = AtomicFile.Acquire(FilePath, SaveLockTimeout);

            var disk = ReadDiskRootForMerge(FilePath, out var readError);
            if (disk is null)
            {
                LastSaveError = readError ?? "磁盘配置不可读，未写盘";
                return false;
            }

            foreach (var operation in _operations)
                operation(disk);

            if (File.Exists(FilePath))
            {
                try { File.Copy(FilePath, FilePath + ".bak", overwrite: true); }
                catch { /* 备份失败不阻塞写入 */ }
            }
            AtomicFile.WriteAllText(FilePath, disk.ToJsonString(WriteOptions));

            Root.Clear();
            foreach (var pair in disk)
                Root[pair.Key] = pair.Value?.DeepClone();
            _operations.Clear();
            System.Threading.Interlocked.Increment(ref _revision);
            return true;
        }
        catch (TimeoutException ex)
        {
            LastSaveError = "获取配置写锁超时，未写盘";
            Trace.WriteLine($"SharedConfig: 写回失败（锁超时）{FilePath}：{ex.Message}");
            return false;
        }
        catch (Exception ex)
        {
            LastSaveError = "写入失败：" + ex.Message;
            Trace.WriteLine($"SharedConfig: 写回失败 {FilePath}：{ex.Message}");
            return false;
        }
    }

    /// <summary>锁内读磁盘根：缺失返回空对象；损坏先隔离，隔离失败返回 null（拒绝写盘）。</summary>
    private static JsonObject? ReadDiskRootForMerge(string path, out string? error)
    {
        error = null;
        if (!File.Exists(path)) return new JsonObject();
        try
        {
            if (JsonNode.Parse(File.ReadAllText(path)) is JsonObject root)
                return root;
        }
        catch (JsonException)
        {
            // 落到下面的隔离路径。
        }
        catch (Exception ex)
        {
            error = "读取磁盘配置失败，未写盘：" + ex.Message;
            Trace.WriteLine($"SharedConfig: 写前读取磁盘失败 {path}：{ex.Message}");
            return null;
        }

        var quarantined = AtomicFile.TryQuarantine(path);
        if (quarantined is null)
        {
            error = "磁盘配置损坏且隔离失败，未写盘";
            Trace.WriteLine($"SharedConfig: 磁盘配置损坏且隔离失败 {path}");
            return null;
        }
        Trace.WriteLine($"SharedConfig: 磁盘配置损坏已隔离 {path} → {quarantined}");
        return new JsonObject();
    }

    private static void ApplySet(JsonObject root, string[] path, JsonNode? value)
    {
        var node = root;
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

    private static void ApplyRemove(JsonObject root, string[] path)
    {
        var node = root;
        for (var i = 0; i < path.Length - 1; i++)
        {
            if (node[path[i]] is not JsonObject next) return;
            node = next;
        }
        node.Remove(path[^1]);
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
