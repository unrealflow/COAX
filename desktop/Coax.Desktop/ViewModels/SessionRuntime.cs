using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using Coax.Acp;
using Coax.Desktop.Services;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// 一个可并行的 ACP 会话：独立连接、独立会话流与运行态。
/// 主窗口只渲染 <c>ActiveSession</c> 的集合，后台会话继续收流并累计未读。
/// </summary>
public sealed class SessionRuntime
{
    /// <summary>本地标签 id（与 ACP 的 sessionId 分开：会话早期还没有 sessionId）。</summary>
    public required string LocalId { get; init; }

    /// <summary>
    /// 创建这条会话的工作区状态。后台会话写盘台账、权限卡、历史回包、用量门控都按它找属主，
    /// 不读切换后窗口「当前」的那份状态。
    /// </summary>
    public WorkspaceState? Workspace { get; set; }

    /// <summary>本会话自己的实时用量节流门：后台回合的实时值不推进当前会话的去重基线。</summary>
    public ContextBudget.LiveUsageGate LiveUsageGate { get; } = new();

    public required GrokSession Session { get; init; }

    /// <summary>
    /// 本会话最近一次回合的上下文用量：切会话时圆环按它重新投影，
    /// 避免把上一个会话的数字带到目标会话上。
    /// </summary>
    public ContextUsage? TurnUsage { get; set; }

    /// <summary>单会话保留的行上限；超出后从头部丢弃（G4：此前无上限）。</summary>
    public const int MaxRows = 20000;

    /// <summary>因上限被丢弃的行数（诊断 / 取证）。</summary>
    public int TrimmedRows { get; private set; }

    /// <summary>全量会话流（分页窗口的数据源）。</summary>
    public ObservableCollection<TranscriptRow> Rows { get; } = [];

    private readonly Lazy<PendingUpdateQueue> _pendingUpdates;

    public SessionRuntime()
    {
        Rows.CollectionChanged += OnRowsChanged;
        // 懒建 + 线程安全：读线程（入队）与 UI 线程（排空）可能同时首次触达，
        // 而溢出文件名要用构造后才赋值的 LocalId。
        _pendingUpdates = new Lazy<PendingUpdateQueue>(
            () => new PendingUpdateQueue(LocalId!), LazyThreadSafetyMode.ExecutionAndPublication);
    }

    private bool _trimScheduled;

    /// <summary>
    /// 超出上限时丢最旧的行。汇总一次（只排一次），并且不能在 CollectionChanged 事件里
    /// 改同一个集合（ObservableCollection 会抛重入），所以排到 UI 队列的下一拍再裁。
    /// </summary>
    private void OnRowsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != System.Collections.Specialized.NotifyCollectionChangedAction.Add) return;
        if (_trimScheduled || Rows.Count <= MaxRows) return;
        _trimScheduled = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(TrimToLimit, Avalonia.Threading.DispatcherPriority.Background);
    }

    /// <summary>把最旧的行裁到上限内：先从渲染窗口摘掉，再释放行内图片与工具行索引。</summary>
    private void TrimToLimit()
    {
        _trimScheduled = false;
        var overflow = Rows.Count - MaxRows;
        if (overflow <= 0) return;
        // 每次只裁本次真正溢出的行（通常 1 行）：ObservableCollection 的头部删除是整体搬移，
        // 攒成一批再删反而会在 UI 线程上卡更久。
        for (var i = 0; i < overflow && Rows.Count > 0; i++)
        {
            var row = Rows[0];
            RemoveFromDisplay(DisplayRows, row);
            if (row is ToolRow tool) ToolRows.Remove(tool.CallId);
            Rows.RemoveAt(0);
            row.Dispose();
            TrimmedRows++;
        }
    }

    /// <summary>从渲染窗口摘一行：批行里的成员要从批里摘掉，散行直接删。</summary>
    private static void RemoveFromDisplay(ObservableCollection<TranscriptRow> display, TranscriptRow row)
    {
        if (display.Remove(row)) return;
        for (var i = 0; i < display.Count; i++)
        {
            if (display[i] is not ToolBatchRow batch || !batch.Remove(row)) continue;
            if (batch.Items.Count == 0) display.Remove(batch);
            return;
        }
    }

    /// <summary>渲染窗口：只保留最近 <see cref="RowWindow"/> 行。</summary>
    public ObservableCollection<TranscriptRow> DisplayRows { get; } = [];

    public Dictionary<string, ToolRow> ToolRows { get; } = new(StringComparer.Ordinal);

    public AssistantRow? AssistantRow { get; set; }

    /// <summary>当前正在追加的思考行（ACP 的 thought 分片按它合并；遇到正文/工具即断开）。</summary>
    public ThoughtRow? ThoughtRow { get; set; }

    public UserRow? UserRow { get; set; }

    public string TurnAssistantText { get; set; } = "";

    /// <summary>本回合助手文本的分片缓冲：按时间片写回 <see cref="TurnAssistantText"/>（G4）。</summary>
    public System.Text.StringBuilder TurnAssistant { get; } = new();

    /// <summary>
    /// 宿主回合隐藏正文：编排的规划 / 修正回合只在卡片上体现结果，计划 JSON 不铺进会话流。
    /// 正文仍进 <see cref="TurnAssistant"/>，宿主结算时能读到。
    /// </summary>
    public bool SuppressAssistantOutput { get; set; }

    /// <summary>leader 会话归属存储（登记时写入；释放按这份引用走，跨工作区收尾也不错位）。</summary>
    public Services.LeaderSessionClaimStore? LeaderClaims { get; set; }

    /// <summary>接管监听：别的窗口请求接管本会话时，先释放归属再中止本窗口的在途回合。</summary>
    public IDisposable? LeaderClaimWatch { get; set; }

    /// <summary>
    /// 未决交互卡（toolCallId → 本地关闭动作）。leader 的 interaction_resolved / cancelAll
    /// 据此关闭卡片并让宿主回合以「已取消」结算，不再发第二次 JSON-RPC。
    /// </summary>
    public Dictionary<string, Action> PendingInteractionCards { get; } = new(StringComparer.Ordinal);

    /// <summary>本会话等待用户裁决的权限请求（标题 → 回包）。读线程登记、UI 线程结算，故用并发字典。</summary>
    public ConcurrentDictionary<string, TaskCompletionSource<string?>> PendingPermissions { get; } =
        new(StringComparer.Ordinal);

    public int RowWindow { get; set; } = 60;

    public ObservableCollection<PlanEntryViewModel> PlanEntries { get; set; } = [];

    public string PlanSummary { get; set; } = "";

    public int Unread { get; set; }

    /// <summary>
    /// 历史回放中：session/load 会把整段会话逐条推回来，逐条做滚动与轨迹重建代价是 O(n²)，
    /// 上万条时 UI 线程会被占满（用户看到的「载入卡死」）。回放期间先挂起这些副作用，
    /// 由 <c>FinishReplay</c> 统一补一次。
    /// </summary>
    public bool Replaying
    {
        get => _replaying;
        set
        {
            if (value && !_replaying) ReplayStartedAt = DateTimeOffset.UtcNow;
            _replaying = value;
        }
    }

    private bool _replaying;

    /// <summary>本次回放开始的时刻（进度浮条上的秒数）。</summary>
    public DateTimeOffset ReplayStartedAt { get; private set; } = DateTimeOffset.UtcNow;

    /// <summary>进度文案前缀：「正在载入历史会话」/「正在续接历史会话」。</summary>
    public string ReplayLabel { get; set; } = "正在载入历史会话";

    /// <summary>回放已应用的条数（状态栏进度用）。</summary>
    public int ReplayCount { get; set; }

    /// <summary>
    /// 待应用的 ACP 更新。回放时一次推送可达上万条，逐条 Dispatcher.Post 会排在 Normal 优先级上，
    /// 把输入/渲染一起饿死；改成先入队、再按批在 UI 线程排空。
    /// 队列自身负责合并分片、度量积压（字节 / 年龄）、背压与磁盘溢出（见 <see cref="PendingUpdateQueue"/>）。
    /// </summary>
    public PendingUpdateQueue PendingUpdates => _pendingUpdates.Value;

    /// <summary>待应用更新的估算字节数（正文 / 工具输入），用于调度日志与积压告警。</summary>
    public long PendingBytes => PendingUpdates.Bytes;

    /// <summary>最老一条待应用更新已等待的时长（队列年龄）。</summary>
    public TimeSpan PendingAge => PendingUpdates.Age;

    /// <summary>丢弃尚未应用的更新（启动失败 / 会话关闭），溢出文件一并删除。</summary>
    public void ClearPendingUpdates()
    {
        if (_pendingUpdates.IsValueCreated) _pendingUpdates.Value.Clear();
    }

    /// <summary>除行数上限外，再给单行 / 单个工具正文设字符上限（行数不约束单行字节数）。</summary>
    public const int MaxRowChars = 200_000;

    public const int MaxToolBodyChars = 400_000;

    /// <summary>
    /// 该会话的控制层：更新入队 / 时间片排空 / 回放收尾 / 队列续跑都归它，
    /// 创建运行时由视图模型注入（<see cref="SessionController"/>）。
    /// </summary>
    public SessionController Controller { get; set; } = null!;

    /// <summary>
    /// 该会话自己的回合中输入队列：后台会话完成后排空它自己的队列，
    /// 不会把别的会话排队消息发到当前会话上。
    /// </summary>
    public ObservableCollection<QueuedMessage> Queue { get; } = [];

    public bool Busy { get; set; }

    /// <summary>本会话自己的输入草稿：切标签 / 切工作区时随会话换回，A 的未发送文字不会落到 B。</summary>
    public string DraftText { get; set; } = "";

    /// <summary>本会话的待发图片：与草稿同一生命周期，切换会话时一起换。</summary>
    public ObservableCollection<ImageAttachment> PendingImages { get; } = [];

    /// <summary>本会话的会话流是否停在底部：切回时决定贴底还是恢复浏览位置。</summary>
    public bool AtBottom { get; set; } = true;

    /// <summary>本会话的会话流滚动偏移：切回时作为浏览位置恢复。</summary>
    public double ScrollOffset { get; set; }

    /// <summary>本会话的推理强度 id：composer 下拉随会话切换，不把 A 的强度显示到 B。</summary>
    public string? EffortId { get; set; }

    /// <summary>本会话的 ACP 可用命令（slash palette 按会话隔离）。</summary>
    public List<CommandItem> Commands { get; } = [];

    /// <summary>免重放续会期间丢弃本会话的回放行；按会话记，避免并行载入互相清除。</summary>
    public bool SuppressReplay { get; set; }

    /// <summary>
    /// 本会话自己的 auto-continue 续跑计数：归属会话而不是工作区 / 活动视图，
    /// 后台会话续跑、切标签、切工作区都不会把计数串到别的会话上。
    /// </summary>
    public int AutoContinues { get; set; }

    /// <summary>
    /// 本会话已完成的回合数（每次回合结束 +1）。复核回路武装时记下当前值，
    /// 只接受之后完成的回合，同一个回合不会因为重复通知而二次送审。
    /// </summary>
    public int TurnSeq { get; set; }

    /// <summary>创建会话时选定的 agent 预设：回收后的恢复按原配置重建，不跟随当前下拉。</summary>
    public AgentPreset? AgentPreset { get; set; }

    /// <summary>
    /// 这个会话实际使用的启动配置（可执行文件 / 参数 / 模型 / 强度 / 环境 / 能力位）。
    /// 回收后恢复时按它重建进程：期间改了页头强度、MCP 白名单或预设都不影响原会话。
    /// </summary>
    public GrokSessionOptions? LaunchProfile { get; set; }

    /// <summary>客户端级进程配额租约；回收 / 关闭时释放（幂等）。</summary>
    public ProcessBudget.Lease? ProcessLease { get; set; }

    /// <summary>
    /// E1：空闲 / 超额回收后进程已退出，但会话项仍留在列表里。
    /// 再激活时按 <see cref="SessionId"/> 走 <c>session/load</c> 恢复，而不是丢掉用户的页签。
    /// </summary>
    public bool Reclaimed { get; set; }

    /// <summary>正在按 session/load 恢复（防止重复激活起两个 agent）。</summary>
    public bool Rehydrating { get; set; }

    /// <summary>最近一次成为当前会话的时间（进程上限的回收顺序，不参与列表排序）。</summary>
    public DateTimeOffset LastUsedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>页头 / 标签显示标题；历史会话用磁盘标题，新会话为空。</summary>
    public string Title { get; set; } = "";

    public string SessionId { get; set; } = "";

    /// <summary>
    /// 本次运行时要载入的历史会话 id（`session/load` 在飞期间 <see cref="SessionId"/> 还是空串）；
    /// 同一会话被重复点开时靠它命中已有运行时，不会再起一个 agent。
    /// </summary>
    public string LoadingSessionId { get; set; } = "";

    public string AgentName { get; set; } = "";

    public string ModelName { get; set; } = "";

    public string StatusPill { get; set; } = "就绪";

    public string StatusText { get; set; } = "";

    public string StatusState { get; set; } = "ready";

    public string UsageText { get; set; } = "";

    public string TrajectoryTitle => string.IsNullOrWhiteSpace(Title) ? LocalId : Title;
}

/// <summary>左栏「打开的会话」条目：标签、未读点与运行态。</summary>
public sealed partial class SessionTabRow : ObservableObject
{
    public SessionTabRow(string localId, string title)
    {
        LocalId = localId;
        _title = title;
        _tip = title;
    }

    public string LocalId { get; }

    /// <summary>
    /// 这条 agent 所属工作区（规范化 cwd）。左栏的「工作区 → agent」树跨工作区展示，
    /// 点开时宿主先按它切工作区，再激活同一个 LocalId。
    /// </summary>
    public string WorkspacePath { get; set; } = "";

    [ObservableProperty]
    private string _title;

    [ObservableProperty]
    private bool _isActive;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private int _unread;

    [ObservableProperty]
    private string _status = "空闲";

    private string _tip;

    /// <summary>悬停提示：本地 id + ACP 会话 id（会话建立前只有本地 id）。</summary>
    public string Tip
    {
        get => _tip;
        set => SetProperty(ref _tip, value);
    }

    public bool HasUnread => Unread > 0;

    public string UnreadText => Unread > 99 ? "99+" : Unread.ToString();

    partial void OnUnreadChanged(int value)
    {
        OnPropertyChanged(nameof(HasUnread));
        OnPropertyChanged(nameof(UnreadText));
    }

    partial void OnTitleChanged(string value) => Tip = value;
}
