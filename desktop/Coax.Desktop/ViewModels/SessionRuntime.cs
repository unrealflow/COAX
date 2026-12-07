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
    /// 本会话的子代理生命周期（attempt_id + 通知序号去重）：
    /// 乱序的 completion 不会把新 attempt 的运行态写成旧终态。
    /// </summary>
    public SubagentAttemptTracker SubagentTracker { get; } = new();

    /// <summary>
    /// 本会话最近一次回合的上下文用量：切会话时圆环按它重新投影，
    /// 避免把上一个会话的数字带到目标会话上。
    /// </summary>
    public ContextUsage? TurnUsage { get; set; }

    /// <summary>单会话保留的行上限；超出后从头部丢弃（G4：此前无上限）。
    /// 真实会话回放实测 663 行就占约 42 MB 托管堆（每行约 63 KB 的对象图），
    /// 400 行既覆盖首屏回顾，也让真实会话的私有提交留在 300 MB 以内。</summary>
    public const int MaxRows = 400;

    /// <summary>切走时保留的行数：后台会话只留最近一段，切回来可继续浏览。
    /// 与 <see cref="MaxRows"/> 同名同值：超过 400 行本来就会被预算裁掉，1200 只是误导性常量
    /// （2026-12-03 复核结论，见 docs/design/done/2026-12-03-memory.md）。</summary>
    public const int InactiveRows = MaxRows;

    /// <summary>因上限被丢弃的行数（诊断 / 取证）。</summary>
    public int TrimmedRows { get; private set; }

    /// <summary>
    /// 被行数 / 正文预算裁掉的行（按原顺序，只存最小副本）。
    /// 「显示更早」把尾部一页复活成行重新插回 <see cref="Rows"/>，因此更早的历史不再受
    /// <see cref="MaxRows"/> 限制；档案自身受 <see cref="MaxArchivedChars"/> 约束。
    /// </summary>
    public List<RowSnapshot> ArchivedRows { get; } = [];

    /// <summary>档案正文预算：本机最长会话（1.69M 字符）几乎整段可回看，同时不保留行的对象图。</summary>
    public const int MaxArchivedChars = 1_500_000;

    /// <summary>档案行数上限（防止大量短行把列表撑长；行对象已释放，代价很小）。</summary>
    public const int MaxArchivedRows = 4_000;

    /// <summary>档案正文总量（字符）。</summary>
    public long ArchivedChars => _archivedChars;

    private long _archivedChars;

    /// <summary>从档案复活并重新插回 <see cref="Rows"/> 的行数（位于 <see cref="Rows"/> 头部）。</summary>
    public int RevealedRows { get; private set; }

    /// <summary>复活行占用的正文量：行数 / 正文字符预算都按它临时抬高，翻页后不会立刻被裁回去。</summary>
    public long RevealedChars { get; private set; }

    /// <summary>当前行数上限 = 常规上限 + 用户已翻出的历史。</summary>
    private int RowLimit => MaxRows + RevealedRows;

    /// <summary>当前正文字符上限 = 常规上限 + 用户已翻出的历史正文。</summary>
    private long CharLimit => MaxRowCharsTotal + RevealedChars;

    /// <summary>档案里还有多少行可翻（「显示更早」的剩余量）。</summary>
    public int ArchivedRemaining => ArchivedRows.Count;

    /// <summary>
    /// 「显示更早」：把档案尾部（离当前窗口最近的）一页复活成行并从 <see cref="Rows"/> 头部插回。
    /// 调用方负责在插入期间挂起显示同步并重建渲染窗口。
    /// </summary>
    public List<TranscriptRow> RevealArchived(int count)
    {
        count = Math.Min(Math.Max(0, count), ArchivedRows.Count);
        if (count == 0) return [];

        var start = ArchivedRows.Count - count;
        var page = ArchivedRows.GetRange(start, count);
        ArchivedRows.RemoveRange(start, count);
        _archivedChars -= page.Sum(s => (long)s.Chars);

        var rows = new List<TranscriptRow>(count);
        foreach (var snapshot in page) rows.Add(snapshot.Restore());
        RevealedRows += rows.Count;
        RevealedChars += rows.Sum(r => (long)r.EstimatedChars);
        return rows;
    }

    /// <summary>
    /// 会话行写入时的显示同步挂起：复活历史是「整页插回 + 重建窗口」，
    /// 不能让逐行 Add 走正常的追加 / 未读 / 追底路径。
    /// </summary>
    public bool SuppressRowEvents { get; set; }

    /// <summary>裁剪时先留副本再释放行；档案按正文预算从最旧的一端丢弃。</summary>
    private void Archive(TranscriptRow row)
    {
        if (row.Snapshot() is not { } snapshot) return;
        ArchivedRows.Add(snapshot);
        _archivedChars += snapshot.Chars;
        while (ArchivedRows.Count > MaxArchivedRows ||
               (_archivedChars > MaxArchivedChars && ArchivedRows.Count > 0))
        {
            _archivedChars -= ArchivedRows[0].Chars;
            ArchivedRows.RemoveAt(0);
        }
    }

    /// <summary>关闭 / 重置会话时丢弃档案（只释放字符串引用）。</summary>
    public void ClearArchive()
    {
        ArchivedRows.Clear();
        _archivedChars = 0;
        RevealedRows = 0;
        RevealedChars = 0;
    }

    /// <summary>当前保留行的正文总量（字符，诊断 / 取证）。</summary>
    public long RowChars => Interlocked.Read(ref _rowChars);

    private long _rowChars;

    /// <summary>
    /// 全会话保留的正文总量上限（字符）：行数达标也可能被几行大工具输出撑爆。
    /// 真实会话回放（117 MB / 2.4 万条更新）实测：4M 字符时托管活堆到 184 MB，
    /// 收尾重建渲染窗口后又涨 50 MB，直接撞 240 MB 硬上限 OOM；压到 1.6M 后活堆约 75 MB。
    /// 超过上限的旧行在这里丢弃；「显示更早」先翻 <see cref="Rows"/>，到顶后再从
    /// <see cref="ArchivedRows"/> 复活（档案只存最小副本，仍受 <see cref="MaxArchivedChars"/> 限制）。
    /// </summary>
    public const int MaxRowCharsTotal = 1_200_000;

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
        if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
        {
            Interlocked.Exchange(ref _rowChars, 0);
            ClearArchive();
            return;
        }

        if (e.NewItems is { } added)
            foreach (TranscriptRow row in added) Interlocked.Add(ref _rowChars, row.EstimatedChars);
        if (e.OldItems is { } removed)
            foreach (TranscriptRow row in removed) Interlocked.Add(ref _rowChars, -row.EstimatedChars);

        if (e.Action != System.Collections.Specialized.NotifyCollectionChangedAction.Add) return;
        if (_trimScheduled || (Rows.Count <= RowLimit && RowChars <= CharLimit)) return;
        _trimScheduled = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(TrimToLimit, Avalonia.Threading.DispatcherPriority.Background);
    }

    /// <summary>把最旧的行裁到上限内：先从渲染窗口摘掉，再释放行内图片与工具行索引。</summary>
    private void TrimToLimit()
    {
        _trimScheduled = false;
        EnforceRowBudget();
    }

    /// <summary>
    /// 按当前行内容重算正文总量并裁剪。工具正文在行创建后才增长，增量记账会低估，
    /// 所以回合收尾 / 回放收尾都调一次；必须在 UI 线程执行。
    /// </summary>
    public void EnforceRowBudget()
    {
        long total = 0;
        foreach (var row in Rows) total += row.EstimatedChars;
        Interlocked.Exchange(ref _rowChars, total);
        if (Rows.Count > RowLimit || total > CharLimit) TrimToCore(RowLimit);
    }

    /// <summary>
    /// 切到后台时只保留最近 <paramref name="keep"/> 行；被丢掉的行不在磁盘索引里，
    /// 切回后只能向上翻仍在 <see cref="Rows"/> 里的部分。不这么做时每个驻留会话会一直带着
    /// 最多 6000 行的正文 / 工具输出。
    /// </summary>
    public void TrimInactive(int keep = InactiveRows)
    {
        if (Rows.Count <= keep) return;
        if (!Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() => TrimToCore(keep),
                Avalonia.Threading.DispatcherPriority.Background);
            return;
        }
        TrimToCore(keep);
    }

    private void TrimToCore(int keep)
    {
        var target = Math.Max(0, keep);
        var trimmedBefore = TrimmedRows;
        // 行数或正文总量任一超限都继续裁；每次只删头部一行，CollectionChanged 会同步扣减重量。
        // 头部先是被「显示更早」复活的历史（RevealedRows 行）：裁到它们时只降回档案，不算常规裁剪。
        while (Rows.Count > 0 && (Rows.Count > target || RowChars > CharLimit))
        {
            var row = Rows[0];
            if (RevealedRows > 0)
            {
                RevealedRows--;
                RevealedChars = Math.Max(0, RevealedChars - row.EstimatedChars);
            }
            RemoveFromDisplay(DisplayRows, row);
            if (row is ToolRow tool) ToolRows.Remove(tool.CallId);
            Archive(row);
            Rows.RemoveAt(0);
            // 窗口起点是绝对下标：从头部丢一行，起点跟着左移，否则下次重建会多跳过一行。
            if (RowWindowStart > 0) RowWindowStart--;
            row.Dispose();
            TrimmedRows++;
        }
        if (TrimmedRows != trimmedBefore)
            StartTrace.Mark($"memory.trim rows={Rows.Count} chars={RowChars} trimmed={TrimmedRows}");
    }

    /// <summary>从渲染窗口摘一行：批行 / 截断组里的成员从容器里摘掉，散行直接删。</summary>
    private static void RemoveFromDisplay(ObservableCollection<TranscriptRow> display, TranscriptRow row)
    {
        if (display.Remove(row)) return;
        for (var i = 0; i < display.Count; i++)
        {
            switch (display[i])
            {
                case ToolBatchRow batch when batch.Remove(row):
                    if (batch.Items.Count == 0) display.Remove(batch);
                    return;
                case TruncationRow truncation when truncation.Remove(row):
                    if (truncation.Items.Count == 0) display.Remove(truncation);
                    return;
            }
        }
    }

    /// <summary>渲染窗口：从 <see cref="RowWindowStart"/> 起显示到尾部（窗口头在用户输入时冻结）。</summary>
    public ObservableCollection<TranscriptRow> DisplayRows { get; } = [];

    /// <summary>回合代次：新回合开始时递增；快照在真正扫描前比对，避免把下一回合的改动记到上一轮。</summary>
    public int TurnStamp { get; set; }

    public Dictionary<string, ToolRow> ToolRows { get; } = new(StringComparer.Ordinal);

    public AssistantRow? AssistantRow { get; set; }

    /// <summary>当前正在追加的思考行（ACP 的 thought 分片按它合并；遇到正文/工具即断开）。</summary>
    public ThoughtRow? ThoughtRow { get; set; }

    /// <summary>
    /// 会话级思考结束态（Grok 的 <c>thinking_display_mode</c>）：默认 Collapsed，
    /// Ctrl+E 在 Collapsed / Expanded 间切换，并作用于之后结束的思考。
    /// </summary>
    public FoldMode ThinkingFoldMode { get; set; } = FoldMode.Collapsed;

    public UserRow? UserRow { get; set; }

    public string TurnAssistantText { get; set; } = "";

    /// <summary>本回合的原始用户输入（回合快照的提交说明首行）。</summary>
    public string LastPrompt { get; set; } = "";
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
    /// 写 owner 时用的 cwd（<c>session/load</c> 后的真实 cwd 优先）。释放必须按同一键，
    /// 否则跨工作区载入的会话会留下一条没人清的 owner（2026-12-01 审计 D-04）。
    /// </summary>
    public string? LeaderClaimCwd { get; set; }

    /// <summary>
    /// 未决交互卡（toolCallId → 本地关闭动作）。leader 的 interaction_resolved / cancelAll
    /// 据此关闭卡片并让宿主回合以「已取消」结算，不再发第二次 JSON-RPC。
    /// </summary>
    public Dictionary<string, Action> PendingInteractionCards { get; } = new(StringComparer.Ordinal);

    /// <summary>本会话等待用户裁决的权限请求（标题 → 回包）。读线程登记、UI 线程结算，故用并发字典。</summary>
    public ConcurrentDictionary<string, TaskCompletionSource<string?>> PendingPermissions { get; } =
        new(StringComparer.Ordinal);

    /// <summary>首屏保留的行数（对齐 ChatACP <c>HISTORY_WINDOW_KEEP=400</c>）。</summary>
    public const int HistoryWindowKeep = 400;

    /// <summary>倒数第 3 个用户行及其之后整段永不裁剪（ChatACP <c>HISTORY_WINDOW_USER_TURNS</c>）。</summary>
    public const int HistoryProtectedTurns = 3;

    /// <summary>「显示更早」每次回退的行数（ChatACP <c>HISTORY_REVEAL_STEP</c>）。</summary>
    public const int HistoryRevealStep = 400;

    /// <summary>
    /// 渲染窗口起点（<see cref="Rows"/> 的下标）：0 表示从保留的最早一行显示。
    /// 用户输入 / 回放收尾时按「尾部 400 行 + 倒数第 3 个用户回合起」重算，流式更新期间冻结；
    /// -1 是回放收尾的哨兵，由视图在重建时重算。
    /// </summary>
    public int RowWindowStart { get; set; }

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

    /// <summary>除行数上限外，再给单行 / 单个工具正文设字符上限（行数不约束单行字节数）。
    /// 真实会话里的 ReadFile / diff 段很容易顶满旧上限，回放时按行放大整套 Avalonia 样式对象；
    /// 40k 单行仍能显示一段完整文件片段，64k 工具正文覆盖绝大多数命令输出。</summary>
    public const int MaxRowChars = 40_000;

    public const int MaxToolBodyChars = 64_000;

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
