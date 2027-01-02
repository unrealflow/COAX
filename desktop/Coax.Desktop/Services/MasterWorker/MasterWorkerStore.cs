using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace Coax.Desktop.Services.MasterWorker;

/// <summary>主从工作区的一个槽位：master（工作区根目录）或 devN（.vscode/.wci/worktrees/devN）。</summary>
public sealed class MasterWorkerSlot
{
    public string Name { get; set; } = "";
    public string Role { get; set; } = "";
    public string Directory { get; set; } = "";
    public string SessionLocalId { get; set; } = "";
    public string SessionAgentId { get; set; } = "";
    public bool FirstPromptInjected { get; set; }
    public string State { get; set; } = "";
    public string LastError { get; set; } = "";
    public string LastSummary { get; set; } = "";
    public long UpdatedAt { get; set; }

    public MasterWorkerSlot Clone() => new()
    {
        Name = Name,
        Role = Role,
        Directory = Directory,
        SessionLocalId = SessionLocalId,
        SessionAgentId = SessionAgentId,
        FirstPromptInjected = FirstPromptInjected,
        State = State,
        LastError = LastError,
        LastSummary = LastSummary,
        UpdatedAt = UpdatedAt,
    };
}

/// <summary>主从工作区配置（&lt;workspace&gt;/.vscode/.wci/master-worker.json）。</summary>
public sealed class MasterWorkerConfig
{
    public bool Enabled { get; set; }
    public int MasterContextCount { get; set; } = -1;
    public List<MasterWorkerSlot> Slots { get; set; } = [];
    /// <summary>曾绑定为 Master 的会话 id：关闭 Master 标签释放槽位后，从历史重开仍能回到 Master 槽。</summary>
    public List<string> MasterHistoryIds { get; set; } = [];
}

/// <summary>
/// 主从工作区的持久化：<c>&lt;workspace&gt;/.vscode/.wci/master-worker.json</c>（走 <see cref="WorkspaceStore"/>，SSH 模式同样落远端）。
/// 槽位规则：master = 现有工作区目录；devN = <c>.vscode/.wci/worktrees/devN</c>；目录缺失时只建目录。
/// </summary>
public static class MasterWorkerStore
{
    public const string DirName = ".vscode/.wci/worktrees";
    public const string MasterName = "master";

#if COAX_PROBE
    private static volatile bool _probeGuard;
    private static readonly ConcurrentDictionary<string, byte> ProbeAllowedWorkspaces =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 探针运行写保护：默认拒绝一切主从状态落盘（槽位绑定 / 配置 / 通知 / ack），
    /// 只放行 master-worker 探针显式登记的临时工作区，避免 --shot 探针在真实工作区内
    /// 新建 mock 会话时改写真实 .vscode/.wci/master-worker.json。
    /// </summary>
    public static void EnableProbeGuard() => _probeGuard = true;

    public static void AllowProbeWorkspace(string workspace) =>
        ProbeAllowedWorkspaces[NormalizeRoot(workspace)] = 0;

    public static bool IsProbeProtected(string? workspace) =>
        _probeGuard && !ProbeAllowedWorkspaces.ContainsKey(NormalizeRoot(workspace ?? ""));
#else
    public static bool IsProbeProtected(string? workspace) => false;
#endif

    private static readonly ConcurrentDictionary<string, object> Gates =
        new(StringComparer.OrdinalIgnoreCase);

    private static object GateFor(string root) => Gates.GetOrAdd(NormalizeRoot(root), _ => new object());

    public static string NormalizeRoot(string? workspace)
    {
        if (string.IsNullOrWhiteSpace(workspace)) return "";
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace.Trim())); }
        catch (Exception) { return workspace.Trim(); }
    }

    public static string ConfigPath(string workspace) =>
        Path.Combine(workspace, ".vscode", ".wci", "master-worker.json");

    public static string WorktreesRoot(string workspace) => Path.Combine(workspace, ".vscode", ".wci", "worktrees");

    public static string AbsoluteDirectory(string workspace, MasterWorkerSlot slot)
    {
        if (string.IsNullOrWhiteSpace(slot.Directory) || slot.Directory == ".")
            return workspace;
        if (Path.IsPathRooted(slot.Directory)) return slot.Directory;
        var rel = slot.Directory.Replace('/', Path.DirectorySeparatorChar);
        return Path.Combine(workspace, rel);
    }

    public static MasterWorkerConfig Load(string workspace)
    {
        lock (GateFor(workspace))
            return LoadCore(workspace);
    }

    private static MasterWorkerConfig LoadCore(string workspace)
    {
        var config = new MasterWorkerConfig();
        try
        {
            var text = WorkspaceStore.ReadAllText(ConfigPath(workspace));
            if (string.IsNullOrWhiteSpace(text)) return config;
            if (JsonNode.Parse(text) is not JsonObject root) return config;
            config.Enabled = root["enabled"] is JsonValue ev && ev.TryGetValue<bool>(out var enabled) && enabled;
            config.MasterContextCount = root["masterContextCount"] is JsonValue cv &&
                                        cv.TryGetValue<int>(out var count)
                ? count
                : -1;
            if (root["slots"] is JsonArray slots)
            {
                foreach (var node in slots)
                {
                    if (node is not JsonObject o) continue;
                    var name = (string?)o["name"] ?? "";
                    if (name.Length == 0) continue;
                    config.Slots.Add(new MasterWorkerSlot
                    {
                        Name = name,
                        Role = (string?)o["role"] ?? "",
                        Directory = (string?)o["directory"] ?? ".",
                        SessionLocalId = (string?)o["sessionLocalId"] ?? "",
                        SessionAgentId = (string?)o["sessionAgentId"] ?? "",
                        FirstPromptInjected = o["firstPromptInjected"] is JsonValue fv &&
                                              fv.TryGetValue<bool>(out var first) && first,
                        State = (string?)o["state"] ?? "",
                        LastError = (string?)o["lastError"] ?? "",
                        LastSummary = (string?)o["lastSummary"] ?? "",
                        UpdatedAt = o["updatedAt"] is JsonValue uv && uv.TryGetValue<long>(out var at) ? at : 0,
                    });
                }
            }
            if (root["masterHistoryIds"] is JsonArray history)
            {
                foreach (var node in history)
                {
                    if (node is JsonValue hv && hv.TryGetValue<string>(out var id) && id.Length > 0 &&
                        !config.MasterHistoryIds.Contains(id, StringComparer.Ordinal))
                        config.MasterHistoryIds.Add(id);
                }
            }
        }
        catch (Exception)
        {
            // 配置损坏按未启用处理，不拖垮工作区打开。
            return new MasterWorkerConfig();
        }
        return config;
    }

    public static void Save(string workspace, MasterWorkerConfig config)
    {
        lock (GateFor(workspace))
            SaveCore(workspace, config);
    }

    private static void SaveCore(string workspace, MasterWorkerConfig config)
    {
        if (IsProbeProtected(workspace)) return;
        var slots = new JsonArray();
        foreach (var slot in config.Slots)
        {
            slots.Add((JsonNode)new JsonObject
            {
                ["name"] = slot.Name,
                ["role"] = slot.Role,
                ["directory"] = slot.Directory,
                ["sessionLocalId"] = slot.SessionLocalId,
                ["sessionAgentId"] = slot.SessionAgentId,
                ["firstPromptInjected"] = slot.FirstPromptInjected,
                ["state"] = slot.State,
                ["lastError"] = slot.LastError,
                ["lastSummary"] = slot.LastSummary,
                ["updatedAt"] = slot.UpdatedAt,
            });
        }
        var root = new JsonObject
        {
            ["enabled"] = config.Enabled,
            ["masterContextCount"] = config.MasterContextCount,
            ["slots"] = slots,
            ["masterHistoryIds"] = new JsonArray([.. config.MasterHistoryIds.Select(id => (JsonNode?)id)]),
        };
        WorkspaceStore.WriteAllText(ConfigPath(workspace), root.ToJsonString());
    }

    public static bool IsEnabled(string? workspace) =>
        !string.IsNullOrWhiteSpace(workspace) && Load(workspace).Enabled;

    private static MasterWorkerSlot EnsureMasterSlot(MasterWorkerConfig config)
    {
        var master = config.Slots.FirstOrDefault(s => s.Name == MasterName);
        if (master is null)
        {
            master = new MasterWorkerSlot
            {
                Name = MasterName,
                Role = "master",
                Directory = ".",
            };
            config.Slots.Insert(0, master);
        }
        master.Role = "master";
        master.Directory = ".";
        return master;
    }

    /// <summary>开启 / 关闭主从模式。开启时保证存在 master 槽；关闭只置标志，保留槽位与会话绑定。</summary>
    public static MasterWorkerConfig SetEnabled(string workspace, bool enabled)
    {
        lock (GateFor(workspace))
        {
            var config = LoadCore(workspace);
            if (IsProbeProtected(workspace)) return config;
            config.Enabled = enabled;
            if (enabled)
            {
                EnsureMasterSlot(config);
                if (config.MasterContextCount < -1) config.MasterContextCount = -1;
            }
            SaveCore(workspace, config);
            return config;
        }
    }

    private static bool IsSlotFree(MasterWorkerSlot slot) =>
        (slot.State != "starting" || IsStaleStarting(slot)) &&
        string.IsNullOrWhiteSpace(slot.SessionLocalId) &&
        string.IsNullOrWhiteSpace(slot.SessionAgentId);

    /// <summary>崩溃遗留的 starting 占位：无绑定且超过 2 分钟未更新，视为空闲可重新分配。</summary>
    private static bool IsStaleStarting(MasterWorkerSlot slot)
    {
        if (slot.State != "starting") return false;
        if (slot.UpdatedAt <= 0) return true;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return now - slot.UpdatedAt > 120_000;
    }

    private static bool IsDevName(string name, out int index)
    {
        index = -1;
        if (name.Length <= 3 || !name.StartsWith("dev", StringComparison.Ordinal)) return false;
        for (var i = 3; i < name.Length; i++)
        {
            if (!char.IsAsciiDigit(name[i])) return false;
        }
        return int.TryParse(name.AsSpan(3), out index);
    }

    /// <summary>.vscode/.wci/worktrees 下现存 dev&lt;数字&gt; 目录的编号（供槽位编号选择；计数口径见 CountDevDirectories）。</summary>
    private static List<int> ListDevDirectoryIndices(string workspace)
    {
        var list = new List<int>();
        var root = WorktreesRoot(workspace);
        if (!WorkspaceStore.DirectoryExists(root)) return list;
        try
        {
            foreach (var entry in WorkspaceStore.ListEntries(root))
            {
                if (!entry.IsDir) continue;
                if (IsDevName(entry.Name, out var index) && !list.Contains(index)) list.Add(index);
            }
        }
        catch (Exception)
        {
            // 目录读取失败按没有现存目录处理：新建槽位照常分配编号。
        }
        return list;
    }

    /// <summary>
    /// 取最小空闲 devN：同时考虑「配置里未绑定的槽位」与「.vscode/.wci/worktrees 下未被任何槽位占用的现存 dev* 目录」。
    /// 现存空目录优先复用（第 2 个会话 dev0、第 3 个 dev1 的顺序不被手工目录/删除槽位打乱）。
    /// </summary>
    private static MasterWorkerSlot ChooseWorkerSlotLocked(string workspace, MasterWorkerConfig config)
    {
        var occupied = new HashSet<int>();
        var slotByIndex = new Dictionary<int, MasterWorkerSlot>();
        var maxIndex = -1;
        foreach (var slot in config.Slots)
        {
            if (!IsDevName(slot.Name, out var index)) continue;
            slotByIndex[index] = slot;
            if (index > maxIndex) maxIndex = index;
            if (!IsSlotFree(slot)) occupied.Add(index);
        }
        foreach (var index in ListDevDirectoryIndices(workspace))
        {
            if (index > maxIndex) maxIndex = index;
        }
        // 最小空闲编号：未被占用槽位 + 现存目录 / 未绑定槽位。
        for (var i = 0; i <= maxIndex + 1; i++)
        {
            if (occupied.Contains(i)) continue;
            if (slotByIndex.TryGetValue(i, out var freeSlot))
            {
                freeSlot.Role = "worker";
                freeSlot.Directory = $"{DirName}/dev{i}";
                return freeSlot;
            }
            // 目录存在但配置里没有槽位（孤立目录）：补一个槽位复用该目录；不存在则取下一个空编号并只建目录。
            var created = new MasterWorkerSlot
            {
                Name = "dev" + i,
                Role = "worker",
                Directory = $"{DirName}/dev{i}",
            };
            config.Slots.Add(created);
            return created;
        }
        // 理论不可达：maxIndex + 1 一定不在 occupied 集合里。
        var next = maxIndex + 1;
        var fallback = new MasterWorkerSlot
        {
            Name = "dev" + next,
            Role = "worker",
            Directory = $"{DirName}/dev{next}",
        };
        config.Slots.Add(fallback);
        return fallback;
    }

    /// <summary>
    /// 为新会话保留槽位：master 空闲则取 master（工作区根目录），否则取最小空闲 devN；
    /// 没有空闲 devN 时追加下一个编号。保留后 State=starting，调用方建完会话再 Bind。
    /// </summary>
    public static MasterWorkerSlot? ReserveNewSlot(string workspace)
    {
        if (IsProbeProtected(workspace)) return null;
        lock (GateFor(workspace))
        {
            var config = LoadCore(workspace);
            if (!config.Enabled) return null;
            var master = EnsureMasterSlot(config);
            var target = IsSlotFree(master) ? master : ChooseWorkerSlotLocked(workspace, config);
            target.State = "starting";
            target.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            SaveCore(workspace, config);
            return target.Clone();
        }
    }

    /// <summary>强制为 Worker 保留槽位（MCP worker_create）：取最小空闲 devN，没有则追加下一编号。</summary>
    public static MasterWorkerSlot? ReserveWorkerSlot(string workspace)
    {
        if (IsProbeProtected(workspace)) return null;
        lock (GateFor(workspace))
        {
            var config = LoadCore(workspace);
            if (!config.Enabled) return null;
            EnsureMasterSlot(config);
            var target = ChooseWorkerSlotLocked(workspace, config);
            target.State = "starting";
            target.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            SaveCore(workspace, config);
            return target.Clone();
        }
    }

    /// <summary>按会话 id / 本地 id 查槽位（历史载入与恢复用；退出主从模式后既有槽位仍可回绑目录）。</summary>
    public static MasterWorkerSlot? FindSlotBySession(string workspace, string? agentSessionId, string? localId = null)
    {
        lock (GateFor(workspace))
        {
            var config = LoadCore(workspace);
            MasterWorkerSlot? byAgent = string.IsNullOrEmpty(agentSessionId)
                ? null
                : config.Slots.FirstOrDefault(s =>
                    string.Equals(s.SessionAgentId, agentSessionId, StringComparison.Ordinal));
            if (byAgent is not null) return byAgent.Clone();
            MasterWorkerSlot? byLocal = string.IsNullOrEmpty(localId)
                ? null
                : config.Slots.FirstOrDefault(s =>
                    string.Equals(s.SessionLocalId, localId, StringComparison.Ordinal));
            return byLocal?.Clone();
        }
    }

    /// <summary>
    /// 按磁盘会话的 cwd 找回 Worker 槽位（关闭标签 / 禁用模式后槽位仍保留；槽被移除时按 devN 目录名补回）。
    /// 已有槽位即使被别的会话占用也原样返回，由调用方判断是否冲突。
    /// </summary>
    public static MasterWorkerSlot? FindOrCreateWorkerSlotByDirectory(string workspace, string? directory)
    {
        if (IsProbeProtected(workspace) || string.IsNullOrWhiteSpace(directory)) return null;
        string full;
        try { full = Path.GetFullPath(directory.Trim()).TrimEnd('\\', '/'); }
        catch (Exception) { return null; }
        lock (GateFor(workspace))
        {
            var config = LoadCore(workspace);
            foreach (var slot in config.Slots)
            {
                if (slot.Role != "worker") continue;
                var slotDir = AbsoluteDirectory(workspace, slot).TrimEnd('\\', '/');
                if (string.Equals(slotDir, full, StringComparison.OrdinalIgnoreCase))
                    return slot.Clone();
            }
            var rootDir = Path.GetFullPath(WorktreesRoot(workspace)).TrimEnd('\\', '/');
            var prefix = rootDir + Path.DirectorySeparatorChar;
            if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
            var leaf = full[prefix.Length..];
            if (leaf.Contains(Path.DirectorySeparatorChar) || !IsDevName(leaf, out _)) return null;
            var created = new MasterWorkerSlot
            {
                Name = leaf,
                Role = "worker",
                Directory = $"{DirName}/{leaf}",
                UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            };
            config.Slots.Add(created);
            SaveCore(workspace, config);
            return created.Clone();
        }
    }

    /// <summary>曾绑定为 Master 的会话：关闭 Master 标签后槽位空闲时，历史重开回到 master 槽。</summary>
    public static MasterWorkerSlot? FindMasterSlotForHistory(string workspace, string? agentSessionId)
    {
        if (string.IsNullOrEmpty(agentSessionId)) return null;
        lock (GateFor(workspace))
        {
            var config = LoadCore(workspace);
            if (!config.MasterHistoryIds.Contains(agentSessionId, StringComparer.Ordinal)) return null;
            var master = config.Slots.FirstOrDefault(s => s.Name == MasterName && s.Role == "master");
            return master is not null && IsSlotFree(master) ? master.Clone() : null;
        }
    }

    public static MasterWorkerSlot? FindWorkerSlotByNameOrSession(string workspace, string? workerRef)
    {
        if (string.IsNullOrWhiteSpace(workerRef)) return null;
        var needle = workerRef.Trim();
        lock (GateFor(workspace))
        {
            var config = LoadCore(workspace);
            return config.Slots
                .Where(s => s.Role == "worker")
                .FirstOrDefault(s =>
                    string.Equals(s.Name, needle, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(s.SessionLocalId, needle, StringComparison.Ordinal) ||
                    string.Equals(s.SessionAgentId, needle, StringComparison.Ordinal))
                ?.Clone();
        }
    }

    public static bool HasWorkerSession(string workspace, string? agentSessionId) =>
        agentSessionId is { Length: > 0 } &&
        FindSlotBySession(workspace, agentSessionId) is { Role: "worker" };

    /// <summary>路径是否落在 &lt;workspace&gt;/.vscode/.wci/worktrees/devN 槽位目录内。</summary>
    public static bool IsWorkerSessionCwd(string workspace, string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return false;
        string full, runRoot;
        try
        {
            full = Path.GetFullPath(directory.Trim()).TrimEnd('\\', '/');
            runRoot = Path.GetFullPath(WorktreesRoot(workspace)).TrimEnd('\\', '/');
        }
        catch (Exception)
        {
            return false;
        }
        var prefix = runRoot + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        var leaf = full[prefix.Length..];
        if (leaf.Length <= 3 || leaf.Contains(Path.DirectorySeparatorChar) ||
            !leaf.StartsWith("dev", StringComparison.Ordinal)) return false;
        for (var i = 3; i < leaf.Length; i++)
            if (!char.IsAsciiDigit(leaf[i])) return false;
        return true;
    }

    /// <summary>
    /// 磁盘会话是否属于本工作区的 Worker 槽位（含关闭标签释放绑定后按 summary cwd 找回的情况）。
    /// </summary>
    public static bool IsWorkerSession(string workspace, string? sessionId)
    {
        if (HasWorkerSession(workspace, sessionId)) return true;
        if (string.IsNullOrEmpty(sessionId)) return false;
        var disk = SessionDiscovery.FindSession(sessionId, workspace);
        return disk is not null && IsWorkerSessionCwd(workspace, disk.Cwd);
    }

    /// <summary>工作区当前槽位快照。</summary>
    public static IReadOnlyList<MasterWorkerSlot> Slots(string workspace) =>
        Load(workspace).Slots.Select(s => s.Clone()).ToArray();

    public static MasterWorkerSlot? FindSlotByName(string workspace, string name) =>
        Load(workspace).Slots.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.Ordinal))?.Clone();

    /// <summary>会话创建成功：绑定槽位并切到 listening。</summary>
    public static void BindSlotSession(string workspace, string slotName, string localId, string agentSessionId)
    {
        lock (GateFor(workspace))
        {
            var config = LoadCore(workspace);
            var slot = config.Slots.FirstOrDefault(s => string.Equals(s.Name, slotName, StringComparison.Ordinal));
            if (slot is null) return;
            var sameSession = !string.IsNullOrEmpty(agentSessionId) &&
                              string.Equals(slot.SessionAgentId, agentSessionId, StringComparison.Ordinal);
            slot.SessionLocalId = localId;
            slot.SessionAgentId = agentSessionId ?? "";
            if (!sameSession)
            {
                slot.FirstPromptInjected = false;
                slot.LastSummary = "";
            }
            if (slot.Role == "master" && !string.IsNullOrEmpty(agentSessionId) &&
                !config.MasterHistoryIds.Contains(agentSessionId, StringComparer.Ordinal))
            {
                config.MasterHistoryIds.Add(agentSessionId);
            }
            slot.State = "listening";
            slot.LastError = "";
            slot.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            SaveCore(workspace, config);
        }
    }

    /// <summary>按快照回滚槽位绑定（原地新对话创建在绑定之后失败时恢复原会话的槽位状态）。</summary>
    public static void RestoreSlotSnapshot(string workspace, MasterWorkerSlot snapshot)
    {
        lock (GateFor(workspace))
        {
            var config = LoadCore(workspace);
            var slot = config.Slots.FirstOrDefault(s => string.Equals(s.Name, snapshot.Name, StringComparison.Ordinal));
            if (slot is null) return;
            slot.SessionLocalId = snapshot.SessionLocalId;
            slot.SessionAgentId = snapshot.SessionAgentId;
            slot.FirstPromptInjected = snapshot.FirstPromptInjected;
            slot.State = snapshot.State;
            slot.LastError = snapshot.LastError;
            slot.LastSummary = snapshot.LastSummary;
            slot.UpdatedAt = snapshot.UpdatedAt;
            SaveCore(workspace, config);
        }
    }

    /// <summary>保留了槽位但会话创建失败：释放起始占用（保留 master 槽条目）。</summary>
    public static void ReleaseUnboundSlot(string workspace, string slotName)
    {
        lock (GateFor(workspace))
        {
            var config = LoadCore(workspace);
            var slot = config.Slots.FirstOrDefault(s => string.Equals(s.Name, slotName, StringComparison.Ordinal));
            if (slot is null) return;
            if (slot.Role == "worker")
            {
                config.Slots.Remove(slot);
            }
            else
            {
                slot.State = "";
                slot.SessionLocalId = "";
                slot.SessionAgentId = "";
                slot.FirstPromptInjected = false;
                slot.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            }
            SaveCore(workspace, config);
        }
    }

    /// <summary>
    /// 清理不属于当前存活会话的槽位绑定（上次进程退出残留 / 归档移除未释放）。
    /// 失联的 Worker 槽位移除（目录保留），Master 槽位清空绑定；下次新建从 master → 最小 devN 重新分配，
    /// 不延续旧的占用编号，也不在 worker_list 里留下幽灵槽位。
    /// </summary>
    public static void ReconcileBindings(string workspace, IReadOnlySet<string> liveLocalIds,
        IReadOnlySet<string> liveAgentIds)
    {
        lock (GateFor(workspace))
        {
            var config = LoadCore(workspace);
            var changed = false;
            for (var i = config.Slots.Count - 1; i >= 0; i--)
            {
                var slot = config.Slots[i];
                if (string.IsNullOrEmpty(slot.SessionLocalId) && string.IsNullOrEmpty(slot.SessionAgentId)) continue;
                var liveLocal = slot.SessionLocalId.Length > 0 && liveLocalIds.Contains(slot.SessionLocalId);
                var liveAgent = slot.SessionAgentId.Length > 0 && liveAgentIds.Contains(slot.SessionAgentId);
                if (liveLocal || liveAgent) continue;
                if (slot.Role == "worker")
                {
                    config.Slots.RemoveAt(i);
                }
                else
                {
                    slot.SessionLocalId = "";
                    slot.SessionAgentId = "";
                    slot.State = "";
                    slot.FirstPromptInjected = false;
                    slot.LastError = "";
                    slot.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                }
                changed = true;
            }
            if (changed) SaveCore(workspace, config);
        }
    }

    /// <summary>会话关闭 / 删除：清空槽位绑定（目录保留；下次新建复用）。</summary>
    public static void ReleaseSession(string workspace, string? localId, string? agentSessionId)
    {
        if (string.IsNullOrWhiteSpace(localId) && string.IsNullOrWhiteSpace(agentSessionId)) return;
        lock (GateFor(workspace))
        {
            var config = LoadCore(workspace);
            var changed = false;
            foreach (var slot in config.Slots)
            {
                if ((!string.IsNullOrEmpty(localId) &&
                     string.Equals(slot.SessionLocalId, localId, StringComparison.Ordinal)) ||
                    (!string.IsNullOrEmpty(agentSessionId) &&
                     string.Equals(slot.SessionAgentId, agentSessionId, StringComparison.Ordinal)))
                {
                    slot.SessionLocalId = "";
                    slot.SessionAgentId = "";
                    slot.State = "";
                    slot.FirstPromptInjected = false;
                    slot.LastError = "";
                    slot.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    changed = true;
                }
            }
            if (changed) SaveCore(workspace, config);
        }
    }

    /// <summary>worker_delete：从配置中移除 worker 槽（会话关闭与释放由调用方完成）。</summary>
    public static void RemoveWorkerSlot(string workspace, string slotName)
    {
        lock (GateFor(workspace))
        {
            var config = LoadCore(workspace);
            var slot = config.Slots.FirstOrDefault(s =>
                s.Role == "worker" && string.Equals(s.Name, slotName, StringComparison.Ordinal));
            if (slot is null) return;
            config.Slots.Remove(slot);
            SaveCore(workspace, config);
        }
    }

    /// <summary>更新槽位运行态（listening / running / error / stopped 等）。</summary>
    public static void UpdateSlotState(string workspace, string slotName, string state,
        string? lastError = null, string? lastSummary = null, bool updateSummary = false)
    {
        lock (GateFor(workspace))
        {
            var config = LoadCore(workspace);
            var slot = config.Slots.FirstOrDefault(s => string.Equals(s.Name, slotName, StringComparison.Ordinal));
            if (slot is null) return;
            slot.State = state;
            if (lastError is not null) slot.LastError = lastError;
            if (updateSummary) slot.LastSummary = lastSummary ?? "";
            slot.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            SaveCore(workspace, config);
        }
    }

    /// <summary>Master 首次 / 数量变化注入：记录本次注入时的 dev* 目录数。</summary>
    public static int UpdateMasterContextCount(string workspace, int count)
    {
        if (IsProbeProtected(workspace)) return count;
        lock (GateFor(workspace))
        {
            var config = LoadCore(workspace);
            config.MasterContextCount = count;
            SaveCore(workspace, config);
            return count;
        }
    }

    /// <summary>槽位首次提示注入标记：返回是否首次（需要注入）；每个绑定会话重置一次。</summary>
    public static bool TryMarkFirstPromptInjected(string workspace, string slotName)
    {
        if (IsProbeProtected(workspace)) return false;
        lock (GateFor(workspace))
        {
            var config = LoadCore(workspace);
            var slot = config.Slots.FirstOrDefault(s => string.Equals(s.Name, slotName, StringComparison.Ordinal));
            if (slot is null || slot.FirstPromptInjected) return false;
            slot.FirstPromptInjected = true;
            slot.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            SaveCore(workspace, config);
            return true;
        }
    }

    /// <summary>按原话只创建空目录：目录不存在时 Directory.CreateDirectory，不执行 git worktree add / 不检出文件。</summary>
    public static string EnsureSlotDirectory(string workspace, MasterWorkerSlot slot)
    {
        var dir = AbsoluteDirectory(workspace, slot);
        if (slot.Role == "worker" && !IsProbeProtected(workspace) && !WorkspaceStore.DirectoryExists(dir))
            WorkspaceStore.CreateDirectory(dir);
        return dir;
    }

    /// <summary>统计 .vscode/.wci/worktrees 下现存 dev* 目录数（信息注入里的 x 口径，按用户约定的 dev* 前缀）。</summary>
    public static int CountDevDirectories(string workspace)
    {
        var root = WorktreesRoot(workspace);
        if (!WorkspaceStore.DirectoryExists(root)) return 0;
        var count = 0;
        try
        {
            foreach (var entry in WorkspaceStore.ListEntries(root))
            {
                if (!entry.IsDir) continue;
                if (entry.Name.StartsWith("dev", StringComparison.OrdinalIgnoreCase)) count++;
            }
        }
        catch (Exception)
        {
            // 读取失败按 0 计；发送链路不因计数失败被阻断。
        }
        return count;
    }

    /// <summary>主从工作区的会话发现扩展目录：工作区根 + 配置里的 worker 槽位目录（存在的）。</summary>
    public static IReadOnlyList<string> SlotDirectories(string workspace)
    {
        var list = new List<string>();
        try
        {
            // 退出主从模式后既有 Worker 会话与目录仍保留：发现列表不随 enabled 丢弃它们。
            var config = Load(workspace);
            foreach (var slot in config.Slots)
            {
                if (slot.Role != "worker") continue;
                var dir = AbsoluteDirectory(workspace, slot);
                if (WorkspaceStore.DirectoryExists(dir) &&
                    !list.Contains(dir, StringComparer.OrdinalIgnoreCase))
                    list.Add(dir);
            }
            // 槽位被 worker_delete 移除但目录按默认保留时，目录里的历史会话仍归本工作区。
            var root = WorktreesRoot(workspace);
            if (WorkspaceStore.DirectoryExists(root))
            {
                foreach (var entry in WorkspaceStore.ListEntries(root))
                {
                    if (!entry.IsDir) continue;
                    if (!IsDevName(entry.Name, out _)) continue;
                    var dir = Path.Combine(root, entry.Name);
                    if (!list.Contains(dir, StringComparer.OrdinalIgnoreCase)) list.Add(dir);
                }
            }
        }
        catch (Exception)
        {
            // 发现失败退回只扫工作区根。
        }
        return list;
    }

    /// <summary>
    /// 校验 Worker 槽位目录：归一化后必须严格位于工作区 <c>.vscode/.wci/worktrees</c> 内，
    /// 且路径各段不存在符号链接 / 重解析点（worker_delete / purge 的路径安全入口）。
    /// </summary>
    public static bool TryResolveSafeWorkerDirectory(string workspace, MasterWorkerSlot slot,
        out string fullPath, out string error)
    {
        fullPath = "";
        error = "";
        if (slot.Role != "worker")
        {
            error = "只接受 Worker 槽位路径";
            return false;
        }
        var root = NormalizeRoot(workspace);
        if (root.Length == 0)
        {
            error = "工作区路径为空";
            return false;
        }
        var raw = (slot.Directory ?? "").Trim();
        if (raw.Length == 0)
        {
            error = "槽位目录为空";
            return false;
        }
        foreach (var segment in raw.Split('/', '\\'))
        {
            if (segment == "..")
            {
                error = "槽位路径不得包含 ..";
                return false;
            }
        }
        string candidate;
        try
        {
            var normalized = raw.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
            candidate = NormalizeRoot(Path.IsPathRooted(normalized)
                ? Path.GetFullPath(normalized)
                : Path.GetFullPath(Path.Combine(root, normalized)));
        }
        catch (Exception)
        {
            error = "槽位路径无效";
            return false;
        }
        if (!IsSafeWorkerDirectory(root, candidate, out error)) return false;
        fullPath = candidate;
        return true;
    }

    /// <summary>已归一化的目录路径是否安全落在工作区 <c>.vscode/.wci/worktrees</c> 内且无链接 / 重解析点。</summary>
    public static bool IsSafeWorkerDirectory(string workspace, string path, out string error)
    {
        error = "";
        var root = NormalizeRoot(workspace);
        if (root.Length == 0)
        {
            error = "工作区路径为空";
            return false;
        }
        string worktrees, candidate;
        try
        {
            worktrees = NormalizeRoot(Path.Combine(root, ".vscode", ".wci", "worktrees"));
            candidate = NormalizeRoot(Path.GetFullPath(path));
        }
        catch (Exception)
        {
            error = "槽位路径无效";
            return false;
        }
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (candidate.Length <= worktrees.Length ||
            !candidate.StartsWith(worktrees + Path.DirectorySeparatorChar, comparison))
        {
            error = "槽位路径越出工作区 .vscode/.wci/worktrees";
            return false;
        }
        var remote = WorkspaceStore.IsRemote;
        var rel = Path.GetRelativePath(root, candidate);
        var current = root;
        foreach (var part in rel.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            bool exists, isDir, isReparse;
            if (remote)
            {
                try
                {
                    var st = RemoteFs.Stat(current);
                    exists = st.Exists;
                    isDir = st.IsDir;
                    isReparse = st.IsReparsePoint;
                }
                catch (Exception)
                {
                    error = "无法校验路径段：" + part;
                    return false;
                }
            }
            else
            {
                FileAttributes attrs;
                try
                {
                    if (!Directory.Exists(current) && !File.Exists(current)) continue;
                    attrs = File.GetAttributes(current);
                }
                catch (Exception)
                {
                    error = "无法校验路径段：" + part;
                    return false;
                }
                exists = true;
                isDir = (attrs & FileAttributes.Directory) != 0;
                isReparse = (attrs & FileAttributes.ReparsePoint) != 0;
            }
            if (!exists) continue;
            if (isReparse)
            {
                error = "路径包含符号链接或重解析点：" + part;
                return false;
            }
            if (!isDir)
            {
                error = "路径段不是目录：" + part;
                return false;
            }
        }
        if (!remote && File.Exists(candidate) && !Directory.Exists(candidate))
        {
            error = "槽位路径不是目录";
            return false;
        }
        return true;
    }

    /// <summary>目录是否为空（worker_delete purge 用）。</summary>
    public static bool DirectoryIsEmpty(string dir)
    {
        if (!WorkspaceStore.DirectoryExists(dir)) return true;
        try { return WorkspaceStore.ListEntries(dir).Count == 0; }
        catch (Exception) { return false; }
    }
}
