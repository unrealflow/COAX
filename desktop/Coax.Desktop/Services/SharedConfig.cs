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
        LastSaveError ?? (IsCorrupt ? "Config file is corrupt; refusing to overwrite" : "Config not saved");

    public static string Home => ThemePackService.ChatAcpHome;

    // B1-4-9：agents.json 只读缓存。缓存键 = Home + 文件存在性 / 长度 / LastWriteTimeUtc + 进程内 Revision；
    // 写入方继续通过 Agents（返回独立克隆）修改，缓存根永不被调用方直接改写。
    private static readonly object AgentsCacheGate = new();
    private static string? _agentsCacheHome;
    private static string? _agentsCachePath;
    private static bool _agentsCacheExists;
    private static long _agentsCacheLength;
    private static DateTime _agentsCacheWriteTimeUtc;
    private static int _agentsCacheRevision = -1;
    private static JsonObject? _agentsCacheRoot;
    private static byte[]? _agentsCacheBytes;

    /// <summary>测试钩子：关闭缓存以验证非缓存路径（默认开启）。</summary>
    internal static bool AgentsCacheEnabledForTest { get; set; } = true;

    /// <summary>外部改盘（如设置页「重新读取」）后强制失效缓存。</summary>
    public static void InvalidateAgentsCache()
    {
        lock (AgentsCacheGate)
        {
            _agentsCacheRoot = null;
            _agentsCacheBytes = null;
            _agentsCachePath = null;
            _agentsCacheHome = null;
            _agentsCacheRevision = -1;
            _agentsCacheExists = false;
        }
    }

    // auto-continue.json 只读缓存：键与 agents.json 同口径（Home + 存在性 / 长度 / LastWriteTimeUtc + Revision）。
    // 回合结束热路径调 EvaluateAutoContinue，避免每回合重复读盘与解析。
    private static readonly object AutoContinueCacheGate = new();
    private static string? _autoContinueCacheHome;
    private static string? _autoContinueCachePath;
    private static bool _autoContinueCacheExists;
    private static long _autoContinueCacheLength;
    private static DateTime _autoContinueCacheWriteTimeUtc;
    private static int _autoContinueCacheRevision = -1;
    private static JsonObject? _autoContinueCacheRoot;

    /// <summary>测试钩子：关闭 auto-continue 缓存以验证非缓存路径（默认开启）。</summary>
    internal static bool AutoContinueCacheEnabledForTest { get; set; } = true;

    /// <summary>外部改盘后强制失效 auto-continue 缓存。</summary>
    public static void InvalidateAutoContinueCache()
    {
        lock (AutoContinueCacheGate)
        {
            _autoContinueCacheRoot = null;
            _autoContinueCachePath = null;
            _autoContinueCacheHome = null;
            _autoContinueCacheRevision = -1;
            _autoContinueCacheExists = false;
        }
    }

    private sealed record AgentsCacheEntry(JsonObject Root, byte[]? Bytes, bool Exists);

    private static AgentsCacheEntry LoadAgentsEntry()
    {
        var home = Home;
        var path = Path.Combine(home, "agents.json");
        if (!AgentsCacheEnabledForTest)
        {
            var fresh = Load("agents.json");
            var bytes = fresh.IsCorrupt ? null : TryReadBytes(path);
            return new AgentsCacheEntry(fresh.Root, bytes, File.Exists(path));
        }

        var info = new FileInfo(path);
        var exists = info.Exists;
        var length = exists ? info.Length : 0;
        var mtime = exists ? info.LastWriteTimeUtc : DateTime.MinValue;
        var revision = Revision;
        lock (AgentsCacheGate)
        {
            if (_agentsCacheRoot is not null &&
                string.Equals(_agentsCacheHome, home, StringComparison.Ordinal) &&
                string.Equals(_agentsCachePath, path, StringComparison.Ordinal) &&
                _agentsCacheExists == exists && _agentsCacheLength == length &&
                _agentsCacheWriteTimeUtc == mtime && _agentsCacheRevision == revision)
            {
                return new AgentsCacheEntry(_agentsCacheRoot, _agentsCacheBytes, exists);
            }
        }

        JsonObject root;
        byte[]? raw = null;
        if (!exists)
        {
            root = new JsonObject();
        }
        else
        {
            try
            {
                raw = File.ReadAllBytes(path);
                root = JsonNode.Parse(raw) as JsonObject ?? throw new JsonException("agents.json root is not an object");
            }
            catch (Exception ex)
            {
                raw = null;
                var quarantined = AtomicFile.TryQuarantine(path);
                Trace.WriteLine(quarantined is null
                    ? $"SharedConfig: agents.json 缓存读取损坏且隔离失败 {path}：{ex.Message}"
                    : $"SharedConfig: agents.json 缓存读取损坏已隔离 {path} → {quarantined}：{ex.Message}");
                root = new JsonObject();
            }
        }

        lock (AgentsCacheGate)
        {
            _agentsCacheHome = home;
            _agentsCachePath = path;
            _agentsCacheExists = exists;
            _agentsCacheLength = length;
            _agentsCacheWriteTimeUtc = mtime;
            _agentsCacheRevision = revision;
            _agentsCacheRoot = root;
            _agentsCacheBytes = raw;
        }
        return new AgentsCacheEntry(root, raw, exists);
    }

    private static byte[]? TryReadBytes(string path)
    {
        try { return File.Exists(path) ? File.ReadAllBytes(path) : null; }
        catch (Exception) { return null; }
    }

    /// <summary>只读缓存根（禁止调用方修改，供只读调用点使用，避免每次 DeepClone）。</summary>
    public static JsonObject AgentsReadOnlyRoot => LoadAgentsEntry().Root;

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

    /// <summary>
    /// agents.json 的只读视图（B1-4-9）：直接读缓存根，不 DeepClone；禁止调用方修改其 <see cref="Root"/>。
    /// </summary>
    public sealed class ReadOnlyConfig(JsonObject root, string filePath)
    {
        public string FilePath { get; } = filePath;

        public JsonObject Root { get; } = root;

        public string? GetString(params string[] path) => GetStringFrom(Root, path);

        public bool? GetBool(params string[] path) => GetBoolFrom(Root, path);

        public int? GetInt(params string[] path) => GetIntFrom(Root, path);

        public double? GetDouble(params string[] path) => GetDoubleFrom(Root, path);

        public string[] GetStrings(params string[] path) => GetStringsFrom(Root, path);
    }

    private static string? GetStringFrom(JsonObject root, params string[] path)
    {
        var node = WalkOn(root, path);
        if (node is JsonValue v && v.TryGetValue<string>(out var s)) return s;
        return null;
    }

    private static bool? GetBoolFrom(JsonObject root, params string[] path)
    {
        var node = WalkOn(root, path);
        if (node is JsonValue v && v.TryGetValue<bool>(out var b)) return b;
        return null;
    }

    private static int? GetIntFrom(JsonObject root, params string[] path)
    {
        var node = WalkOn(root, path);
        if (node is JsonValue v)
        {
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<long>(out var l)) return (int)l;
        }
        return null;
    }

    private static double? GetDoubleFrom(JsonObject root, params string[] path)
    {
        var node = WalkOn(root, path);
        if (node is JsonValue v)
        {
            if (v.TryGetValue<double>(out var d)) return d;
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<long>(out var l)) return l;
        }
        return null;
    }

    private static string[] GetStringsFrom(JsonObject root, params string[] path)
    {
        var node = WalkOn(root, path);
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

    public static ReadOnlyConfig AgentsReadOnly =>
        new(LoadAgentsEntry().Root, Path.Combine(Home, "agents.json"));

    /// <summary>agents.json：每次返回基于缓存的独立克隆（写入方 Set / Update 不会污染缓存根）。</summary>
    public static SharedConfig Agents
    {
        get
        {
            var entry = LoadAgentsEntry();
            return new SharedConfig(Path.Combine(Home, "agents.json"), (JsonObject)entry.Root.DeepClone(),
                isCorrupt: false, quarantinedPath: null);
        }
    }

    private static int _revision;

    /// <summary>配置写入代数：任何一处 Save 都自增，供切换工作区后核对「没有重读 / 重置」。</summary>
    public static int Revision => System.Threading.Volatile.Read(ref _revision);

    /// <summary>agents.json 的内容哈希（缺文件时为 missing）；复用缓存字节，同一进程内两个工作区应完全一致。</summary>
    public static string AgentsHash
    {
        get
        {
            var entry = LoadAgentsEntry();
            if (!entry.Exists) return "missing";
            if (entry.Bytes is null) return "unreadable";
            var bytes = System.Security.Cryptography.SHA256.HashData(entry.Bytes);
            return Convert.ToHexString(bytes)[..16].ToLowerInvariant();
        }
    }

    /// <summary>直接从磁盘计算 agents.json 哈希（取证探针用，不经过缓存）。</summary>
    internal static string ComputeAgentsHashFromDisk()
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

    public static SharedConfig AutoContinue
    {
        get
        {
            if (!AutoContinueCacheEnabledForTest)
            {
                InvalidateAutoContinueCache();
                return Load("auto-continue.json");
            }
            var home = Home;
            var path = Path.Combine(home, "auto-continue.json");
            var info = new FileInfo(path);
            var exists = info.Exists;
            var length = exists ? info.Length : 0;
            var mtime = exists ? info.LastWriteTimeUtc : DateTime.MinValue;
            var revision = Revision;
            lock (AutoContinueCacheGate)
            {
                if (_autoContinueCacheRoot is not null &&
                    string.Equals(_autoContinueCacheHome, home, StringComparison.Ordinal) &&
                    string.Equals(_autoContinueCachePath, path, StringComparison.Ordinal) &&
                    _autoContinueCacheExists == exists && _autoContinueCacheLength == length &&
                    _autoContinueCacheWriteTimeUtc == mtime && _autoContinueCacheRevision == revision)
                {
                    // 与 Agents 同口径：返回独立克隆，调用方 Set / Update 不会污染缓存根。
                    return new SharedConfig(path, (JsonObject)_autoContinueCacheRoot.DeepClone(),
                        isCorrupt: false, quarantinedPath: null);
                }
            }

            var fresh = Load("auto-continue.json");
            // 损坏文件不缓存：后续读取仍由 Load 隔离并返回 IsCorrupt=true（拒绝覆盖），
            // 不能先缓存空根再命中成 isCorrupt:false。
            if (!fresh.IsCorrupt)
            {
                lock (AutoContinueCacheGate)
                {
                    _autoContinueCacheHome = home;
                    _autoContinueCachePath = path;
                    _autoContinueCacheExists = exists;
                    _autoContinueCacheLength = length;
                    _autoContinueCacheWriteTimeUtc = mtime;
                    _autoContinueCacheRevision = revision;
                    _autoContinueCacheRoot = fresh.Root;
                }
            }
            return fresh;
        }
    }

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
                ? "Config file is corrupt; quarantined to " + QuarantinedPath
                : "Config file is corrupt and quarantine failed; not saved";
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
                LastSaveError = readError ?? "The on-disk config is unreadable; not saved";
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
            InvalidateAutoContinueCache();
            return true;
        }
        catch (TimeoutException ex)
        {
            LastSaveError = "Timed out acquiring the config write lock; not saved";
            Trace.WriteLine($"SharedConfig: 写回失败（锁超时）{FilePath}：{ex.Message}");
            return false;
        }
        catch (Exception ex)
        {
            LastSaveError = "Write failed: " + ex.Message;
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
            error = "Failed to read the on-disk config; not saved: " + ex.Message;
            Trace.WriteLine($"SharedConfig: 写前读取磁盘失败 {path}：{ex.Message}");
            return null;
        }

        var quarantined = AtomicFile.TryQuarantine(path);
        if (quarantined is null)
        {
            error = "The on-disk config is corrupt and quarantine failed; not saved";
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

    private JsonNode? Walk(string[] path) => WalkOn(Root, path);

    private static JsonNode? WalkOn(JsonObject root, string[] path)
    {
        JsonNode? node = root;
        foreach (var key in path)
        {
            if (node is not JsonObject o) return null;
            node = o[key];
        }
        return node;
    }
}
