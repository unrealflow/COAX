using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ChatACP.WorkerServer.Core;
using Coax.Acp;
using Coax.Desktop.Services;
using Coax.Desktop.Services.MasterWorker;
using Coax.Desktop.Services.Notifications;

namespace Coax.Desktop.ViewModels;

public partial class MainWindowViewModel
{
    // ─────────────────────────── 主从工作区（Master / Worker） ───────────────────────────

    /// <summary>每工作区一条串行投递通道：避免并发完成通知乱序或重复投递。</summary>
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _masterNoticeDeliveryGates =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>正在被 worker_delete 关闭的 Worker（抑制删除过程中产生的 cancelled 通知）。</summary>
    private readonly HashSet<string> _deletingWorkers = new(StringComparer.OrdinalIgnoreCase);

    private static string WorkerKey(string root, string slotName) => root + "\u0001" + slotName;

    /// <summary>会话创建前解析槽位：恢复按原槽位；新会话按 master → 最小空闲 devN 分配。</summary>
    private MasterWorkerSlot? ResolveMasterWorkerSlotForSession(WorkspaceState workspace, string? loadSessionId,
        SessionRuntime? replacing, out bool reserved)
    {
        reserved = false;
        var root = MasterWorkerStore.NormalizeRoot(workspace.Cwd);
        // 探针运行未登记的工作区（真实仓库）不参与主从路由：不清理、不分配、不绑定槽位。
        if (MasterWorkerStore.IsProbeProtected(root)) return null;
        if (replacing is not null && replacing.SlotName.Length > 0)
        {
            return new MasterWorkerSlot
            {
                Name = replacing.SlotName,
                Role = replacing.SlotRole,
                Directory = replacing.SlotRole == "worker"
                    ? $"{MasterWorkerStore.DirName}/{replacing.SlotName}"
                    : ".",
                SessionLocalId = replacing.LocalId,
                SessionAgentId = replacing.SessionId,
            };
        }
        if (!string.IsNullOrEmpty(loadSessionId))
        {
            var existing = MasterWorkerStore.FindSlotBySession(root, loadSessionId, replacing?.LocalId);
            if (existing is not null)
            {
                reserved = true;
                return existing;
            }
            // Master 历史会话不依赖 cwd 判定：曾绑定为 Master 且槽位空闲时直接回绑。
            var masterHistory = MasterWorkerStore.FindMasterSlotForHistory(root, loadSessionId);
            if (masterHistory is not null)
            {
                reserved = true;
                return masterHistory;
            }
            // 关闭标签会释放槽位绑定；从历史重新打开时按磁盘 summary 的 cwd 找回原槽位。
            // 退出主从模式后既有槽位与目录仍保留，同样允许回绑（注入与工具面会按 enabled 关闭）。
            var disk = SessionDiscovery.FindSession(loadSessionId, root);
            var diskCwd = disk?.Cwd;
            if (!string.IsNullOrWhiteSpace(diskCwd))
            {
                if (string.Equals(Path.GetFullPath(diskCwd), Path.GetFullPath(root),
                        StringComparison.OrdinalIgnoreCase))
                {
                    // Master 槽位被另一个 Master 占用（或该会话不是 Master 历史）：普通会话打开。
                    return null;
                }
                if (MasterWorkerStore.IsWorkerSessionCwd(root, diskCwd))
                {
                    var byDir = MasterWorkerStore.FindOrCreateWorkerSlotByDirectory(root, diskCwd);
                    if (byDir is not null &&
                        (string.IsNullOrEmpty(byDir.SessionAgentId) || byDir.SessionAgentId == loadSessionId))
                    {
                        reserved = true;
                        return byDir;
                    }
                    // 原 devN 槽位已被另一个会话占用：不抢占槽位，按原磁盘目录打开为无槽位会话。
                    string rel;
                    try { rel = Path.GetRelativePath(root, diskCwd); }
                    catch (Exception) { rel = diskCwd; }
                    return new MasterWorkerSlot { Name = "", Role = "", Directory = rel };
                }
            }
            return null;
        }
        if (replacing is not null) return null;
        if (!MasterWorkerStore.IsEnabled(root)) return null;
        // 槽位编号不跨应用进程延续：上次进程退出后留下的槽位绑定不再视为占用，
        // 新会话从 master → 最小空闲 devN（第一个 Master、第二个 dev0）重新开始。
        var liveLocal = new HashSet<string>(StringComparer.Ordinal);
        var liveAgent = new HashSet<string>(StringComparer.Ordinal);
        foreach (var live in workspace.Sessions)
        {
            if (!string.IsNullOrEmpty(live.LocalId)) liveLocal.Add(live.LocalId);
            if (!string.IsNullOrEmpty(live.SessionId)) liveAgent.Add(live.SessionId);
            if (!string.IsNullOrEmpty(live.LoadingSessionId)) liveAgent.Add(live.LoadingSessionId);
        }
        MasterWorkerStore.ReconcileBindings(root, liveLocal, liveAgent);
        var allocated = MasterWorkerStore.ReserveNewSlot(root);
        if (allocated is not null) reserved = true;
        return allocated;
    }

    /// <summary>去除前导空白后以 "/" 开头的文本按斜杠命令处理，不参与主从身份注入。</summary>
    private static bool IsSlashCommandText(string text) =>
        text.TrimStart().StartsWith("/", StringComparison.Ordinal);

    /// <summary>
    /// 首次 / 重注入身份提示：Master 按 .vscode/.wci/worktrees 下现存 dev* 目录数判断变化；
    /// Worker 仅首次发送注入。注入文本拼在用户消息前，会话流原样显示 agent 实际收到的文本。
    /// </summary>
    private string ApplyMasterWorkerInjection(SessionRuntime runtime, string text)
    {
        if (runtime.SlotRole.Length == 0) return text;
        var workspace = runtime.Workspace;
        if (workspace is null) return text;
        var root = MasterWorkerStore.NormalizeRoot(workspace.Cwd);
        if (MasterWorkerStore.IsProbeProtected(root)) return text;
        try
        {
            if (runtime.SlotRole == "master")
            {
                var config = MasterWorkerStore.Load(root);
                if (!config.Enabled) return text;
                var count = MasterWorkerStore.CountDevDirectories(root);
                // 每个 Master 会话的首条用户消息都要注入；数量变化时在当前会话再注入一次。
                var first = MasterWorkerStore.TryMarkFirstPromptInjected(root, runtime.SlotName);
                if (!first && config.MasterContextCount == count) return text;
                MasterWorkerStore.UpdateMasterContextCount(root, count);
                return $"你作为Master管理.vscode/.wci/worktrees下共{count}个工作区\n优先调用worker在worktree完成任务，Master验收后合并到主工作区。\n不要过多替Worker设计实现，只交代目标、约束与验收；优先复用空闲Worker并行派活，尽量少新建会话与worktree。\n\n{text}";
            }
            if (runtime.SlotRole == "worker")
            {
                var config = MasterWorkerStore.Load(root);
                if (!config.Enabled) return text;
                if (!MasterWorkerStore.TryMarkFirstPromptInjected(root, runtime.SlotName)) return text;
                var project = WorkspaceLauncher.DisplayName(root);
                return $"你是Worker在项目{project}的{runtime.SlotName}工作区工作\n\n{text}";
            }
        }
        catch (Exception ex)
        {
            AddLog($"主从工作区提示注入失败：{ex.Message}", "masterworker");
        }
        return text;
    }

    // ─────────────────────────── chatacp-master MCP 工具面 ───────────────────────────

    private async Task<JsonObject> MasterWorkerMcpAsync(WorkspaceState state, string name, JsonObject args,
        string caller, CancellationToken ct)
    {
        if (!string.Equals(caller, McpPolicy.MasterCaller, StringComparison.Ordinal))
            return MasterWorkerError("MASTER_ONLY", "只有主从工作区的 Master 会话可以调用 chatacp-master");
        var root = MasterWorkerStore.NormalizeRoot(state.Cwd);
        if (!MasterWorkerStore.IsEnabled(root) || MasterWorkerStore.IsProbeProtected(root))
            return MasterWorkerError("MASTER_WORKER_DISABLED", "该工作区未启用主从工作区模式");
        try
        {
            return name switch
            {
                "worker_list" => await _ui.InvokeAsync(() => WorkerListJson(state)).ConfigureAwait(false),
                "worker_create" => await _ui.InvokeAsync(() => WorkerCreateAsync(state, args)).ConfigureAwait(false),
                "worker_send" => await WorkerSendAsync(state, args, ct).ConfigureAwait(false),
                "worker_wait" => await WorkerWaitAsync(state, args, ct).ConfigureAwait(false),
                "worker_cancel" => await _ui.InvokeAsync(() => WorkerCancelAsync(state, args)).ConfigureAwait(false),
                "worker_delete" => await _ui.InvokeAsync(() => WorkerDeleteAsync(state, args)).ConfigureAwait(false),
                _ => MasterWorkerError("BAD_ARGUMENT", "chatacp-master 无此工具：" + name),
            };
        }
        catch (Exception ex)
        {
            AddLog($"[masterworker] {name} 失败：{ex.GetType().Name}: {ex.Message}", "masterworker");
            return MasterWorkerError("MASTER_WORKER_FAILED", ex.Message);
        }
    }

    private static JsonObject MasterWorkerError(string code, string message) => new()
    {
        ["ok"] = false,
        ["error"] = code,
        ["message"] = message,
    };

    private static SessionRuntime? FindSlotRuntime(WorkspaceState state, MasterWorkerSlot slot)
    {
        if (!string.IsNullOrEmpty(slot.SessionLocalId))
        {
            var byLocal = state.Sessions.FirstOrDefault(r =>
                string.Equals(r.LocalId, slot.SessionLocalId, StringComparison.Ordinal));
            if (byLocal is not null) return byLocal;
        }
        if (!string.IsNullOrEmpty(slot.SessionAgentId))
        {
            var byAgent = state.Sessions.FirstOrDefault(r =>
                string.Equals(r.SessionId, slot.SessionAgentId, StringComparison.Ordinal) ||
                string.Equals(r.LoadingSessionId, slot.SessionAgentId, StringComparison.Ordinal));
            if (byAgent is not null) return byAgent;
        }
        // 槽位绑定写完之前的极短窗口（或配置文件被外部清空）：按运行时绑定的槽位名找回。
        if (slot.Role == "worker" && slot.Name.Length > 0)
        {
            return state.Sessions.FirstOrDefault(r =>
                r.SlotRole == "worker" && string.Equals(r.SlotName, slot.Name, StringComparison.Ordinal));
        }
        return null;
    }

    private JsonObject WorkerListJson(WorkspaceState state)
    {
        var root = MasterWorkerStore.NormalizeRoot(state.Cwd);
        var config = MasterWorkerStore.Load(root);
        var workers = new JsonArray();
        foreach (var slot in config.Slots)
        {
            var runtime = FindSlotRuntime(state, slot);
            var slotState = runtime is null
                ? (string.IsNullOrEmpty(slot.SessionLocalId) && string.IsNullOrEmpty(slot.SessionAgentId)
                    ? "stopped"
                    : slot.State is "error" ? "error" : "listening")
                : runtime.Reclaimed
                    ? "reclaimed"
                    : runtime.Busy
                        ? "running"
                        : slot.State == "error" || runtime.StatusState == "error" ? "error" : "listening";
            workers.Add((JsonNode)new JsonObject
            {
                ["name"] = slot.Name,
                ["role"] = slot.Role,
                ["directory"] = slot.Directory,
                ["sessionLocalId"] = runtime?.LocalId ?? slot.SessionLocalId,
                ["sessionId"] = runtime?.SessionId ?? slot.SessionAgentId,
                ["title"] = runtime?.TrajectoryTitle ?? "",
                ["state"] = slotState,
                ["busy"] = runtime?.Busy ?? false,
                ["queueDepth"] = runtime?.Queue.Count ?? 0,
                ["lastSummary"] = slot.LastSummary,
                ["lastError"] = slot.LastError,
            });
        }
        return new JsonObject
        {
            ["ok"] = true,
            ["workspace"] = WorkspaceLauncher.DisplayName(root),
            ["count"] = MasterWorkerStore.CountDevDirectories(root),
            ["workers"] = workers,
        };

    }

    private async Task<JsonObject> WorkerCreateAsync(WorkspaceState state, JsonObject args)
    {
        var root = MasterWorkerStore.NormalizeRoot(state.Cwd);
        var slot = MasterWorkerStore.ReserveWorkerSlot(root);
        if (slot is null)
            return MasterWorkerError("MASTER_WORKER_DISABLED", "该工作区未启用主从工作区模式");
        // 新建 Worker 前按 .vscode/.wci/worktree-links.json 检查并刷新槽位目录链接；失败释放槽位，不留半创建状态。
        var links = WorktreeLinks.EnsureWorkerSlot(root, slot);
        if (!links.Ok)
        {
            MasterWorkerStore.ReleaseUnboundSlot(root, slot.Name);
            AddLog($"[masterworker] worker_create 失败：{links.Message}", "masterworker");
            return MasterWorkerError(links.ErrorCode, links.Message);
        }
        // 原话：目录不存在则只创建空目录（不自动 git worktree add / 不检出文件）。
        MasterWorkerStore.EnsureSlotDirectory(root, slot);
        var title = Json.StrOf(args, "title");
        if (string.IsNullOrWhiteSpace(title)) title = $"Worker {slot.Name}";
        var runtime = await CreateSessionRuntimeAsync(null, title, null, null, state, null, slot,
            activate: false, workerLinksPrepared: true).ConfigureAwait(true);
        if (runtime is null)
        {
            MasterWorkerStore.ReleaseUnboundSlot(root, slot.Name);
            return MasterWorkerError("SESSION_CREATE_FAILED", "Worker 会话未创建（额度已满或 agent 启动失败）");
        }
        var prompt = Json.StrOf(args, "prompt");
        if (!string.IsNullOrWhiteSpace(prompt))
        {
            MasterWorkerStore.UpdateSlotState(root, slot.Name, "running");
            _ = ObserveWorkerSendAsync(state, slot.Name, SendTextWithResultAsync(prompt.Trim(), target: runtime));
        }
        return new JsonObject
        {
            ["ok"] = true,
            ["worker"] = slot.Name,
            ["sessionLocalId"] = runtime.LocalId,
            ["sessionId"] = runtime.SessionId,
            ["directory"] = slot.Directory,
            ["state"] = string.IsNullOrWhiteSpace(prompt) ? "listening" : "running",
        };
    }

    private async Task<JsonObject> WorkerSendAsync(WorkspaceState state, JsonObject args, CancellationToken ct)
    {
        var workerRef = Json.StrOf(args, "worker") ?? "";
        var message = Json.StrOf(args, "message") ?? "";
        if (message.Length == 0) return MasterWorkerError("BAD_ARGUMENT", "message 不能为空");
        var wait = Json.BoolOf(args, "wait") ?? false;
        var timeoutMs = Math.Clamp(Json.IntOf(args, "timeoutMs") ?? 60_000, 1, 600_000);
        return await _ui.InvokeAsync(async () =>
        {
            var root = MasterWorkerStore.NormalizeRoot(state.Cwd);
            var slot = MasterWorkerStore.FindWorkerSlotByNameOrSession(root, workerRef);
            if (slot is null) return MasterWorkerError("WORKER_NOT_FOUND", "没有这个 Worker：" + workerRef);
            var runtime = await EnsureWorkerRuntimeAsync(state, slot).ConfigureAwait(true);
            if (runtime is null)
                return MasterWorkerError("WORKER_NOT_FOUND", "Worker 会话不存在或无法恢复：" + slot.Name);
            var wasBusy = runtime.Busy;
            MasterWorkerStore.UpdateSlotState(root, slot.Name, "running");
            var beforeSeq = MasterWorkerCoordinator.For(root).LatestSeqFor(slot.Name);
            if (!wait)
            {
                var sendTask = SendTextWithResultAsync(message, target: runtime);
                _ = ObserveWorkerSendAsync(state, slot.Name, sendTask);
                return new JsonObject
                {
                    ["ok"] = true,
                    ["worker"] = slot.Name,
                    ["delivered"] = true,
                    ["queued"] = wasBusy,
                    ["state"] = wasBusy ? "queued" : "running",
                };
            }
            var dispatch = await SendTextWithResultAsync(message, target: runtime).ConfigureAwait(true);
            if (dispatch is SendDispatchResult.Rejected or SendDispatchResult.RejectedConsumed)
                return MasterWorkerError("SEND_REJECTED", "Worker 未消费消息：" + slot.Name);
            bool noticeSeen;
            if (dispatch == SendDispatchResult.Queued)
            {
                // 忙碌时消息进 Worker 自己的输入队列：等队列清空且不在忙碌，再取落盘的完成通知。
                noticeSeen = await WaitForWorkerQueuedDoneAsync(state, slot, runtime, beforeSeq, timeoutMs).ConfigureAwait(true);
            }
            else
            {
                // SendWithResultAsync 已等到回合结束；完成通知由 UI 回调落盘，给回调一个短暂窗口。
                noticeSeen = await WaitForWorkerNoticeAsync(root, slot.Name, beforeSeq, Math.Min(timeoutMs, 5000))
                    .ConfigureAwait(true);
            }
            var updated = MasterWorkerStore.FindSlotByName(root, slot.Name);
            return new JsonObject
            {
                ["ok"] = true,
                ["worker"] = slot.Name,
                ["delivered"] = true,
                ["queued"] = dispatch == SendDispatchResult.Queued,
                ["timedOut"] = !noticeSeen || MasterWorkerCoordinator.For(root).LatestSeqFor(slot.Name) <= beforeSeq,
                ["state"] = updated?.State ?? "listening",
                ["summary"] = updated?.LastSummary ?? "",
                ["lastError"] = updated?.LastError ?? "",
            };
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Worker 忙碌时发送的消息会进入会话自己的输入队列；等待目标应是「队列清空且不再忙碌」后的完成通知，
    /// 而不是队首正在执行的上一轮通知。
    /// </summary>
    private async Task<bool> WaitForWorkerQueuedDoneAsync(WorkspaceState state, MasterWorkerSlot slot,
        SessionRuntime fallback, long beforeSeq, int timeoutMs)
    {
        var root = MasterWorkerStore.NormalizeRoot(state.Cwd);
        var coordinator = MasterWorkerCoordinator.For(root);
        var deadline = Environment.TickCount64 + Math.Clamp(timeoutMs, 0, 600_000);
        while (Environment.TickCount64 < deadline)
        {
            bool Probe()
            {
                var current = FindSlotRuntime(state, slot) ?? fallback;
                return !current.Busy && current.Queue.Count == 0 && coordinator.LatestSeqFor(slot.Name) > beforeSeq;
            }
            var done = _ui.CheckAccess() ? Probe() : await _ui.InvokeAsync(Probe).ConfigureAwait(true);
            if (done) return true;
            await Task.Delay(100).ConfigureAwait(true);
        }
        return false;
    }

    private static Task<bool> WaitForWorkerNoticeAsync(string root, string worker, long afterSeq, int timeoutMs)
    {
        return Task.Run(async () =>
        {
            var deadline = Environment.TickCount64 + Math.Clamp(timeoutMs, 0, 600_000);
            var coordinator = MasterWorkerCoordinator.For(root);
            while (Environment.TickCount64 < deadline)
            {
                if (coordinator.LatestSeqFor(worker) > afterSeq) return true;
                await Task.Delay(50).ConfigureAwait(false);
            }
            return coordinator.LatestSeqFor(worker) > afterSeq;
        });
    }

    private async Task ObserveWorkerSendAsync(WorkspaceState state, string slotName, Task<SendDispatchResult> send)
    {
        try
        {
            var result = await send.ConfigureAwait(false);
            if (result is SendDispatchResult.Rejected or SendDispatchResult.RejectedConsumed)
            {
                AddLog($"[masterworker] 发送给 {slotName} 未消费（{result}）", "masterworker");
                var root = MasterWorkerStore.NormalizeRoot(state.Cwd);
                MasterWorkerStore.UpdateSlotState(root, slotName, "error", $"发送未消费（{result}）");
            }
        }
        catch (Exception ex)
        {
            AddLog($"[masterworker] 发送给 {slotName} 失败：{ex.Message}", "masterworker");
            var root = MasterWorkerStore.NormalizeRoot(state.Cwd);
            MasterWorkerStore.UpdateSlotState(root, slotName, "error", ex.Message);
        }
    }

    private async Task<SessionRuntime?> EnsureWorkerRuntimeAsync(WorkspaceState state, MasterWorkerSlot slot)
    {
        var root = MasterWorkerStore.NormalizeRoot(state.Cwd);
        // 复用既有 Worker 工作树时按当前配置刷新链接：缺失创建、普通目录转换、错误目标更新；缺配置 / SSH 跳过。
        var refreshed = WorktreeLinks.RefreshExistingWorkerSlot(root, slot);
        if (!refreshed.Ok)
            AddLog($"[masterworker] 刷新已有 Worker 槽位 {slot.Name} 失败：{refreshed.Message}", "masterworker");
        var runtime = FindSlotRuntime(state, slot);
        if (runtime is not null && !runtime.Reclaimed) return runtime;
        if (runtime is not null && runtime.Reclaimed)
        {
            var replaced = await CreateSessionRuntimeAsync(slot.SessionAgentId, runtime.Title, null, runtime,
                state, null, slot, activate: false).ConfigureAwait(true);
            if (replaced is not null) return replaced;
        }
        if (!string.IsNullOrEmpty(slot.SessionAgentId))
        {
            var loaded = await CreateSessionRuntimeAsync(slot.SessionAgentId, null, null, null, state, null, slot,
                activate: false).ConfigureAwait(true);
            if (loaded is not null) return loaded;
        }
        // 槽位仍保留但会话已被关闭（标签关闭 / 历史清理）：用该槽位重建绑定目录的 Worker 会话。
        if (MasterWorkerStore.IsEnabled(root) && MasterWorkerStore.FindSlotByName(root, slot.Name) is { Role: "worker" })
        {
            var fresh = await CreateSessionRuntimeAsync(null, $"Worker {slot.Name}", null, null, state, null, slot,
                activate: false).ConfigureAwait(true);
            if (fresh is not null) return fresh;
        }
        return FindSlotRuntime(state, slot);
    }

    private async Task<JsonObject> WorkerCancelAsync(WorkspaceState state, JsonObject args)
    {
        var root = MasterWorkerStore.NormalizeRoot(state.Cwd);
        var workerRef = Json.StrOf(args, "worker") ?? "";
        var slot = MasterWorkerStore.FindWorkerSlotByNameOrSession(root, workerRef);
        if (slot is null) return MasterWorkerError("WORKER_NOT_FOUND", "没有这个 Worker：" + workerRef);
        var runtime = FindSlotRuntime(state, slot);
        if (runtime is null) return MasterWorkerError("WORKER_NOT_FOUND", "Worker 会话未打开：" + slot.Name);
        var wasBusy = runtime.Busy;
        try
        {
            if (runtime.Session is { } session) await session.CancelAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AddLog($"[masterworker] 取消 {slot.Name} 失败：{ex.Message}", "masterworker");
        }
        if (wasBusy) MasterWorkerStore.UpdateSlotState(root, slot.Name, "listening");
        return new JsonObject
        {
            ["ok"] = true,
            ["worker"] = slot.Name,
            ["cancelled"] = wasBusy,
        };
    }

    private async Task<JsonObject> WorkerDeleteAsync(WorkspaceState state, JsonObject args)
    {
        var root = MasterWorkerStore.NormalizeRoot(state.Cwd);
        var workerRef = Json.StrOf(args, "worker") ?? "";
        var purge = Json.BoolOf(args, "purge") ?? false;
        var slot = MasterWorkerStore.FindWorkerSlotByNameOrSession(root, workerRef);
        if (slot is null) return MasterWorkerError("WORKER_NOT_FOUND", "没有这个 Worker：" + workerRef);
        if (!MasterWorkerStore.TryResolveSafeWorkerDirectory(root, slot, out var dir, out var pathError))
            return MasterWorkerError("UNSAFE_WORKER_DIRECTORY", pathError);
        if (purge && WorkspaceStore.DirectoryExists(dir))
        {
            if (WorkspaceStore.IsRemote)
            {
                if (!MasterWorkerStore.DirectoryIsEmpty(dir))
                    return MasterWorkerError("PURGE_NOT_EMPTY", "目录非空，拒绝 purge：" + slot.Directory);
            }
            else
            {
                // 只清理受管理的 worktree 目录联接（删链接本身）与空目录；含用户数据 / 非托管链接时拒绝。
                var purgePrep = WorktreeLinks.ClearManagedLinksForPurge(root, dir);
                if (!purgePrep.Ok)
                {
                    return purgePrep.NotEmpty
                        ? MasterWorkerError("PURGE_NOT_EMPTY", "目录非空，拒绝 purge：" + slot.Directory)
                        : MasterWorkerError(WorktreeLinksResult.FailedError, purgePrep.Message);
                }
            }
        }
        var runtime = FindSlotRuntime(state, slot);
        var deleteKey = WorkerKey(root, slot.Name);
        _deletingWorkers.Add(deleteKey);
        try
        {
            if (runtime is not null && state.Sessions.Contains(runtime))
            {
                await CloseSessionTabAsync(new SessionTabRow(runtime.LocalId, runtime.TrajectoryTitle))
                    .ConfigureAwait(true);
            }
            MasterWorkerStore.ReleaseSession(root, slot.SessionLocalId, slot.SessionAgentId);
            MasterWorkerStore.RemoveWorkerSlot(root, slot.Name);
        }
        finally
        {
            _deletingWorkers.Remove(deleteKey);
        }
        // 删除 Worker 会话本身（含磁盘历史）；未打开的会话也要删，避免历史里残留幽灵 Worker。
        if (!string.IsNullOrEmpty(slot.SessionAgentId))
        {
            try
            {
                var disk = SessionDiscovery.FindSession(slot.SessionAgentId, root);
                var ok = Services.RemoteSessions.Delete(slot.SessionAgentId, disk?.Cwd ?? dir);
                AddLog(ok
                    ? $"[masterworker] 已删除会话 {slot.SessionAgentId}（{slot.Name}）"
                    : $"[masterworker] 会话删除未命中 {slot.SessionAgentId}（{slot.Name}）", "masterworker");
            }
            catch (Exception ex)
            {
                AddLog($"[masterworker] 删除会话失败 {slot.SessionAgentId}：{ex.Message}", "masterworker");
            }
        }
        var removedDir = purge && await TryRemoveEmptySlotDirectoryAsync(dir, slot.Directory, root).ConfigureAwait(true);
        _ = RefreshSessionsAsync();
        return new JsonObject
        {
            ["ok"] = true,
            ["worker"] = slot.Name,
            ["deleted"] = true,
            ["directoryRemoved"] = removedDir,
        };
    }

    /// <summary>
    /// purge 收尾：关闭会话后子进程可能还短暂持有目录句柄，Windows 上会拒绝删除空目录。
    /// 有界重试删除，每次删除前都重新确认目录为空；非空 / 删除失败都写日志并返回 false。
    /// </summary>
    private async Task<bool> TryRemoveEmptySlotDirectoryAsync(string dir, string relative, string root)
    {
        var deadline = Environment.TickCount64 + 4000;
        Exception? lastError = null;
        while (true)
        {
            if (!WorkspaceStore.DirectoryExists(dir)) return false;
            if (!MasterWorkerStore.IsSafeWorkerDirectory(root, dir, out var unsafeError))
            {
                AddLog($"[masterworker] 拒绝删除不安全目录 {relative}：{unsafeError}", "masterworker");
                return false;
            }
            if (!MasterWorkerStore.DirectoryIsEmpty(dir))
            {
                AddLog($"[masterworker] 目录非空，保留 {relative}", "masterworker");
                return false;
            }
            try
            {
                WorkspaceStore.Delete(dir);
                if (!WorkspaceStore.DirectoryExists(dir)) return true;
            }
            catch (Exception ex)
            {
                lastError = ex;
            }
            if (Environment.TickCount64 >= deadline) break;
            await Task.Delay(100).ConfigureAwait(true);
        }
        AddLog($"[masterworker] 删除目录失败 {relative}：{lastError?.Message ?? "目录仍存在"}", "masterworker");
        return false;
    }

    private async Task<JsonObject> WorkerWaitAsync(WorkspaceState state, JsonObject args, CancellationToken ct)
    {
        var root = MasterWorkerStore.NormalizeRoot(state.Cwd);
        var workerRef = Json.StrOf(args, "worker");
        var timeoutMs = Math.Clamp(Json.IntOf(args, "timeoutMs") ?? 60_000, 0, 600_000);
        Func<WorkerNotice, bool>? match = null;
        if (!string.IsNullOrWhiteSpace(workerRef))
        {
            var slot = MasterWorkerStore.FindWorkerSlotByNameOrSession(root, workerRef);
            if (slot is null) return MasterWorkerError("WORKER_NOT_FOUND", "没有这个 Worker：" + workerRef);
            match = n => string.Equals(n.Worker, slot.Name, StringComparison.Ordinal);
        }
        var coordinator = MasterWorkerCoordinator.For(root);
        if (WorkerWaitImmediate)
        {
            // 默认立即返回：不等待、不轮询；已有未读通知立即取一条（消费一次），否则直接说明未阻塞。
            // 宿主注入始终走 pending/ack，与本游标及本开关互不影响。
            var ready = await coordinator.WaitAsync(match, 0, ct).ConfigureAwait(false);
            if (ready is not null) return ready.ToJson();
            return new JsonObject { ["ok"] = false, ["timeout"] = true, ["immediate"] = true };
        }
        var notice = await coordinator.WaitAsync(match, timeoutMs, ct).ConfigureAwait(false);
        if (notice is null) return new JsonObject { ["ok"] = false, ["timeout"] = true };
        return notice.ToJson();
    }

    // ─────────────────────────── Worker 回合结束 → 通知 Master / 用户 ───────────────────────────

    private void OnMasterWorkerTurnEnded(SessionRuntime runtime, TurnEndedInfo info)
    {
        if (runtime.SlotRole != "worker" || runtime.Workspace is null) return;
        var state = runtime.Workspace;
        // 已被原地替换 / 关闭的旧会话迟到收尾：不写槽位状态，也不给新会话补通知。
        if (!state.Sessions.Contains(runtime)) return;
        var root = MasterWorkerStore.NormalizeRoot(state.Cwd);
        if (MasterWorkerStore.IsProbeProtected(root) || !MasterWorkerStore.IsEnabled(root)) return;
        if (_deletingWorkers.Contains(WorkerKey(root, runtime.SlotName))) return;
        if (MasterWorkerStore.FindSlotByName(root, runtime.SlotName) is not { Role: "worker" }) return;
        var status = info.Kind switch
        {
            TurnOutcomeKind.Cancelled => "cancelled",
            TurnOutcomeKind.Failed => "failed",
            _ => "completed",
        };
        var summary = runtime.AssistantRow?.Text is { Length: > 0 } liveText && liveText.Length > 0
            ? liveText
            : runtime.TurnFinalText.Length > 0
                ? runtime.TurnFinalText
                : runtime.TurnAssistantText.Length > 0
                    ? runtime.TurnAssistantText
                    : runtime.TurnAssistant.ToString();
        if (string.IsNullOrWhiteSpace(summary)) summary = "(无文本输出)";
        var shortSummary = summary.Length > 600 ? summary[..600] + "…" : summary;
        var error = info.Error ?? "";
        var slotName = runtime.SlotName;
        var localId = runtime.LocalId;
        var sessionId = runtime.SessionId;
        var workerDirectory = runtime.BoundDirectory.Length > 0 ? runtime.BoundDirectory : runtime.ExecutionCwd;
        var workspaceName = WorkspaceLauncher.DisplayName(root);
        // 变更证据在后台采集（有界预算，失败 / 非 git 优雅降级），不阻塞 UI 线程。
        _ = CompleteMasterWorkerTurnAsync(state, root, slotName, localId, sessionId, workerDirectory,
            workspaceName, status, shortSummary, error);
    }

    private async Task CompleteMasterWorkerTurnAsync(WorkspaceState state, string root, string slotName,
        string localId, string sessionId, string workerDirectory, string workspaceName, string status,
        string shortSummary, string error)
    {
        WorkerEvidence evidence;
        try
        {
            evidence = await WorkerEvidenceCollector.CaptureAsync(root, workspaceName, workerDirectory, slotName)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            evidence = new WorkerEvidence
            {
                Workspace = workspaceName,
                Error = "git evidence failed: " + ex.GetType().Name,
            };
        }
        try
        {
            await _ui.InvokeAsync(() =>
            {
                if (MasterWorkerStore.IsProbeProtected(root) || !MasterWorkerStore.IsEnabled(root)) return;
                if (_deletingWorkers.Contains(WorkerKey(root, slotName))) return;
                if (MasterWorkerStore.FindSlotByName(root, slotName) is not { Role: "worker" }) return;
                // 槽位已被原地替换的新会话接续：旧会话的迟到收尾不得覆盖新绑定。
                if (!state.Sessions.Any(r => r.SlotRole == "worker" &&
                        string.Equals(r.SlotName, slotName, StringComparison.Ordinal) &&
                        string.Equals(r.SessionId, sessionId, StringComparison.Ordinal) &&
                        r.Session?.IsAlive == true))
                    return;
                MasterWorkerStore.UpdateSlotState(root, slotName,
                    status == "failed" ? "error" : "listening", error, shortSummary, updateSummary: true);
                var notice = MasterWorkerCoordinator.For(root).Enqueue(new WorkerNotice
                {
                    Worker = slotName,
                    SessionLocalId = localId,
                    SessionAgentId = sessionId,
                    Status = status,
                    Ok = status == "completed",
                    Summary = shortSummary,
                    Error = error,
                    FinishedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    Evidence = evidence,
                });
                RefreshSessionTabsFor(state);
                ShowToast($"Worker {notice.Worker} {status}: {ShortNoticeText(shortSummary)}");
                AddLog($"[masterworker] Worker {notice.Worker} 回合结束（{status}）", "masterworker");
                _ = DeliverPendingNoticesToMasterAsync(state);
                _ = NotifyWorkerCompletionToUserAsync(notice, state);
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AddLog($"[masterworker] 补全 Worker 完成通知失败：{ex.Message}", "masterworker");
        }
    }

    private static string ShortNoticeText(string text)
    {
        var line = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return line.Length > 80 ? line[..80] + "…" : line;
    }

    private static string BuildMasterNoticeText(WorkerNotice notice)
    {
        var sb = new StringBuilder();
        sb.Append("[Worker ").Append(notice.Worker).Append(" ").Append(notice.Status).Append("]\n");
        sb.Append("状态: ").Append(notice.Status).Append('\n');
        if (!string.IsNullOrWhiteSpace(notice.Summary))
            sb.Append("摘要: ").Append(notice.Summary.Trim()).Append('\n');
        if (!string.IsNullOrWhiteSpace(notice.Error))
            sb.Append("错误: ").Append(notice.Error.Trim()).Append('\n');
        AppendWorkerEvidence(sb, notice.Evidence);
        sb.Append("验收提示: ").Append(WorkerNotice.AcceptanceHintFor(notice.Status)).Append('\n');
        return sb.ToString().TrimEnd();
    }

    private static void AppendWorkerEvidence(StringBuilder sb, WorkerEvidence? evidence)
    {
        if (evidence is null) return;
        if (!evidence.Available)
        {
            sb.Append("变更证据: 不可用");
            if (!string.IsNullOrWhiteSpace(evidence.Error))
                sb.Append("（").Append(evidence.Error.Replace('\r', ' ').Replace('\n', ' ').Trim()).Append("）");
            sb.Append('\n');
            return;
        }
        sb.Append("变更证据:\n");
        sb.Append("  工作区: ").Append(evidence.Workspace);
        if (!string.IsNullOrWhiteSpace(evidence.Directory))
            sb.Append("（").Append(evidence.Directory).Append("）");
        sb.Append('\n');
        sb.Append("  分支: ").Append(string.IsNullOrWhiteSpace(evidence.Branch) ? "(未知)" : evidence.Branch);
        if (!string.IsNullOrWhiteSpace(evidence.Head)) sb.Append(" · HEAD: ").Append(evidence.Head);
        if (!string.IsNullOrWhiteSpace(evidence.LastCommit))
            sb.Append(" · 最近提交: ").Append(evidence.LastCommit);
        sb.Append('\n');
        if (evidence.Dirty)
        {
            sb.Append("  未提交变更: ");
            sb.Append(string.IsNullOrWhiteSpace(evidence.DiffStat)
                ? $"{evidence.Files.Count} 个文件有变更"
                : evidence.DiffStat);
            sb.Append('\n');
            AppendEvidenceFiles(sb, evidence.Files, 10);
        }
        else
        {
            sb.Append("  未提交变更: 无\n");
        }
        if (evidence.LastCommitFiles.Count > 0)
        {
            sb.Append("  最近提交变更: ");
            sb.Append(string.IsNullOrWhiteSpace(evidence.LastCommitDiffStat)
                ? $"{evidence.LastCommitFiles.Count} 个文件有变更"
                : evidence.LastCommitDiffStat);
            sb.Append('\n');
            AppendEvidenceFiles(sb, evidence.LastCommitFiles, 10);
        }
    }

    private static void AppendEvidenceFiles(StringBuilder sb, IReadOnlyList<WorkerEvidenceFile> files, int limit)
    {
        if (files.Count == 0) return;
        var take = Math.Min(files.Count, limit);
        for (var i = 0; i < take; i++)
        {
            var file = files[i];
            sb.Append("    - ");
            if (!string.IsNullOrWhiteSpace(file.Status)) sb.Append(file.Status).Append(' ');
            sb.Append(file.Path);
            if (file.Binary) sb.Append(" (binary)");
            else if (file.Added > 0 || file.Deleted > 0)
                sb.Append(" (+").Append(file.Added).Append(" -").Append(file.Deleted).Append(')');
            sb.Append('\n');
        }
        if (files.Count > take)
            sb.Append("    … 另有 ").Append(files.Count - take).Append(" 个文件\n");
    }

    /// <summary>
    /// 把 pending 完成通知注入 Master 会话（宿主消息、可见、不占真实用户回合号）。
    /// 串行投递：只在 Master 空闲且输入队列已排空时发送并等本轮结束再取下一条；
    /// Master 忙碌 / 重连 / 仍有排队消息时保留 pending 不 ack，等回合结束或队列排空后重试；
    /// 只有真正发送成功（Sent）才推进 ack，Master 中途关闭或被拒绝时通知留在收件箱，下次 Master 建立后补投。
    /// </summary>
    private async Task DeliverPendingNoticesToMasterAsync(WorkspaceState state)
    {
        SemaphoreSlim? gate = null;
        try
        {
            var root = MasterWorkerStore.NormalizeRoot(state.Cwd);
            if (MasterWorkerStore.IsProbeProtected(root) || !MasterWorkerStore.IsEnabled(root)) return;
            gate = _masterNoticeDeliveryGates.GetOrAdd(root, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync().ConfigureAwait(true);
            try
            {
                while (true)
                {
                    var pending = MasterWorkerCoordinator.For(root).PeekPending();
                    if (pending.Count == 0) return;
                    var notice = pending[0];
                    var master = state.Sessions.FirstOrDefault(r => r.SlotRole == "master");
                    if (master is null) return; // Master 不存在：通知留在收件箱，等 Master 建好再投递
                    if (master.Reclaimed)
                    {
                        var slot = MasterWorkerStore.FindSlotByName(root, MasterWorkerStore.MasterName);
                        if (slot is null) return;
                        var replaced = await CreateSessionRuntimeAsync(slot.SessionAgentId, master.Title, null, master,
                            state, null, slot, activate: false).ConfigureAwait(true);
                        if (replaced is null) return;
                        master = replaced;
                    }
                    var text = BuildMasterNoticeText(notice);
                    var ready = false;
                    var result = SendDispatchResult.Rejected;
                    await _ui.InvokeAsync(async () =>
                    {
                        // 检查与开回合在 UI 线程一次完成：Master 忙碌 / 会话重连 / 仍有排队消息时
                        // 保留 pending 不入队（入队即 ack 会在 Master 被关闭时丢通知），稍后重试。
                        if (!state.Sessions.Contains(master) || master.Busy || master.Queue.Count > 0 ||
                            master.Session is { IsRecovering: true })
                            return;
                        ready = true;
                        result = await SendTextWithResultAsync(text, target: master, revisionEligible: false)
                            .ConfigureAwait(true);
                    }).ConfigureAwait(true);
                    if (!ready || result == SendDispatchResult.Queued) return;
                    if (result is SendDispatchResult.Rejected or SendDispatchResult.RejectedConsumed)
                    {
                        AddLog($"[masterworker] 通知 Master 未消费（{result}），保留待投递：{notice.Worker}#{notice.Seq}",
                            "masterworker");
                        return;
                    }
                    MasterWorkerCoordinator.For(root).AckUpTo(notice.Seq);
                }
            }
            finally
            {
                gate.Release();
            }
        }
        catch (Exception ex)
        {
            AddLog($"[masterworker] 通知 Master 失败：{ex.Message}", "masterworker");
        }
    }

    private async Task NotifyWorkerCompletionToUserAsync(WorkerNotice notice, WorkspaceState state)
    {
        try
        {
            if (!FeishuChannelStore.List().Any(c => c.Enabled)) return;
            var workspaceName = WorkspaceLauncher.DisplayName(MasterWorkerStore.NormalizeRoot(state.Cwd));
            var status = notice.Status == "failed"
                ? FeishuCardStatus.Failed
                : notice.Status == "cancelled" ? FeishuCardStatus.Info : FeishuCardStatus.Passed;
            var body = BuildMasterNoticeText(notice);
            var result = await FeishuCard.SendAsync(new FeishuCardOptions(
                    "master-worker", status, body,
                    Meta: [workspaceName, notice.Worker],
                    Title: $"Coax Worker · {notice.Worker} · {notice.Status}"),
                [FeishuCard.AllChannels]).ConfigureAwait(false);
            if (!result.Ok)
                AddLog($"[masterworker] 飞书通知未送达：{result.Error}", "masterworker");
        }
        catch (Exception ex)
        {
            AddLog($"[masterworker] 完成通知异常：{ex.Message}", "masterworker");
        }
    }
#if COAX_PROBE
    // ─────────────────────────── 探针入口（仅 COAX_PROBE） ───────────────────────────

    internal static string ProbeBuildMasterNoticeText(WorkerNotice notice) => BuildMasterNoticeText(notice);

    internal string ProbeSessionAgentText(string cwd, string localId) =>
        ProbeWorkspaceAt(cwd)?.Sessions.FirstOrDefault(r => r.LocalId == localId)?.ProbeLastAgentText ?? "";

    internal string ProbeSessionTitleOf(string cwd, string localId) =>
        ProbeWorkspaceAt(cwd)?.Sessions.FirstOrDefault(r => r.LocalId == localId)?.TrajectoryTitle ?? "";

    internal string ProbeMcpStateOf(string cwd)
    {
        var runtime = ProbeWorkspaceAt(cwd)?.Runtime;
        if (runtime is null) return "<no-runtime>";
        return $"running={runtime.Mcp.Running} http={runtime.Mcp.HttpListening} url='{runtime.Mcp.Url}' " +
               $"summary='{McpSessionSummary}'";
    }

    internal IReadOnlyList<(string Kind, string Text)> ProbeRowsOf(string cwd, string localId)
    {
        var runtime = ProbeWorkspaceAt(cwd)?.Sessions.FirstOrDefault(r => r.LocalId == localId);
        if (runtime is null) return [];
        var list = new List<(string, string)>();
        foreach (var row in runtime.Rows)
        {
            switch (row)
            {
                case UserRow user: list.Add(("user", user.Text ?? "")); break;
                case AssistantRow assistant: list.Add(("assistant", assistant.Text ?? "")); break;
                case ErrorRow error: list.Add(("error", error.Text ?? "")); break;
                case SystemRow system: list.Add(("system", system.Text ?? "")); break;
            }
        }
        return list;
    }

    internal string ProbeSessionSlotInfo(string cwd, string localId)
    {
        var runtime = ProbeWorkspaceAt(cwd)?.Sessions.FirstOrDefault(r => r.LocalId == localId);
        if (runtime is null) return "<missing>";
        return $"role={runtime.SlotRole} slot={runtime.SlotName} bound={runtime.BoundDirectory} " +
               $"exec={runtime.ExecutionCwd} sessionCwd={runtime.Session?.Cwd} " +
               $"busy={runtime.Busy} state={runtime.StatusState} prompt='{runtime.LastPrompt}'";
    }

    internal string ProbeSessionLastPrompt(string cwd, string localId) =>
        ProbeWorkspaceAt(cwd)?.Sessions.FirstOrDefault(r => r.LocalId == localId)?.LastPrompt ?? "";

    internal string ProbeSessionStatusOf(string cwd, string localId)
    {
        var runtime = ProbeWorkspaceAt(cwd)?.Sessions.FirstOrDefault(r => r.LocalId == localId);
        return runtime is null ? "<missing>" : $"{runtime.StatusState}|{runtime.Busy}|{runtime.Reclaimed}";
    }

    internal string ProbeSlotBadgeOf(string localId) =>
        SessionTabs.FirstOrDefault(t => t.LocalId == localId)?.SlotBadge ?? "";

    internal string ProbeTabStatusOf(string localId) =>
        SessionTabs.FirstOrDefault(t => t.LocalId == localId)?.Status ?? "";

    internal async Task<(int Status, string? Body)> ProbeMcpCallAsync(string cwd, string path, string caller,
        string body)
    {
        var runtime = ProbeWorkspaceAt(cwd)?.Runtime;
        if (runtime is null) return (-1, "NO_RUNTIME");
        var token = runtime.Mcp.TokenFor(caller);
        return await runtime.Mcp.HandleForProbeAsync(path, token, body).ConfigureAwait(false);
    }

    internal async Task<(int Status, string? Body)> ProbeMcpCallWithTokenAsync(string cwd, string path,
        string token, string body)
    {
        var runtime = ProbeWorkspaceAt(cwd)?.Runtime;
        if (runtime is null) return (-1, "NO_RUNTIME");
        return await runtime.Mcp.HandleForProbeAsync(path, token, body).ConfigureAwait(false);
    }

    /// <summary>探针：走真实 loopback HTTP（Coax.AcpHost 中继 → 命名管道 → 桌面），与 agent 客户端同路径。</summary>
    internal async Task<(int Status, string? Body)> ProbeMcpHttpAsync(string cwd, string path, string bearer,
        string body, string? sessionId = null)
    {
        var runtime = ProbeWorkspaceAt(cwd)?.Runtime;
        if (runtime is null || string.IsNullOrEmpty(runtime.Mcp.Url)) return (-1, "NO_RUNTIME");
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        using var request = new HttpRequestMessage(HttpMethod.Post, runtime.Mcp.Url + path);
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + bearer);
        request.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
        if (!string.IsNullOrEmpty(sessionId))
            request.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessionId);
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await client.SendAsync(request).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        return ((int)response.StatusCode, text);
    }

    internal IReadOnlyList<(string Name, string Bearer)> ProbeMcpServersOf(string cwd, string role)
    {
        var state = ProbeWorkspaceAt(cwd);
        if (state is null) return [];
        var list = new List<(string, string)>();
        foreach (var server in BuildSessionMcpServers(state, role))
        {
            var name = Json.StrOf(server, "name") ?? "";
            var bearer = "";
            if (server["headers"] is JsonArray headers)
            {
                foreach (var header in headers)
                {
                    if (header is JsonObject h && Json.StrOf(h, "name") == "Authorization")
                    {
                        bearer = (Json.StrOf(h, "value") ?? "").Replace("Bearer ", "", StringComparison.Ordinal);
                        break;
                    }
                }
            }
            list.Add((name, bearer));
        }
        return list;
    }

    internal string ProbeLogsContaining(string needle, int take = 5)
    {
        var matches = Diagnostics
            .Where(r => r.Text.Contains(needle, StringComparison.Ordinal))
            .Select(r => r.Text)
            .Take(take)
            .ToList();
        return string.Join(" | ", matches);
    }

    internal IReadOnlyList<string> ProbeToastTexts() => Toasts.Select(t => t.Text).ToList();

    internal int ProbeUserTurnSeq(string cwd, string localId) =>
        ProbeWorkspaceAt(cwd)?.Sessions.FirstOrDefault(r => r.LocalId == localId)?.Controller?.UserTurnSeq ?? -1;

    internal async Task<string> ProbeWaitSessionByAgentIdAsync(string cwd, string agentSessionId, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + Math.Max(0, timeoutMs);
        while (Environment.TickCount64 < deadline)
        {
            var localId = await _ui.InvokeAsync(() =>
                ProbeWorkspaceAt(cwd)?.Sessions
                    .FirstOrDefault(r => r.SessionId == agentSessionId || r.LoadingSessionId == agentSessionId)
                    ?.LocalId ?? "");
            if (localId.Length > 0)
            {
                await ProbeWaitSessionReadyInAsync(cwd, localId, Math.Max(1000, timeoutMs)).ConfigureAwait(true);
                return localId;
            }
            await Task.Delay(100).ConfigureAwait(false);
        }
        return "";
    }

    internal Task ProbeWaitSessionIdleInAsync(string cwd, string localId, int timeoutMs) =>
        ProbeWaitTurnIdleInAsync(cwd, localId, timeoutMs);
#endif
}
