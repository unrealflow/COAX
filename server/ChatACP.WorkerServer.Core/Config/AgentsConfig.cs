using System.Text.Json;
using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core.Workers;

namespace ChatACP.WorkerServer.Core.Config;

// ─────────────────────────────────────────────────────────────────────────────
// agents.json 读取/patch（shared/agentConfig.ts + §6.9 硬性规范）：
//  - 一律 System.Text.Json 的 JsonNode 读原文 → 只 patch 目标键 → 写回；
//    绝不从 typed model 生成整文件（typed 反序列化会静默删掉 wci.llm.apiKey /
//    extensions.sources 等未建模型键 = 密钥级数据丢失）。
//  - 写前 stat（mtime+size）CAS，失败重读重试 3 次。
//  - mtime+size 读取缓存 + FileSystemWatcher 热生效。
//  - normalize（resolveWorkersConfig 移植）只做读取视图；未知键透传。
// ─────────────────────────────────────────────────────────────────────────────

public sealed class AgentsConfig : IAgentsConfig, IAgentsConfigLastUsed, IDisposable
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    private readonly string _filePath;
    private readonly object _lock = new();
    private (DateTimeOffset MtimeUtc, long Size, JsonObject Root)? _cache;
    private FileSystemWatcher? _watcher;
    private readonly List<Action> _changedHandlers = [];
    private bool _disposed;
    private int _reloading;

    public AgentsConfig(string? filePath = null)
    {
        _filePath = filePath ?? DefaultConfigFilePath();
        EnsureWatcher();
    }

    public string FilePath => _filePath;

    public static string DefaultConfigFilePath()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".chatacp");
        return Path.Combine(dir, "agents.json");
    }

    // ───────────────────────────── 读取 ─────────────────────────────

    /// <summary>读原文根对象（mtime+size 缓存）。文件缺失/坏 JSON → 空对象。</summary>
    private JsonObject GetRoot()
    {
        lock (_lock)
        {
            var stat = Stat(_filePath);
            if (stat is null)
            {
                _cache = null;
                return new JsonObject();
            }
            if (_cache is { } c && c.MtimeUtc == stat.Value.MtimeUtc && c.Size == stat.Value.Size)
                return c.Root.DeepClone().AsObject();
            try
            {
                var raw = File.ReadAllText(_filePath);
                var node = JsonNode.Parse(raw) as JsonObject ?? new JsonObject();
                _cache = (stat.Value.MtimeUtc, stat.Value.Size, node.DeepClone().AsObject());
                return node;
            }
            catch
            {
                // 读失败沿用上次缓存（§11 配置坏 → fail-closed + 继续服务）
                if (_cache is { } last) return last.Root.DeepClone().AsObject();
                return new JsonObject();
            }
        }
    }

    private static (DateTimeOffset MtimeUtc, long Size)? Stat(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) return null;
            return (fi.LastWriteTimeUtc, fi.Length);
        }
        catch
        {
            return null;
        }
    }

    public AgentEntry? GetAgent(string name)
    {
        var key = (name ?? "").Trim();
        if (key.Length == 0) return null;
        var root = GetRoot();
        if (root["agents"] is not JsonObject agents) return null;
        if (agents[key] is not JsonObject entry) return null;
        return MapEntry(key, entry);
    }

    internal static AgentEntry MapEntry(string name, JsonObject entry)
    {
        var mapped = new AgentEntry
        {
            Name = name,
            Command = entry["command"] as JsonValue is { } cv && cv.TryGetValue<string>(out var cmd) ? cmd : "",
            SpawnMode = GetString(entry, "spawnMode"),
            ApprovalMode = GetString(entry, "approvalMode"),
            DefaultModel = GetString(entry, "defaultModel"),
            PreStartScript = GetString(entry, "preStartScript"),
            AcpFsBridge = GetString(entry, "acpFsBridge"),
        };
        if (entry["args"] is JsonArray args)
            foreach (var n in args)
                if (n is JsonValue v && v.TryGetValue<string>(out var s)) mapped.Args.Add(s);
        if (entry["env"] is JsonObject env)
            foreach (var (k, v) in env)
                if (v is JsonValue jv && jv.TryGetValue<string>(out var s)) mapped.Env[k] = s;
        if (entry["preStartScriptArgs"] is JsonArray psArgs)
        {
            mapped.PreStartScriptArgs = [];
            foreach (var n in psArgs)
                if (n is JsonValue v && v.TryGetValue<string>(out var s)) mapped.PreStartScriptArgs.Add(s);
        }
        mapped.McpViewImage = GetBoolOrNull(entry, "mcpViewImage");
        mapped.McpHostContext = GetBoolOrNull(entry, "mcpHostContext");
        mapped.Wci = GetBoolOrNull(entry, "wci");
        mapped.McpWorkers = GetBoolOrNull(entry, "mcpWorkers");
        mapped.UseVpn = GetBoolOrNull(entry, "useVpn");
        return mapped;
    }

    private static string? GetString(JsonObject? o, string key) =>
        o?[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;

    private static bool? GetBoolOrNull(JsonObject? o, string key) =>
        o?[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    public List<AgentNameEntry> GetAgentNames()
    {
        var list = new List<AgentNameEntry>();
        var root = GetRoot();
        if (root["agents"] is JsonObject agents)
        {
            foreach (var (name, node) in agents)
            {
                var displayName = node is JsonObject o && o["displayName"] is JsonValue v && v.TryGetValue<string>(out var s)
                    ? s
                    : name;
                list.Add(new AgentNameEntry { Name = name, DisplayName = displayName, Virtual = false });
            }
        }
        return list;
    }

    // ───────────────────────────── workers 视图 ─────────────────────────────

    /// <summary>resolveWorkersConfig 移植（读取视图；normalize 透传未知键）。</summary>
    public WorkersConfigView Workers
    {
        get
        {
            var root = GetRoot();
            var raw = root["workers"] as JsonObject;
            return ParseWorkersView(raw);
        }
    }

    internal static WorkersConfigView ParseWorkersView(JsonObject? raw)
    {
        static int PositiveInt(JsonObject? o, string key, int fallback)
        {
            if (o?[key] is JsonValue v && v.TryGetValue<double>(out var d) && double.IsFinite(d) && d > 0)
                return (int)Math.Floor(d);
            return fallback;
        }
        static bool Bool(JsonObject? o, string key, bool dflt) =>
            o?[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : dflt;

        var view = new WorkersConfigView
        {
            // TS: enabled = r.enabled === true（默认关）
            Enabled = Bool(raw, "enabled", false),
            MaxWorkers = PositiveInt(raw, "maxWorkers", 0),
            MaxAgentProcesses = PositiveInt(raw, "maxAgentProcesses", 0),
            DefaultApprovalMode = (GetString(raw, "defaultApprovalMode") ?? "ask").Trim() is { Length: > 0 } s ? s : "ask",
            InjectMcpToPrimary = Bool(raw, "injectMcpToPrimary", true),
            RetainOnPanelDispose = Bool(raw, "retainOnPanelDispose", true),
            OutputBufferMaxLines = PositiveInt(raw, "outputBufferMaxLines", 500),
            OutputBufferMaxChars = PositiveInt(raw, "outputBufferMaxChars", 262144),
            AllowWorkerSpawn = Bool(raw, "allowWorkerSpawn", false),
            WorkerMutations = Bool(raw, "workerMutations", false),
            RestoreLastUsedOnOpen = Bool(raw, "restoreLastUsedOnOpen", false),
            McpToolName = (GetString(raw, "mcpToolName") ?? "workers").Trim() is { Length: > 0 } t ? t : "workers",
        };
        var inject = raw?["injectMcpToWorkers"];
        view.InjectMcpToWorkers = inject switch
        {
            // TS: inject === false || 'readonly' || 'full' ? inject : 'readonly'（bool true 非法 → readonly）
            JsonValue v when v.GetValueKind() == JsonValueKind.False => "false",
            JsonValue v when v.TryGetValue<string>(out var sv) && (sv == "readonly" || sv == "full") => sv,
            _ => "readonly",
        };
        var dirty = GetString(raw, "dirtyFilePolicy");
        view.DirtyFilePolicy = dirty is "confirm" or "block" or "off" or "git" ? dirty : "confirm";
        var storage = GetString(raw, "workflowStorage") ?? GetSubString(raw, "workflow", "storage");
        view.WorkflowStorage = storage is "workspace" or "global" ? storage : "auto";
        view.WorkflowWorkspacePath = GetSubString(raw, "workflow", "workspacePath") ?? ".vscode/.wci/workflows";
        view.WorkflowRestoreLastOnOpen = GetSubBool(raw, "workflow", "restoreLastOnOpen") ?? true;
        var budget = GetSubInt(raw, "workflow", "agentBudget", 128);
        view.WorkflowAgentBudget = Math.Clamp(budget, 1, 1024);
        if (raw?["workflow"] is JsonObject wf &&
            wf["runTimeoutMs"] is JsonValue rt && rt.TryGetValue<double>(out var rtv) &&
            double.IsFinite(rtv) && rtv > 0 && Math.Floor(rtv) == rtv)
        {
            view.WorkflowRunTimeoutMs = (int)rtv;
        }
        view.Server = (raw?["server"] as JsonObject)?.DeepClone().AsObject() ?? new JsonObject();
        return view;
    }

    private static string? GetSubString(JsonObject? o, string sub, string key) =>
        o?[sub] is JsonObject so && so[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;

    private static bool? GetSubBool(JsonObject? o, string sub, string key) =>
        o?[sub] is JsonObject so && so[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    private static int GetSubInt(JsonObject? o, string sub, string key, int dflt) =>
        o?[sub] is JsonObject so && so[key] is JsonValue v && v.TryGetValue<double>(out var d) && double.IsFinite(d) && d > 0
            ? (int)Math.Floor(d)
            : dflt;

    // ───────────────────────────── JsonNode 原文 patch ─────────────────────────────

    /// <summary>
    /// patch workers.lastUsed[duty]（JsonNode 原文 + CAS + 重试 3 次）。
    /// 合并语义（persistLastUsed 同构）：agentName 非空才覆盖；label/modelId 非 null
    /// 才覆盖 —— 单字段更新（set_model / switchAgent）不丢其余字段。
    /// </summary>
    public void PatchLastUsed(string duty, string agentName, string? label, string? modelId)
    {
        var id = (duty ?? "").Trim();
        if (id.Length == 0) return;
        PatchWorkerSubObject("lastUsed", id, entry =>
        {
            if (!string.IsNullOrEmpty(agentName)) entry["agentName"] = agentName;
            if (label is not null) entry["label"] = label;
            if (modelId is not null) entry["modelId"] = modelId;
        });
    }

    /// <summary>移除 workers.lastUsed[duty]（面板删除且无同 duty 存活）。</summary>
    public void RemoveLastUsed(string duty)
    {
        var id = (duty ?? "").Trim();
        if (id.Length == 0) return;
        PatchRoot(root =>
        {
            if (root["workers"] is not JsonObject workers) return false;
            if (workers["lastUsed"] is not JsonObject lastUsed) return false;
            if (!lastUsed.Remove(id)) return false;
            return true;
        });
    }

    /// <summary>patch workers.workflow.last 指针；值为 null 的键从 last 中移除。</summary>
    public void PatchWorkflowLast(JsonObject patch)
    {
        PatchRoot(root =>
        {
            var workers = root["workers"] as JsonObject ?? new JsonObject();
            root["workers"] = workers;
            var workflow = workers["workflow"] as JsonObject ?? new JsonObject();
            workers["workflow"] = workflow;
            var last = workflow["last"] as JsonObject ?? new JsonObject();
            workflow["last"] = last;
            foreach (var (key, value) in patch)
            {
                if (value is null || (value is JsonValue v && v.GetValueKind() == JsonValueKind.Null))
                    last.Remove(key);
                else
                    last[key] = value.DeepClone();
            }
            return true;
        });
    }

    public JsonObject? GetWorkflowLast()
    {
        var root = GetRoot();
        if (root["workers"]?["workflow"]?["last"] is JsonObject last)
            return last.DeepClone().AsObject();
        return null;
    }

    /// <summary>theme 块原文（与原 ChatACP 仓库共用同一份 agents.json；面板不写回）。</summary>
    public JsonObject? GetTheme()
    {
        var root = GetRoot();
        if (root["theme"] is JsonObject theme)
            return theme.DeepClone().AsObject();
        return null;
    }

    /// <summary>workers.lastUsed 视图（restoreLastUsedOnOpen 数据源；IAgentsConfigLastUsed）。</summary>
    public JsonObject? GetLastUsed()
    {
        var root = GetRoot();
        if (root["workers"]?["lastUsed"] is JsonObject lastUsed)
            return lastUsed.DeepClone().AsObject();
        return null;
    }

    /// <summary>workers 下指定子对象（lastUsed / …）内单个键的 merge-patch。</summary>
    private void PatchWorkerSubObject(string sub, string key, Action<JsonObject> mutate)
    {
        PatchRoot(root =>
        {
            var workers = root["workers"] as JsonObject ?? new JsonObject();
            root["workers"] = workers;
            var subObj = workers[sub] as JsonObject ?? new JsonObject();
            workers[sub] = subObj;
            var entry = subObj[key] as JsonObject ?? new JsonObject();
            mutate(entry);
            subObj[key] = entry;
            return true;
        });
    }

    /// <summary>CAS 冲突重试计数（并发正确性测试观测点）。</summary>
    internal long CasConflicts;

    /// <summary>
    /// CAS patch 核心：读原文（带写前 stat）→ mutate → 写前再 stat 对比 → 不一致
    /// 重读重试（最多 3 次）。写盘 = 原子 temp + replace。mutate 返回 false 表示
    /// 无变化（跳过写盘）。
    /// </summary>
    private void PatchRoot(Func<JsonObject, bool> mutate)
    {
        const int maxAttempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            (DateTimeOffset MtimeUtc, long Size)? before;
            JsonObject root;
            var readable = false;
            lock (_lock)
            {
                before = Stat(_filePath);
                readable = TryLoadRootUnlocked(_filePath, before, out root);
            }
            if (!readable)
            {
                // 文件存在但读不出合法 JSON：外部进程整写中的截断态（File.WriteAllText
                // 先截断后写入，中间是 0 字节/半截内容）。此时按空配置 patch 会把
                // wci.llm.apiKey、agents、theme 等未参与 patch 的键整文件抹掉，
                // 只能当作 CAS 冲突重读重试。
                lock (_lock) { CasConflicts++; }
                if (attempt >= maxAttempts)
                    throw new WorkerServerException(ErrorCodes.Busy,
                        "agents.json unreadable while concurrently rewritten: gave up after retries");
                Thread.Sleep(5 * attempt); // 让外部整写先落地，再重读
                continue;
            }
            var changed = mutate(root);
            if (!changed) return;

            lock (_lock)
            {
                var after = Stat(_filePath);
                if (before.HasValue != after.HasValue ||
                    (before.HasValue && after.HasValue &&
                     (before.Value.MtimeUtc != after.Value.MtimeUtc || before.Value.Size != after.Value.Size)))
                {
                    // CAS 冲突：他人先写盘 → 重读重试
                    CasConflicts++;
                    if (attempt >= maxAttempts)
                        throw new WorkerServerException(ErrorCodes.Busy,
                            "agents.json CAS conflict: concurrently modified too many times");
                    continue;
                }
                var dir = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                var body = root.ToJsonString(Indented) + "\n";
                var tmp = _filePath + ".tmp-" + Guid.NewGuid().ToString("N").AsSpan(0, 8).ToString();
                try
                {
                    File.WriteAllText(tmp, body);
                    File.Move(tmp, _filePath, overwrite: true);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    // 目标被外部占用（插件整写中）→ 按 CAS 冲突重试
                    try { File.Delete(tmp); } catch { /* ignore */ }
                    CasConflicts++;
                    if (attempt >= maxAttempts)
                        throw new WorkerServerException(ErrorCodes.Busy,
                            "agents.json CAS conflict: target file busy too many times");
                    continue;
                }
                // 立即以写入内容刷新缓存（stat 可能因时钟精度不可比）
                var finalStat = Stat(_filePath);
                _cache = finalStat is null ? null : (finalStat.Value.MtimeUtc, finalStat.Value.Size, root.DeepClone().AsObject());
            }
            return;
        }
    }

    /// <summary>
    /// patch 专用读取：文件缺失 → 空对象（可从零创建）；文件存在但解析失败 → false。
    /// 写回路径不能把「读不出来」当成「空配置」，否则并发整写期间会丢未知键。
    /// </summary>
    private static bool TryLoadRootUnlocked(
        string path, (DateTimeOffset MtimeUtc, long Size)? stat, out JsonObject root)
    {
        root = new JsonObject();
        if (stat is null) return true;
        try
        {
            if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject node) return false;
            root = node;
            return true;
        }
        catch
        {
            return false;
        }
    }

    // ───────────────────────────── 热生效 ─────────────────────────────

    public event Action? OnChanged
    {
        add { lock (_lock) { if (value is not null) _changedHandlers.Add(value); } }
        remove { lock (_lock) { if (value is not null) _changedHandlers.Remove(value); } }
    }

    private void EnsureWatcher()
    {
        try
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
            var watcher = new FileSystemWatcher(dir, Path.GetFileName(_filePath))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
                EnableRaisingEvents = true,
            };
            watcher.Changed += (_, _) => ScheduleReload();
            watcher.Renamed += (_, _) => ScheduleReload();
            watcher.Created += (_, _) => ScheduleReload();
            watcher.Error += (_, _) => { /* keep going; stat cache still works */ };
            _watcher = watcher;
        }
        catch
        {
            // 无 watcher 时 stat 缓存仍兜底
        }
    }

    private void ScheduleReload()
    {
        if (Interlocked.CompareExchange(ref _reloading, 1, 0) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(200).ConfigureAwait(false); // debounce
                Action[] handlers;
                lock (_lock)
                {
                    var stat = Stat(_filePath);
                    if (stat is not null)
                    {
                        try
                        {
                            var node = JsonNode.Parse(File.ReadAllText(_filePath)) as JsonObject;
                            _cache = (stat.Value.MtimeUtc, stat.Value.Size, node ?? new JsonObject());
                        }
                        catch
                        {
                            // 坏 JSON：沿用旧缓存，不 fire
                            return;
                        }
                    }
                    else
                    {
                        _cache = null;
                    }
                    handlers = [.. _changedHandlers];
                }
                foreach (var h in handlers)
                {
                    try { h(); } catch { /* handler 必须不抛 */ }
                }
            }
            finally
            {
                Interlocked.Exchange(ref _reloading, 0);
            }
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _watcher?.Dispose();
        _watcher = null;
    }
}
