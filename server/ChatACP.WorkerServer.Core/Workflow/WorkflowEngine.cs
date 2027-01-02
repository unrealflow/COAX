// WorkflowEngine.cs — Workflow v3 Rhai script engine with file-backed storage.
// Port of src/acp-module/workers/workflowService.ts + workflowHost.ts.
//
// - Each workflow = a .rhai file in global (~/.chatacp/workflows) or the
//   workspace library (<ws>/<workflowWorkspacePath>). Slots are runtime views
//   of files; builtin default-chain is a memory slot with stable id
//   `builtin:default-chain` (a per-workspace second instance gets a `-<n>`
//   suffix when the plain id is taken — see EnsureBuiltinEditor).
// - agents.json stores only pointers via IAgentsConfig.PatchWorkflowLast
//   (scriptFile / presetId / cleared / updatedAt); script bodies never land in
//   agents.json.
// - Run state machine running/paused/done/error/stopped; pause()/await_user()
//   suspend in-process on a fresh gate per pause; Stop aborts synchronously;
//   WORKFLOW_BUSY covers the validate dry-run window (reservingRunIds).
// - Model.WorkflowRun has no startedAt/finishedAt fields（Model 冻结）— they are
//   kept in the _runMeta side table and rendered into the run report.
// - Run reports: <ws>/.vscode/workers/workflow-<name>-sv-<stamp>.md, rewritten
//   on every agent() call, finishedAt/result included in the terminal write;
//   only `-sv-` files are pruned, keeping the newest 5.

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ChatACP.WorkerServer.Core.Workflow.Rhai;
using ChatACP.WorkerServer.Core.Workers;
using RhaiValidate = ChatACP.WorkerServer.Core.Workflow.Rhai.Validate;

namespace ChatACP.WorkerServer.Core.Workflow;

public sealed partial class WorkflowEngine : IWorkflowEngine, IDisposable
{
    private const int MaxRunEvents = 600;
    private const int MaxWorkflowExports = 5;
    private const int LastPersistDebounceMs = 200;
    private const int LibraryPollMs = 2_000;

    private readonly IWorkflowWorkerDispatch _dispatch;
    private readonly IAgentsConfig _config;
    private readonly IWorkspaceRegistry _registry;
    private readonly IWorkerEventSink _sink;
    private readonly string _homeDir;
    private readonly bool _enableLibraryPolling;

    private readonly object _gate = new();
    private readonly object _reportGate = new();
    private readonly Dictionary<string, WorkflowSlot> _workflows = new(StringComparer.Ordinal);
    private readonly HashSet<string> _reserving = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RunHandle> _runs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RunMeta> _runMeta = new(StringComparer.Ordinal);
    /// <summary>工具层附加字段（timedOut/hint）——Model.WorkflowRun 冻结无字段，经 WeakTable 携带。</summary>
    private readonly ConditionalWeakTable<WorkflowRun, WorkflowToolEnvelope> _toolEnvelopes = new();
    /// <summary>workspaceId → 活动项 workflowId（单活动项，设计文档 §7）。</summary>
    private readonly Dictionary<string, string> _active = new(StringComparer.Ordinal);
    private string? _lastPersistWorkflowId;
    private string _lastPersistSig = "";
    private Timer? _persistTimer;
    private Timer? _pollTimer;
    private int _builtinSeq;
    private bool _disposed;

    private const string HintRunning =
        "run 已在后台继续；完成后会注入 Primary（若 notifyMode=primary），或用 mode=wait + workflowId 查询终态";

    public WorkflowEngine(IWorkflowWorkerDispatch dispatch, IAgentsConfig config,
        IWorkspaceRegistry registry, IWorkerEventSink sink,
        string? homeDirOverride = null, bool enableLibraryPolling = true)
    {
        _dispatch = dispatch;
        _config = config;
        _registry = registry;
        _sink = sink;
        _homeDir = homeDirOverride
            ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(_homeDir)) _homeDir = AppContext.BaseDirectory;
        _enableLibraryPolling = enableLibraryPolling;
        if (enableLibraryPolling)
        {
            _pollTimer = new Timer(_ => SafePoll(), null, LibraryPollMs, LibraryPollMs);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var id in _runs.Keys.ToList()) StopInternal(id);
            _persistTimer?.Dispose();
            _pollTimer?.Dispose();
        }
    }

    // ── slot model ─────────────────────────────────────────────

    private sealed class WorkflowSlot
    {
        public required string WorkflowId { get; init; }
        public required string WorkspaceId { get; init; }
        public string Name { get; set; } = "";
        public string Stem { get; set; } = "";
        /// <summary>workspace | global | builtin（内存槽）。</summary>
        public string Storage { get; set; } = WorkflowStorageId.Workspace;
        /// <summary>"" = 内置内存槽（不落盘）。</summary>
        public string FilePath { get; set; } = "";
        public string Script { get; set; } = "";
        public string? PresetId { get; set; }
        public bool Dirty { get; set; }
        public WorkflowRun? Run { get; set; }
        public long UpdatedAt { get; set; }
        public long DiskMtimeMs { get; set; }
    }

    private sealed class RunMeta
    {
        public long StartedAt;
        public long? FinishedAt;
    }

    private sealed class RunHandle
    {
        public required CancellationTokenSource Cts { get; init; }
        public required ResumeGateHolder Gate { get; init; }
        public volatile bool TimedOut;
        public long TimeoutMs;
        public Timer? TimeoutTimer;
    }

    /// <summary>每次 pause()/await_user() 都要等到一个全新未决门（workflowService.ts 同语义）。</summary>
    private sealed class ResumeGateHolder
    {
        private volatile TaskCompletionSource _tcs = NewTcs();

        private static TaskCompletionSource NewTcs() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Gate => _tcs.Task;

        public void Resolve()
        {
            var g = _tcs;
            _tcs = NewTcs();
            g.TrySetResult();
        }
    }

    private static string GenId(string prefix)
    {
        long t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var rand = Random.Shared.NextInt64(0, 2176782336L); // 36^6
        return $"{prefix}-{ToBase36(t)}{ToBase36(rand).PadLeft(6, '0')[..6]}";
    }

    private static string ToBase36(long value)
    {
        const string digits = "0123456789abcdefghijklmnopqrstuvwxyz";
        if (value == 0) return "0";
        var uv = (ulong)value;
        var sb = new StringBuilder();
        while (uv > 0)
        {
            sb.Insert(0, digits[(int)(uv % 36)]);
            uv /= 36;
        }
        return sb.ToString();
    }

    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private void SetRunStarted(WorkflowRun run) =>
        _runMeta[run.RunId] = new RunMeta { StartedAt = NowMs() };

    private long StartedAtOf(WorkflowRun run) =>
        _runMeta.GetValueOrDefault(run.RunId)?.StartedAt ?? NowMs();

    private long? FinishedAtOf(WorkflowRun run) =>
        _runMeta.GetValueOrDefault(run.RunId)?.FinishedAt;

    private void SetFinishedAt(WorkflowRun run)
    {
        var meta = _runMeta.GetValueOrDefault(run.RunId);
        if (meta is not null) meta.FinishedAt ??= NowMs();
    }

    // ── roots / storage ────────────────────────────────────────

    private LibraryRoots RootsFor(string? workspaceId)
    {
        var wsPath = workspaceId is null ? null : _registry.Get(workspaceId)?.WorkspacePath;
        return WorkflowLibrary.ResolveRoots(_homeDir,
            string.IsNullOrEmpty(wsPath) ? null : wsPath,
            _config.Workers.WorkflowWorkspacePath);
    }

    private string ResolvedStorage(string? workspaceId)
    {
        var roots = RootsFor(workspaceId);
        var s = _config.Workers.WorkflowStorage;
        if (s == "workspace")
        {
            if (roots.WorkspaceDir is not null) return WorkflowStorageId.Workspace;
            return WorkflowStorageId.Global;
        }
        if (s == "global") return WorkflowStorageId.Global;
        return roots.WorkspaceDir is not null ? WorkflowStorageId.Workspace : WorkflowStorageId.Global;
    }

    private int AgentBudget()
    {
        var v = _config.Workers.WorkflowAgentBudget;
        if (v > 0) return Math.Min(1024, Math.Max(1, v));
        return 128;
    }

    private string? RegistryPath(string workspaceId) => _registry.Get(workspaceId)?.WorkspacePath;

    // ── IWorkflowEngine: 快照 / 列表 ───────────────────────────

    public WorkflowListItem? Active(string workspaceId)
    {
        lock (_gate)
        {
            var id = _active.GetValueOrDefault(workspaceId);
            var slot = id is null ? null : _workflows.GetValueOrDefault(id);
            return slot is null ? null : ToListItem(slot);
        }
    }

    /// <summary>单活动项语义：0～1 条（当前编辑器 active）。</summary>
    public List<WorkflowListItem> List(string workspaceId)
    {
        lock (_gate)
        {
            var id = _active.GetValueOrDefault(workspaceId);
            var slot = id is null ? null : _workflows.GetValueOrDefault(id);
            return slot is null ? [] : [ToListItem(slot)];
        }
    }

    /// <summary>库目录瘦目录（只 readdir + stat，不读内容；每库 ≤200，按 updatedAt 降序）。</summary>
    public List<WorkflowScriptCatalogEntry> Catalog(string workspaceId)
    {
        var roots = RootsFor(workspaceId);
        var outList = new List<WorkflowScriptCatalogEntry>();
        foreach (var (storage, dir) in new[]
                 {
                     (WorkflowStorageId.Workspace, roots.WorkspaceDir),
                     (WorkflowStorageId.Global, roots.GlobalDir),
                 })
        {
            if (dir is null) continue;
            HostFileEntry[] entries;
            try
            {
                entries = HostIo.DirectoryExists(dir)
                    ? HostIo.ListFiles(dir)
                        .Where(f => f.Path.EndsWith(".rhai", StringComparison.OrdinalIgnoreCase)).ToArray()
                    : [];
            }
            catch
            {
                continue;
            }
            foreach (var entry in entries.Take(WorkflowLibrary.MaxFilesPerRoot))
            {
                try
                {
                    var fname = entry.Path;
                    var stem = Path.GetFileNameWithoutExtension(fname);
                    outList.Add(new WorkflowScriptCatalogEntry
                    {
                        ScriptFile = WorkflowLibrary.RefOf(storage, stem),
                        Stem = stem,
                        Storage = storage,
                        UpdatedAt = entry.LastWriteUtcTicksMs,
                    });
                }
                catch
                {
                    continue;
                }
            }
        }
        return outList.OrderByDescending(e => e.UpdatedAt).ToList();
    }

    private WorkflowListItem ToListItem(WorkflowSlot s)
    {
        var isBuiltin = s.FilePath.Length == 0;
        return new WorkflowListItem
        {
            WorkflowId = s.WorkflowId,
            WorkspaceId = s.WorkspaceId,
            Name = s.Name,
            Builtin = isBuiltin,
            ScriptFile = isBuiltin ? null : WorkflowLibrary.RefOf(s.Storage, s.Stem),
            Storage = isBuiltin ? WorkflowStorageId.Builtin : s.Storage,
            Dirty = s.Dirty,
            RunStatus = s.Run?.Status,
            LastError = s.Run?.LastError,
            UpdatedAt = s.UpdatedAt,
        };
    }

    // ── 槽位管理 ───────────────────────────────────────────────

    /// <summary>§7：当前 running/paused 时切换/新建/打开都拒绝（不静默 Stop）。</summary>
    private void AssertCurrentNotRunning(string workspaceId)
    {
        var cur = _active.TryGetValue(workspaceId, out var id) ? _workflows.GetValueOrDefault(id) : null;
        if (cur?.Run is { Status: "running" or "paused" })
        {
            throw new WorkerServerException(ErrorCodes.WorkflowBusy, "当前工作流正在运行中；先 Stop 再切换");
        }
    }

    private WorkflowSlot RequireWorkflow(string workflowId)
    {
        var slot = _workflows.GetValueOrDefault(workflowId);
        if (slot is null)
        {
            throw new WorkerServerException(ErrorCodes.WorkflowValidation, $"workflow not found: {workflowId}");
        }
        return slot;
    }

    private WorkflowScriptResult ScriptResultOf(WorkflowSlot slot)
    {
        WorkflowDiagnostics? diag = null;
        string? metaName = null, metaDescription = null;
        try
        {
            var lint = RhaiValidate.LintScript(slot.Script);
            diag = new WorkflowDiagnostics
            { Ok = lint.Ok, Error = lint.Error, Name = lint.Name, Description = lint.Description };
            metaName = lint.Name;
            metaDescription = lint.Description;
        }
        catch
        {
            // lint 不应抛；兜底忽略
        }
        var isBuiltin = slot.FilePath.Length == 0;
        return new WorkflowScriptResult
        {
            WorkflowId = slot.WorkflowId,
            Script = slot.Script,
            Diagnostics = diag,
            MetaName = metaName,
            MetaDescription = metaDescription,
            FilePath = isBuiltin ? null : slot.FilePath,
            Storage = isBuiltin ? WorkflowStorageId.Builtin : slot.Storage,
        };
    }

    public WorkflowScriptResult Select(string workspaceId, string? workflowId)
    {
        lock (_gate)
        {
            if (string.IsNullOrEmpty(workflowId))
            {
                return RestoreLast(workspaceId);
            }
            var slot = _workflows.GetValueOrDefault(workflowId);
            if (slot is null && workflowId == DefaultScripts.BuiltinDefaultChainId)
            {
                slot = EnsureBuiltinEditor(workspaceId);
            }
            if (slot is null && !workflowId.Contains(':'))
            {
                // 非 id 引用 → 当作库脚本 stem 打开（面板「打开脚本…」容错路径）
                try
                {
                    slot = EnsureFromScriptFileInternal(workspaceId, workflowId);
                }
                catch (WorkerServerException)
                {
                    slot = null;
                }
            }
            if (slot is null)
            {
                throw new WorkerServerException(ErrorCodes.WorkflowValidation, $"workflow not found: {workflowId}");
            }
            SwitchEditorToInternal(slot);
            return ScriptResultOf(slot);
        }
    }

    /// <summary>单活动项恢复：last.scriptFile → builtin default-chain；cleared → 空编辑器。</summary>
    private WorkflowScriptResult RestoreLast(string workspaceId)
    {
        if (!_config.Workers.WorkflowRestoreLastOnOpen)
        {
            var current = _active.TryGetValue(workspaceId, out var cid) ? _workflows.GetValueOrDefault(cid) : null;
            return current is null
                ? new WorkflowScriptResult { WorkflowId = "", Script = "" }
                : ScriptResultOf(current);
        }
        var last = _config.GetWorkflowLast();
        if (last?["cleared"] is JsonValue cv && cv.TryGetValue<bool>(out var isCleared) && isCleared)
        {
            return new WorkflowScriptResult { WorkflowId = "", Script = "" };
        }
        if (last?["scriptFile"] is JsonValue sv && sv.TryGetValue<string>(out var scriptFile) && !string.IsNullOrEmpty(scriptFile))
        {
            try
            {
                var slot = EnsureFromScriptFileInternal(workspaceId, scriptFile);
                SetActive(slot);
                return ScriptResultOf(slot);
            }
            catch (Exception e)
            {
                FireLog("warn", $"[workflow] 恢复 last.scriptFile 失败，回退内置 default-chain: {e.Message}");
            }
        }
        var builtin = EnsureBuiltinEditor(workspaceId);
        SetActive(builtin);
        return ScriptResultOf(builtin);
    }

    /// <summary>编辑器切换统一入口：running/paused 拒绝 → flush → setActive → 丢 idle 旧槽。</summary>
    private void SwitchEditorToInternal(WorkflowSlot slot)
    {
        // 重复选中当前活动项（含运行中查看）允许；仅切换到其它 workflow 时要求非 running/paused
        var alreadyActive = _active.TryGetValue(slot.WorkspaceId, out var cid) && cid == slot.WorkflowId;
        if (!alreadyActive) AssertCurrentNotRunning(slot.WorkspaceId);
        FlushPersist();
        SetActive(slot);
        DropIdleNonActive(slot.WorkspaceId);
        FireChange(slot.WorkspaceId);
    }

    private void SetActive(WorkflowSlot slot)
    {
        _active[slot.WorkspaceId] = slot.WorkflowId;
        _lastPersistWorkflowId = slot.WorkflowId;
        PersistLastNow();
        FireChange(slot.WorkspaceId);
    }

    /// <summary>丢掉 idle 且非 active 的旧编辑器槽（不 unlink 文件；运行中的槽保留）。</summary>
    private void DropIdleNonActive(string workspaceId)
    {
        var activeId = _active.GetValueOrDefault(workspaceId);
        foreach (var (id, s) in _workflows)
        {
            if (id == activeId || s.WorkspaceId != workspaceId) continue;
            if (s.Run is { Status: "running" or "paused" }) continue;
            _workflows.Remove(id);
        }
    }

    private WorkflowSlot EnsureBuiltinEditor(string workspaceId)
    {
        var existing = _workflows.Values.FirstOrDefault(s =>
            s.PresetId == DefaultScripts.BuiltinDefaultChainPresetId && s.WorkspaceId == workspaceId);
        if (existing is not null)
        {
            // 仅在无未落盘编辑时刷新默认模板；dirty（200ms debounce 未 flush / 落盘
            // 失败 / RestoreLast 路径）时保留用户内容，否则编辑被抹回默认 = 丢稿。
            if (!existing.Dirty)
            {
                existing.Script = DefaultScripts.DefaultChainScript;
                existing.Name = DefaultScripts.BuiltinDefaultChainName;
                existing.UpdatedAt = NowMs();
            }
            return existing;
        }
        // 内存槽：不落盘；storage 用于「内置首次编辑/另存为」决定目标库。
        var id = DefaultScripts.BuiltinDefaultChainId;
        if (_workflows.ContainsKey(id))
        {
            var n = Interlocked.Increment(ref _builtinSeq);
            id = $"{DefaultScripts.BuiltinDefaultChainId}-{n}";
        }
        var slot = new WorkflowSlot
        {
            WorkflowId = id,
            WorkspaceId = workspaceId,
            Name = DefaultScripts.BuiltinDefaultChainName,
            Stem = DefaultScripts.BuiltinDefaultChainPresetId,
            Storage = ResolvedStorage(workspaceId),
            FilePath = "",
            Script = DefaultScripts.DefaultChainScript,
            PresetId = DefaultScripts.BuiltinDefaultChainPresetId,
            UpdatedAt = NowMs(),
        };
        _workflows[slot.WorkflowId] = slot;
        FireChange(workspaceId);
        return slot;
    }

    private WorkflowSlot FileSlotFromScript(string workspaceId, string script,
        string? name = null, string? storage = null)
    {
        if (Encoding.UTF8.GetByteCount(script) > WorkflowLibrary.MaxScriptBytes)
        {
            throw new WorkerServerException(ErrorCodes.WorkflowTooLarge,
                $"脚本超过 {WorkflowLibrary.MaxScriptBytes} 字节上限");
        }
        var displayName = (name ?? "").Trim();
        if (displayName.Length == 0)
        {
            try { displayName = Meta.ExtractMeta(script).Name; }
            catch { displayName = DefaultScripts.DefaultWorkflowName; }
        }
        var roots = RootsFor(workspaceId);
        var st = storage ?? ResolvedStorage(workspaceId);
        var dir = st == WorkflowStorageId.Workspace ? roots.WorkspaceDir : roots.GlobalDir;
        if (dir is null)
        {
            throw new WorkerServerException(ErrorCodes.WorkflowValidation,
                $"no {st} library directory available");
        }
        var stem = WorkflowLibrary.UniqueStem(dir, WorkflowLibrary.SlugifyWorkflowName(displayName));
        var filePath = Path.Combine(dir, $"{stem}.rhai");
        try
        {
            WorkflowLibrary.WriteLibraryFile(filePath, script, roots);
        }
        catch (Exception e)
        {
            throw new WorkerServerException(ErrorCodes.WorkflowValidation,
                $"failed to write script file: {e.Message}");
        }
        var slot = new WorkflowSlot
        {
            WorkflowId = GenId("wf"),
            WorkspaceId = workspaceId,
            Name = displayName,
            Stem = stem,
            Storage = st,
            FilePath = filePath,
            Script = script,
            UpdatedAt = NowMs(),
            DiskMtimeMs = MtimeOf(filePath),
        };
        _workflows[slot.WorkflowId] = slot;
        FireChange(workspaceId);
        return slot;
    }

    public WorkflowScriptResult Create(string workspaceId, string label, string storage)
    {
        lock (_gate)
        {
            AssertCurrentNotRunning(workspaceId);
            var slot = FileSlotFromScript(workspaceId, DefaultScripts.DefaultScriptTemplate,
                name: label, storage: NormalizeStorage(storage));
            SwitchEditorToInternal(slot);
            return ScriptResultOf(slot);
        }
    }

    private string? NormalizeStorage(string? storage) =>
        storage == WorkflowStorageId.Workspace || storage == WorkflowStorageId.Global ? storage : null;

    public WorkflowScriptResult UpdateScript(string workflowId, string script)
    {
        lock (_gate)
        {
            var slot = RequireWorkflow(workflowId);
            if (Encoding.UTF8.GetByteCount(script) > WorkflowLibrary.MaxScriptBytes)
            {
                throw new WorkerServerException(ErrorCodes.WorkflowTooLarge,
                    $"脚本超过 {WorkflowLibrary.MaxScriptBytes} 字节上限");
            }
            slot.Script = script;
            slot.Dirty = true;
            slot.UpdatedAt = NowMs();
            try
            {
                var meta = Meta.ExtractMeta(script);
                if (meta.Name.Length > 0) slot.Name = meta.Name;
            }
            catch
            {
                // meta 解析失败不阻断编辑
            }
            FireChange(slot.WorkspaceId);
            SchedulePersistLast();
            var result = ScriptResultOf(slot);
            FireScript(slot, result);
            return result;
        }
    }

    public WorkflowDiagnostics Validate(string workflowId, bool deep)
    {
        WorkflowSlot slot;
        lock (_gate)
        {
            slot = RequireWorkflow(workflowId);
        }
        WorkflowDiagnostics diag;
        if (deep)
        {
            // 干跑校验（可达秒级）；server 无 SynchronizationContext，sync-over-async 安全。
            var report = RhaiValidate.ValidateScript(slot.Script, AgentBudget()).GetAwaiter().GetResult();
            diag = new WorkflowDiagnostics
            { Ok = report.Ok, Error = report.Error, Name = report.Name, Description = report.Description };
        }
        else
        {
            var lint = RhaiValidate.LintScript(slot.Script);
            diag = new WorkflowDiagnostics
            { Ok = lint.Ok, Error = lint.Error, Name = lint.Name, Description = lint.Description };
        }
        FireDiagnostics(slot, diag);
        return diag;
    }

    public void Delete(string workspaceId, string workflowId)
    {
        lock (_gate)
        {
            var slot = RequireWorkflow(workflowId);
            if (slot.PresetId is not null)
            {
                throw new WorkerServerException(ErrorCodes.WorkflowValidation, "内置预设不可改名/删除");
            }
            StopInternal(workflowId);
            var wasActive = _active.GetValueOrDefault(workspaceId) == workflowId;
            if (slot.FilePath.Length > 0)
            {
                try
                {
                    WorkflowLibrary.RemoveLibraryFile(slot.FilePath, RootsFor(workspaceId));
                }
                catch (Exception e)
                {
                    FireLog("warn", $"[workflow] delete file failed: {e.Message}");
                }
            }
            _workflows.Remove(workflowId);
            if (_lastPersistWorkflowId == workflowId) _lastPersistWorkflowId = null;
            if (wasActive)
            {
                // 删除当前项 → 清空活动项并持久化「已清空」：重启后保持无 workflow。
                _active.Remove(workspaceId);
                MarkLastCleared();
            }
            else if (_active.ContainsKey(workspaceId))
            {
                PersistLastNow();
            }
            FireChange(workspaceId);
        }
    }

    private void MarkLastCleared()
    {
        _lastPersistSig = "";
        PatchLast(new JsonObject { ["cleared"] = true, ["updatedAt"] = NowMs() });
    }

    public WorkflowScriptResult SaveAs(string workflowId, string name)
    {
        lock (_gate)
        {
            var slot = RequireWorkflow(workflowId);
            AssertCurrentNotRunning(slot.WorkspaceId);
            var roots = RootsFor(slot.WorkspaceId);
            var dir = slot.Storage == WorkflowStorageId.Global ? roots.GlobalDir : roots.WorkspaceDir;
            if (dir is null)
            {
                throw new WorkerServerException(ErrorCodes.WorkflowValidation, "no target directory");
            }
            var stem = WorkflowLibrary.SlugifyWorkflowName(name);
            var filePath = Path.Combine(dir, $"{stem}.rhai");
            if (slot.FilePath.Length > 0 &&
                string.Equals(Path.GetFullPath(filePath), Path.GetFullPath(slot.FilePath), StringComparison.OrdinalIgnoreCase))
            {
                throw new WorkerServerException(ErrorCodes.WorkflowValidation, "另存为目标与当前文件相同");
            }
            stem = WorkflowLibrary.UniqueStem(dir, stem);
            filePath = Path.Combine(dir, $"{stem}.rhai");
            try
            {
                WorkflowLibrary.WriteLibraryFile(filePath, slot.Script, roots);
            }
            catch (Exception e)
            {
                throw new WorkerServerException(ErrorCodes.WorkflowValidation, $"saveAs failed: {e.Message}");
            }
            var newSlot = new WorkflowSlot
            {
                WorkflowId = GenId("wf"),
                WorkspaceId = slot.WorkspaceId,
                Name = slot.Name,
                Stem = stem,
                Storage = slot.Storage,
                FilePath = filePath,
                Script = slot.Script,
                UpdatedAt = NowMs(),
                DiskMtimeMs = MtimeOf(filePath),
            };
            _workflows[newSlot.WorkflowId] = newSlot;
            // 另存为 = 切到新文件编辑器。
            SwitchEditorToInternal(newSlot);
            return ScriptResultOf(newSlot);
        }
    }

    public WorkflowScriptResult OpenFromLibrary(string workspaceId, string? scriptFile)
    {
        // 空 scriptFile：返回空 result —— 面板选择器数据走 Catalog(workspaceId)。
        if (string.IsNullOrWhiteSpace(scriptFile))
        {
            return new WorkflowScriptResult { WorkflowId = "", Script = "" };
        }
        lock (_gate)
        {
            AssertCurrentNotRunning(workspaceId);
            var slot = EnsureFromScriptFileInternal(workspaceId, scriptFile);
            SwitchEditorToInternal(slot);
            return ScriptResultOf(slot);
        }
    }

    private WorkflowSlot EnsureFromScriptFileInternal(string workspaceId, string reference)
    {
        FlushPersist(); // 编辑 200ms debounce 未落盘时，引用读到的是旧内容
        var roots = RootsFor(workspaceId);
        var parsed = WorkflowLibrary.ParseScriptRef(reference);
        var dirs = new List<(string Storage, string Dir)>();
        if (parsed.Storage is not null)
        {
            var d = parsed.Storage == WorkflowStorageId.Workspace ? roots.WorkspaceDir : roots.GlobalDir;
            if (d is not null) dirs.Add((parsed.Storage, d));
        }
        else
        {
            var auto = ResolvedStorage(workspaceId);
            var autoDir = auto == WorkflowStorageId.Workspace ? roots.WorkspaceDir : roots.GlobalDir;
            var otherDir = auto == WorkflowStorageId.Workspace ? roots.GlobalDir : roots.WorkspaceDir;
            var other = auto == WorkflowStorageId.Workspace ? WorkflowStorageId.Global : WorkflowStorageId.Workspace;
            if (autoDir is not null) dirs.Add((auto, autoDir));
            if (otherDir is not null) dirs.Add((other, otherDir));
        }
        foreach (var (storage, dir) in dirs)
        {
            var filePath = Path.Combine(dir, $"{parsed.Stem}.rhai");
            if (!HostIo.FileExists(filePath)) continue;
            // win32 大小写不敏感：'Foobar' 与 'foobar' 是同一物理文件。
            var existing = _workflows.Values.FirstOrDefault(s => SameFilePath(s.FilePath, filePath));
            if (existing is not null) return existing;
            var script = WorkflowLibrary.ReadLibraryFile(filePath, roots);
            string name;
            try { name = Meta.ExtractMeta(script).Name; }
            catch { name = parsed.Stem; }
            var slot = new WorkflowSlot
            {
                WorkflowId = GenId("wf"),
                WorkspaceId = workspaceId,
                Name = name,
                Stem = parsed.Stem,
                Storage = storage,
                FilePath = filePath,
                Script = script,
                UpdatedAt = NowMs(),
                DiskMtimeMs = MtimeOf(filePath),
            };
            _workflows[slot.WorkflowId] = slot;
            FireChange(workspaceId);
            return slot;
        }
        throw new WorkerServerException(ErrorCodes.WorkflowValidation, $"scriptFile not found: {reference}");
    }

    private static bool SameFilePath(string? a, string? b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
        return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
    }

    public WorkflowScriptResult Rename(string workflowId, string currentStem, string newStem)
    {
        lock (_gate)
        {
            var slot = RequireWorkflow(workflowId);
            if (slot.FilePath.Length == 0)
            {
                throw new WorkerServerException(ErrorCodes.WorkflowValidation, "内置工作流没有文件可重命名（请先另存为）");
            }
            var roots = RootsFor(slot.WorkspaceId);
            var stem = WorkflowLibrary.SlugifyWorkflowName(newStem);
            var dir = slot.Storage == WorkflowStorageId.Global ? roots.GlobalDir : roots.WorkspaceDir;
            if (dir is null)
            {
                throw new WorkerServerException(ErrorCodes.WorkflowValidation, "no target directory");
            }
            var newFilePath = Path.Combine(dir, $"{WorkflowLibrary.UniqueStem(dir, stem)}.rhai");
            try
            {
                WorkflowLibrary.RenameLibraryFile(slot.FilePath, newFilePath, roots);
            }
            catch (Exception e)
            {
                throw new WorkerServerException(ErrorCodes.WorkflowValidation, $"rename failed: {e.Message}");
            }
            slot.Stem = Path.GetFileNameWithoutExtension(newFilePath);
            slot.FilePath = newFilePath;
            slot.UpdatedAt = NowMs();
            slot.DiskMtimeMs = MtimeOf(newFilePath);
            FireChange(slot.WorkspaceId);
            SchedulePersistLast();
            return ScriptResultOf(slot);
        }
    }

    public WorkflowScriptResult MoveTo(string workflowId, string storage)
    {
        lock (_gate)
        {
            var slot = RequireWorkflow(workflowId);
            if (slot.FilePath.Length == 0)
            {
                throw new WorkerServerException(ErrorCodes.WorkflowValidation, "内置工作流没有文件可移动（请先另存为）");
            }
            var target = NormalizeStorage(storage);
            if (target is null || slot.Storage == target) return ScriptResultOf(slot);
            var roots = RootsFor(slot.WorkspaceId);
            var dir = target == WorkflowStorageId.Workspace ? roots.WorkspaceDir : roots.GlobalDir;
            if (dir is null)
            {
                throw new WorkerServerException(ErrorCodes.WorkflowValidation, $"no {target} directory");
            }
            var newFilePath = Path.Combine(dir, $"{WorkflowLibrary.UniqueStem(dir, slot.Stem)}.rhai");
            try
            {
                WorkflowLibrary.RenameLibraryFile(slot.FilePath, newFilePath, roots);
            }
            catch (Exception e)
            {
                throw new WorkerServerException(ErrorCodes.WorkflowValidation, $"move failed: {e.Message}");
            }
            slot.Storage = target;
            slot.FilePath = newFilePath;
            slot.UpdatedAt = NowMs();
            slot.DiskMtimeMs = MtimeOf(newFilePath);
            FireChange(slot.WorkspaceId);
            SchedulePersistLast();
            return ScriptResultOf(slot);
        }
    }

    public WorkflowScriptResult Import(string workspaceId, string path)
    {
        string script;
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".rhai")
        {
            try
            {
                script = File.ReadAllText(path);
            }
            catch (Exception e)
            {
                throw new WorkerServerException(ErrorCodes.WorkflowValidation, $"导入 .rhai 文件失败: {e.Message}");
            }
        }
        else
        {
            string raw;
            try
            {
                raw = File.ReadAllText(path);
            }
            catch (Exception e)
            {
                throw new WorkerServerException(ErrorCodes.WorkflowValidation, $"导入文件解析失败: {e.Message}");
            }
            JsonObject? obj;
            try
            {
                obj = JsonNode.Parse(raw) as JsonObject;
            }
            catch (Exception e)
            {
                throw new WorkerServerException(ErrorCodes.WorkflowValidation, $"导入文件解析失败: {e.Message}");
            }
            if (obj?["script"] is JsonValue sv && sv.TryGetValue<string>(out var s))
            {
                script = s;
            }
            else
            {
                throw new WorkerServerException(ErrorCodes.WorkflowValidation, "导入文件不是 .rhai 脚本或 workflow JSON");
            }
        }
        string? name = null;
        try { name = Meta.ExtractMeta(script).Name; }
        catch { }
        lock (_gate)
        {
            AssertCurrentNotRunning(workspaceId);
            var slot = FileSlotFromScript(workspaceId, script, name: name);
            SwitchEditorToInternal(slot);
            return ScriptResultOf(slot);
        }
    }

    public string Reveal(string workflowId)
    {
        lock (_gate)
        {
            var slot = RequireWorkflow(workflowId);
            return slot.FilePath;
        }
    }

    /// <summary>在系统资源管理器中显示脚本文件（best-effort；不支持平台返回 false）。</summary>
    public (string Path, bool Shown) ShowInExplorer(string workflowId)
    {
        string path;
        lock (_gate)
        {
            path = RequireWorkflow(workflowId).FilePath;
        }
        if (string.IsNullOrEmpty(path) || HostIo.IsRemote || !File.Exists(path)) return (path, false);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{path}\"",
                    UseShellExecute = true,
                });
                return (path, true);
            }
            if (OperatingSystem.IsMacOS())
            {
                Process.Start(new ProcessStartInfo("open", $"-R \"{path}\"") { UseShellExecute = true });
                return (path, true);
            }
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                Process.Start(new ProcessStartInfo("xdg-open", $"\"{dir}\"") { UseShellExecute = true });
                return (path, true);
            }
        }
        catch
        {
            // best-effort：宿主可能无 GUI / 策略限制，静默回退为仅复制路径。
        }
        return (path, false);
    }

    public string Export(string workspaceId, string workflowId)
    {
        lock (_gate)
        {
            var slot = RequireWorkflow(workflowId);
            string path;
            if (slot.FilePath.Length > 0)
            {
                path = slot.FilePath;
            }
            else
            {
                // 内置槽导出：写副本到 .vscode/workers/。
                var wsPath = RegistryPath(workspaceId);
                if (string.IsNullOrEmpty(wsPath))
                {
                    throw new WorkerServerException(ErrorCodes.NoWorkspace, "no workspace open");
                }
                var dir = Path.Combine(wsPath!, ".vscode", "workers");
                HostIo.CreateDirectory(dir);
                path = Path.Combine(dir,
                    $"workflow-{SanitizeFileName(slot.Name)}-export-{WorkflowStamp(NowMs())}.rhai");
                WriteHostText(path, slot.Script);
            }
            FireSafe(() => _sink.WorkflowExported(workspaceId, workflowId, path));
            return path;
        }
    }

    // ── 持久化（last 指针 / debounce 落盘）────────────────────

    private void SchedulePersistLast()
    {
        lock (_gate)
        {
            _persistTimer?.Dispose();
            _persistTimer = new Timer(_ => SafePersistLast(), null, LastPersistDebounceMs, Timeout.Infinite);
        }
    }

    private void SafePersistLast()
    {
        try
        {
            lock (_gate)
            {
                PersistLastNow();
            }
        }
        catch (Exception e)
        {
            FireLog("warn", $"[workflow] persistLast failed: {e.Message}");
        }
    }

    public void FlushPersist()
    {
        lock (_gate)
        {
            _persistTimer?.Dispose();
            _persistTimer = null;
            PersistLastNow();
        }
    }

    private void PersistLastNow()
    {
        var target = _lastPersistWorkflowId is null ? null : _workflows.GetValueOrDefault(_lastPersistWorkflowId);
        if (target is null) return;
        var roots = RootsFor(target.WorkspaceId);
        if (target.FilePath.Length == 0)
        {
            // 内置编辑器：首次编辑才绑定文件（§5）。
            EnsureBuiltinBoundFile(target, roots);
        }
        if (target.FilePath.Length > 0 && target.Dirty)
        {
            try
            {
                WorkflowLibrary.WriteLibraryFile(target.FilePath, target.Script, roots);
                target.Dirty = false;
                target.DiskMtimeMs = MtimeOf(target.FilePath);
            }
            catch (Exception e)
            {
                FireLog("warn", $"[workflow] debounce write file failed: {e.Message}");
            }
        }
        if (target.FilePath.Length == 0)
        {
            var sig = $"preset:{target.PresetId ?? ""}:{target.UpdatedAt}";
            if (sig == _lastPersistSig) return;
            _lastPersistSig = sig;
            PatchLast(new JsonObject
            {
                ["presetId"] = target.PresetId ?? DefaultScripts.BuiltinDefaultChainPresetId,
                ["updatedAt"] = NowMs(),
            });
            return;
        }
        var reference = WorkflowLibrary.RefOf(target.Storage, target.Stem);
        var fileSig = $"{reference}:{target.UpdatedAt}";
        if (fileSig == _lastPersistSig) return;
        _lastPersistSig = fileSig;
        PatchLast(new JsonObject { ["scriptFile"] = reference, ["updatedAt"] = NowMs() });
    }

    private void PatchLast(JsonObject patch)
    {
        try
        {
            _config.PatchWorkflowLast(patch);
        }
        catch (Exception e)
        {
            FireLog("warn", $"[workflow] patchWorkflowConfig failed: {e.Message}");
        }
    }

    /// <summary>内置编辑器首次编辑的落盘：内容相对内置有变化 → 按 storage 写库并绑定；未改 → 清 dirty。</summary>
    private void EnsureBuiltinBoundFile(WorkflowSlot slot, LibraryRoots roots)
    {
        if (slot.FilePath.Length > 0 || slot.PresetId is null) return;
        var storage = ResolvedStorage(slot.WorkspaceId);
        var dir = storage == WorkflowStorageId.Workspace ? roots.WorkspaceDir : roots.GlobalDir;
        var changed = slot.Script != DefaultScripts.DefaultChainScript;
        if (!changed)
        {
            slot.Dirty = false;
            return;
        }
        if (dir is null) return;
        var stem = WorkflowLibrary.UniqueStem(dir, DefaultScripts.BuiltinDefaultChainPresetId);
        var filePath = Path.Combine(dir, $"{stem}.rhai");
        try
        {
            WorkflowLibrary.WriteLibraryFile(filePath, slot.Script, roots);
        }
        catch (Exception e)
        {
            FireLog("warn", $"[workflow] builtin 首次编辑落盘失败: {e.Message}");
            return;
        }
        slot.Stem = stem;
        slot.Storage = storage;
        slot.FilePath = filePath;
        slot.PresetId = null;
        slot.Dirty = false;
        slot.DiskMtimeMs = MtimeOf(filePath);
        FireChange(slot.WorkspaceId);
    }

    // ── 运行 ───────────────────────────────────────────────────

    public Task<WorkflowRun> RunAsync(string workspaceId, string workflowId, string? input,
        bool notifyPrimary, CancellationToken ct)
    {
        return RunCoreAsync(workspaceId, workflowId, input ?? "", notifyPrimary,
            focus: false, onRunStart: null, runTimeoutMs: null, ct: ct);
    }

    /// <summary>
    /// 单次运行覆盖超时：<paramref name="runTimeoutMs"/> 为 0 表示本次不限时（编排 run 用），
    /// null 沿用 <c>workers.workflowRunTimeoutMs</c>。只覆盖本次 run，不改全局配置。
    /// </summary>
    public Task<WorkflowRun> RunAsync(string workspaceId, string workflowId, string? input,
        bool notifyPrimary, int? runTimeoutMs, CancellationToken ct)
    {
        return RunCoreAsync(workspaceId, workflowId, input ?? "", notifyPrimary,
            focus: false, onRunStart: null, runTimeoutMs: runTimeoutMs, ct: ct);
    }

    private async Task<WorkflowRun> RunCoreAsync(string workspaceId, string workflowId, string input,
        bool notifyPrimary, bool focus, Action<WorkflowRun>? onRunStart, int? runTimeoutMs,
        CancellationToken ct)
    {
        WorkflowSlot slot;
        WorkflowRun run;
        lock (_gate)
        {
            slot = RequireWorkflow(workflowId);
            if (_reserving.Contains(workflowId) ||
                slot.Run is { Status: "running" or "paused" })
            {
                var statusInfo = slot.Run is null ? "" : $", status: {slot.Run.Status}";
                throw new WorkerServerException(ErrorCodes.WorkflowBusy,
                    $"workflow {workflowId} 已在运行中（run {slot.Run?.RunId ?? "-"}{statusInfo}）; stop 后再运行");
            }
            // validateScript 是全脚本干跑（可达秒级）：busy 检查与 slot.Run 置位之间
            // 必须同步占坑（reservingRunIds 语义），否则并发双发互斥失效。
            _reserving.Add(workflowId);
        }
        try
        {
            if (Encoding.UTF8.GetByteCount(slot.Script) > WorkflowLibrary.MaxScriptBytes)
            {
                throw new WorkerServerException(ErrorCodes.WorkflowTooLarge,
                    $"脚本超过 {WorkflowLibrary.MaxScriptBytes} 字节上限");
            }
            var report = await RhaiValidate.ValidateScript(slot.Script, AgentBudget());
            if (!report.Ok || report.Meta is null)
            {
                throw new WorkerServerException(ErrorCodes.WorkflowValidation,
                    report.Error ?? "workflow 脚本校验失败");
            }
            run = new WorkflowRun
            {
                RunId = GenId("wfrun"),
                WorkflowId = workflowId,
                Name = slot.Name,
                Status = "running",
                Steps = [],
                Events = [],
            };
            lock (_gate)
            {
                slot.Run = run;
                SetRunStarted(run);
            }
        }
        finally
        {
            lock (_gate)
            {
                _reserving.Remove(workflowId);
            }
        }

        onRunStart?.Invoke(run);
        // Primary/MCP 触发的运行自动成为当前编辑器项（不切则运行在面板完全不可见）。
        lock (_gate)
        {
            if (_active.GetValueOrDefault(workspaceId) != workflowId)
            {
                SetActive(slot);
            }
        }
        if (focus)
        {
            FireSafe(() => _sink.WorkflowFocus(workspaceId, workflowId));
        }
        FireState(workspaceId, run);
        FireChange(workspaceId);

        var handle = new RunHandle { Cts = new CancellationTokenSource(), Gate = new ResumeGateHolder() };
        var timeoutMs = runTimeoutMs ?? _config.Workers.WorkflowRunTimeoutMs;
        handle.TimeoutMs = timeoutMs is > 0 ? timeoutMs.Value : 0;
        lock (_gate)
        {
            _runs[workflowId] = handle;
        }

        // 仅显式正整数才限时；缺省 / 0 / 非法 = 不限，不因墙钟 abort（Stop 仍可用）。
        if (handle.TimeoutMs > 0)
        {
            handle.TimeoutTimer = new Timer(_ =>
            {
                handle.TimedOut = true;
                try { handle.Cts.Cancel(); } catch { }
            }, null, handle.TimeoutMs, Timeout.Infinite);
        }

        try
        {
            var argsMap = new RhaiMap();
            argsMap.Set("input", RhaiValue.Str(input ?? ""));

            var host = new RunHost(this, slot, run, handle, input ?? "");
            var outcome = await Interp.EvalScript(new EvalOptions
            {
                Src = slot.Script,
                Args = RhaiValue.Map(argsMap),
                Host = host,
                Ct = handle.Cts.Token,
                AgentBudget = AgentBudget(),
            });

            lock (run)
            {
                MapOutcome(run, outcome, handle);
                // stop()/超时后迟到的 completed/paused 不得覆盖终态。
                if (handle.Cts.IsCancellationRequested && run.Status is "done" or "paused")
                {
                    run.Status = handle.TimedOut ? "error" : "stopped";
                    run.Pause = null;
                    if (handle.TimedOut) run.LastError = $"run 超时（{handle.TimeoutMs}ms）";
                }
            }
        }
        catch (Exception e)
        {
            lock (run)
            {
                run.Status = "error";
                run.LastError = e.Message;
            }
        }
        finally
        {
            handle.TimeoutTimer?.Dispose();
            bool isTerminal;
            lock (_gate)
            {
                lock (run)
                {
                    isTerminal = run.Status is "done" or "error" or "stopped";
                    if (isTerminal)
                    {
                        // 步骤级失败不改变整体终态，但 'done' 下失败痕迹必须浮到顶层 lastError。
                        if (run.Status == "done" && string.IsNullOrEmpty(run.LastError))
                        {
                            var failedSteps = run.Steps.Where(st => !string.IsNullOrEmpty(st.LastError)).ToList();
                            if (failedSteps.Count > 0)
                            {
                                run.LastError = string.Join(" | ", failedSteps.Take(3)
                                    .Select(st => $"{st.Duty}: {Truncate(st.LastError, 120)}"));
                            }
                        }
                        // 仅当仍是本次 run 的控制器/门闩时才清理：快速 Stop→再 Run 时旧 run 的
                        // 收尾不得删掉新 run 的 handle。
                        if (_runs.GetValueOrDefault(workflowId) == handle) _runs.Remove(workflowId);
                        SetFinishedAt(run);
                    }
                }
                if (isTerminal)
                {
                    run.ReportPath = WriteRunReport(slot, run, input);
                }
                FireState(workspaceId, run);
                FireChange(workspaceId);
            }
            if (isTerminal && notifyPrimary && _dispatch is IWorkflowPrimaryNotify notify)
            {
                string text;
                lock (run)
                {
                    text = BuildPrimaryNotifyText(run);
                }
                try
                {
                    notify.NotifyPrimary(workspaceId, text);
                }
                catch
                {
                    // Primary 注入失败静默（bridge 离线语义）
                }
            }
        }
        return run;
    }

    private static string Truncate(string? s, int len) =>
        (s ?? "").Length > len ? (s ?? "")[..len] : (s ?? "");

    private void MapOutcome(WorkflowRun run, EvalOutcome outcome, RunHandle handle)
    {
        switch (outcome.Kind)
        {
            case "completed":
                run.Status = "done";
                run.Result = outcome.Result is null ? null : Stdlib.RhaiToJs(outcome.Result);
                break;
            case "paused":
                run.Status = "paused";
                run.Pause = new WorkflowPauseInfo { Kind = outcome.PauseKind ?? "user", Message = outcome.Message ?? "" };
                break;
            case "cancelled":
                run.Status = handle.TimedOut ? "error" : "stopped";
                if (handle.TimedOut) run.LastError = $"run 超时（{handle.TimeoutMs}ms）";
                break;
            case "budget":
                run.Status = "error";
                run.LastError = outcome.Message;
                break;
            case "failed":
                if (handle.Cts.IsCancellationRequested && !handle.TimedOut)
                {
                    run.Status = "stopped";
                }
                else
                {
                    run.Status = "error";
                    run.LastError = handle.TimedOut ? $"run 超时（{handle.TimeoutMs}ms）" : outcome.Error;
                }
                break;
        }
    }

    private string BuildPrimaryNotifyText(WorkflowRun run)
    {
        var bits = new List<string> { $"[workflow {run.Name}] {run.Status}" };
        var skippedDuties = run.Steps.Where(st => st.Status == "skipped")
            .Select(st => st.Duty).Distinct().ToList();
        if (run.Status == "done" && skippedDuties.Count > 0) bits.Add($"skipped: {string.Join(", ", skippedDuties)}");
        if (run.ReportPath is not null) bits.Add($"report: {run.ReportPath}");
        if (run.LastError is not null) bits.Add($"lastError: {run.LastError}");
        return string.Join(" · ", bits);
    }

    public async Task<WorkflowRun> ResumeAsync(string workflowId, CancellationToken ct)
    {
        RunHandle? handle;
        WorkflowSlot? slot;
        lock (_gate)
        {
            handle = _runs.GetValueOrDefault(workflowId);
            slot = _workflows.GetValueOrDefault(workflowId);
            if (handle is null)
            {
                if (slot?.Run is not null)
                {
                    return slot.Run;
                }
                throw new WorkerServerException(ErrorCodes.WorkflowValidation,
                    $"workflow {workflowId} 没有可恢复的运行");
            }
            if (slot?.Run is not null)
            {
                slot.Run.Status = "running";
                slot.Run.Pause = null;
            }
        }
        if (slot is not null)
        {
            FireChange(slot.WorkspaceId);
            FireState(slot.WorkspaceId, slot.Run!);
        }
        handle.Gate.Resolve();
        return await WaitForRunFinish(workflowId, ct);
    }

    private async Task<WorkflowRun> WaitForRunFinish(string workflowId, CancellationToken ct)
    {
        while (true)
        {
            WorkflowRun? run;
            lock (_gate)
            {
                run = _workflows.GetValueOrDefault(workflowId)?.Run;
            }
            ct.ThrowIfCancellationRequested();
            if (run is not null && run.Status is not ("running" or "paused"))
            {
                return run;
            }
            await Task.Delay(50, ct);
        }
    }

    public void Stop(string workflowId)
    {
        lock (_gate)
        {
            StopInternal(workflowId);
        }
    }    private void StopInternal(string workflowId)
    {
        var known = _workflows.ContainsKey(workflowId) || _runs.ContainsKey(workflowId);
        if (!known) return;
        var handle = _runs.GetValueOrDefault(workflowId);
        if (handle is not null)
        {
            try { handle.Cts.Cancel(); } catch { }
            handle.Gate.Resolve();
        }
        var slot = _workflows.GetValueOrDefault(workflowId);
        if (slot?.Run is { Status: "running" or "paused" })
        {
            slot.Run.Status = "stopped";
            SetFinishedAt(slot.Run);
        }
        if (slot is not null) FireChange(slot.WorkspaceId);
    }

    /// <summary>mode=wait 等价：阻塞到终态或 timeoutMs；超时返回 timedOut 快照（不 abort 后台 run）。</summary>
    public async Task<WorkflowRun> WaitAsync(string workflowId, int timeoutMs, CancellationToken ct)
    {
        WorkflowSlot slot;
        lock (_gate)
        {
            slot = RequireWorkflow(workflowId);
        }
        var run = slot.Run;
        if (run is null || run.Status is not ("running" or "paused"))
        {
            return CloneRun(run ?? new WorkflowRun
            {
                RunId = "", WorkflowId = workflowId, Name = slot.Name,
                Status = "done", Steps = [], Events = [],
            });
        }
        var deadline = Environment.TickCount64 + Math.Max(0, timeoutMs);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            WorkflowRun? cur;
            lock (_gate)
            {
                cur = slot.Run;
            }
            if (cur is null || cur.Status is not ("running" or "paused"))
            {
                return CloneRun(cur ?? run);
            }
            if (Environment.TickCount64 >= deadline)
            {
                var snap = CloneRun(cur);
                SetToolEnvelope(snap, timedOut: true, hint: null);
                return snap;
            }
            await Task.Delay(50, ct);
        }
    }

    private static WorkflowRun CloneRun(WorkflowRun run)
    {
        return new WorkflowRun
        {
            RunId = run.RunId,
            WorkflowId = run.WorkflowId,
            Name = run.Name,
            Status = run.Status,
            CurrentPhase = run.CurrentPhase,
            ReportPath = run.ReportPath,
            LastError = run.LastError,
            Result = run.Result,
            Pause = run.Pause is null
                ? null
                : new WorkflowPauseInfo { Kind = run.Pause.Kind, Message = run.Pause.Message },
            Steps = run.Steps.Select(s => new WorkflowStepRun
            {
                Id = s.Id, Label = s.Label, Duty = s.Duty, Status = s.Status,
                SkippedReason = s.SkippedReason, ExportPath = s.ExportPath, LastError = s.LastError,
            }).ToList(),
            Events = run.Events.Select(e => new WorkflowEventRecord
            { At = e.At, Kind = e.Kind, Message = e.Message }).ToList(),
        };
    }

    /// <summary>
    /// 工具层附加字段（timedOut / hint）。RunByPresetOrIdAsync / WaitAsync 的返回 run
    /// 可能携带 —— 集成方（WorkersTool 序列化层）在返回 MCP 响应前取出并与 run 合并
    /// 为扁平 JSON（timedOut / hint，TS WorkflowRunToolData 同构）。
    /// </summary>
    public WorkflowToolEnvelope? GetToolEnvelope(WorkflowRun run) =>
        _toolEnvelopes.TryGetValue(run, out var e) ? e : null;

    private void SetToolEnvelope(WorkflowRun run, bool? timedOut, string? hint)
    {
        _toolEnvelopes.TryGetValue(run, out var existing);
        _toolEnvelopes.Remove(run);
        _toolEnvelopes.Add(run, new WorkflowToolEnvelope(timedOut ?? existing?.TimedOut, hint ?? existing?.Hint));
    }

    // ── run_workflow（MCP 入口；workflowId > scriptFile > script > presetId）──

    public async Task<WorkflowRun> RunByPresetOrIdAsync(string workspaceId, WorkersToolArgs args,
        ToolCallerContext caller, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(args.Script) && !string.IsNullOrEmpty(args.ScriptFile))
        {
            throw new WorkerServerException(ErrorCodes.WorkflowValidation, "cannot pass both script and scriptFile");
        }

        string wid;
        lock (_gate)
        {
            var id = args.WorkflowId?.Trim();
            if (string.IsNullOrEmpty(id) && !string.IsNullOrWhiteSpace(args.ScriptFile))
            {
                id = EnsureFromScriptFileInternal(workspaceId, args.ScriptFile!.Trim()).WorkflowId;
            }
            if (string.IsNullOrEmpty(id) && !string.IsNullOrWhiteSpace(args.Script))
            {
                id = EnsureFileFromInline(workspaceId, args.Script!, args.Name);
            }
            if (string.IsNullOrEmpty(id) && !string.IsNullOrWhiteSpace(args.PresetId))
            {
                id = LoadPresetInternal(workspaceId, args.PresetId!.Trim())
                    ?? throw new WorkerServerException(ErrorCodes.WorkflowValidation,
                        $"preset not found: {args.PresetId}");
            }
            if (string.IsNullOrEmpty(id))
            {
                throw new WorkerServerException(ErrorCodes.WorkflowValidation,
                    "workflowId, scriptFile, script, or presetId is required");
            }
            // 内置 default-chain 是内存槽：直接按 id run 前先 materialize（§7「builtin:default-chain」稳定 id）。
            if (id == DefaultScripts.BuiltinDefaultChainId)
            {
                id = EnsureBuiltinEditor(workspaceId).WorkflowId;
            }
            wid = id;
        }

        var isMcp = string.Equals(caller.CallerChannel, "mcp", StringComparison.OrdinalIgnoreCase);
        bool notifyPrimary;
        bool wait;
        if (isMcp)
        {
            var mode = args.NotifyMode;
            var legacy = args.NotifyPrimaryOnComplete;
            if (mode == "next")
            {
                throw new WorkerServerException(ErrorCodes.NotifyNextUnsupported,
                    "workflow 引擎自己 await 各步骤，不做 next 链跳");
            }
            if (mode is not null && mode != "primary" && mode != "none")
            {
                throw new WorkerServerException(ErrorCodes.InvalidNotifyMode, $"invalid notifyMode: {mode}");
            }
            if (mode is not null && legacy is not null && legacy.Value != (mode == "primary"))
            {
                throw new WorkerServerException(ErrorCodes.NotifyModeConflict,
                    "notifyMode 与 notifyPrimaryOnComplete 冲突");
            }
            notifyPrimary = mode switch
            {
                "primary" => true,
                "none" => false,
                _ => legacy ?? true,
            };
            wait = args.Wait ?? false; // MCP Primary 默认 wait:false
        }
        else
        {
            // 面板 / HTTP：默认 wait:true；不注入 Primary（notifyPrimary 仅 MCP primary 语义）。
            wait = args.Wait ?? true;
            notifyPrimary = false;
        }

        WorkflowRun? started = null;
        var startTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var promise = RunCoreAsync(workspaceId, wid, args.Input ?? "", notifyPrimary,
            focus: isMcp, onRunStart: r => { started = r; startTcs.TrySetResult(); },
            runTimeoutMs: null, ct: ct);

        if (!wait)
        {
            // wait:false 只等到 run 启动（onRunStart / 校验通过）或启动前失败。
            var winner = await Task.WhenAny(promise, startTcs.Task);
            if (winner == promise)
            {
                return await promise; // 启动前失败 → 异常照常传播；已完成 → 真实终态
            }
            _ = promise.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            var snapshot = CloneRun(started!);
            if (snapshot.Status is "running" or "paused")
            {
                SetToolEnvelope(snapshot, timedOut: null, hint: HintRunning);
            }
            return snapshot;
        }

        var rawTimeout = args.TimeoutMs is > 0 ? args.TimeoutMs.Value : 300_000;
        var timeoutMs = Math.Min(900_000, Math.Max(5_000, rawTimeout));
        var completed = await Task.WhenAny(promise, Task.Delay(timeoutMs, ct));
        if (completed == promise)
        {
            return await promise;
        }
        // 超时：不 abort、不置 error —— 后台继续，返回实际运行态快照 + timedOut + hint。
        if (started is null)
        {
            // 超时时 run 尚未启动（仍在 validate 干跑）：等启动或启动前失败，不伪造快照。
            var winner2 = await Task.WhenAny(startTcs.Task, promise);
            if (winner2 == promise)
            {
                return await promise;
            }
        }
        WorkflowRun? liveRun;
        lock (_gate)
        {
            liveRun = _workflows.GetValueOrDefault(wid)?.Run ?? started;
        }
        var timeoutSnapshot = CloneRun(liveRun ?? started!);
        var nonTerminal = (liveRun ?? started) is { Status: "running" or "paused" };
        SetToolEnvelope(timeoutSnapshot, timedOut: nonTerminal ? true : null, hint: HintRunning);
        _ = promise.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        return timeoutSnapshot;
    }

    private string EnsureFileFromInline(string workspaceId, string script, string? name)
    {
        FlushPersist(); // 同名 stem 覆盖复用前先把 pending debounce 落盘
        if (Encoding.UTF8.GetByteCount(script) > WorkflowLibrary.MaxScriptBytes)
        {
            throw new WorkerServerException(ErrorCodes.WorkflowTooLarge,
                $"脚本超过 {WorkflowLibrary.MaxScriptBytes} 字节上限");
        }
        var stem = "untitled";
        var displayName = name;
        try
        {
            var meta = Meta.ExtractMeta(script);
            displayName ??= meta.Name;
            stem = WorkflowLibrary.SlugifyWorkflowName(displayName ?? meta.Name);
        }
        catch
        {
            // 无合法 meta → untitled
        }
        if (!string.IsNullOrEmpty(name)) stem = WorkflowLibrary.SlugifyWorkflowName(name);
        var roots = RootsFor(workspaceId);
        var storage = ResolvedStorage(workspaceId);
        var dir = storage == WorkflowStorageId.Workspace ? roots.WorkspaceDir : roots.GlobalDir;
        if (dir is null)
        {
            throw new WorkerServerException(ErrorCodes.WorkflowValidation, $"no {storage} library directory");
        }
        var filePath = Path.Combine(dir, $"{stem}.rhai");
        var existing = _workflows.Values.FirstOrDefault(s =>
            s.FilePath.Length > 0 && string.Equals(s.FilePath, filePath, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            existing.Script = script;
            existing.Dirty = false;
            try { WorkflowLibrary.WriteLibraryFile(filePath, script, roots); }
            catch (Exception e) { FireLog("warn", $"[workflow] inline overwrite failed: {e.Message}"); }
            existing.UpdatedAt = NowMs();
            existing.DiskMtimeMs = MtimeOf(filePath);
            FireChange(workspaceId);
            return existing.WorkflowId;
        }
        if (HostIo.FileExists(filePath))
        {
            var diskContent = ReadHostText(filePath) ?? "";
            if (diskContent == script)
            {
                var sameSlot = new WorkflowSlot
                {
                    WorkflowId = GenId("wf"),
                    WorkspaceId = workspaceId,
                    Name = displayName ?? stem,
                    Stem = stem,
                    Storage = storage,
                    FilePath = filePath,
                    Script = script,
                    UpdatedAt = NowMs(),
                    DiskMtimeMs = MtimeOf(filePath),
                };
                _workflows[sameSlot.WorkflowId] = sameSlot;
                FireChange(workspaceId);
                return sameSlot.WorkflowId;
            }
            stem = WorkflowLibrary.UniqueStem(dir, stem);
        }
        try
        {
            WorkflowLibrary.WriteLibraryFile(Path.Combine(dir, $"{stem}.rhai"), script, roots);
        }
        catch (Exception e)
        {
            throw new WorkerServerException(ErrorCodes.WorkflowValidation,
                $"failed to write script file: {e.Message}");
        }
        var finalPath = Path.Combine(dir, $"{stem}.rhai");
        var created = new WorkflowSlot
        {
            WorkflowId = GenId("wf"),
            WorkspaceId = workspaceId,
            Name = displayName ?? stem,
            Stem = stem,
            Storage = storage,
            FilePath = finalPath,
            Script = script,
            UpdatedAt = NowMs(),
            DiskMtimeMs = MtimeOf(finalPath),
        };
        _workflows[created.WorkflowId] = created;
        FireChange(workspaceId);
        return created.WorkflowId;
    }

    /// <summary>内置 preset → 内存槽；库 stem → 文件槽；未知 → null（调用方抛 not found）。</summary>
    private string? LoadPresetInternal(string workspaceId, string presetId)
    {
        if (presetId == DefaultScripts.BuiltinDefaultChainPresetId)
        {
            return EnsureBuiltinEditor(workspaceId).WorkflowId;
        }
        try
        {
            return EnsureFromScriptFileInternal(workspaceId, presetId).WorkflowId;
        }
        catch (WorkerServerException)
        {
            return null;
        }
    }

    // ── run host（workflowHost.ts createWorkflowHost 移植）─────

    private sealed class RunHost(WorkflowEngine eng, WorkflowSlot slot, WorkflowRun run,
        RunHandle handle, string input) : IRhaiHost
    {
        private readonly object _eventGate = new();
        private int _agentSeq;
        private int _parallelSeq;
        private int _spent;
        private bool _eventsTruncated;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly string? _workspaceRoot = eng.RegistryPath(slot.WorkspaceId);
        private readonly string? _scratchDir = eng.RegistryPath(slot.WorkspaceId) is { Length: > 0 } wsRoot
            ? Path.Combine(wsRoot, ".vscode", "workers", "scratch", run.RunId)
            : null;

        private int AgentBudget => eng.AgentBudget();

        private void AddEvent(string kind, string message)
        {
            lock (_eventGate)
            {
                run.Events.Add(new WorkflowEventRecord { At = NowMs(), Kind = kind, Message = message });
                if (run.Events.Count > MaxRunEvents)
                {
                    run.Events.RemoveRange(0, run.Events.Count - MaxRunEvents);
                    if (!_eventsTruncated)
                    {
                        _eventsTruncated = true;
                        run.Events.Insert(0, new WorkflowEventRecord
                        {
                            At = NowMs(),
                            Kind = "log",
                            Message = $"（早期事件已截断，仅保留最近 {MaxRunEvents} 条；完整序列见运行报告）",
                        });
                    }
                }
            }
            eng.FireChange(slot.WorkspaceId);
        }

        private WorkflowStepRun AppendStep(string duty, string? label = null)
        {
            _agentSeq++;
            var id = $"a{_agentSeq}";
            var step = new WorkflowStepRun { Id = id, Label = label ?? "", Duty = duty, Status = "pending" };
            lock (run)
            {
                run.Steps.Add(step);
            }
            return step;
        }

        private RhaiValue MakeAgentResult(string workerId, bool ok, string? assistantText,
            string? exportPath, bool cancelled, long durationMs, bool skipped,
            JsonObject? outputSchema, string? lastError)
        {
            var m = new RhaiMap();
            m.Set("agent_id", RhaiValue.Str(workerId));
            m.Set("success", RhaiValue.Bool(ok));
            m.Set("cancelled", RhaiValue.Bool(cancelled));
            m.Set("tokens_used", RhaiValue.Int(0)); // 现版 stub，照实保留
            m.Set("duration_ms", RhaiValue.Int(durationMs));
            m.Set("skipped", RhaiValue.Bool(skipped));
            m.Set("export_path", exportPath is not null ? RhaiValue.Str(exportPath) : RhaiValue.Unit);
            m.Set("last_error", lastError is not null ? RhaiValue.Str(lastError) : RhaiValue.Unit);
            if (outputSchema is not null)
            {
                var parsed = ParseOutputSchema(assistantText, outputSchema);
                if (parsed is not null)
                {
                    m.Set("output", Interp.ToolValueToRhai(parsed));
                }
                else
                {
                    m.Set("output", ok ? RhaiValue.Str(assistantText ?? "") : RhaiValue.Unit);
                }
            }
            else
            {
                m.Set("output", ok
                    ? (assistantText is not null ? RhaiValue.Str(assistantText) : RhaiValue.Unit)
                    : RhaiValue.Unit);
            }
            return RhaiValue.Map(m);
        }

        public async Task<RhaiValue> AgentAsync(AgentCallOpts opts, CancellationToken ct)
        {
            if (_spent >= AgentBudget)
            {
                throw new ControlTokenException("budget", RhaiValue.Unit,
                    $"agent budget exceeded: {_spent}/{AgentBudget}");
            }
            var step = AppendStep(opts.Duty, opts.Label);
            AddEvent("agent", $"agent {opts.Duty} ({step.Id}) starting");
            step.Status = "waiting";

            // 兜底日志：每次 agent() 调用同步写盘（同 run 同文件覆盖更新），
            // 路径交由 dispatch 注入该轮 prompt。
            var reportPath = eng.WriteRunReport(slot, run, input);
            if (reportPath is not null)
            {
                run.ReportPath = reportPath;
            }

            ct.ThrowIfCancellationRequested();
            var start = _clock.ElapsedMilliseconds;
            JsonObject resp;
            try
            {
                resp = await eng._dispatch.AgentAsync(
                    slot.Name, opts.Prompt, opts.Duty, opts.Label, opts.Phase,
                    opts.OutputSchema, opts.CapabilityMode, reportPath ?? "", ct)
                    ?? new JsonObject { ["skipped"] = true };
            }
            catch (Exception e)
            {
                step.Status = "error";
                step.LastError = e.Message;
                AddEvent("error", $"agent {opts.Duty} ({step.Id}) error: {e.Message}");
                throw;
            }
            var duration = _clock.ElapsedMilliseconds - start;

            var skipped = JBool(resp, "skipped");
            if (skipped)
            {
                step.Status = "skipped";
                step.SkippedReason = "DUTY_NOT_ENABLED";
                AddEvent("log", $"skip {opts.Duty} ({step.Id}): DUTY_NOT_ENABLED");
                return RhaiValue.Unit;
            }

            if (ct.IsCancellationRequested)
            {
                step.Status = "error";
                AddEvent("error", $"agent {opts.Duty} ({step.Id}) cancelled");
                throw new ControlTokenException("cancelled");
            }

            var agentId = JStr(resp, "agent_id") ?? JStr(resp, "agentId") ?? JStr(resp, "workerId") ?? "";
            var ok = JBool(resp, "success") || JBool(resp, "ok");
            var assistantText = JStr(resp, "output") ?? JStr(resp, "assistantText");
            var exportPath = JStr(resp, "export_path") ?? JStr(resp, "exportPath");
            var lastError = JStr(resp, "last_error") ?? JStr(resp, "lastError");
            _spent++;

            if (ok)
            {
                step.Status = "done";
                if (exportPath is not null) step.ExportPath = exportPath;
                AddEvent("agent", $"agent {opts.Duty} ({step.Id}) done{(exportPath is not null ? $" · export: {exportPath}" : "")}");
                if (opts.OutputSchema is not null && ParseOutputSchema(assistantText, opts.OutputSchema) is null)
                {
                    // server 版收紧：output_schema 给了但尾部抽不出合规 JSON → 步骤记 error
                    //（结果 map 的 success/output 仍按 TS 语义回落为原始文本）。
                    step.Status = "error";
                    step.LastError = "output_schema 校验失败：assistantText 尾部未找到符合 schema 的 JSON";
                    AddEvent("error", $"agent {opts.Duty} ({step.Id}) output_schema validation failed");
                }
                return MakeAgentResult(agentId, true, assistantText, exportPath, false, duration, false, opts.OutputSchema, null);
            }
            step.Status = "error";
            step.LastError = lastError ?? "见 worker 会话";
            AddEvent("error", $"agent {opts.Duty} ({step.Id}) failed: {lastError ?? ""}");
            return MakeAgentResult(agentId, false, assistantText, null, false, duration, false, opts.OutputSchema, lastError);
        }

        public async Task<List<RhaiValue>> ParallelAsync(List<AgentCallOpts> optsArr, CancellationToken ct)
        {
            _parallelSeq++;
            var parId = $"p{_parallelSeq}";
            AddEvent("parallel", $"parallel ({parId}) dispatching {optsArr.Count} slots");

            var liveCount = optsArr.Count(o =>
                eng._dispatch.ListIdleWorkers(slot.WorkspaceId, o.Duty).Count > 0);
            if (_spent + liveCount > AgentBudget)
            {
                throw new ControlTokenException("budget", RhaiValue.Unit,
                    $"parallel budget exceeded: requested {liveCount}, remaining {AgentBudget - _spent}");
            }

            var tasks = optsArr.Select(async (o, i) =>
            {
                try
                {
                    return await AgentAsync(new AgentCallOpts
                    {
                        Prompt = o.Prompt,
                        Duty = o.Duty,
                        Label = o.Label ?? $"{parId}.{i}",
                        Phase = o.Phase,
                        CapabilityMode = o.CapabilityMode,
                        OutputSchema = o.OutputSchema,
                    }, ct);
                }
                catch (Exception e)
                {
                    if (ct.IsCancellationRequested) throw;
                    AddEvent("error", $"parallel slot {parId}.{i} failed: {e.Message}");
                    return RhaiValue.Unit;
                }
            }).ToList();
            var results = await Task.WhenAll(tasks);
            return results.ToList();
        }

        public void Phase(string title)
        {
            run.CurrentPhase = title;
            AddEvent("phase", title);
        }

        public void Log(string message) => AddEvent("log", message);

        public BudgetInfo Budget() => new(AgentBudget, _spent, 0, Math.Max(0, AgentBudget - _spent));

        public Task<string> WriteScratchAsync(string name, string content, CancellationToken ct)
        {
            if (_scratchDir is null) throw new RhaiRuntimeException("no scratch directory available");
            if (!ScratchNameRegex().IsMatch(name))
                throw new RhaiRuntimeException($"invalid scratch file name: {name}");
            HostIo.CreateDirectory(_scratchDir);
            WriteHostText(Path.Combine(_scratchDir, name), content);
            return Task.FromResult($"scratch/{name}");
        }

        public Task<string> ReadScratchAsync(string name, CancellationToken ct)
        {
            if (_scratchDir is null) throw new RhaiRuntimeException("no scratch directory available");
            if (!ScratchNameRegex().IsMatch(name))
                throw new RhaiRuntimeException($"invalid scratch file name: {name}");
            var bytes = HostIo.ReadBytes(Path.Combine(_scratchDir, name))
                        ?? throw new FileNotFoundException("scratch file not found", name);
            return Task.FromResult(Encoding.UTF8.GetString(bytes));
        }

        public Task<string> GitDiffSinceAsync(string commit, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(_workspaceRoot))
                throw new RhaiRuntimeException("no workspace open");
            var psi = new ProcessStartInfo
            {
                FileName = "git",
                ArgumentList = { "-C", _workspaceRoot!, "diff", commit },
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using var proc = Process.Start(psi)
                ?? throw new RhaiRuntimeException("git diff failed: cannot start git");
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
            if (!proc.WaitForExit(30_000))
            {
                try { proc.Kill(true); } catch { }
                throw new RhaiRuntimeException("git diff failed: timeout");
            }
            var stdout = stdoutTask.GetAwaiter().GetResult();
            if (proc.ExitCode != 0)
            {
                var stderr = proc.StandardError.ReadToEnd();
                throw new RhaiRuntimeException($"git diff failed: {stderr.Trim()}");
            }
            return Task.FromResult(stdout.Length > 1024 * 1024 ? stdout[..(1024 * 1024)] : stdout);
        }

        public async Task WaitResumeAsync(CancellationToken ct)
        {
            // abort 时也必须解锁（run 超时 / Stop）：否则 run 永远卡在 paused。
            if (ct.IsCancellationRequested)
            {
                throw new ControlTokenException("cancelled");
            }
            try
            {
                await handle.Gate.Gate.WaitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                throw new ControlTokenException("cancelled");
            }
        }

        public void OnPause(string kind, string message)
        {
            lock (run)
            {
                run.Status = "paused";
                run.Pause = new WorkflowPauseInfo { Kind = kind, Message = message };
            }
            eng.FireChange(slot.WorkspaceId);
            eng.FireState(slot.WorkspaceId, run);
        }

        public async Task<HostToolResult> CallToolAsync(string name, JsonObject args, CancellationToken ct)
        {
            AddEvent("log", $"tool {name} {args.ToJsonString()}");
            var resp = await eng._dispatch.HostToolAsync(name, args, ct);
            var ok = resp is not null && JBool(resp, "ok");
            if (!ok)
            {
                string? code = null, msg = null;
                if (resp?["error"] is JsonObject err)
                {
                    code = JStr(err, "code");
                    msg = JStr(err, "message");
                }
                AddEvent("log", $"tool {name} ERR {code ?? "unknown"}: {msg ?? ""}");
                return HostToolResult.Fail(code ?? "unknown", msg ?? "unknown error");
            }
            AddEvent("log", $"tool {name} ok");
            return HostToolResult.OkResult(resp?["value"]);
        }

        /// <summary>output_schema：尾部抽 JSON + required/type 轻校验（workflowHost.ts parseOutputSchema 移植）。</summary>
        private static JsonNode? ParseOutputSchema(string? assistantText, JsonObject schema)
        {
            if (string.IsNullOrEmpty(assistantText)) return null;
            var text = assistantText.Trim();
            JsonNode? parsed;
            var jsonMatch = OutputSchemaTailObjectRegex().Match(text);
            if (!jsonMatch.Success)
            {
                var arrMatch = OutputSchemaTailArrayRegex().Match(text);
                if (!arrMatch.Success) return null;
                try { parsed = JsonNode.Parse(arrMatch.Value); }
                catch { return null; }
            }
            else
            {
                try
                {
                    parsed = JsonNode.Parse(jsonMatch.Value);
                }
                catch
                {
                    parsed = null;
                    foreach (Match m in OutputSchemaLazyObjectRegex().Matches(text))
                    {
                        try
                        {
                            parsed = JsonNode.Parse(m.Value);
                            break;
                        }
                        catch
                        {
                            continue;
                        }
                    }
                    if (parsed is null) return null;
                }
            }
            if (schema["required"] is JsonArray reqArr && parsed is JsonObject pObj)
            {
                foreach (var r in reqArr)
                {
                    if (r is JsonValue rv && rv.TryGetValue<string>(out var key) && pObj[key] is null)
                    {
                        return null;
                    }
                }
            }
            if (schema["type"] is JsonValue tv && tv.TryGetValue<string>(out var t))
            {
                if (t == "object" && parsed is not JsonObject) return null;
                if (t == "array" && parsed is not JsonArray) return null;
            }
            return parsed;
        }

        private static string? JStr(JsonObject o, string key) =>
            o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

        private static bool JBool(JsonObject o, string key) =>
            o[key] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
    }

    [GeneratedRegex("^[\\w.\\-]+$")]
    private static partial Regex ScratchNameRegex();

    [GeneratedRegex("\\{[\\s\\S]*\\}\\s*$")]
    private static partial Regex OutputSchemaTailObjectRegex();

    [GeneratedRegex("\\[[\\s\\S]*\\]\\s*$")]
    private static partial Regex OutputSchemaTailArrayRegex();

    [GeneratedRegex("\\{[\\s\\S]*?\\}")]
    private static partial Regex OutputSchemaLazyObjectRegex();

    [GeneratedRegex("[\\\\/:*?\"<>|]")]
    private static partial Regex SanitizeFileNameRegex();

    // ── run report ─────────────────────────────────────────────

    /// <summary>每次 agent() 调用同步覆盖写盘；终态 finally 再写一次带 finishedAt/result。</summary>
    private string? WriteRunReport(WorkflowSlot slot, WorkflowRun run, string input)
    {
        var root = RegistryPath(slot.WorkspaceId);
        if (string.IsNullOrEmpty(root)) return null;
        try
        {
            lock (_reportGate)
            {
                var dir = Path.Combine(root!, ".vscode", "workers");
                HostIo.CreateDirectory(dir);
                var file = Path.Combine(dir,
                    $"workflow-{SanitizeFileName(slot.Name)}-sv-{WorkflowStamp(StartedAtOf(run))}.md");
                var lines = new List<string>
                {
                    "# ChatACP Workflow Run",
                    "",
                    $"- workflow: {slot.Name}",
                    $"- workflowId: {slot.WorkflowId}",
                    $"- runId: {run.RunId}",
                    $"- status: {run.Status}",
                    $"- startedAt: {IsoTime(StartedAtOf(run))}",
                };
                var finishedAt = FinishedAtOf(run);
                if (finishedAt is not null) lines.Add($"- finishedAt: {IsoTime(finishedAt.Value)}");
                if (run.LastError is not null) lines.Add($"- lastError: {run.LastError}");
                if (run.CurrentPhase is not null) lines.Add($"- phase: {run.CurrentPhase}");
                if (run.Pause is not null) lines.Add($"- pause: {run.Pause.Kind} — {run.Pause.Message}");
                lines.Add("");
                lines.Add("## 合成步骤");
                lines.Add("");
                lines.AddRange(run.Steps.Select(s =>
                    $"- [{s.Status}] {s.Id} {s.Duty}{(s.SkippedReason is not null ? $" ({s.SkippedReason})" : "")}{(s.ExportPath is not null ? $" · export: {s.ExportPath}" : "")}{(s.LastError is not null ? $" · error: {s.LastError}" : "")}"));
                lines.Add("");
                lines.Add("## 事件日志");
                lines.Add("");
                lines.AddRange(run.Events.Select(e => $"- [{e.Kind}] {e.Message}"));
                lines.Add("");
                lines.Add("## 本轮输入");
                lines.Add("");
                var trimmedInput = (input ?? "").Trim();
                lines.Add(trimmedInput.Length == 0
                    ? "（无输入）"
                    : trimmedInput.Length > 4000 ? trimmedInput[..4000] : trimmedInput);
                if (run.Result is not null)
                {
                    lines.Add("");
                    lines.Add("## 结果");
                    lines.Add("");
                    lines.Add("```json");
                    lines.Add(run.Result is JsonNode jn
                        ? jn.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true })
                        : run.Result.ToString() ?? "");
                    lines.Add("```");
                }
                lines.Add("");
                WriteHostText(file, string.Join("\n", lines));
                PruneWorkflowExports(dir, slot.Name);
                return file;
            }
        }
        catch (Exception e)
        {
            FireLog("warn", $"[workflow] run report 写盘失败: {e.Message}");
            return null;
        }
    }

    private static string IsoTime(long ms) =>
        DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");

    /// <summary>server 版文件名带 -sv- 段（UTC yyyymmdd-hhmmss-mmmZ）；只数 -sv- 文件、保留最新 5 份。</summary>
    private static string WorkflowStamp(long ms)
    {
        var d = DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;
        return $"{d:yyyyMMdd}-{d:HHmmss}{d:fff}Z";
    }

    private static string SanitizeFileName(string? name)
    {
        var s = SanitizeFileNameRegex().Replace(name ?? "workflow", "-");
        if (s.Length > 60) s = s[..60];
        return s.Length == 0 ? "workflow" : s;
    }

    private static void PruneWorkflowExports(string dir, string name)
    {
        try
        {
            var prefix = $"workflow-{SanitizeFileName(name)}-sv-";
            var files = HostIo.ListFiles(dir)
                .Select(entry => Path.GetFileName(entry.Path))
                .Where(f => f is not null
                    && f.StartsWith(prefix, StringComparison.Ordinal)
                    && f.EndsWith(".md", StringComparison.Ordinal))
                .Select(f => f!)
                .OrderBy(f => f, StringComparer.Ordinal)
                .ToList();
            var excess = files.Count - MaxWorkflowExports;
            for (int i = 0; i < Math.Max(0, excess); i++)
            {
                try { HostIo.DeleteFile(Path.Combine(dir, files[i])); }
                catch { }
            }
        }
        catch
        {
            // ignore
        }
    }

    // ── 库轮询（fs.watch 的 server 等价：2s mtime 轮询刷新打开槽）──

    private void SafePoll()
    {
        try
        {
            RefreshOpenSlotsFromDisk();
        }
        catch
        {
            // 轮询失败静默
        }
    }

    /// <summary>单活动项语义：只刷新已打开的文件槽，不把库文件扫成槽位。</summary>
    public void RefreshOpenSlotsFromDisk()
    {
        List<WorkflowSlot> snapshot;
        lock (_gate)
        {
            snapshot = _workflows.Values.Where(s => s.FilePath.Length > 0).ToList();
        }
        var changedWs = new HashSet<string>(StringComparer.Ordinal);
        var removedActive = new List<WorkflowSlot>();
        foreach (var s in snapshot)
        {
            if (!HostIo.FileExists(s.FilePath))
            {
                // 已打开的文件被外部删除：若 idle → 撤槽；当前编辑器 → 回退 builtin。
                lock (_gate)
                {
                    if (s.Run is { Status: "running" or "paused" }) continue;
                    _workflows.Remove(s.WorkflowId);
                    if (_lastPersistWorkflowId == s.WorkflowId) _lastPersistWorkflowId = null;
                    if (_active.GetValueOrDefault(s.WorkspaceId) == s.WorkflowId)
                    {
                        removedActive.Add(s);
                    }
                }
                changedWs.Add(s.WorkspaceId);
                continue;
            }
            var mtime = MtimeOf(s.FilePath);
            if (mtime <= s.DiskMtimeMs) continue;
            lock (_gate)
            {
                if (s.Dirty) continue;
                try
                {
                    var text = ReadHostText(s.FilePath);
                    if (text is null) continue;
                    s.Script = text;
                    try { s.Name = Meta.ExtractMeta(s.Script).Name; }
                    catch { }
                    s.UpdatedAt = mtime;
                    s.DiskMtimeMs = mtime;
                    changedWs.Add(s.WorkspaceId);
                }
                catch
                {
                    // 读失败保留旧内容
                }
            }
        }
        foreach (var removed in removedActive)
        {
            lock (_gate)
            {
                var builtin = EnsureBuiltinEditor(removed.WorkspaceId);
                _active[removed.WorkspaceId] = builtin.WorkflowId;
            }
        }
        foreach (var ws in changedWs)
        {
            lock (_gate)
            {
                FireChange(ws);
            }
        }
    }

    // ── sink 辅助 ──────────────────────────────────────────────

    private void FireChange(string workspaceId)
    {
        List<WorkflowListItem> items;
        lock (_gate)
        {
            items = List(workspaceId);
        }
        FireSafe(() => _sink.WorkflowChanged(workspaceId, items));
    }

    private void FireState(string workspaceId, WorkflowRun run)
    {
        string? lastError, reportPath;
        lock (run)
        {
            lastError = run.LastError;
            reportPath = run.ReportPath;
        }
        FireSafe(() => _sink.WorkflowState(workspaceId, run.WorkflowId, run, lastError, reportPath));
    }

    private void FireScript(WorkflowSlot slot, WorkflowScriptResult result)
    {
        FireSafe(() => _sink.WorkflowScript(slot.WorkflowId, result.Script, result.Diagnostics,
            result.MetaName, result.MetaDescription, result.FilePath, result.Storage));
    }

    private void FireDiagnostics(WorkflowSlot slot, WorkflowDiagnostics diag)
    {
        FireSafe(() => _sink.WorkflowDiagnostics(slot.WorkspaceId, slot.WorkflowId, diag));
    }

    private void FireLog(string level, string message)
    {
        try
        {
            _sink.Log(level, message);
        }
        catch
        {
            // sink 异常不外溢
        }
    }

    private static void FireSafe(Action action)
    {
        try
        {
            action();
        }
        catch
        {
            // fire-and-forget 广播不抛
        }
    }

    private static long MtimeOf(string filePath)
    {
        try
        {
            var dir = Path.GetDirectoryName(filePath);
            if (string.IsNullOrEmpty(dir) || !HostIo.DirectoryExists(dir)) return 0;
            var name = Path.GetFileName(filePath);
            foreach (var entry in HostIo.ListFiles(dir))
            {
                if (string.Equals(Path.GetFileName(entry.Path), name, StringComparison.OrdinalIgnoreCase))
                    return entry.LastWriteUtcTicksMs;
            }
            return 0;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>读工作区/库文本：本机走文件系统，SSH 模式经 HostIo 读远端；不存在返回 null。</summary>
    private static string? ReadHostText(string path)
    {
        var bytes = HostIo.ReadBytes(path);
        return bytes is null ? null : Encoding.UTF8.GetString(bytes);
    }

    /// <summary>写工作区/库文本：本机走文件系统，SSH 模式经 HostIo 落远端并自动建父目录。</summary>
    private static void WriteHostText(string path, string text)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) HostIo.CreateDirectory(dir);
        HostIo.WriteBytes(path, Encoding.UTF8.GetBytes(text));
    }
}
