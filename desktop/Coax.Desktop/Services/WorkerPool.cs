using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core;
using ChatACP.WorkerServer.Core.Workers;
using Coax.Acp;

namespace Coax.Desktop.Services;

/// <summary>worker 池选项（对齐 agents.json 的 workers 块，§4.7）。</summary>
public sealed class WorkerPoolOptions
{
    public required string Cwd { get; init; }

    /// <summary>workspaceId：本桌面版单工作区，默认 <c>coax-primary</c>。</summary>
    public string WorkspaceId { get; init; } = "coax-primary";

    public string AgentName { get; init; } = "grok";

    /// <summary>agent 可执行文件（null = 真实 grok；--mock 时为 Coax.MockAgent）。</summary>
    public string? ExecutablePath { get; init; }

    public bool AlwaysApprove { get; init; } = true;

    /// <summary>agents.json workers.maxWorkers（0 = 不限）。</summary>
    public int MaxWorkers { get; init; }

    public bool Enabled { get; init; } = true;

    /// <summary>agents.json workers.allowWorkerSpawn（worker 是否可再派 worker）。</summary>
    public bool AllowWorkerSpawn { get; init; }

    /// <summary>agents.json workers.injectMcpToWorkers：false | readonly | full。</summary>
    public string InjectMcpToWorkers { get; init; } = "readonly";

    /// <summary>按角色产出 MCP 端点（role = primary | worker-readonly | worker-full；null = 不注入）。</summary>
    public Func<string, IReadOnlyList<JsonObject>>? McpServers { get; init; }
}

/// <summary>
/// worker 池（plan §4.7 的桌面版落地）：每个 worker 一个 agent 进程 + 一个 ACP 会话，
/// 复用 Core 的 <see cref="WorkerDuty"/>（职责预设与写门闩）、
/// <see cref="WorkerSlotStatus"/> / <see cref="WorkerCompletionNotice"/> / <see cref="NotifyInbox"/>
/// 与 Model 层 DTO，形态与 ChatACP 的 worker 池一致。
///
/// 完成通知双通道：
/// <list type="bullet">
/// <item>HTTP 长轮询：MCP <c>workers</c> 工具的 <c>action=wait</c>（见 McpToolSurface）。</item>
/// <item>文件通道：<c>&lt;cwd&gt;/.wci/host/worker-notifications.jsonl</c>，等价 ChatACP 的
/// <c>chatacp-worker-cli notify wait</c>，供外部 CLI 消费。</item>
/// </list>
/// 通知语义（primary / next / none）与 Next 链（designer → developer → reviewer → primary）复用 Core 实现。
/// </summary>
public sealed class WorkerPool : IAsyncDisposable
{
    private sealed class Slot
    {
        public string Id = "";
        public string Duty = WorkerDutyId.Designer;
        public string Label = "";
        public string Status = WorkerSlotStatus.Starting;
        public bool Busy;
        public string? LastError;
        public string? ModelId;
        public string? SessionId;

        /// <summary>当前焦点会话的本地 id（nx 的 session-tab active）。</summary>
        public string ActiveLocalId = "";
        public GrokSession? Session;
        public string NotifyMode = WorkerNotifyMode.Primary;
        public int AutoContinues;
        public long LastActiveAt;
        public int Pid;
        public readonly List<WorkerMessageRecord> Messages = [];
        /// <summary>按会话本地 id 分开的 transcript（右栏 worker 视图只看焦点会话）。</summary>
        public readonly Dictionary<string, List<WorkerMessageRecord>> MessagesBySession = new(StringComparer.Ordinal);
        public readonly List<WorkerSessionInfo> Sessions = [];
        public readonly List<WorkerWriteRecord> WrittenFiles = [];
        public readonly SemaphoreSlim Gate = new(1, 1);
    }

    private readonly WorkerPoolOptions _options;
    private readonly Action<string>? _log;
    private readonly string _sessionLocalId = "s1";
    private readonly ConcurrentDictionary<string, Slot> _slots = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SubagentSpectatorUi> _spectators = new(StringComparer.Ordinal);
    private int _seq;
    private bool _disposed;

    public WorkerPool(WorkerPoolOptions options, Action<string>? log = null)
    {
        _options = options;
        _log = log;
        Inbox = new NotifyInbox(
            queueLimit: 100,
            persist: true,
            // 返回工作区根目录：NotifyInbox 自己会再拼 <root>/.wci/host（多拼一层会落成 .wci/host/.wci/host）。
            persistDirForWorkspace: _ => options.Cwd);
    }

    public string WorkspaceId => _options.WorkspaceId;

    /// <summary>完成通知队列（HTTP 长轮询与文件通道共用）。</summary>
    public INotifyInbox Inbox { get; }

    /// <summary>worker 状态变化（面板刷新用）。</summary>
    public event Action<string>? Changed;

    /// <summary>worker 会话的报文抓取（workerId, direction, rawJson）：Inspector 的 worker 通道用（§4.13）。</summary>
    public event Action<string, string, string>? Wire;

    /// <summary>一次 worker 回合完成（父代理据此注入回 primary）。</summary>
    public event Action<WorkerCompletionNotice>? Completed;

    public static IReadOnlyList<WorkerDutyInfo> Duties => WorkerDuty.ListDutyPresets();

    public bool Enabled => _options.Enabled;

    public int Count => _slots.Count;

    // ───────────────────────────── 查询面 ─────────────────────────────

    public IReadOnlyList<WorkerListItem> List() =>
        _slots.Values.OrderBy(s => s.Id, StringComparer.Ordinal).Select(ToListItem).ToList();

    /// <summary>带 messages 的快照（面板/旁观视图读取）。</summary>
    public WorkerUiEntry? Snapshot(string workerId)
    {
        if (!_slots.TryGetValue(workerId, out var slot)) return null;
        var item = ToListItem(slot);
        return new WorkerUiEntry
        {
            WorkerId = item.WorkerId,
            WorkspaceId = item.WorkspaceId,
            Label = item.Label,
            AgentName = item.AgentName,
            Duty = item.Duty,
            Role = item.Role,
            CanWrite = item.CanWrite,
            Status = item.Status,
            Busy = item.Busy,
            LastActiveAt = item.LastActiveAt,
            SessionCount = item.SessionCount,
            ActiveLocalId = item.ActiveLocalId,
            ActiveSessionId = item.ActiveSessionId,
            Cwd = item.Cwd,
            ModelId = item.ModelId,
            Pid = item.Pid,
            Sessions = [.. slot.Sessions],
            Messages = [.. slot.Messages],
            MessagesRevision = slot.Messages.Count,
            LastError = slot.LastError,
        };
    }

    /// <summary>worker 会话上报的可用模型（nx `.ch-select` 的选项源；未上报时为空）。</summary>
    public IReadOnlyList<GrokModelInfo> Models(string workerId)
    {
        var slot = Require(workerId);
        lock (slot) return slot.Session?.Models is { Count: > 0 } models ? [.. models] : [];
    }

    /// <summary>焦点会话当前使用的模型 id（用于下拉的选中项）。</summary>
    public string? ActiveSessionModelId(string? workerId)
    {
        if (string.IsNullOrEmpty(workerId) || !_slots.TryGetValue(workerId, out var slot)) return null;
        lock (slot) return slot.Session?.CurrentModelId ?? slot.ModelId;
    }

    /// <summary>某个会话的 transcript 快照（localId 为空时取焦点会话）。</summary>
    public List<WorkerMessageRecord> Messages(string workerId, string? localId = null)
    {
        var slot = Require(workerId);
        lock (slot)
        {
            var key = localId is { Length: > 0 } ? localId : slot.ActiveLocalId;
            return slot.MessagesBySession.TryGetValue(key, out var list) ? [.. list] : [];
        }
    }

    /// <summary>把一条记录同时写进聚合列表与它所属会话的列表。</summary>
    private static void AddMessage(Slot slot, string? localId, WorkerMessageRecord record)
    {
        // 无会话（理论上的空 worker）时 SessionMessages 直接返回聚合列表，此时只加一次。
        var list = SessionMessages(slot, localId);
        slot.Messages.Add(record);
        if (!ReferenceEquals(list, slot.Messages)) list.Add(record);
    }

    /// <summary>取某个会话的记录列表；焦点会话按 <see cref="Slot.ActiveLocalId"/> 解析。</summary>
    private static List<WorkerMessageRecord> SessionMessages(Slot slot, string? localId)
    {
        var key = localId is { Length: > 0 } ? localId : slot.ActiveLocalId;
        if (key.Length == 0) return slot.Messages;
        if (!slot.MessagesBySession.TryGetValue(key, out var list))
            slot.MessagesBySession[key] = list = [];
        return list;
    }

    /// <summary>旁观视图：worker 当前回合的只读镜像。</summary>
    public IReadOnlyList<SubagentSpectatorUi> Spectators() =>
        _spectators.Values.OrderBy(s => s.StartedAt).ToList();

    // ───────────────────────────── 生命周期 ─────────────────────────────

    /// <summary>创建（或按 duty 复用）一个 worker。forceNew=true 时总是新建。</summary>
    public async Task<WorkerListItem> CreateAsync(
        string duty, string? label = null, string? modelId = null, bool forceNew = false,
        CancellationToken ct = default)
    {
        if (!_options.Enabled) throw new InvalidOperationException("workers 已在配置中关闭（workers.enabled=false）");
        duty = WorkerDuty.ResolveDuty(duty);

        if (!forceNew)
        {
            var reusable = _slots.Values.FirstOrDefault(s =>
                s.Duty == duty && !s.Busy && s.Status is WorkerSlotStatus.Idle or WorkerSlotStatus.Starting);
            if (reusable is not null) return ToListItem(reusable);
        }

        if (_options.MaxWorkers > 0 && _slots.Count >= _options.MaxWorkers)
            throw new InvalidOperationException($"worker 数已达上限 maxWorkers={_options.MaxWorkers}");

        var preset = WorkerDuty.GetPreset(duty);
        var id = "w" + Interlocked.Increment(ref _seq).ToString("D3");
        var slot = new Slot
        {
            Id = id,
            Duty = duty,
            Label = label ?? $"{preset.LabelZh}-{id}",
            ModelId = modelId,
        };
        slot.Sessions.Add(new WorkerSessionInfo
        {
            LocalId = _sessionLocalId,
            Status = WorkerSlotStatus.Starting,
            NotifyMode = slot.NotifyMode,
        });
        slot.ActiveLocalId = _sessionLocalId;
        _slots[id] = slot;
        Changed?.Invoke(id);

        try
        {
            var session = new GrokSession(new GrokSessionOptions
            {
                Cwd = _options.Cwd,
                ExecutablePath = _options.ExecutablePath,
                Model = modelId,
                AlwaysApprove = _options.AlwaysApprove,
                // worker 的写身份：duty 门闩在 Core WritePipeline 内执行（designer/reviewer 只读）。
                FsRole = "worker",
                FsDuty = duty,
                ClientName = "coax-worker",
                Log = message => _log?.Invoke($"[{id}] {message}"),
                ExtraEnv = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["CHATACP_WORKER_ID"] = id,
                    ["CHATACP_DUTY"] = duty,
                },
            });
            Hook(id, slot, session);
            await session.StartAsync(ct).ConfigureAwait(false);

            var role = _options.AllowWorkerSpawn && _options.InjectMcpToWorkers == "full"
                ? "worker-full"
                : "worker-readonly";
            var servers = _options.InjectMcpToWorkers == "false"
                ? null
                : _options.McpServers?.Invoke(role);
            var created = await session.NewSessionAsync(servers, ct).ConfigureAwait(false);

            lock (slot)
            {
                slot.Session = session;
                slot.SessionId = created.SessionId;
                slot.Status = WorkerSlotStatus.Idle;
                slot.Pid = session.ProcessId ?? 0;
                slot.LastActiveAt = Now();
                slot.Sessions[0].SessionId = created.SessionId;
                slot.Sessions[0].Status = WorkerSlotStatus.Idle;
            }

            _log?.Invoke($"worker {id} 就绪 duty={duty} pid={slot.Pid} session={created.SessionId}");
        }
        catch (Exception ex)
        {
            lock (slot)
            {
                slot.Status = WorkerSlotStatus.Error;
                slot.LastError = ex.Message;
            }
            _log?.Invoke($"worker {id} 启动失败：{ex.Message}");
        }

        Changed?.Invoke(id);
        return ToListItem(slot);
    }

    /// <summary>发一轮提示。返回 <c>{workerId, duty, status, ok, assistantText, writtenFiles}</c>。</summary>
    public async Task<JsonObject> SendAsync(
        string workerId, string prompt, string notifyMode = WorkerNotifyMode.Primary,
        CancellationToken ct = default)
    {
        var slot = Require(workerId);
        if (!WorkerNotifyMode.IsValid(notifyMode)) notifyMode = WorkerNotifyMode.Primary;
        slot.NotifyMode = notifyMode;
        var active = ActiveSession(slot);
        if (active is not null) active.NotifyMode = notifyMode;

        if (slot.Session is null)
            return Fail(workerId, "WORKER_NOT_STARTED", slot.LastError ?? "worker 未启动");

        // 焦点会话可能属于另一个会话；prompt 只投给它。
        var promptSessionId = active?.SessionId;

        await slot.Gate.WaitAsync(ct).ConfigureAwait(false);
        var writesBefore = slot.WrittenFiles.Count;
        var text = WorkerDuty.ComposeWorkerSendText(slot.Duty, prompt);
        try
        {
            lock (slot)
            {
                slot.Busy = true;
                slot.Status = WorkerSlotStatus.Running;
                slot.LastActiveAt = Now();
                if (active is not null)
                {
                    active.Busy = true;
                    active.Status = WorkerSlotStatus.Running;
                }
                AddMessage(slot, active?.LocalId, new WorkerMessageRecord
                {
                    Id = "m" + (slot.Messages.Count + 1),
                    Role = "user",
                    Kind = "message",
                    Text = prompt,
                    Source = "mcp",
                });
            }
            Changed?.Invoke(workerId);
            StartSpectator(slot);

            var result = await slot.Session.PromptAsync(promptSessionId, text, ct).ConfigureAwait(false);
            var status = result.StopReason is null or "end_turn" ? WorkerSlotStatus.Idle : WorkerSlotStatus.Idle;
            WorkerCompletionNotice notice;
            lock (slot)
            {
                slot.Busy = false;
                slot.Status = status;
                slot.LastActiveAt = Now();
                var done = ActiveSession(slot);
                if (done is not null)
                {
                    done.Busy = false;
                    done.Status = status;
                }

                notice = BuildNotice(slot, writesBefore, result.StopReason);
            }
            EndSpectator(slot, "done");
            Inbox.Enqueue(WorkspaceId, notice);
            try { Completed?.Invoke(notice); } catch (Exception ex) { _log?.Invoke("通知回调异常：" + ex.Message); }
            Changed?.Invoke(workerId);

            return new JsonObject
            {
                ["workerId"] = workerId,
                ["duty"] = slot.Duty,
                ["status"] = slot.Status,
                ["ok"] = true,
                ["stopReason"] = result.StopReason,
                ["assistantText"] = notice.AssistantText,
                ["writtenFiles"] = new JsonArray([.. notice.WrittenFiles.Select(f => (JsonNode?)f)]),
            };
        }
        catch (Exception ex)
        {
            WorkerCompletionNotice notice;
            lock (slot)
            {
                slot.Busy = false;
                slot.Status = WorkerSlotStatus.Error;
                slot.LastError = ex.Message;
                var failed = ActiveSession(slot);
                if (failed is not null)
                {
                    failed.Busy = false;
                    failed.Status = WorkerSlotStatus.Error;
                }
                AddMessage(slot, failed?.LocalId, new WorkerMessageRecord
                {
                    Id = "m" + (slot.Messages.Count + 1),
                    Role = "system",
                    Kind = "error",
                    Text = ex.Message,
                });
                notice = BuildNotice(slot, writesBefore, null);
                notice.Ok = false;
                notice.LastError = ex.Message;
                notice.Text = string.Join('\n', $"[ChatACP Worker 失败] {slot.Label} · duty={slot.Duty}", ex.Message);
            }
            EndSpectator(slot, "error");
            Inbox.Enqueue(WorkspaceId, notice);
            Changed?.Invoke(workerId);
            return Fail(workerId, "WORKER_PROMPT_FAILED", ex.Message);
        }
        finally
        {
            slot.Gate.Release();
        }
    }

    /// <summary>等待 worker 空闲（长轮询，对齐 workers 工具 action=wait）。</summary>
    public async Task<JsonObject> WaitAsync(string workerId, int timeoutMs, CancellationToken ct = default)
    {
        var slot = Require(workerId);
        var deadline = Environment.TickCount64 + Math.Max(0, timeoutMs);
        while (Environment.TickCount64 < deadline)
        {
            lock (slot)
            {
                if (!slot.Busy) return WaitBody(slot, timedOut: false);
            }
            await Task.Delay(120, ct).ConfigureAwait(false);
        }
        lock (slot)
        {
            return WaitBody(slot, timedOut: true);
        }
    }

    /// <summary>等待池内任一 worker 完成（对齐 workers 工具的 wait 无 id 形态）。</summary>
    public async Task<JsonObject> WaitAnyAsync(int timeoutMs, CancellationToken ct = default)
    {
        var notice = await Inbox.WaitAsync(WorkspaceId, Math.Max(0, timeoutMs), ct).ConfigureAwait(false);
        if (notice is null) return new JsonObject { ["timedOut"] = true };
        return new JsonObject
        {
            ["timedOut"] = false,
            ["seq"] = notice.Seq,
            ["workerId"] = notice.WorkerId,
            ["duty"] = notice.Duty,
            ["status"] = notice.Status,
            ["ok"] = notice.Ok,
            ["assistantText"] = notice.AssistantText,
            ["writtenFiles"] = new JsonArray([.. notice.WrittenFiles.Select(f => (JsonNode?)f)]),
            ["text"] = notice.Text,
        };
    }

    public void Stop(string workerId, bool force = true)
    {
        if (!_slots.TryGetValue(workerId, out var slot)) return;
        var session = slot.Session;
        if (session is null) return;
        try
        {
            if (force) session.StopAsync().GetAwaiter().GetResult();
            else session.CancelAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[{workerId}] 停止失败：{ex.Message}");
        }
        lock (slot)
        {
            slot.Status = WorkerSlotStatus.Stopped;
            slot.Busy = false;
            foreach (var info in slot.Sessions)
            {
                info.Busy = false;
                info.Status = WorkerSlotStatus.Stopped;
            }
        }
        Changed?.Invoke(workerId);
    }

    public WorkerSessionInfo[] Sessions(string workerId)
    {
        var slot = Require(workerId);
        lock (slot) return [.. slot.Sessions.Select(Clone)];
    }

    /// <summary>当前焦点会话（找不到焦点时退回第一个）。</summary>
    private static WorkerSessionInfo? ActiveSession(Slot slot) =>
        slot.Sessions.FirstOrDefault(s => s.LocalId == slot.ActiveLocalId) ?? slot.Sessions.FirstOrDefault();

    /// <summary>
    /// 在 worker 的同一个 agent 进程上再开一个 ACP 会话（nx 的「新进程标签页 / addSession」），
    /// 并把焦点切到新会话。
    /// </summary>
    public async Task<WorkerSessionInfo?> AddSessionAsync(string workerId, CancellationToken ct = default)
    {
        var slot = Require(workerId);
        if (slot.Session is null) throw new InvalidOperationException("worker 未启动");

        var role = _options.AllowWorkerSpawn && _options.InjectMcpToWorkers == "full" ? "worker-full" : "worker-readonly";
        var servers = _options.InjectMcpToWorkers == "false" ? null : _options.McpServers?.Invoke(role);
        var created = await slot.Session.NewSessionAsync(servers, ct).ConfigureAwait(false);

        WorkerSessionInfo info;
        lock (slot)
        {
            var localId = _sessionLocalId + "-" + (slot.Sessions.Count + 1);
            info = new WorkerSessionInfo
            {
                LocalId = localId,
                SessionId = created.SessionId,
                Status = WorkerSlotStatus.Idle,
                NotifyMode = slot.NotifyMode,
            };
            slot.Sessions.Add(info);
            slot.ActiveLocalId = localId;
            slot.SessionId = created.SessionId;
            slot.LastActiveAt = Now();
        }

        _log?.Invoke($"worker {workerId} 新增会话 session={created.SessionId}（共 {Sessions(workerId).Length} 个）");
        Changed?.Invoke(workerId);
        return Sessions(workerId).FirstOrDefault(s => s.LocalId == info.LocalId);
    }

    /// <summary>某 worker 的当前焦点会话本地 id（会话标签页的 active 判定）。</summary>
    public string? ActiveSessionLocalId(string workerId)
    {
        var slot = Require(workerId);
        lock (slot) return ActiveSession(slot)?.LocalId;
    }

    /// <summary>切换 worker 的焦点会话（nx 的 focusSession）：后续 prompt / 状态都落在它上面。</summary>
    public bool FocusSession(string workerId, string localId)
    {
        var slot = Require(workerId);
        bool ok;
        string? sessionId;
        lock (slot)
        {
            var info = slot.Sessions.FirstOrDefault(s => s.LocalId == localId);
            ok = info is not null;
            sessionId = info?.SessionId;
            if (ok) slot.ActiveLocalId = localId;
        }

        if (!ok) return false;
        if (!string.IsNullOrEmpty(sessionId) && slot.Session is not null && !slot.Session.ActivateSession(sessionId))
        {
            // 焦点切到一个本连接没创建过的会话（例如宿主重启后从磁盘列出的）：交给 session/load。
            _log?.Invoke($"worker {workerId} 会话 {localId} 不在本连接，尝试 session/load");
        }

        Changed?.Invoke(workerId);
        return true;
    }

    public void SetModel(string workerId, string modelId)
    {
        var slot = Require(workerId);
        slot.ModelId = modelId;
        _ = Task.Run(async () =>
        {
            try
            {
                var target = ActiveSession(slot);
                if (slot.Session is not null)
                {
                    await slot.Session.SetModelAsync(modelId, target?.SessionId).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[{workerId}] set_model 失败：{ex.Message}");
            }
        });
        Changed?.Invoke(workerId);
    }

    public void SetLabel(string workerId, string label)
    {
        var slot = Require(workerId);
        slot.Label = label;
        Changed?.Invoke(workerId);
    }

    /// <summary>把 worker 的 MCP 装配方案（用于 session/new 注入）交回调用方。</summary>
    public IReadOnlyList<JsonObject>? McpServersFor(string role) => _options.McpServers?.Invoke(role);

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var slot in _slots.Values)
        {
            try
            {
                if (slot.Session is not null) await slot.Session.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception) { /* 退出期竞态 */ }
        }
        if (Inbox is IDisposable disposable) disposable.Dispose();
    }

    // ───────────────────────────── 内部 ─────────────────────────────

    private void Hook(string id, Slot slot, GrokSession session)
    {
        session.Update += update => Apply(id, slot, update);
        session.FileWritten += written =>
        {
            lock (slot)
            {
                slot.WrittenFiles.Add(new WorkerWriteRecord
                {
                    Path = written.AbsolutePath,
                    At = written.At.ToUnixTimeMilliseconds(),
                    LocalId = _sessionLocalId,
                });
            }
            Changed?.Invoke(id);
        };
        session.ProcessExited += code =>
        {
            lock (slot)
            {
                if (slot.Status != WorkerSlotStatus.Stopped)
                {
                    slot.Status = WorkerSlotStatus.Error;
                    slot.LastError = "agent 进程退出 code=" + (code?.ToString() ?? "null");
                }
                slot.Busy = false;
            }
            Changed?.Invoke(id);
        };
        // worker 恒自动批准（§11-4）：优先 allow* 选项，其次第一个选项。
        session.PermissionSelector = request =>
            Task.FromResult(request.Options.FirstOrDefault(o => o.Kind is "allow" or "allow_once")?.OptionId
                            ?? request.Options.FirstOrDefault()?.OptionId);
        // 报文抓取：worker 通道也接进 Inspector（与主会话同一处分发，§4.13）。
        session.WireTap = (direction, raw) => Wire?.Invoke(id, direction, raw);
    }

    /// <summary>session/update → worker 消息记录（语义 kind 直取，不从文本反推）。</summary>
    private void Apply(string id, Slot slot, GrokUpdate update)
    {
        lock (slot)
        {
            // 多会话：按报文自带的 sessionId 落到对应会话条目（找不到就退回焦点会话）。
            var routed = slot.Sessions.FirstOrDefault(s =>
                update.SessionId is { Length: > 0 } sid && s.SessionId == sid) ?? ActiveSession(slot);

            switch (update.Kind)
            {
                case GrokUpdateKind.AgentMessageChunk:
                    AppendText(slot, routed?.LocalId, "assistant", "message", update.Text);
                    break;
                case GrokUpdateKind.AgentThoughtChunk:
                    AppendText(slot, routed?.LocalId, "assistant", "thought", update.Text);
                    break;
                case GrokUpdateKind.ToolCall:
                    if (update.ToolCall is { } call)
                    {
                        AddMessage(slot, routed?.LocalId, new WorkerMessageRecord
                        {
                            Id = "m" + (slot.Messages.Count + 1),
                            Role = "assistant",
                            Kind = "tool",
                            Label = call.Title,
                            ToolKind = call.Kind,
                            Status = call.Status,
                            Text = call.Title ?? call.ToolName ?? "",
                            Detail = call.InputJson,
                            Path = Json.StrOf(call.Raw, "path"),
                        });
                    }
                    break;
                case GrokUpdateKind.Plan:
                    AddMessage(slot, routed?.LocalId, new WorkerMessageRecord
                    {
                        Id = "m" + (slot.Messages.Count + 1),
                        Role = "assistant",
                        Kind = "plan",
                        Text = update.Text ?? "",
                        PlanEntries = PlanEntriesOf(update.Payload),
                    });
                    break;
                case GrokUpdateKind.UsageUpdate:
                    var usage = GrokUsage.Parse(update.Payload["usage"]) ?? GrokUsage.Parse(update.Meta["usage"]);
                    if (usage is not null && routed is not null)
                    {
                        routed.Usage = new TurnUsage
                        {
                            InputTokens = usage.InputTokens,
                            OutputTokens = usage.OutputTokens,
                            TotalTokens = usage.TotalTokens,
                        };
                    }
                    break;
                case GrokUpdateKind.SessionInfoUpdate:
                    // 会话标题（会话标签页上显示 title，缺失时退回本地 id 前 10 位）。
                    if (routed is not null && Json.StrOf(update.Payload, "title") is { Length: > 0 } sessionTitle)
                    {
                        routed.Title = sessionTitle;
                    }
                    break;
            }
            slot.LastActiveAt = Now();
        }

        if (_spectators.TryGetValue(SpectatorKey(slot), out var spectator) && update.Kind != GrokUpdateKind.UsageUpdate)
        {
            lock (spectator.Messages)
            {
                spectator.Messages.Add(new WorkerMessageRecord
                {
                    Id = "sp" + (spectator.Messages.Count + 1),
                    Role = "assistant",
                    Kind = update.Kind switch
                    {
                        GrokUpdateKind.AgentMessageChunk => "message",
                        GrokUpdateKind.AgentThoughtChunk => "thought",
                        GrokUpdateKind.ToolCall => "tool",
                        GrokUpdateKind.Plan => "plan",
                        _ => "system",
                    },
                    Text = update.Kind == GrokUpdateKind.ToolCall
                        ? update.ToolCall?.Title ?? ""
                        : update.Text ?? "",
                    Status = update.ToolCall?.Status,
                });
            }
        }
        Changed?.Invoke(id);
    }

    /// <summary>解析 ACP plan 更新的 entries（与主会话 ApplyPlan 同一形状）。</summary>
    private static List<WorkerPlanEntry> PlanEntriesOf(JsonObject payload)
    {
        var list = new List<WorkerPlanEntry>();
        if (payload["entries"] is not JsonArray entries) return list;
        foreach (var item in entries.OfType<JsonObject>())
        {
            list.Add(new WorkerPlanEntry
            {
                Content = Json.StrOf(item, "content") ?? "",
                Status = Json.StrOf(item, "status") ?? "pending",
                Priority = Json.StrOf(item, "priority") ?? "medium",
            });
        }
        return list;
    }

    private static void AppendText(Slot slot, string? localId, string role, string kind, string? text)
    {
        if (string.IsNullOrEmpty(text)) return;
        // 合并判定只看该会话的最后一条：焦点会话各自的流不能互相续写。
        var list = SessionMessages(slot, localId);
        var last = list.Count > 0 ? list[^1] : null;
        if (last is not null && last.Role == role && last.Kind == kind)
        {
            last.Text += text;
            return;
        }
        AddMessage(slot, localId, new WorkerMessageRecord
        {
            Id = "m" + (slot.Messages.Count + 1),
            Role = role,
            Kind = kind,
            Text = text,
        });
    }

    private void StartSpectator(Slot slot)
    {
        var key = SpectatorKey(slot);
        _spectators[key] = new SubagentSpectatorUi
        {
            Id = key,
            Label = $"{slot.Label}（{slot.Duty}）",
            Status = "running",
            StartedAt = Now(),
            ToolLineId = slot.Id,
        };
    }

    private void EndSpectator(Slot slot, string status)
    {
        if (_spectators.TryGetValue(SpectatorKey(slot), out var spectator))
        {
            spectator.Status = status;
            var truncated = spectator.Messages.Count > 400;
            spectator.MessagesTruncated = truncated;
            if (truncated) spectator.Messages.RemoveRange(0, spectator.Messages.Count - 400);
        }
    }

    private static string SpectatorKey(Slot slot) => slot.Id + ":" + slot.SessionId;

    private WorkerCompletionNotice BuildNotice(Slot slot, int writesBefore, string? stopReason)
    {
        var writes = slot.WrittenFiles.Skip(writesBefore).Select(w => w.Path).ToList();
        var assistant = string.Join("\n\n", slot.Messages
            .Where(m => m.Role == "assistant" && m.Kind == "message")
            .Select(m => m.Text));
        var preset = WorkerDuty.GetPreset(slot.Duty);
        var ok = slot.Status != WorkerSlotStatus.Error;
        var text = string.Join('\n',
            $"[ChatACP Worker 完成] {slot.Label} · duty={slot.Duty}（{preset.LabelZh}）· status={slot.Status}",
            writes.Count > 0 ? "写入：" + string.Join(", ", writes) : "写入：无",
            stopReason is null ? "" : $"stopReason={stopReason}",
            "",
            assistant.Length > 4000 ? assistant[^4000..] : assistant);
        return new WorkerCompletionNotice
        {
            WorkerId = slot.Id,
            LocalId = _sessionLocalId,
            Duty = slot.Duty,
            Label = slot.Label,
            Status = slot.Status,
            Ok = ok,
            LastError = slot.LastError,
            AssistantText = assistant,
            WrittenFiles = writes,
            Chain = slot.Duty,
            NextHop = slot.NotifyMode == WorkerNotifyMode.Next ? WorkerDuty.NextWorkerDutyHop(slot.Duty) : null,
            FinishedAt = Now(),
            Text = text.TrimEnd(),
        };
    }

    private JsonObject WaitBody(Slot slot, bool timedOut) => new()
    {
        ["timedOut"] = timedOut,
        ["workerId"] = slot.Id,
        ["duty"] = slot.Duty,
        ["status"] = slot.Status,
        ["busy"] = slot.Busy,
        ["ok"] = slot.Status != WorkerSlotStatus.Error,
        ["lastError"] = slot.LastError,
        ["assistantText"] = string.Join("\n\n", slot.Messages
            .Where(m => m.Role == "assistant" && m.Kind == "message").Select(m => m.Text)),
        ["writtenFiles"] = new JsonArray([.. slot.WrittenFiles.Select(w => (JsonNode?)w.Path)]),
    };

    private JsonObject Fail(string workerId, string code, string message) => new()
    {
        ["error"] = code,
        ["message"] = message,
        ["workerId"] = workerId,
    };

    private Slot Require(string workerId) =>
        _slots.TryGetValue(workerId, out var slot)
            ? slot
            : throw new InvalidOperationException("unknown worker: " + workerId);

    private WorkerListItem ToListItem(Slot slot)
    {
        lock (slot)
        {
            return new WorkerListItem
            {
                WorkerId = slot.Id,
                WorkspaceId = WorkspaceId,
                Label = slot.Label,
                AgentName = _options.AgentName,
                Duty = slot.Duty,
                Role = "worker",
                CanWrite = WorkerDuty.CanWrite(slot.Duty),
                Status = slot.Status,
                Busy = slot.Busy,
                LastActiveAt = slot.LastActiveAt,
                SessionCount = slot.Sessions.Count,
                ActiveLocalId = _sessionLocalId,
                ActiveSessionId = slot.SessionId,
                Cwd = _options.Cwd,
                ModelId = slot.ModelId,
                Pid = slot.Pid == 0 ? null : slot.Pid,
                WrittenFiles = [.. slot.WrittenFiles],
                Sessions = [.. slot.Sessions.Select(Clone)],
                NotifyMode = slot.NotifyMode,
            };
        }
    }

    private static WorkerSessionInfo Clone(WorkerSessionInfo s) => new()
    {
        LocalId = s.LocalId,
        SessionId = s.SessionId,
        Title = s.Title,
        Busy = s.Busy,
        PendingPermission = s.PendingPermission,
        Status = s.Status,
        QueueDepth = s.QueueDepth,
        NotifyMode = s.NotifyMode,
        NotifyEnabled = s.NotifyEnabled,
        NotifyPending = s.NotifyPending,
        Usage = s.Usage,
        UsageDisplay = s.UsageDisplay,
    };

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
