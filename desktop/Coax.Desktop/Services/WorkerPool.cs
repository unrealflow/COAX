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

    /// <summary>条带里标注的工作区别名（目录名）。</summary>
    public string? WorkspaceName { get; init; }

    /// <summary>窗口级 agent 终端注册表：worker 会话的 terminal/create 也进同一条带。</summary>
    public IAgentTerminalSink? TerminalSink { get; init; }

    public string AgentName { get; init; } = "grok";

    /// <summary>agent 可执行文件（null = 真实 grok；--mock 时为 Coax.MockAgent）。</summary>
    public string? ExecutablePath { get; init; }

    /// <summary>
    /// worker 是否接入机器级 leader 共享后端。默认 <c>true</c>：ChatACP 的 worker 走同一条
    /// <c>serverMode: "leader"</c> 通道（<c>agent.ts</c> 的 <c>wantLeader</c> 没有 worker 例外），
    /// COAX 的 worker 不能是唯一还在各起一个 stdio 单实例的入口。
    /// 逐字命令行预设（kimi / codex / agy…）与 mock agent 由桌面端显式关掉。
    /// </summary>
    public bool LeaderEnabled { get; init; } = true;

    /// <summary>显式 leader 管道（<c>\\.\pipe\grok-leader-…</c> 或裸名）；null → 自动发现。</summary>
    public string? LeaderPipe { get; init; }

    /// <summary>显式 leader socket 路径（<c>~/.grok/leader.sock</c>）；null → 默认路径推导。</summary>
    public string? LeaderSocket { get; init; }

    /// <summary>COAX 私有 leader supervisor（非空时 worker 只连私有 leader，不探测共享 leader）。</summary>
    public Coax.Acp.Leader.GrokPrivateLeaderSupervisor? LeaderSupervisor { get; init; }

    /// <summary>SSH 远端模式：worker 会话与反向桥全部作用在远端主机。</summary>
    public Coax.Acp.Remote.SshRemote? Remote { get; init; }

    /// <summary>
    /// 是否给 worker agent 传 <c>--always-approve</c>（B1-A：缺省 <c>false</c>）。
    /// worker 的自动批准由 <c>WorkerPool</c> 注入的 PermissionSelector 承担，不依赖该 flag。
    /// </summary>
    public bool AlwaysApprove { get; init; }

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
/// <item>文件通道：<c>&lt;cwd&gt;/.vscode/.wci/host/worker-notifications.jsonl</c>，等价 ChatACP 的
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

        /// <summary>
        /// 这个 worker 选用的 agent 预设（nx 头部 `.ch-select.agent-select`）；null = 用池级
        /// <see cref="WorkerPoolOptions.AgentName"/>（grok 系）。
        /// </summary>
        public AgentPreset? Agent;

        /// <summary>当前焦点会话的本地 id（nx 的 session-tab active）。</summary>
        public string ActiveLocalId = "";
        public GrokSession? Session;
        public string NotifyMode = WorkerNotifyMode.Primary;
        public long LastActiveAt;
        public int Pid;

        /// <summary>
        /// workflow / 编排派发正在等这个会话的回合：面板输入此时算细调——
        /// 取消在途回合并作为同一步的下一条回合接续（2026-11-26）。
        /// </summary>
        public bool WorkflowWait;

        /// <summary>细调期间排队的面板输入（由 <see cref="SendAsync"/> 逐条采纳；图片随文本一起排队）。</summary>
        public List<WorkerPanelInput>? RevisionQueue;

        /// <summary>在途回合的取消源（面板细调取消它，回合按 cancelled 结算后由细调循环接续）。</summary>
        public CancellationTokenSource? ActiveTurnCts;

        /// <summary>客户端级进程额度租约；进程停下 / 启动失败 / 删除时释放（幂等）。</summary>
        public ProcessBudget.Lease? Lease;
        public readonly List<WorkerMessageRecord> Messages = [];
        /// <summary>工具记录表：ACP toolCallId -> 该工具的消息记录（tool_call / tool_call_update
        /// 落同一条，供后续 update 就地改标题、状态与输出）。</summary>
        public readonly Dictionary<string, WorkerMessageRecord> ToolRecords = new(StringComparer.Ordinal);
        /// <summary>同一条工具调用的合并帧：会话流投影按它还原与主 Chat 相同的工具行形状。</summary>
        public readonly Dictionary<string, GrokToolCall> ToolCalls = new(StringComparer.Ordinal);
        /// <summary>按会话本地 id 分开的 transcript（右栏 worker 视图只看焦点会话）。</summary>
        public readonly Dictionary<string, List<WorkerMessageRecord>> MessagesBySession = new(StringComparer.Ordinal);
        public readonly List<WorkerSessionInfo> Sessions = [];
        public readonly List<WorkerWriteRecord> WrittenFiles = [];
        /// <summary>写入前的宿主基线（ChatACP writeGuard 的 slot.writeBaselines）：工具行打开 diff 用。</summary>
        public readonly WorkerWriteBaselines WriteBaselines = new();
        public readonly SemaphoreSlim Gate = new(1, 1);
    }

    private readonly WorkerPoolOptions _options;
    private readonly Action<string>? _log;
    private readonly string _sessionLocalId = "s1";
    private readonly ConcurrentDictionary<string, Slot> _slots = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SubagentSpectatorUi> _spectators = new(StringComparer.Ordinal);
    /// <summary>旁观条目 id -> 消息 id -> 合并后的工具帧（旁观会话流按主面板口径建行用）。</summary>
    private readonly ConcurrentDictionary<string, Dictionary<string, GrokToolCall>> _spectatorCalls = new(StringComparer.Ordinal);
    private int _seq;
    private bool _disposed;

    public WorkerPool(WorkerPoolOptions options, Action<string>? log = null)
    {
        _options = options;
        _log = log;
        Inbox = new NotifyInbox(
            queueLimit: 100,
            persist: true,
            // 返回工作区根目录：NotifyInbox 自己会再拼 <root>/.vscode/.wci/host（多拼一层会落成 .vscode/.wci/host/.vscode/.wci/host）。
            persistDirForWorkspace: _ => options.Cwd);
    }

    public string WorkspaceId => _options.WorkspaceId;

    /// <summary>完成通知队列（HTTP 长轮询与文件通道共用）。</summary>
    public INotifyInbox Inbox { get; }

    /// <summary>worker 状态变化（面板刷新用）。</summary>
    public event Action<string>? Changed;

    /// <summary>worker 会话的报文抓取（workerId, direction, rawJson）：Inspector 的 worker 通道用（§4.13）。</summary>
    public event Action<string, string, string>? Wire;

    /// <summary>
/// 一条面板输入：文本 + 可选附图（ACP image 块）。
/// 细调排队要连同图片一起保存：只留文本的话，排队期间粘贴的图片会在接续回合丢掉。
/// </summary>
public sealed record WorkerPanelInput(string Text, IReadOnlyList<WorkerMessageImage>? Images = null)
{
    /// <summary>只有文本、没有附图（绝大多数调用）。</summary>
    public static WorkerPanelInput TextOnly(string text) => new(text);
}
/// <summary>一次 worker 回合完成（父代理据此注入回 primary）。</summary>
    public event Action<WorkerCompletionNotice>? Completed;

    public static IReadOnlyList<WorkerDutyInfo> Duties => WorkerDuty.ListDutyPresets();

    public bool Enabled => _options.Enabled;

    public int Count => _slots.Count;

    // ───────────────────────────── 查询面 ─────────────────────────────

    public IReadOnlyList<WorkerListItem> List() =>
        _slots.Values.OrderBy(s => s.Id, StringComparer.Ordinal).Select(ToListItem).ToList();

    /// <summary>只读：是否有 worker 正处于 workflow / 编排派发的细调等待（工作区在写盘）。</summary>
    public bool AnyWorkflowWait()
    {
        foreach (var slot in _slots.Values)
        {
            lock (slot)
            {
                if (slot.WorkflowWait) return true;
            }
        }
        return false;
    }

    /// <summary>
    /// 复核回路的数据接缝：只暴露 List / Resolve / Create / Send / Remove，
    /// 回路拿不到整池，服务级测试也只需脚本化这五个动作。
    /// </summary>
    public ReviewWorkerOps ToReviewOps() => new(
        () => List().Select(w => new ReviewWorkerInfo(w.WorkerId, w.Duty, w.Status)).ToList(),
        ResolveDutyForRole,
        async (duty, label, ct) =>
        {
            var worker = await CreateAsync(duty, label, ct: ct).ConfigureAwait(false);
            return new ReviewWorkerInfo(worker.WorkerId, worker.Duty, worker.Status);
        },
        (workerId, prompt, ct) => SendAsync(workerId, prompt, ct: ct),
        RemoveAsync,
        this);

    // ───────────────────────────── 角色抽象（对齐 workerDuty.ts roleAvailability / dutyCanServe）──

    /// <summary>具体职责能否承担某个编排角色：合并职责 designer+reviewer 同时服务 designer / reviewer。</summary>
    public static bool DutyCanServe(string? duty, string? role) => role switch
    {
        "designer" => duty is WorkerDutyId.Designer or WorkerDutyId.DesignerReviewer,
        "reviewer" => duty is WorkerDutyId.Reviewer or WorkerDutyId.DesignerReviewer,
        "developer" => duty is WorkerDutyId.Developer,
        _ => false,
    };

    /// <summary>按角色给出可用性。只有进程在场（starting / idle / running）的 worker 才算可见。</summary>
    public IReadOnlyDictionary<string, bool> RoleAvailability()
    {
        var duties = _slots.Values
            .Where(s => s.Session is not null && s.Status is WorkerSlotStatus.Starting
                or WorkerSlotStatus.Idle or WorkerSlotStatus.Running)
            .Select(s => s.Duty)
            .ToHashSet(StringComparer.Ordinal);
        var result = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var role in new[] { "designer", "developer", "reviewer" })
            result[role] = duties.Any(d => DutyCanServe(d, role));
        return result;
    }

    public bool RoleAvailable(string role) => RoleAvailability().GetValueOrDefault(role);

    /// <summary>
    /// 派发时把角色落到具体职责：同名职责的 worker 在场就用它；否则用能服务该角色的合并职责；
    /// 都没有时保持原 duty（由 CreateAsync 按需新建）。
    /// </summary>
    public string ResolveDutyForRole(string duty)
    {
        duty = WorkerDuty.ResolveDuty(duty);
        var present = _slots.Values
            .Where(s => s.Session is not null && s.Status is WorkerSlotStatus.Starting
                or WorkerSlotStatus.Idle or WorkerSlotStatus.Running)
            .Select(s => s.Duty)
            .ToHashSet(StringComparer.Ordinal);
        if (present.Contains(duty)) return duty;
        if (duty is WorkerDutyId.Designer or WorkerDutyId.Reviewer
            && present.Contains(WorkerDutyId.DesignerReviewer))
            return WorkerDutyId.DesignerReviewer;
        return duty;
    }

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

    /// <summary>
    /// 任一 worker 记住的写前副本（最近活跃的槽位优先，对齐 ChatACP <c>getWriteBaseline</c>）。
    /// 主会话台账没有该文件时，工具行用这份基线当 diff 左栏。
    /// </summary>
    public WorkerWriteBaselines.Entry? GetWriteBaseline(string path)
    {
        foreach (var slot in _slots.Values.OrderByDescending(s => s.LastActiveAt))
        {
            WorkerWriteBaselines.Entry? hit;
            lock (slot) hit = slot.WriteBaselines.Get(path);
            if (hit is not null) return hit;
        }
        return null;
    }

    /// <summary>worker 会话上报的可用模型（nx `.ch-select` 的选项源；未上报时为空）。</summary>
    public IReadOnlyList<GrokModelInfo> Models(string workerId)
    {
        // 读路径：刷新与选中之间 worker 可能刚被回收（同 Messages），按「未上报」处理。
        if (!_slots.TryGetValue(workerId, out var slot)) return [];
        lock (slot) return slot.Session?.Models is { Count: > 0 } models ? [.. models] : [];
    }

    /// <summary>焦点会话当前使用的模型 id（用于下拉的选中项）。</summary>
    public string? ActiveSessionModelId(string? workerId)
    {
        if (string.IsNullOrEmpty(workerId) || !_slots.TryGetValue(workerId, out var slot)) return null;
        lock (slot) return slot.Session?.CurrentModelId ?? slot.ModelId;
    }

    /// <summary>worker 会话上报的模式（nx `Mh` 的 MODE 下拉选项源；不足 2 个时 UI 隐藏该组）。</summary>
    public IReadOnlyList<GrokSessionMode> Modes(string workerId)
    {
        // 读路径：同上，worker 刚被回收时按「未上报」处理。
        if (!_slots.TryGetValue(workerId, out var slot)) return [];
        lock (slot) return slot.Session?.Modes is { Count: > 0 } modes ? [.. modes] : [];
    }

    /// <summary>焦点会话当前模式 id（下拉的选中项）。</summary>
    public string? ActiveSessionModeId(string? workerId)
    {
        if (string.IsNullOrEmpty(workerId) || !_slots.TryGetValue(workerId, out var slot)) return null;
        lock (slot) return slot.Session?.ModeIdForSession(slot.SessionId);
    }

    /// <summary>焦点会话的配置项（nx `Mh` 的 config 组：reasoning_effort 等的当前值）。</summary>
    public IReadOnlyList<GrokConfigOption> ConfigOptions(string workerId)
    {
        // 读路径：同上，worker 刚被回收时按「无配置项」处理。
        if (!_slots.TryGetValue(workerId, out var slot)) return [];
        lock (slot)
        {
            var session = slot.Session;
            if (session is null) return [];
            var options = session.ConfigOptionsForSession(slot.SessionId);
            return options is { Count: > 0 } ? [.. options] : [];
        }
    }

    /// <summary>该 worker 选用的 agent 预设 id（nx 头部 `agent-select` 的选中项）。</summary>
    public string? AgentId(string? workerId)
    {
        if (string.IsNullOrEmpty(workerId) || !_slots.TryGetValue(workerId, out var slot)) return null;
        lock (slot) return slot.Agent?.Id ?? _options.AgentName;
    }

    /// <summary>该 worker 的完成通知模式（nx 头部 `notify-select` 的选中项）。</summary>
    public string NotifyModeOf(string? workerId)
    {
        if (string.IsNullOrEmpty(workerId) || !_slots.TryGetValue(workerId, out var slot))
            return WorkerNotifyMode.Primary;
        lock (slot) return slot.NotifyMode;
    }

    /// <summary>某个会话的 transcript 快照（localId 为空时取焦点会话）。</summary>
    public List<WorkerMessageRecord> Messages(string workerId, string? localId = null)
    {
        // 读路径：刷新与选中之间 worker 可能刚被回收，按「暂无消息」处理。
        if (!_slots.TryGetValue(workerId, out var slot)) return [];
        lock (slot)
        {
            var key = localId is { Length: > 0 } ? localId : slot.ActiveLocalId;
            return slot.MessagesBySession.TryGetValue(key, out var list) ? [.. list] : [];
        }
    }

    /// <summary>
    /// 某条工具记录背后的合并帧（首帧的 rawInput + 末帧的 content / title / status）。
    /// 会话流投影按它建工具行，与主 Chat 的 <c>GrokToolCall</c> 输入同形。
    /// </summary>
    public GrokToolCall? ToolCallOf(string workerId, string messageId)
    {
        if (!_slots.TryGetValue(workerId, out var slot)) return null;
        lock (slot) return slot.ToolCalls.TryGetValue(messageId, out var call) ? call : null;
    }

    /// <summary>worker 槽位旁观条目里某条工具记录的合并帧（旁观会话流同样按主面板口径渲染）。</summary>
    public GrokToolCall? SpectatorToolCallOf(string spectatorId, string messageId)
    {
        if (!_spectatorCalls.TryGetValue(spectatorId, out var calls)) return null;
        lock (calls) return calls.TryGetValue(messageId, out var call) ? call : null;
    }

    /// <summary>文本 + 每张图一个 ACP <c>image</c> 块（与主会话同一形状：<c>{type,mimeType,data}</c>）。</summary>
    internal static IReadOnlyList<JsonObject> BuildPromptBlocks(string text, IReadOnlyList<WorkerMessageImage> images)
    {
        var blocks = new List<JsonObject>(1 + images.Count);
        if (text.Length > 0) blocks.Add(new JsonObject { ["type"] = "text", ["text"] = text });
        foreach (var image in images)
        {
            var data = image.Data ?? DataOfDataUrl(image.DataUrl);
            if (string.IsNullOrEmpty(data)) continue;
            blocks.Add(new JsonObject
            {
                ["type"] = "image",
                ["mimeType"] = image.MimeType ?? "image/png",
                ["data"] = data,
            });
        }
        return blocks;
    }

    /// <summary><c>data:image/png;base64,xxx</c> → <c>xxx</c>。</summary>
    internal static string? DataOfDataUrl(string? dataUrl)
    {
        if (string.IsNullOrEmpty(dataUrl)) return null;
        var comma = dataUrl.IndexOf(",", StringComparison.Ordinal);
        return comma < 0 ? null : dataUrl[(comma + 1)..];
    }

    /// <summary>
    /// 回显副本：丢掉 <see cref="WorkerMessageImage.Data"/>（全量 base64），只留 MIME 与可重解缩略图的 dataUrl。
    /// 主会话的 <c>ImageAttachment.ForEcho</c> 是同一口径。
    /// </summary>
    internal static List<WorkerMessageImage> EchoImages(IReadOnlyList<WorkerMessageImage> images)
    {
        var echo = new List<WorkerMessageImage>(images.Count);
        foreach (var image in images)
        {
            echo.Add(new WorkerMessageImage
            {
                MimeType = image.MimeType,
                DataUrl = image.DataUrl,
            });
        }
        return echo;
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

    /// <summary>primary 侧的创建锁（C1 <c>setPrimaryCreateLock</c>）：true 时拒绝任何新建 worker。</summary>
    public bool PrimaryCreateLock { get; set; }

    /// <summary>创建（或按 duty 复用）一个 worker。forceNew=true 时总是新建。</summary>
    /// <param name="agent">
    /// agent 预设（nx 头部 `agent-select` 的候选项）；null = 池级默认 agent。
    /// grok 系走 grok 的参数面，其余 `agents.json` 预设按原样命令行 spawn。
    /// </param>
    public async Task<WorkerListItem> CreateAsync(
        string duty, string? label = null, string? modelId = null, bool forceNew = false,
        CancellationToken ct = default, AgentPreset? agent = null)
    {
        if (!_options.Enabled) throw new InvalidOperationException("workers 已在配置中关闭（workers.enabled=false）");
        if (PrimaryCreateLock) throw new InvalidOperationException("primary 创建已锁定（setPrimaryCreateLock=true）");
        duty = WorkerDuty.ResolveDuty(duty);

        if (!forceNew)
        {
            var reusable = _slots.Values.FirstOrDefault(s =>
                s.Duty == duty && !s.Busy && s.Status is WorkerSlotStatus.Idle or WorkerSlotStatus.Starting);
            if (reusable is not null) return ToListItem(reusable);
        }

        if (_options.MaxWorkers > 0 && _slots.Count >= _options.MaxWorkers)
            throw new InvalidOperationException($"worker 数已达上限 maxWorkers={_options.MaxWorkers}");

        // 客户端级硬额度：primary 与所有工作区的 worker 共用一份计数，满额直接拒绝起进程。
        if (!ProcessBudget.Shared.TryAcquireWorker(_options.MaxWorkers, out var lease))
            throw new InvalidOperationException(
                $"客户端进程额度已满（{ProcessBudget.Shared.Describe()}），未启动 worker；先停掉空闲会话或 worker");

        var preset = WorkerDuty.GetPreset(duty);
        var id = "w" + Interlocked.Increment(ref _seq).ToString("D3");
        var slot = new Slot
        {
            Id = id,
            Duty = duty,
            Label = label ?? $"{preset.LabelZh}-{id}",
            ModelId = modelId,
            Agent = agent,
            Lease = lease,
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

        await LaunchAsync(slot, modelId, ct).ConfigureAwait(false);

        Changed?.Invoke(id);
        return ToListItem(slot);
    }

    /// <summary>
    /// 起一个 worker 会话（进程 + 首个 ACP 会话）。agent 预设按 nx `switchAgent` 的口径：
    /// grok 系走 grok 的参数面，其余 <c>agents.json</c> 预设按原样命令行 spawn。
    /// </summary>
    private async Task LaunchAsync(Slot slot, string? modelId, CancellationToken ct)
    {
        var agent = slot.Agent;
        var verbatim = agent is not null
            && !string.Equals(agent.Id, _options.AgentName, StringComparison.Ordinal)
            && !string.Equals(agent.Id, "grok", StringComparison.Ordinal);
        var executable = _options.ExecutablePath;
        if (!verbatim && executable is null) executable = agent?.Command;
        if (executable is null && _options.Remote is { } remote) executable = remote.Profile.GrokExecutable;

        try
        {
            var session = new GrokSession(new GrokSessionOptions
            {
                Cwd = _options.Cwd,
                ExecutablePath = verbatim ? null : executable,
                CommandOverride = verbatim ? agent!.Command : null,
                ArgsOverride = verbatim ? agent!.Args : [],
                Model = modelId,
                AlwaysApprove = _options.AlwaysApprove,
                // worker 与 primary 一样接 leader 共享后端（对齐 ChatACP）：agent 进程只有一个，
                // worker 只是 leader 上的另一个 client（client_type = coax-worker）。
                // 逐字命令行预设 / mock 仍按独立进程跑。
                LeaderEnabled = !verbatim && _options.LeaderEnabled,
                LeaderPipe = _options.LeaderPipe,
                LeaderSocket = _options.LeaderSocket,
                LeaderSupervisor = verbatim || _options.Remote is not null ? null : _options.LeaderSupervisor,
                Remote = _options.Remote,
                // worker 的写身份：duty 门闩在 Core WritePipeline 内执行（designer/reviewer 只读）。
                FsRole = "worker",
                FsDuty = slot.Duty,
                ClientName = "coax-worker",
                TerminalSink = _options.TerminalSink,
                TerminalWorkspaceId = _options.WorkspaceId,
                TerminalWorkspaceName = _options.WorkspaceName,
                // Worker 也走同一个 host：agent 进程不再挂在本进程下，崩溃隔离同样适用。
                HostTransport = _options.Remote is null && AcpHostTransport.Available,
                Log = message => _log?.Invoke($"[{slot.Id}] {message}"),
                ExtraEnv = BuildWorkerEnv(slot, verbatim ? agent!.Env : null),
                // worker 标签页共享一条连接：按报文 sessionId 收进各自会话，切焦点不丢后台会话的流。
                MultiSession = true,
            });
            Hook(slot.Id, slot, session);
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

            _log?.Invoke($"worker {slot.Id} 就绪 duty={slot.Duty} pid={slot.Pid} session={created.SessionId}");
        }
        catch (Exception ex)
        {
            // 进程没起来：把客户端额度当场还回去，别让一次失败永久占一个位置。
            ReleaseLease(slot);
            lock (slot)
            {
                slot.Status = WorkerSlotStatus.Error;
                slot.LastError = ex.Message;
            }
            _log?.Invoke($"worker {slot.Id} 启动失败：{ex.Message}");
        }
    }

    /// <summary>归还这个 slot 的客户端进程额度（幂等；多次调用只减一次）。</summary>
    private static void ReleaseLease(Slot slot)
    {
        ProcessBudget.Lease? lease;
        lock (slot)
        {
            lease = slot.Lease;
            slot.Lease = null;
        }
        lease?.Dispose();
    }

    /// <summary>worker 进程的环境：duty 身份 + agent 预设自带 env（Agy 的 Gemini 端点等）。</summary>
    private static Dictionary<string, string> BuildWorkerEnv(Slot slot, IReadOnlyDictionary<string, string>? extra)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        if (extra is not null)
        {
            foreach (var kv in extra) env[kv.Key] = kv.Value;
        }
        env["CHATACP_WORKER_ID"] = slot.Id;
        env["CHATACP_DUTY"] = slot.Duty;
        return env;
    }

    /// <summary>一步关键回合可被细调替换的最大次数（对齐 ChatACP MAX_WORKER_REVISIONS）。</summary>
    private const int MaxWorkerRevisions = 4;

    /// <summary>
    /// 发一轮提示。返回 <c>{workerId, duty, status, ok, assistantText, writtenFiles}</c>。
    /// <para>
    /// <paramref name="workflowTurn"/>=true 表示这是 workflow / 编排派发的一步：随之而来的面板输入
    /// 算细调——取消在途回合并作为同一步的下一条回合接续（最多 <see cref="MaxWorkerRevisions"/> 次），
    /// 这类文本永不把步骤判成失败（对齐 ChatACP sendAndWait workflowTurn，2026-11-26）。
    /// </para>
    /// </summary>
    public async Task<JsonObject> SendAsync(
        string workerId, string prompt, string notifyMode = WorkerNotifyMode.Primary,
        CancellationToken ct = default, bool workflowTurn = false,
        IReadOnlyList<WorkerMessageImage>? images = null)
    {
        var slot = Require(workerId);

        if (!workflowTurn && slot.WorkflowWait)
        {
            // 步骤回合正等着这个会话：这条面板输入是细调。入队并取消在途回合，
            // 由下方细调循环把它当作同一步的下一条回合发出（图片一起排队）。
            lock (slot)
            {
                (slot.RevisionQueue ??= []).Add(new WorkerPanelInput(prompt, images));
                slot.LastActiveAt = Now();
            }
            CancelActiveTurn(slot);
            Changed?.Invoke(workerId);
            return new JsonObject
            {
                ["workerId"] = workerId,
                ["duty"] = slot.Duty,
                ["status"] = slot.Status,
                ["ok"] = false,
                ["cancelled"] = false,
                ["queued"] = true,
                ["stopReason"] = "workflow-revision",
                ["assistantText"] = "",
                ["writtenFiles"] = new JsonArray(),
                ["images"] = images?.Count ?? 0,
            };
        }

        if (!workflowTurn)
            return await SendTurnAsync(slot, workerId, prompt, notifyMode, ct, images).ConfigureAwait(false);

        slot.WorkflowWait = true;
        try
        {
            var text = prompt;
            var turnImages = images;
            var revisions = 0;
            for (;;)
            {
                var result = await SendTurnAsync(slot, workerId, text, notifyMode, ct, turnImages).ConfigureAwait(false);
                // 回合结算后再排一次队：既覆盖「回合中点发送」，也覆盖
                // 「刚落定瞬间点发送」这个窗口，输入都不会丢。
                WorkerPanelInput? revision;
                lock (slot)
                {
                    if (slot.RevisionQueue is { Count: > 0 } queue)
                    {
                        revision = queue[0];
                        queue.RemoveAt(0);
                    }
                    else
                    {
                        revision = null;
                    }
                }
                if (revision is null) return result;
                revisions++;
                if (revisions > MaxWorkerRevisions) return result;
                text = revision.Text;
                turnImages = revision.Images;
                _log?.Invoke($"[worker {workerId}] 已把面板细调作为同一步的下一回合（{revisions}/{MaxWorkerRevisions}）");
            }
        }
        finally
        {
            slot.WorkflowWait = false;
            // 超出次数上限的输入只属于这一步，不能漏进下一步的首回合。
            lock (slot) slot.RevisionQueue?.Clear();
        }
    }

    /// <summary>取消这个 worker 在途的回合（面板细调 / 显式取消用）。</summary>
    private static void CancelActiveTurn(Slot slot)
    {
        CancellationTokenSource? cts;
        lock (slot) cts = slot.ActiveTurnCts;
        try { cts?.Cancel(); }
        catch (ObjectDisposedException) { /* 回合已结算 */ }
    }

    private async Task<JsonObject> SendTurnAsync(
        Slot slot, string workerId, string prompt, string notifyMode, CancellationToken ct,
        IReadOnlyList<WorkerMessageImage>? images = null)
    {
        if (!WorkerNotifyMode.IsValid(notifyMode)) notifyMode = WorkerNotifyMode.Primary;
        slot.NotifyMode = notifyMode;
        var active = ActiveSession(slot);
        if (active is not null) active.NotifyMode = notifyMode;

        if (slot.Session is null)
            return Fail(workerId, "WORKER_NOT_STARTED", slot.LastError ?? "worker not started");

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
                    // 回显只留缩略图定位（MimeType + dataUrl），全量 base64 只进 prompt，
                    // 否则每张图都会跟着 snapshot / SSE 复制好几遍。
                    Images = images is { Count: > 0 } ? EchoImages(images) : null,
                });
            }
            Changed?.Invoke(workerId);
            StartSpectator(slot);

            var turnCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            lock (slot) slot.ActiveTurnCts = turnCts;
            GrokPromptResult result;
            try
            {
                result = images is { Count: > 0 }
                    ? await slot.Session.PromptAsync(promptSessionId, BuildPromptBlocks(text, images), turnCts.Token)
                        .ConfigureAwait(false)
                    : await slot.Session.PromptAsync(promptSessionId, text, turnCts.Token).ConfigureAwait(false);
            }
            finally
            {
                lock (slot)
                {
                    if (ReferenceEquals(slot.ActiveTurnCts, turnCts)) slot.ActiveTurnCts = null;
                }
                turnCts.Dispose();
            }
            // 取消 / 报错的 stopReason 与 end_turn 一样是正常 RPC 返回：按终态结算。
            var outcome = TurnOutcome.Classify(result.StopReason);
            var status = outcome == TurnOutcomeKind.Failed ? WorkerSlotStatus.Error : WorkerSlotStatus.Idle;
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
            EndSpectator(slot, outcome == TurnOutcomeKind.Cancelled ? "cancelled" : "done");
            Inbox.Enqueue(WorkspaceId, notice);
            try { Completed?.Invoke(notice); } catch (Exception ex) { _log?.Invoke("通知回调异常：" + ex.Message); }
            Changed?.Invoke(workerId);

            return new JsonObject
            {
                ["workerId"] = workerId,
                ["duty"] = slot.Duty,
                ["status"] = slot.Status,
                ["ok"] = outcome == TurnOutcomeKind.Completed,
                ["cancelled"] = outcome == TurnOutcomeKind.Cancelled,
                ["error"] = outcome == TurnOutcomeKind.Failed ? result.StopReason ?? "failed" : null,
                ["stopReason"] = result.StopReason,
                ["assistantText"] = notice.AssistantText,
                ["writtenFiles"] = new JsonArray([.. notice.WrittenFiles.Select(f => (JsonNode?)f)]),
            };
        }
        catch (Exception ex) when (ct.IsCancellationRequested || ex is OperationCanceledException)
        {
            WorkerCompletionNotice notice;
            lock (slot)
            {
                slot.Busy = false;
                // 取消不是 worker 故障：回 Idle，保留可用性（对齐 ChatACP「Worker Cancel 不退出」）。
                slot.Status = WorkerSlotStatus.Idle;
                var cancelled = ActiveSession(slot);
                if (cancelled is not null)
                {
                    cancelled.Busy = false;
                    cancelled.Status = WorkerSlotStatus.Idle;
                }
                notice = BuildNotice(slot, writesBefore, "cancelled");
                notice.Ok = false;
                notice.Text = $"[ChatACP Worker cancelled] {slot.Label} · duty={slot.Duty}";
            }
            EndSpectator(slot, "cancelled");
            Inbox.Enqueue(WorkspaceId, notice);
            Changed?.Invoke(workerId);
            return new JsonObject
            {
                ["workerId"] = workerId,
                ["duty"] = slot.Duty,
                ["status"] = "idle",
                ["ok"] = false,
                ["cancelled"] = true,
                ["stopReason"] = "cancelled",
                ["assistantText"] = notice.AssistantText,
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
                notice.Text = string.Join('\n', $"[ChatACP Worker failed] {slot.Label} · duty={slot.Duty}", ex.Message);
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

    public async Task StopAsync(string workerId, bool force = true)
    {
        if (!_slots.TryGetValue(workerId, out var slot)) return;
        var session = slot.Session;
        if (session is null) return;
        try
        {
            if (force) await session.StopAsync().ConfigureAwait(false);
            else await session.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[{workerId}] 停止失败：{ex.Message}");
        }
        ReleaseLease(slot);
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
        // 读路径：worker 已被回收时返回空列表，让刷新按「无会话」收尾而不是抛异常。
        if (!_slots.TryGetValue(workerId, out var slot)) return [];
        lock (slot) return [.. slot.Sessions.Select(Clone)];
    }

    /// <summary>当前焦点会话（找不到焦点时退回第一个）。</summary>
    private static WorkerSessionInfo? ActiveSession(Slot slot) =>
        slot.Sessions.FirstOrDefault(s => s.LocalId == slot.ActiveLocalId) ?? slot.Sessions.FirstOrDefault();

    /// <summary>
    /// 焦点会话的本回合用量（工作台输入栏那颗 ContextDonut 的数据源，nx 取的是
    /// `activeSession.usage`）。会话未上报 usage 时返回 null，环上不画弧。
    /// </summary>
    public TurnUsage? ActiveSessionUsage(string workerId)
    {
        if (!_slots.TryGetValue(workerId, out var slot)) return null;
        lock (slot) return ActiveSession(slot)?.Usage;
    }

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
            var localId = NextLocalId(slot);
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

    /// <summary>
    /// 把磁盘上的历史会话挂回该 worker 的进程（ACP <c>session/load</c>），
    /// 作为新标签页加入并切换焦点（C4 worker 会话历史）。
    /// </summary>
    /// <summary>会话标签的本地 id：取现有最大后缀 + 1（会话会被移除，不能按 Count 推算）。</summary>
    private string NextLocalId(Slot slot)
    {
        var max = 0;
        foreach (var session in slot.Sessions)
        {
            var dash = session.LocalId.LastIndexOf('-');
            if (dash >= 0 && int.TryParse(session.LocalId[(dash + 1)..], out var n) && n > max) max = n;
        }
        return _sessionLocalId + "-" + (max + 1);
    }

    public async Task<WorkerSessionInfo?> LoadSessionAsync(string workerId, string sessionId,
        CancellationToken ct = default)
    {
        var slot = Require(workerId);
        if (slot.Session is null) throw new InvalidOperationException("worker 未启动");

        // 先登记目标会话（或清空已有同名会话的消息），再发 session/load：
        // 重放报文按 update.SessionId 路由，占位项必须在第一帧之前就在列表里，
        // 否则会被「找不到就用焦点会话」的兜底规则灌进旧标签页。
        WorkerSessionInfo target;
        var wasNew = false;
        string prevActiveLocalId;
        lock (slot)
        {
            prevActiveLocalId = slot.ActiveLocalId;
            target = slot.Sessions.FirstOrDefault(s =>
                string.Equals(s.SessionId, sessionId, StringComparison.Ordinal))!;
            if (target is null)
            {
                wasNew = true;
                target = new WorkerSessionInfo
                {
                    LocalId = NextLocalId(slot),
                    SessionId = sessionId,
                    Title = null,
                    Status = WorkerSlotStatus.Starting,
                    NotifyMode = slot.NotifyMode,
                };
                slot.Sessions.Add(target);
            }
            else if (slot.MessagesBySession.TryGetValue(target.LocalId, out var stale))
            {
                foreach (var message in stale) slot.Messages.Remove(message);
                stale.Clear();
            }

            slot.ActiveLocalId = target.LocalId;
            slot.SessionId = sessionId;
            slot.Status = WorkerSlotStatus.Starting;
            slot.Busy = true;
            slot.LastActiveAt = Now();
        }
        Changed?.Invoke(workerId);

        GrokSessionCreated created;
        try
        {
            created = await slot.Session.LoadSessionAsync(sessionId, ct: ct).ConfigureAwait(false);
        }
        catch
        {
            lock (slot)
            {
                if (wasNew) slot.Sessions.Remove(target);
                else
                {
                    // 载入失败时把标签从 Starting 状态放回，并恢复到失败前的焦点会话。
                    target.Busy = false;
                    target.Status = WorkerSlotStatus.Idle;
                }
                slot.Status = slot.Sessions.Count > 0 ? WorkerSlotStatus.Idle : WorkerSlotStatus.Error;
                slot.Busy = false;
                var restored = slot.Sessions.FirstOrDefault(s => s.LocalId == prevActiveLocalId)
                    ?? slot.Sessions.FirstOrDefault();
                slot.ActiveLocalId = restored?.LocalId ?? "";
                slot.SessionId = restored?.SessionId;
            }
            Changed?.Invoke(workerId);
            throw;
        }

        WorkerSessionInfo? reused = null;
        lock (slot)
        {
            if (!string.Equals(target.SessionId, created.SessionId, StringComparison.Ordinal))
            {
                var existing = slot.Sessions.FirstOrDefault(s =>
                    !ReferenceEquals(s, target) &&
                    string.Equals(s.SessionId, created.SessionId, StringComparison.Ordinal));
                if (existing is not null)
                {
                    // 磁盘会话已挂在另一个标签上：清掉占位，聚到已有标签。
                    if (wasNew) slot.Sessions.Remove(target);
                    slot.ActiveLocalId = existing.LocalId;
                    slot.SessionId = created.SessionId;
                    reused = Clone(existing);
                }
                else
                {
                    target.SessionId = created.SessionId;
                    slot.SessionId = created.SessionId;
                }
            }

            target.Status = WorkerSlotStatus.Idle;
            target.Busy = false;
            slot.Status = WorkerSlotStatus.Idle;
            slot.Busy = false;
            slot.LastActiveAt = Now();
        }

        if (reused is not null)
        {
            _log?.Invoke($"worker {workerId} 载入历史会话 session={created.SessionId}（复用已有标签）");
            Changed?.Invoke(workerId);
            return reused;
        }

        _log?.Invoke($"worker {workerId} 载入历史会话 session={created.SessionId}");
        Changed?.Invoke(workerId);
        return Sessions(workerId).FirstOrDefault(s =>
            string.Equals(s.SessionId, created.SessionId, StringComparison.Ordinal));
    }

    /// <summary>
    /// nx `newWorkerSession`（⋮ 菜单的「新建对话」）：清空焦点会话的消息列表，进程与本地标签都保留 ——
    /// 在本进程上另起一条 ACP 会话，`localId` 不变，故 `.session-tabs` 标签数不涨。
    /// </summary>
    public async Task<WorkerSessionInfo?> ResetSessionAsync(string workerId, CancellationToken ct = default)
    {
        var slot = Require(workerId);
        if (slot.Session is null) throw new InvalidOperationException("worker 未启动");

        var role = _options.AllowWorkerSpawn && _options.InjectMcpToWorkers == "full" ? "worker-full" : "worker-readonly";
        var servers = _options.InjectMcpToWorkers == "false" ? null : _options.McpServers?.Invoke(role);
        var created = await slot.Session.NewSessionAsync(servers, ct).ConfigureAwait(false);

        string localId;
        lock (slot)
        {
            var info = ActiveSession(slot);
            if (info is null)
            {
                localId = _sessionLocalId + "-" + (slot.Sessions.Count + 1);
                info = new WorkerSessionInfo
                {
                    LocalId = localId,
                    SessionId = created.SessionId,
                    Status = WorkerSlotStatus.Idle,
                    NotifyMode = slot.NotifyMode,
                };
                slot.Sessions.Add(info);
            }
            else
            {
                localId = info.LocalId;
                info.SessionId = created.SessionId;
                info.Status = WorkerSlotStatus.Idle;
                info.Busy = false;
            }

            slot.ActiveLocalId = localId;
            slot.SessionId = created.SessionId;
            slot.Status = WorkerSlotStatus.Idle;
            slot.Busy = false;
            slot.LastActiveAt = Now();
            if (slot.MessagesBySession.TryGetValue(localId, out var list))
            {
                // 同一条记录同时挂在聚合列表（通知摘要）与分会话列表上，两处都要清。
                foreach (var message in list) slot.Messages.Remove(message);
                list.Clear();
            }
        }

        _log?.Invoke($"worker {workerId} 新对话 session={created.SessionId}（保留标签 {localId}）");
        Changed?.Invoke(workerId);
        return Sessions(workerId).FirstOrDefault(s => s.LocalId == localId);
    }

    /// <summary>某 worker 的当前焦点会话本地 id（会话标签页的 active 判定）。</summary>
    public string? ActiveSessionLocalId(string workerId)
    {
        if (!_slots.TryGetValue(workerId, out var slot)) return null;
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

    /// <summary>切模式（ACP <c>session/set_mode</c>），与 <see cref="SetModel"/> 同为「异步下发、失败只记日志」。</summary>
    public void SetMode(string workerId, string modeId)
    {
        var slot = Require(workerId);
        _ = Task.Run(async () =>
        {
            try
            {
                var target = ActiveSession(slot);
                if (slot.Session is not null)
                {
                    await slot.Session.SetModeAsync(modeId, target?.SessionId).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[{workerId}] set_mode 失败：{ex.Message}");
            }
        });
        Changed?.Invoke(workerId);
    }

    /// <summary>改一个会话级配置项（nx `Mh` 的 config 下拉，例如 <c>reasoning_effort</c>）。</summary>
    public void SetConfigOption(string workerId, string configId, string value)
    {
        var slot = Require(workerId);
        _ = Task.Run(async () =>
        {
            try
            {
                var target = ActiveSession(slot);
                if (slot.Session is not null)
                {
                    await slot.Session.SetConfigOptionAsync(configId, value, target?.SessionId).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[{workerId}] set_config_option({configId}) 失败：{ex.Message}");
            }
        });
        Changed?.Invoke(workerId);
    }

    /// <summary>
    /// 换 agent（nx 头部 `agent-select` 的 switchAgent）：停掉旧进程、按新预设重起。
    /// 旧进程的 ACP 会话随进程一起作废，故会话表重置为一枚新会话。
    /// </summary>
    public async Task SwitchAgentAsync(string workerId, AgentPreset agent, CancellationToken ct = default)
    {
        var slot = Require(workerId);
        var current = slot.Agent?.Id ?? _options.AgentName;
        if (string.Equals(current, agent.Id, StringComparison.Ordinal)) return;

        var old = slot.Session;
        if (old is not null)
        {
            try
            {
                await old.StopAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[{workerId}] 换 agent 时停旧进程失败：{ex.Message}");
            }
        }

        // 旧进程已退出：先还额度，再按同一份客户端上限重新申请（满额就停在错误态）。
        ReleaseLease(slot);
        if (!ProcessBudget.Shared.TryAcquireWorker(_options.MaxWorkers, out var lease))
        {
            lock (slot)
            {
                slot.Session = null;
                slot.Status = WorkerSlotStatus.Error;
                slot.LastError = "客户端进程额度已满，未重起 worker";
            }
            Changed?.Invoke(workerId);
            return;
        }

        lock (slot)
        {
            slot.Agent = agent;
            slot.Lease = lease;
            slot.Session = null;
            slot.SessionId = null;
            slot.Pid = 0;
            slot.Status = WorkerSlotStatus.Starting;
            slot.Busy = false;
            slot.Messages.Clear();
            slot.MessagesBySession.Clear();
            slot.WrittenFiles.Clear();
            slot.WriteBaselines.Clear();
            slot.Sessions.Clear();
            slot.Sessions.Add(new WorkerSessionInfo
            {
                LocalId = _sessionLocalId,
                Status = WorkerSlotStatus.Starting,
                NotifyMode = slot.NotifyMode,
            });
            slot.ActiveLocalId = _sessionLocalId;
        }

        Changed?.Invoke(workerId);
        await LaunchAsync(slot, slot.ModelId, ct).ConfigureAwait(false);
        _log?.Invoke($"worker {workerId} 已切到 agent {agent.Id}");
        Changed?.Invoke(workerId);
    }

    /// <summary>
    /// 改完成通知模式（nx 头部 `notify-select`）：<c>next</c> 在 merged duty（designer+reviewer）下
    /// 不支持 —— 与服务端 <c>WorkerService.SetNotify</c> 同一条规则，返回 false 表示被拒。
    /// </summary>
    public bool SetNotifyMode(string workerId, string mode)
    {
        if (!WorkerNotifyMode.IsValid(mode)) return false;
        var slot = Require(workerId);
        if (mode == WorkerNotifyMode.Next && slot.Duty == WorkerDutyId.DesignerReviewer) return false;

        lock (slot)
        {
            slot.NotifyMode = mode;
            var active = ActiveSession(slot);
            if (active is not null) active.NotifyMode = mode;
        }
        Changed?.Invoke(workerId);
        return true;
    }

    /// <summary>停掉并移除这个 worker（nx ⋮ 菜单的「删除 Worker」）。</summary>
    public async Task RemoveAsync(string workerId)
    {
        if (!_slots.ContainsKey(workerId)) return;
        await StopAsync(workerId).ConfigureAwait(false);
        _slots.Remove(workerId, out _);
        _log?.Invoke($"worker {workerId} 已停止并删除");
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
        // 各 worker 进程彼此独立；串行停会让每个会话的宽限相加。
        var slots = _slots.Values.ToArray();
        await Task.WhenAll(slots.Select(StopSlotAsync)).ConfigureAwait(false);
        if (Inbox is IDisposable disposable) disposable.Dispose();
    }

    private static async Task StopSlotAsync(Slot slot)
    {
        try
        {
            if (slot.Session is not null) await slot.Session.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception) { /* 退出期竞态 */ }
        ReleaseLease(slot);
    }

    // ───────────────────────────── 内部 ─────────────────────────────

    /// <summary>worker 恒自动批准（§11-4）：优先 allow* 选项，其次第一个选项。</summary>
    internal static Task<string?> SelectWorkerPermission(GrokPermissionRequest request) =>
        Task.FromResult<string?>(request.Options.FirstOrDefault(o => o.Kind is "allow" or "allow_once")?.OptionId
                                  ?? request.Options.FirstOrDefault()?.OptionId);

    private void Hook(string id, Slot slot, GrokSession session)
    {
        session.Update += update => Apply(id, slot, update);
        session.FileWritten += written =>
        {
            lock (slot)
            {
                // 写前基线与 writtenFiles 一起收：第一次写入前的副本才是 diff 的左栏
                // （对齐 ChatACP rememberWriteBaseline）。
                slot.WriteBaselines.Remember(written.AbsolutePath, written.Before);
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
        // §4-7：宿主重启期间 worker 也排队；恢复后重新排空待发消息。
        session.HostReconnecting += () =>
        {
            lock (slot) slot.LastError = "agent 宿主已退出，正在恢复";
            Changed?.Invoke(id);
        };
        session.HostReconnected += () =>
        {
            lock (slot) slot.LastError = null;
            Changed?.Invoke(id);
        };
        // worker 恒自动批准（§11-4）：优先 allow* 选项，其次第一个选项。
        session.PermissionSelector = SelectWorkerPermission;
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
                case GrokUpdateKind.ToolCallUpdate:
                    if (update.ToolCall is { } call)
                    {
                        ApplyTool(slot, routed?.LocalId, call, update.Kind == GrokUpdateKind.ToolCallUpdate);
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
                    // 用量在线上有两种形态：x.ai 的会话通知把字段嵌在 usage 对象里（上面两个 Parse 取的就是它），
                    // 而 MockAgent 与主会话通路把 totalTokens / inputTokens / outputTokens 直接挂在 payload 上
                    // （MainWindowViewModel 的同一 case 就是按扁平字段读的）。两种都要认：只认嵌套形态时
                    // worker 侧永远拿不到用量，worker composer 的 ContextDonut 弧会恒为空。
                    var usage = GrokUsage.Parse(update.Payload["usage"]) ?? GrokUsage.Parse(update.Meta["usage"]);
                    if (usage is null && Json.Long(update.Payload["totalTokens"]) is { } flatTotal)
                    {
                        usage = new GrokUsage(
                            Json.Long(update.Payload["inputTokens"]),
                            Json.Long(update.Payload["outputTokens"]),
                            flatTotal,
                            null,
                            null,
                            null,
                            null);
                    }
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
            AppendSpectator(spectator, update);
        }
        Changed?.Invoke(id);
    }

    /// <summary>
    /// worker 槽位旁观的会话流：与主 Chat / worker 面板同一套流式语义——
    /// 连续同类分片并入尾行，工具按 toolCallId 原地更新（标题 / 状态 / 输出），不再一条更新一行。
    /// </summary>
    private void AppendSpectator(SubagentSpectatorUi spectator, GrokUpdate update)
    {
        var calls = _spectatorCalls.GetOrAdd(
            spectator.Id, _ => new Dictionary<string, GrokToolCall>(StringComparer.Ordinal));
        lock (spectator.Messages)
        {
            switch (update.Kind)
            {
                case GrokUpdateKind.AgentMessageChunk:
                    AppendSpectatorText(spectator, "assistant", "message", update.Text);
                    break;
                case GrokUpdateKind.AgentThoughtChunk:
                    AppendSpectatorText(spectator, "assistant", "thought", update.Text);
                    break;
                case GrokUpdateKind.ToolCall:
                case GrokUpdateKind.ToolCallUpdate:
                    if (update.ToolCall is { } toolCall) UpsertSpectatorTool(spectator, calls, toolCall);
                    break;
                case GrokUpdateKind.Plan:
                    AppendSpectatorText(spectator, "assistant", "plan", update.Text);
                    break;
                default:
                    AppendSpectatorText(spectator, "system", "system", update.Text);
                    break;
            }

            // 与 EndSpectator 同一上限：长回合不让旁观列表无界增长。
            if (spectator.Messages.Count > 400)
                spectator.Messages.RemoveRange(0, spectator.Messages.Count - 400);
        }
    }

    private static void AppendSpectatorText(SubagentSpectatorUi spectator, string role, string kind, string? text)
    {
        if (text is not { Length: > 0 }) return;
        var last = spectator.Messages.Count > 0 ? spectator.Messages[^1] : null;
        if (last is not null && last.Role == role && last.Kind == kind)
        {
            last.Text += text;
            return;
        }
        spectator.Messages.Add(new WorkerMessageRecord
        {
            Id = "sp" + (spectator.Messages.Count + 1),
            Role = role,
            Kind = kind,
            Text = text,
        });
    }

    private static void UpsertSpectatorTool(
        SubagentSpectatorUi spectator, Dictionary<string, GrokToolCall> calls, GrokToolCall call)
    {
        var key = call.ToolCallId is { Length: > 0 } id ? id : "sp_tool_" + (spectator.Messages.Count + 1);
        calls[key] = calls.TryGetValue(key, out var previous) ? GrokToolCallMerge.Combine(previous, call) : call;
        var messageId = "sp_tool_" + key;
        var record = spectator.Messages.FirstOrDefault(m => string.Equals(m.Id, messageId, StringComparison.Ordinal));
        if (record is null)
        {
            record = new WorkerMessageRecord
            {
                Id = messageId,
                Role = "assistant",
                Kind = "tool",
                Text = call.Title ?? call.ToolName ?? "",
            };
            spectator.Messages.Add(record);
        }
        if (call.Title is { Length: > 0 } title) record.Label = title;
        if (call.Kind is { Length: > 0 } kind) record.ToolKind = kind;
        if (call.Status is { Length: > 0 } status) record.Status = status;
        if (ToolPath.Of(call.Raw) is { Length: > 0 } path) record.Path = path;
        if (call.InputJson is { Length: > 0 } input) record.Detail = input;
    }

    /// <summary>
    /// ACP tool_call / tool_call_update -> 同一条工具记录。
    /// </summary>
    /// <remarks>
    /// 首帧 <c>tool_call</c> 的 title 就是工具名（`read_file`），人类可读标题、状态与输出都在后到的
    /// <c>tool_call_update</c> 里。就地改记录对象即可两侧同步：<see cref="AddMessage"/> 把同一对象
    /// 同时放进聚合列表与会话列表（见其注释）。
    /// </remarks>
    private static void ApplyTool(Slot slot, string? localId, GrokToolCall call, bool isUpdate)
    {
        var key = call.ToolCallId is { Length: > 0 } id ? id : "m" + (slot.Messages.Count + 1);
        // 合并帧供会话流投影使用：首帧的 rawInput 与末帧的 content / title / status 在同一条上。
        slot.ToolCalls[key] = slot.ToolCalls.TryGetValue(key, out var previousCall)
            ? GrokToolCallMerge.Combine(previousCall, call)
            : call;
        if (!slot.ToolRecords.TryGetValue(key, out var record))
        {
            record = new WorkerMessageRecord
            {
                Id = key,
                Role = "assistant",
                Kind = "tool",
                Label = call.Title,
                ToolKind = call.Kind,
                Status = call.Status,
                Text = call.Title ?? call.ToolName ?? "",
                Path = ToolPath.Of(call.Raw),
            };
            slot.ToolRecords[key] = record;
            AddMessage(slot, localId, record);
        }
        else
        {
            // update 才带人类可读标题；空标题不覆盖首帧已有的值。
            if (isUpdate && call.Title is { Length: > 0 } title)
            {
                record.Label = title;
                record.Text = title;
            }
            if (call.Kind is { Length: > 0 } kind) record.ToolKind = kind;
            if (call.Status is { Length: > 0 } status) record.Status = status;
        }

        if (ToolPath.Of(call.Raw) is { Length: > 0 } path) record.Path = path;
        if (call.InputJson is { Length: > 0 } input) record.Detail = input;
        if (ToolOutputOf(call.Raw) is { Length: > 0 } output)
        {
            var sections = new List<WorkerMessageDetailSection>();
            if (record.Detail is { Length: > 0 } inputJson)
            {
                sections.Add(new WorkerMessageDetailSection { Kind = "input", Label = "Input", Body = inputJson });
            }
            sections.Add(new WorkerMessageDetailSection { Kind = "output", Label = "Output", Body = output });
            record.DetailSections = sections;
        }
    }

    /// <summary>
    /// tool_call_update 的 `content` 文本。实测两种形状：mock agent 是
    /// `[{type:"text",text}]`，grok 的 ACP 是 `[{type:"content",content:{type:"text",text}}]`。
    /// </summary>
    private static string ToolOutputOf(JsonObject raw)
    {
        if (Json.Arr(raw["content"]) is not { } blocks) return "";
        var parts = new List<string>();
        foreach (var block in blocks.OfType<JsonObject>())
        {
            if (Json.Obj(block["content"]) is { } inner)
            {
                // grok 的包装层：content.text 是文本，content.{type:"image",data} 是图片。
                if (Json.StrOf(inner, "text") is { Length: > 0 } nested)
                {
                    parts.Add(nested);
                    continue;
                }
                if (Json.StrOf(inner, "type") == "image" && Json.StrOf(inner, "data") is { Length: > 0 } imageData)
                {
                    var imageMime = Json.StrOf(inner, "mimeType") ?? "image/png";
                    parts.Add($"data:{imageMime};base64,{imageData}");
                    continue;
                }
            }
            if (Json.StrOf(block, "text") is { Length: > 0 } text)
            {
                parts.Add(text);
            }
            else if (Json.StrOf(block, "type") == "image" && Json.StrOf(block, "data") is { Length: > 0 } data)
            {
                // V3.6：图片块转 data URI，详情区据此出缩略图。
                var mime = Json.StrOf(block, "mimeType") ?? "image/png";
                parts.Add($"data:{mime};base64,{data}");
            }
        }
        return string.Join("\n", parts);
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
            $"[ChatACP Worker completed] {slot.Label} · duty={slot.Duty} ({preset.LabelZh}) · status={slot.Status}",
            writes.Count > 0 ? "Writes: " + string.Join(", ", writes) : "Writes: none",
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
                AgentName = slot.Agent?.Id ?? _options.AgentName,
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
