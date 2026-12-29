using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Coax.Acp;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// 会话流对外部的依赖（plan §2.3 SessionStreamViewModel）：活动会话、思考显示开关、
/// 回放态、追底请求与转录回放走这里，子 VM 不直接持有窗口 VM。
/// </summary>
public interface ISessionStreamHost
{
    IUiDispatcher Ui { get; }

    SessionRuntime? ActiveSession { get; }

    bool ShowThinking { get; }

    bool ReplayActive { get; }

    /// <summary>新尾行（12 帧门槛追底）：行集合追加时由窗口侧合并排队。</summary>
    void RequestNewTail();

    /// <summary>行被上限裁掉时摘掉轨迹快照条目。</summary>
    void DropTrajectoryEntry(TranscriptRow row);

    void AddLog(string text, string category);

    /// <summary>回放页：临时运行时的更新复用同一条 Apply 渲染路径。</summary>
    void ApplyTranscriptUpdate(GrokUpdate update, SessionRuntime target);

    /// <summary>「显示更早」真的插入了更早的行：窗口侧通知视图钉回窗口顶部。</summary>
    void NotifyHistoryRevealed();
}

/// <summary>
/// 会话流（plan §2.3 / Phase 3 第 4 步）：全量行集合的分页窗口、折叠预算、未读与追底、
/// 显示归一（工具批 / 截断组）与「显示更早」的磁盘档案翻页。
/// 窗口 VM 保留同名转发属性 / 命令，AXAML 绑定与探针读取路径不变。
/// </summary>
public sealed partial class SessionStreamViewModel : ObservableObject
{
    private readonly ISessionStreamHost _host;

    public SessionStreamViewModel(ISessionStreamHost host) => _host = host;

    private static readonly ObservableCollection<TranscriptRow> EmptyDisplayRows = [];

    /// <summary>上一次归一后的顶层行签名：折叠点击只重扫签名变化的相邻截断 run。</summary>
    private SessionRuntime? _displaySnapshotRuntime;
    private readonly List<TranscriptRow> _displaySnapshotRows = [];
    private readonly List<int> _displaySnapshotSignatures = [];

    /// <summary>同一 UI 拍内连续尾追加的合并缓冲；仅累积 active 会话的 Add 行。</summary>
    private readonly List<TranscriptRow> _pendingAppends = [];
    /// <summary>跨线程（非 UI 摘除运行时）同步 pending 缓冲的锁。</summary>
    private readonly object _pendingAppendSync = new();
    private SessionRuntime? _pendingAppendRuntime;
    private bool _appendFlushQueued;
    /// <summary>当前合并批开始前 Rows 的行数（窗口起点按批内最后一个 UserRow 的到达位置算）。</summary>
    private int _pendingAppendBaseCount;

    /// <summary>
    /// 已 Add 进显示窗口但未计未读的流式行（只有它们还会续写）：离底后首次续写补计一次。
    /// 上限约束避免长期贴底只增不减；按行被计 / 吸收 / 移除 / 回底 / Reset / Rebuild 清理。
    /// </summary>
    private const int MaxUnreadPending = 256;
    private readonly Dictionary<TranscriptRow, SessionRuntime> _unreadPending = new();
    private readonly LinkedList<TranscriptRow> _unreadPendingOrder = new();

    /// <summary>探针读数：本次归一算出的变化区间与实际重扫区间（含相邻 run 扩展）。</summary>
    internal (int Lo, int Hi) LastTruncationDirty { get; private set; }
    internal (int Lo, int Hi) LastTruncationSpan { get; private set; }

    /// <summary>U-18 测试缝：追加路径走整窗 / 局部规范化的次数。</summary>
    internal int FullNormalizationsForTest { get; private set; }

    internal int LocalNormalizationsForTest { get; private set; }

    /// <summary>U-18 测试缝：追加路径在尾部 run 上做局部规范化时使用的起点。</summary>
    internal int LastNormalizeStartForTest { get; private set; }

    /// <summary>stream-append 合并测试缝：实际执行的非空批次数与最近一批行数。</summary>
    internal int AppendFlushesForTest { get; private set; }

    internal int LastAppendBatchSizeForTest { get; private set; }

    /// <summary>B3-D2 测试缝：翻页插入失败注入与诊断计数（失败次数 / 失败前已被裁掉的不可恢复行数）。</summary>
    internal Action<int>? BeforeRevealInsertForTest { get; set; }

    internal int RevealInsertFailuresForTest { get; private set; }

    internal int RevealTrimLostRowsForTest { get; private set; }

    internal string? LastRevealInsertFailTraceForTest { get; private set; }

    internal string? LastRevealTrimLostTraceForTest { get; private set; }

    /// <summary>当前会话的分页视图：只渲染 <see cref="SessionRuntime.RowWindowStart"/> 之后的尾部。</summary>
    public ObservableCollection<TranscriptRow> DisplayRows => _host.ActiveSession?.DisplayRows ?? EmptyDisplayRows;

    // ── 工作区状态往返（与 Composer / DetailsTabs 同一契约） ──

    public void RestoreFrom(WorkspaceState s)
    {
#pragma warning disable MVVMTK0034 // 恢复状态直写后备字段：窗口 VM 随后统一发绑定通知
        _unreadCount = s.UnreadCount;
        _atBottom = s.AtBottom;
#pragma warning restore MVVMTK0034
        OnPropertyChanged(nameof(UnreadCount));
        OnPropertyChanged(nameof(AtBottom));
        OnPropertyChanged(nameof(ShowJumpBottom));
        OnPropertyChanged(nameof(HasUnread));
        OnPropertyChanged(nameof(JumpBottomText));
    }

    public void SaveTo(WorkspaceState s)
    {
        s.UnreadCount = UnreadCount;
        s.AtBottom = AtBottom;
    }
    // ───────────────────────── 会话流分页 / 滚动 / 复制 / toast ─────────────────────────

    /// <summary>
    /// 首屏窗口的行数：对齐 ChatACP 的 400 条；<c>COAX_AB_ROW_WINDOW</c> 可覆盖（4–400）
    /// 用于内存 A/B，未设置时 400。
    /// </summary>
    private static readonly int HistoryKeep = ReadHistoryKeep();

    private static int ReadHistoryKeep()
    {
        var raw = Environment.GetEnvironmentVariable("COAX_AB_ROW_WINDOW");
        return int.TryParse(raw, out var n) && n is >= 4 and <= SessionRuntime.HistoryWindowKeep
            ? n
            : SessionRuntime.HistoryWindowKeep;
    }

    /// <summary>窗口头之前未显示的行数（对齐 ChatACP 的 <c>hiddenCount</c>）。</summary>
    public int HiddenEarlierCount
    {
        get
        {
            var runtime = _host.ActiveSession;
            if (runtime is null) return 0;
            // 口径只看源文件游标：预算裁掉的页内行计入游标之前，横幅不会因裁剪次数虚高或少计。
            var sourceHidden = runtime.Transcript is { } log ? log.LinesBefore(runtime.TranscriptCursor) : 0;
            if (runtime.Rows.Count == 0) return sourceHidden;
            return Math.Clamp(runtime.RowWindowStart, 0, runtime.Rows.Count) + sourceHidden;
        }
    }

    /// <summary>
    /// 是否还有更早的行未显示：窗口起点在 0 之后，或 Grok 的 <c>updates.jsonl</c> 游标之前
    /// 还有更早的事件（唯一历史来源）。
    /// </summary>
    public bool HasEarlier => HiddenEarlierCount > 0 || _host.ActiveSession?.HasTranscriptEarlier == true;

    /// <summary>第三态摘要：被行预算裁掉的历史留下的有界摘要（轮数 / 工具计数 / 早期请求）。</summary>
    public bool HasCompactionSummary => _host.ActiveSession is { CompactionSummary.Length: > 0 };

    public string CompactionText => _host.ActiveSession?.CompactionSummary ?? "";

    public string CompactionTip => HasEarlier
        ? "Folded history is still reachable: click Show earlier below to page it back from the Grok session archive."
        : "No history before the current window.";

    /// <summary>「显示更早」按钮文案：给出本次步长与未显示总数（ChatACP 的 Header 文案）。</summary>
    public string LoadEarlierText
    {
        get
        {
            var hidden = HiddenEarlierCount;
            if (hidden <= 0) return "Show earlier messages";
            var step = Math.Min(SessionRuntime.HistoryRevealStep, hidden);
            return hidden > step
                ? $"Show {step} earlier messages ({hidden} not shown)"
                : $"Show {step} earlier messages";
        }
    }

    public string LoadEarlierTip
    {
        get
        {
            var hidden = HiddenEarlierCount;
            return hidden > 0 ? $"{hidden} earlier messages are hidden" : "Earlier history is paged in from the Grok session archive";
        }
    }

    /// <summary>窗口状态变化后刷新按钮的文案与可见性（窗口起点无缓存，通知只让绑定重读）。</summary>
    internal void NotifyEarlierChanged()
    {
        OnPropertyChanged(nameof(HasEarlier));
        OnPropertyChanged(nameof(HiddenEarlierCount));
        OnPropertyChanged(nameof(LoadEarlierText));
        OnPropertyChanged(nameof(LoadEarlierTip));
        OnPropertyChanged(nameof(HasCompactionSummary));
        OnPropertyChanged(nameof(CompactionText));
        OnPropertyChanged(nameof(CompactionTip));
        // 还有更早历史时后台预取下一页：点「显示更早」只做行物化与插入，UI 不阻塞在 I/O 与 JSON 上。
        if (_host.ActiveSession is { } active) PrefetchEarlierPage(active);
    }

    /// <summary>
    /// 首屏窗口起点：保留尾部 <see cref="HistoryKeep"/> 行，并保证倒数第
    /// <see cref="SessionRuntime.HistoryProtectedTurns"/> 个用户行及其之后整段不被裁掉
    /// （ChatACP <c>tailWindowRecs</c> 的 anchor 规则：取 anchor 与尾部预算里更靠前的一个）。
    /// </summary>
    private static int ComputeWindowStart(SessionRuntime runtime) => ComputeWindowStart(runtime, runtime.Rows.Count);

    /// <summary>按指定长度计算起点：合并批里传批内最后一个 UserRow 到达时的行数，与逐行路径等价。</summary>
    private static int ComputeWindowStart(SessionRuntime runtime, int len)
    {
        var rows = runtime.Rows;
        len = Math.Clamp(len, 0, rows.Count);
        var budget = Math.Max(0, HistoryKeep);
        if (len <= budget) return 0;

        // 不足 3 个用户回合时取最早的那个：首回合超过 400 行也不折（方案 §4.6 的有意差异）。
        var anchor = -1;
        var seen = 0;
        for (var i = len - 1; i >= 0 && seen < SessionRuntime.HistoryProtectedTurns; i--)
        {
            if (rows[i] is not UserRow) continue;
            seen++;
            anchor = i;
        }

        var keepFrom = anchor >= 0 ? Math.Min(anchor, len - budget) : len - budget;
        return Math.Max(0, keepFrom);
    }


    /// <summary>会话流是否为空（显示 nx `.empty-state`）。</summary>
    public bool IsTranscriptEmpty => DisplayRows.Count == 0 && !_host.ReplayActive;

    /// <summary>会话流是否已滚到底（由视图的 ScrollChanged 回读）。</summary>
    [ObservableProperty]
    private bool _atBottom = true;

    /// <summary>离开底部后新增的行数（nx `.jump-bottom.has-unread` 的计数）。</summary>
    [ObservableProperty]
    private int _unreadCount;

    public bool ShowJumpBottom => !AtBottom || UnreadCount > 0;

    /// <summary>是否有未读（`!UnreadCount` 在 UI 框架绑定里对 int 无效，故单列一个 bool）。</summary>
    public bool HasUnread => UnreadCount > 0;

    /// <summary>未读按钮上的文案（无未读时只显示箭头，与 nx 的纯图标态一致）。</summary>
    public string JumpBottomText => UnreadCount switch { 0 => "", 1 => "1 new message", _ => $"{UnreadCount} new messages" };

    public void ReportAtBottom(bool atBottom)
    {
        // 底部状态按会话记：切回来时贴底还是恢复浏览位置由它决定。
        if (_host.ActiveSession is { } runtime) runtime.AtBottom = atBottom;
        AtBottom = atBottom;
    }

    /// <summary>
    /// 流式文本通知：离底时补计 Add 在底、尚未计过未读的同一行（只计一次）；
    /// 合并缓冲里的行由 flush 的 Add 路径统一计，不在这里抢先计。
    /// </summary>
    internal void NoteStreamedText(TranscriptRow? row)
    {
        if (row is null || AtBottom) return;
        if (row.UnreadCounted || row.IsAbsorbed) return;
        if (!_host.ShowThinking && row is ThoughtRow) return;
        lock (_pendingAppendSync)
        {
            if (_pendingAppends.Contains(row)) return;
        }
        if (!_unreadPending.TryGetValue(row, out var owner)) return;
        if (!ReferenceEquals(owner, _host.ActiveSession)) return;
        _unreadPending.Remove(row);
        _unreadPendingOrder.Remove(row);
        row.UnreadCounted = true;
        UnreadCount++;
    }

    partial void OnAtBottomChanged(bool value)
    {
        if (value)
        {
            UnreadCount = 0;
            ClearUnreadPending();
        }
        OnPropertyChanged(nameof(ShowJumpBottom));
    }

    partial void OnUnreadCountChanged(int value)
    {
        OnPropertyChanged(nameof(ShowJumpBottom));
        OnPropertyChanged(nameof(HasUnread));
        OnPropertyChanged(nameof(JumpBottomText));
    }

    /// <summary>
    /// 把全量 <see cref="Rows"/> 的增量同步进 <see cref="DisplayRows"/>。
    /// 写入可能来自 ACP 读线程（<c>AddSystem</c>/<c>AddLog</c> 里有直接调用），
    /// 所以这里先回到 UI 线程再动 ObservableCollection，避免跨线程枚举/变更崩溃。
    /// </summary>
    internal void OnRowsChanged(SessionRuntime runtime, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (!_host.Ui.CheckAccess())
        {
            var args = e;
            _host.Ui.Post(() => OnRowsChanged(runtime, args));
            return;
        }

        var display = runtime.DisplayRows;
        var active = ReferenceEquals(runtime, _host.ActiveSession);

        // 「显示更早」整页插回 + 重建窗口：逐行 Add 的追加 / 未读 / 追底路径全部让开。
        if (runtime.SuppressRowEvents)
        {
            FlushPendingAppends();
            return;
        }

        // 到达序号在进入全量集合时分配：折叠归一以此为准，窗口重建沿用原序号。
        if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Add
            && e.NewItems is { } seqAdded)
        {
            foreach (var item in seqAdded.OfType<TranscriptRow>())
                if (item.Seq == 0) item.Seq = runtime.NextRowSeq();
        }

        // 回放期冻结渲染窗口：逐条 Add 会逐条触发布局与渲染，这是首屏回放的主要耗时。
        // 收尾由 FinishReplay 的 RebuildDisplayWindow 一次重建（行数据照常进 Rows）。
        if (runtime.Replaying
            && e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Add)
        {
            FlushPendingAppends();
            return;
        }

        // 连续尾追加（active 会话）在同一 UI 拍合并，由下一拍 Send 回调批量落显示窗口。
        if (active
            && e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Add
            && e.NewItems is { } activeAdded
            && !(e.NewStartingIndex >= 0 && e.NewStartingIndex + activeAdded.Count < runtime.Rows.Count))
        {
            if (IsRuntimeUnregistered(runtime)) return;
            var flushOther = false;
            lock (_pendingAppendSync)
                flushOther = _pendingAppendRuntime is { } pending && !ReferenceEquals(pending, runtime);
            if (flushOther) FlushPendingAppends();

            var queued = false;
            lock (_pendingAppendSync)
            {
                if (_pendingAppends.Count == 0)
                    _pendingAppendBaseCount = Math.Max(0, runtime.Rows.Count - activeAdded.Count);
                _pendingAppendRuntime = runtime;
                foreach (var item in activeAdded)
                    if (item is TranscriptRow row) _pendingAppends.Add(row);
                if (!_appendFlushQueued)
                {
                    _appendFlushQueued = true;
                    queued = true;
                }
            }
            if (queued) _host.Ui.Post(FlushPendingAppends, UiDispatchPriority.Send);
            return;
        }

        // 其它变更（Remove / Reset / 中段插入 / 后台会话尾追加）先落完已合并的尾追加。
        FlushPendingAppends();

        switch (e.Action)
        {
            case System.Collections.Specialized.NotifyCollectionChangedAction.Add
                when e.NewItems is { } added:
                // 中段插入（Super agent 压缩卡按摘要边界 Insert）不能按到达顺序追到窗口末尾：
                // 全量行已经按真实时序落在中间，逐行追加会让条目无视时间总排到最后。
                // 插入稀有，整窗按新集合重建，顺序与折叠归一都重新算。
                if (e.NewStartingIndex >= 0 && e.NewStartingIndex + added.Count < runtime.Rows.Count)
                {
                    if (runtime.RowWindowStart > e.NewStartingIndex) runtime.RowWindowStart += added.Count;
                    RebuildDisplay(runtime);
                    if (active && AtBottom) _host.RequestNewTail();
                    break;
                }
                var addedRows = new List<TranscriptRow>(added.Count);
                foreach (var item in added)
                    if (item is TranscriptRow row) addedRows.Add(row);
                var addedVisible = AppendDisplayRows(runtime, addedRows);
                // 窗口头冻结（ChatACP 的 2026-09-08 方案）：流式新增不重算窗口，只在用户输入时按
                // 「尾部 400 行 + 倒数第 3 个用户回合起」重算；窗口起点稳定，行 key 不平移。
                var userInput = addedRows.Any(item => item is UserRow);
                if (userInput)
                {
                    var start = ComputeWindowStart(runtime);
                    // 用户显式展开的历史不回收（体验优先）：只允许继续前移，不把起点改大。
                    // 默认窗口头（未展开）按 ChatACP 语义随新回合重算，允许变大以收住可见行数。
                    if (runtime.RowWindowPinned && runtime.RowWindowStart >= 0)
                        start = Math.Min(start, runtime.RowWindowStart);
                    // 数据层只裁到折叠底：起点本来就会随裁剪左移，不需要先把窗口压回 0。
                    if (start != runtime.RowWindowStart)
                    {
                        runtime.RowWindowStart = start;
                        RebuildDisplay(runtime);
                    }
                }
                // 新尾行：按 ChatACP 的 12 帧门槛追底（流式分片走 FollowRequested 的 2 帧路径）。
                if (active) _host.RequestNewTail();
                if (active && !AtBottom && addedVisible > 0) UnreadCount += addedVisible;
                break;
            case System.Collections.Specialized.NotifyCollectionChangedAction.Remove
                when e.OldItems is { } removed:
                foreach (var item in removed.OfType<TranscriptRow>())
                {
                    ForgetUnreadPending(item);
                    RemoveDisplayRow(runtime, item);
                    // 行被上限裁掉时同步摘掉轨迹条目：轨迹快照不该把已释放的工具行（含段正文）留住。
                    if (active) _host.DropTrajectoryEntry(item);
                }
                break;
            case System.Collections.Specialized.NotifyCollectionChangedAction.Reset:
                ReleaseDisplayRows(display);
                display.Clear();
                runtime.RowWindowStart = 0;
                runtime.RowWindowPinned = false;
                if (active)
                {
                    UnreadCount = 0;
                    ClearUnreadPending();
                }
                else
                {
                    ForgetUnreadPendingFor(runtime);
                }
                break;
        }

        RefreshDisplaySnapshot(runtime);
        if (!active) return;
        NotifyEarlierChanged();
        OnPropertyChanged(nameof(IsTranscriptEmpty));
    }

    /// <summary>
    /// 追加一行到渲染窗口。连续同族工具行按 nx 的批规则合并成一行
    /// （read|list|search|fetch 一批、execute 一批）；
    /// 折叠单位是「工具 run + 其间已完成的思考」，组收起只留组头，
    /// 连续可折叠行超过 10 条时再收进一个通用截断组（Grok 的 truncation run）。
    /// </summary>
    private void AppendDisplayRow(SessionRuntime runtime, TranscriptRow row) =>
        AppendDisplayRows(runtime, [row]);

    /// <summary>
    /// 批量追加显示行：先过滤被吸收 / 隐藏思考，再一次性 AddRange；
    /// 尾部局部归一只扫一次尾部 run，末行不在尾部时回退整窗规范化。
    /// </summary>
    private int AppendDisplayRows(SessionRuntime runtime, IReadOnlyList<TranscriptRow> rows)
    {
        var display = runtime.DisplayRows;
        var visible = new List<TranscriptRow>(rows.Count);
        foreach (var row in rows)
        {
            if (row.IsAbsorbed) continue;
            if (!_host.ShowThinking && row is ThoughtRow) continue;
            visible.Add(row);
        }
        if (visible.Count == 0) return 0;

        display.AddRange(visible);
        if (display.Count == 0 || !ReferenceEquals(display[^1], visible[^1]))
        {
            // 新行不在显示窗口尾部：复用既有整窗路径，保持与整窗规范化完全一致。
            AppendFullNormalize(display, runtime);
            return CountNewVisibleRows(visible);
        }

        // 追加只可能改变尾部 run：从尾部向前找到第一个断行（及相邻的思考 / 收起态批行），
        // 只在这一段上重走归一并只重扫受影响的截断 run；整批 flush 只算一次局部规范化。
        var start = FindTailNormalizeStart(display);
        LocalNormalizationsForTest++;
        LastNormalizeStartForTest = start;
        NormalizeDisplayRuns(display, runtime, start);
        CollapseTruncation(display, start, display.Count);
        return CountNewVisibleRows(visible);
    }

    /// <summary>本次追加留下的新可见行数：被相邻思考吸收的行并入已有思考，不另计一条。</summary>
    private static int CountNewVisibleRows(IReadOnlyList<TranscriptRow> visible)
    {
        var counted = 0;
        for (var i = 0; i < visible.Count; i++)
            if (!visible[i].IsAbsorbed) counted++;
        return counted;
    }

    /// <summary>
    /// 把同一拍内合并的尾追加一次性落进显示窗口：批量 AddRange、一次尾部局部归一、
    /// 一次追底 / 未读 / 快照与横幅刷新。切换会话、重建与释放入口都会先调用它。
    /// </summary>
    internal void FlushPendingAppends()
    {
        if (!_host.Ui.CheckAccess())
        {
            var shouldPost = false;
            lock (_pendingAppendSync)
            {
                if (_pendingAppends.Count == 0 || _pendingAppendRuntime is null)
                {
                    _pendingAppendRuntime = null;
                    _pendingAppendBaseCount = 0;
                    _pendingAppends.Clear();
                    _appendFlushQueued = false;
                    return;
                }
                if (!_appendFlushQueued)
                {
                    _appendFlushQueued = true;
                    shouldPost = true;
                }
            }
            if (shouldPost) _host.Ui.Post(FlushPendingAppends, UiDispatchPriority.Send);
            return;
        }

        SessionRuntime? runtime;
        TranscriptRow[] rows;
        int baseCount;
        lock (_pendingAppendSync)
        {
            if (_pendingAppends.Count == 0 || _pendingAppendRuntime is null)
            {
                // 空批也清掉残留的 pending 运行时与队列标记。
                _pendingAppendRuntime = null;
                _pendingAppendBaseCount = 0;
                _pendingAppends.Clear();
                _appendFlushQueued = false;
                return;
            }
            // 摘行 / 移出工作区可能在锁外并发发生：锁内先复查，已失效就整批丢弃。
            if (IsRuntimeUnregistered(_pendingAppendRuntime))
            {
                _pendingAppendRuntime = null;
                _pendingAppendBaseCount = 0;
                _pendingAppends.Clear();
                _appendFlushQueued = false;
                return;
            }
            _appendFlushQueued = false;
            runtime = _pendingAppendRuntime;
            _pendingAppendRuntime = null;
            baseCount = _pendingAppendBaseCount;
            _pendingAppendBaseCount = 0;
            rows = _pendingAppends.ToArray();
            _pendingAppends.Clear();
        }

        var active = ReferenceEquals(runtime, _host.ActiveSession);
        var lastUserIndex = -1;
        for (var i = 0; i < rows.Length; i++)
            if (rows[i] is UserRow) lastUserIndex = i;

        var appended = 0;
        // 摘行复查与显示写入收进运行时同步门：与 DetachRows / 工作区移除交错时绝不写已摘除 runtime。
        var wrote = runtime.TryWriteRows(
            () => !IsRuntimeUnregistered(runtime),
            () =>
            {
                AppendFlushesForTest++;
                LastAppendBatchSizeForTest = rows.Length;
                // 合并 flush 发生在集合事件之外：归一期间延后被吸收思考的同步摘除，避免重入显示窗口。
                var previousSuspend = runtime.SuspendAbsorbedRemoval;
                runtime.SuspendAbsorbedRemoval = true;
                try
                {
                    appended = AppendDisplayRows(runtime, rows);
                    if (lastUserIndex >= 0)
                    {
                        // 窗口起点按批内最后一个 UserRow 到达时的行数算，批内后续行不计入。
                        var start = ComputeWindowStart(runtime, baseCount + lastUserIndex + 1);
                        if (runtime.RowWindowPinned && runtime.RowWindowStart >= 0)
                            start = Math.Min(start, runtime.RowWindowStart);
                        if (start != runtime.RowWindowStart)
                        {
                            runtime.RowWindowStart = start;
                            RebuildDisplay(runtime);
                        }
                    }
                }
                finally
                {
                    runtime.SuspendAbsorbedRemoval = previousSuspend;
                }

                // 挂起结束后统一摘除归一期间被吸收的思考行（集合事件内由集合派发末尾兜底）。
                runtime.FlushAbsorbedRemovals();
            });
        if (!wrote) return;

        if (active) NoteAddedRowsForUnread(runtime, rows);
        if (active) MarkEntering(rows);
        if (active) _host.RequestNewTail();
        if (active && !AtBottom && appended > 0) UnreadCount += appended;

        RefreshDisplaySnapshot(runtime);
        if (!active) return;
        NotifyEarlierChanged();
        OnPropertyChanged(nameof(IsTranscriptEmpty));
    }

    /// <summary>追加行入场（BACKLOG §14）：只在贴底跟随时给本批最多 4 行打一次 160 ms 标记。
    /// 标记会在 180 ms 后统一清除，滚动复用容器因此不会重播入场。</summary>
    private readonly List<TranscriptRow> _enteringRows = [];

    private bool _enterScheduled;

    private void MarkEntering(TranscriptRow[] rows)
    {
        if (!AtBottom || !MotionPolicy.Enabled) return;
        var marked = 0;
        foreach (var row in rows)
        {
            if (row.IsAbsorbed || row.IsEntering) continue;
            if (marked >= 4) break;
            row.IsEntering = true;
            _enteringRows.Add(row);
            marked++;
        }
        if (marked == 0 || _enterScheduled) return;
        _enterScheduled = true;
        UiRun.Once(TimeSpan.FromMilliseconds(180), () =>
        {
            _enterScheduled = false;
            foreach (var row in _enteringRows) row.IsEntering = false;
            _enteringRows.Clear();
        });
    }

    /// <summary>运行时已摘行或已移出所属工作区：延迟 flush 不得再写入它。</summary>
    private static bool IsRuntimeUnregistered(SessionRuntime runtime) =>
        runtime.RowsDetached || (runtime.Workspace is { } owner && !owner.Sessions.Contains(runtime));

    private bool IsUnreadVisible(TranscriptRow row) =>
        !row.IsAbsorbed && (_host.ShowThinking || row is not ThoughtRow);

    internal int UnreadPendingCountForTest => _unreadPending.Count;

    private void TrackUnreadPending(TranscriptRow row, SessionRuntime runtime)
    {
        if (row.IsAbsorbed || row is not IStreamingRow) return;
        if (!_unreadPending.TryAdd(row, runtime)) return;
        _unreadPendingOrder.AddLast(row);
        if (_unreadPendingOrder.Count <= MaxUnreadPending) return;
        var oldest = _unreadPendingOrder.First!.Value;
        _unreadPendingOrder.RemoveFirst();
        _unreadPending.Remove(oldest);
        // 淘汰后标记已计：该行续写不再被当作待补计行，永久跳过。
        oldest.UnreadCounted = true;
    }

    private void ForgetUnreadPending(TranscriptRow row)
    {
        if (!_unreadPending.Remove(row)) return;
        _unreadPendingOrder.Remove(row);
    }

    /// <summary>思考行被吸收时同步移除未读待补计条目（非 UI 线程投递回 UI）。</summary>
    internal void ForgetUnreadPendingRow(TranscriptRow row)
    {
        if (!_host.Ui.CheckAccess())
        {
            try
            {
                _host.Ui.Post(() => ForgetUnreadPending(row));
            }
            catch (Exception)
            {
                // 调度器不可用（窗口关闭）：降级直接清，且不让异常从 DetachRows 冒出。
                ForgetUnreadPending(row);
            }
            return;
        }
        ForgetUnreadPending(row);
    }

    /// <summary>会话切换 / 释放 / 摘行时按 owner 清掉未读待补计条目（非 UI 线程投递回 UI）。</summary>
    internal void ForgetUnreadPendingFor(SessionRuntime runtime)
    {
        if (!_host.Ui.CheckAccess())
        {
            try
            {
                _host.Ui.Post(() =>
                {
                    // 目标运行时已重新成为当前会话：晚到的清理不再动它的待补计条目。
                    if (ReferenceEquals(_host.ActiveSession, runtime)) return;
                    ForgetUnreadPendingForCore(runtime);
                });
            }
            catch (Exception)
            {
                ForgetUnreadPendingForCore(runtime);
            }
            return;
        }
        ForgetUnreadPendingForCore(runtime);
    }

    private void ForgetUnreadPendingForCore(SessionRuntime runtime)
    {
        if (_unreadPending.Count == 0) return;
        List<TranscriptRow>? stale = null;
        foreach (var pair in _unreadPending)
            if (ReferenceEquals(pair.Value, runtime)) (stale ??= []).Add(pair.Key);
        if (stale is null) return;
        foreach (var row in stale)
        {
            _unreadPending.Remove(row);
            _unreadPendingOrder.Remove(row);
        }
    }

    /// <summary>会话切换后只保留当前 owner 的待补计条目，其余一并清掉。</summary>
    internal void ForgetUnreadPendingExcept(SessionRuntime? active)
    {
        if (!_host.Ui.CheckAccess())
        {
            try
            {
                _host.Ui.Post(() =>
                {
                    // 目标已不是当前会话（期间又切走）：不按旧目标误清别的会话的待补计条目。
                    if (!ReferenceEquals(_host.ActiveSession, active)) return;
                    ForgetUnreadPendingExceptCore(active);
                });
            }
            catch (Exception)
            {
                ForgetUnreadPendingExceptCore(active);
            }
            return;
        }
        ForgetUnreadPendingExceptCore(active);
    }

    private void ForgetUnreadPendingExceptCore(SessionRuntime? active)
    {
        if (_unreadPending.Count == 0) return;
        List<TranscriptRow>? stale = null;
        foreach (var pair in _unreadPending)
            if (!ReferenceEquals(pair.Value, active)) (stale ??= []).Add(pair.Key);
        if (stale is null) return;
        foreach (var row in stale)
        {
            _unreadPending.Remove(row);
            _unreadPendingOrder.Remove(row);
        }
    }

    private void ClearUnreadPending()
    {
        _unreadPending.Clear();
        _unreadPendingOrder.Clear();
    }

    /// <summary>Add 批次落显示后记未读：离底按可见行计并标已计；贴底只登记「已 Add 未计」待续写补计。</summary>
    private void NoteAddedRowsForUnread(SessionRuntime runtime, IReadOnlyList<TranscriptRow> rows)
    {
        if (AtBottom)
        {
            for (var i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                if (!IsUnreadVisible(row))
                {
                    ForgetUnreadPending(row);
                    continue;
                }
                TrackUnreadPending(row, runtime);
            }
            return;
        }
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            ForgetUnreadPending(row);
            if (IsUnreadVisible(row)) row.UnreadCounted = true;
        }
    }

    /// <summary>丢弃属于指定运行时的合并尾追加（会话释放 / 终结前可跨线程同步调用）。</summary>
    internal void DiscardPendingAppends(SessionRuntime runtime)
    {
        lock (_pendingAppendSync)
        {
            if (!ReferenceEquals(_pendingAppendRuntime, runtime)) return;
            _pendingAppendRuntime = null;
            _pendingAppendBaseCount = 0;
            _pendingAppends.Clear();
            _appendFlushQueued = false;
        }
    }

    private void AppendFullNormalize(IList<TranscriptRow> display, SessionRuntime? runtime)
    {
        FullNormalizationsForTest++;
        LastNormalizeStartForTest = 0;
        NormalizeDisplayRuns(display, runtime);
        CollapseTruncation(display);
    }

    /// <summary>尾部 run 起点：折叠成员里按相邻关系工作的行（思考 / 收起态批行）一并纳入，等价整窗。</summary>
    private static int FindTailNormalizeStart(IList<TranscriptRow> display)
    {
        if (display.Count == 0) return 0;
        var start = display.Count;
        while (start > 0 && IsFoldRunMember(display[start - 1])) start--;
        while (start > 0 && (display[start - 1] is ThoughtRow || display[start - 1] is ToolBatchRow { IsOpen: false }))
            start--;
        return Math.Clamp(start, 0, display.Count - 1);
    }

    private static bool IsFoldRunMember(TranscriptRow row) =>
        DisplayKindOf(row) is DisplayRowKind.Tool or DisplayRowKind.Batch or DisplayRowKind.Thought;

    /// <summary>批行至少还有一个收起态成员，才能继续做 verb run 的组头。</summary>
    private static bool IsMemberBatch(ToolBatchRow batch) =>
        batch.Items.Count > 0
        && batch.Items.All(i => ToolBatchRow.IsRunMember(i))
        && batch.Items.Any(i => i.FoldMode == FoldMode.Collapsed);

    private static void AddDisplayRowCore(IList<TranscriptRow> display, TranscriptRow row) =>
        display.Add(row);

    /// <summary>
    /// 重整渲染窗口：把相邻的工具 / 已完成思考并入同一个组头。
    /// 组头固定在该组最早条目（含前置思考）的位置；组内条目按到达序号排序，
    /// 展开后恢复「工具 → 思考 → 工具」的交错顺序。正文 / edit / MCP / 展开行是断行。
    /// </summary>
    internal static void NormalizeDisplayRuns(IList<TranscriptRow> display, SessionRuntime? source = null) =>
        NormalizeDisplayRuns(display, source, 0);

    /// <summary>只重整 <paramref name="startIndex"/> 起的尾部片段；整窗路径等价于 startIndex = 0。</summary>
    internal static void NormalizeDisplayRuns(IList<TranscriptRow> display, SessionRuntime? source, int startIndex)
    {
        if (display.Count == 0) return;
        startIndex = Math.Clamp(startIndex, 0, display.Count - 1);
        // 收起态组头里有工具被展开（Ctrl+E / 单条展开）：先还原成按序号排列的独立行，
        // 展开内容留在原时序位置；工具重新收起后由下面的扫描重新成组。
        DissolvePartiallyExpandedBatches(display, startIndex);
        // 兜住回放 / 旧窗口里的两行思考；合并同步落到全量数据源，重建窗口后不会再吸收一次。
        MergeAdjacentThoughts(display, source, startIndex);

        var count = display.Count - startIndex;
        if (count <= 0) return;
        var rows = new DisplayRowInput[count];
        for (var i = 0; i < count; i++)
            rows[i] = new DisplayRowInput(display[startIndex + i].Seq, DisplayKindOf(display[startIndex + i]));

        // 从后往前合并：区间内的成员行被移除，前面的下标不受影响。
        var runs = DisplayOrderContract.BuildRuns(rows);
        for (var r = runs.Count - 1; r >= 0; r--)
            MergeToolEntries(display, startIndex + runs[r].Start, startIndex + runs[r].End);
    }

    /// <summary>
    /// 收起态组头里有工具被展开时解散该组：工具与思考按到达序号插回组头的位置，
    /// 展开内容在原时序位置显示；全部工具重新收起后由归一扫描重新成组。
    /// 思考自己的 FoldMode 只控制正文，不影响它留在组内。
    /// </summary>
    private static void DissolvePartiallyExpandedBatches(IList<TranscriptRow> display, int startIndex)
    {
        for (var i = startIndex; i < display.Count; i++)
        {
            if (display[i] is not ToolBatchRow { IsOpen: false } batch) continue;
            if (batch.Items.All(item => item.FoldMode == FoldMode.Collapsed)) continue;

            var entries = batch.TakeEntries().OrderBy(item => item.Seq).ToList();
            display.RemoveAt(i);
            batch.Dispose();
            var at = i;
            foreach (var entry in entries) display.Insert(at++, entry);
            i = at - 1;
        }
    }

    /// <summary>
    /// 相邻两行思考合并成一条（两条工具调用之间最多一条思考）。
    /// 合并同时落到全量数据源：被吸收的一行从 <see cref="SessionRuntime.Rows"/> 摘掉，
    /// 否则「归一 → 全量重建 → 再归一」会把同一段正文再拼一次（A+B → A+B+B）。
    /// </summary>
    private static void MergeAdjacentThoughts(IList<TranscriptRow> display, SessionRuntime? source, int startIndex)
    {
        for (var i = display.Count - 1; i > startIndex; i--)
        {
            if (display[i] is not ThoughtRow right || display[i - 1] is not ThoughtRow left) continue;
            left.Absorb(right);
            display.RemoveAt(i);
            source?.DropAbsorbedThought(right, left);
        }
    }

    /// <summary>归一扫描里的行角色：工具 / 既有收起组头 / 已完成思考参与合并，其余都是断行。</summary>
    private static DisplayRowKind DisplayKindOf(TranscriptRow row) => row switch
    {
        ToolRow tool when ToolBatchRow.IsRunMember(tool) && tool.FoldMode == FoldMode.Collapsed
            => DisplayRowKind.Tool,
        // 展开的组头不再参与合并：用户刚点开它，下一拍把它并进相邻 run 会让整行消失 /
        // 行序重排，表现为点击后会话流跳动。
        ToolBatchRow batch when !batch.IsOpen && IsMemberBatch(batch) => DisplayRowKind.Batch,
        // 运行中的思考保留实时预览行；结束后（Collapsed / Preview / Expanded）随组折叠。
        ThoughtRow { IsRunning: false } => DisplayRowKind.Thought,
        ThoughtRow => DisplayRowKind.Break,
        TruncationRow => DisplayRowKind.Truncation,
        // 上下文压缩卡是散文段边界：不并入工具组 / 思考组，也不进截断组（§4 折叠契约）。
        CompactionRow => DisplayRowKind.Break,
        _ => DisplayRowKind.Break,
    };

    /// <summary>
    /// 把 <c>[start, end)</c> 里的工具与思考收进同一个组头；组头放在该组最早条目的位置。
    /// 组内条目按到达序号排序（工具 + 思考交错），展开后由模板按这份顺序输出。
    /// </summary>
    private static void MergeToolEntries(IList<TranscriptRow> display, int start, int end)
    {
        var entries = new List<TranscriptRow>(Math.Max(0, end - start));
        ToolBatchRow? host = null;
        var hostCreated = false;
        for (var i = start; i < end; i++)
        {
            switch (display[i])
            {
                case ToolBatchRow { IsOpen: false } batch:
                    if (host is null)
                    {
                        // 宿主保留自己的条目：判定集合未变时直接复用，不搬移。
                        host = batch;
                        entries.AddRange(batch.Entries);
                    }
                    else
                    {
                        entries.AddRange(batch.TakeEntries());
                    }
                    break;
                case ToolRow { FoldMode: FoldMode.Collapsed } tool when ToolBatchRow.IsRunMember(tool):
                    if (host is null)
                    {
                        host = new ToolBatchRow(ToolBatchRow.FamilyOf(tool)!);
                        hostCreated = true;
                    }
                    entries.Add(tool);
                    break;
                case ThoughtRow { IsRunning: false } thought:
                    entries.Add(thought);
                    break;
                default:
                    // 归一扫描已把其它角色当断行；这里保底放弃这段合并，不搬移任何行。
                    return;
            }
        }
        if (host is null) return;

        entries.Sort((a, b) => a.Seq.CompareTo(b.Seq));

        // 已经是一段完整的组头：条目集合不变就只调顺序，不 RemoveAt / Insert，容器不重建。
        var sameEntries = !hostCreated && SameEntrySet(host, entries);
        if (sameEntries && end - start == 1)
        {
            ReorderEntries(host, entries);
            return;
        }

        // 段内除宿主外的行离开窗口；宿主留在原位，自然落到段起点（最早条目）。
        for (var i = end - 1; i >= start; i--)
        {
            if (!hostCreated && ReferenceEquals(display[i], host)) continue;
            var row = display[i];
            display.RemoveAt(i);
            if (row is ToolBatchRow batch && !ReferenceEquals(batch, host)) batch.Dispose();
        }
        if (hostCreated) display.Insert(start, host);
        if (sameEntries)
        {
            ReorderEntries(host, entries);
            return;
        }
        var firstTool = entries.OfType<ToolRow>().FirstOrDefault();
        bool? initialOpen = hostCreated && firstTool is not null ? firstTool.GroupOpen : null;
        host.SetEntries(entries, initialOpen);
    }

    /// <summary>组内条目集合（按引用）是否与目标一致：顺序不同交给 Move 调序。</summary>
    private static bool SameEntrySet(ToolBatchRow host, List<TranscriptRow> entries)
    {
        if (host.Entries.Count != entries.Count) return false;
        var set = new HashSet<TranscriptRow>(host.Entries, ReferenceEqualityComparer.Instance);
        for (var i = 0; i < entries.Count; i++)
        {
            Interlocked.Increment(ref _sameEntrySetChecksForTest);
            if (!set.Contains(entries[i])) return false;
        }
        return true;
    }

    private static long _sameEntrySetChecksForTest;
    private static long _reorderMovesForTest;

    /// <summary>U-18 测试缝：SameEntrySet 逐项核对次数与 ReorderEntries 实际 Move 次数。</summary>
    internal static long SameEntrySetChecksForTest => Interlocked.Read(ref _sameEntrySetChecksForTest);

    internal static long ReorderMovesForTest => Interlocked.Read(ref _reorderMovesForTest);

    internal static void ResetNormalizeCountersForTest()
    {
        Interlocked.Exchange(ref _sameEntrySetChecksForTest, 0);
        Interlocked.Exchange(ref _reorderMovesForTest, 0);
    }

    internal static void ReorderEntriesForTest(ToolBatchRow host, List<TranscriptRow> entries) =>
        ReorderEntries(host, entries);

    /// <summary>集合不变时的顺序调整：两端顺序一致时零通知；否则按目标序映射逐位 Move，保住容器。</summary>
    private static void ReorderEntries(ToolBatchRow host, List<TranscriptRow> entries)
    {
        ReorderByTarget(host.Entries, entries);
        var tools = new List<ToolRow>(host.Items.Count);
        foreach (var entry in entries)
            if (entry is ToolRow tool) tools.Add(tool);
        ReorderByTarget(host.Items, tools);
    }

    private static void ReorderByTarget<T>(ObservableCollection<T> list, List<T> desired) where T : class
    {
        if (list.Count != desired.Count) return;
        var same = true;
        for (var i = 0; i < desired.Count; i++)
        {
            if (ReferenceEquals(list[i], desired[i])) continue;
            same = false;
            break;
        }
        if (same) return;

        var positions = new Dictionary<T, int>(list.Count, (IEqualityComparer<T>)ReferenceEqualityComparer.Instance);
        for (var i = 0; i < list.Count; i++) positions[list[i]] = i;
        for (var target = 0; target < desired.Count; target++)
        {
            var item = desired[target];
            if (!positions.TryGetValue(item, out var current)) continue;
            if (current == target) continue;
            list.Move(current, target);
            Interlocked.Increment(ref _reorderMovesForTest);
            var lo = Math.Min(current, target);
            var hi = Math.Max(current, target);
            for (var k = lo; k <= hi; k++) positions[list[k]] = k;
        }
    }

    /// <summary>
    /// 截断组（Grok 的 truncation run）：连续收起态工具 / 折叠思考超过 11 条时，
    /// 组头放在 run 起点（「N more」），隐藏紧随其后的条目；最新的 10 条留在组外原位。
    /// </summary>
    internal static void CollapseTruncation(IList<TranscriptRow> rows, bool fullScan = false)
    {
        if (fullScan)
        {
            DissolveAllTruncations(rows);
            var slots = new TruncationRunContract.Slot[rows.Count];
            for (var i = 0; i < rows.Count; i++)
                slots[i] = TruncationSlot(rows[i]);
            // 从后往前收组：前面的下标不受已插入组头影响。
            var runs = TruncationRunContract.FindRuns(slots);
            for (var r = runs.Count - 1; r >= 0; r--)
                CollapseRun(rows, runs[r].Start, runs[r].End);
            return;
        }

        // 尾段可能已有截断组：先还原，再按最新行数重建（保留展开态）。
        var wasOpen = false;
        while (DissolveTailTruncation(rows, out var open)) wasOpen |= open;

        var tailStart = rows.Count;
        while (tailStart > 0 && IsTruncationMember(rows[tailStart - 1])) tailStart--;
        CollapseRun(rows, tailStart, rows.Count, wasOpen);
    }

    /// <summary>
    /// 只重扫 <c>[start, end)</c> 及其相邻的完整截断 run：已有组与周边成员仍一致时原样保留
    /// （组对象引用不变，容器不重建）；只拆开 / 重建受影响的组。
    /// fullScan 留给批量折叠（E / Ctrl+E）与历史重建。
    /// </summary>
    internal static (int Start, int End) CollapseTruncation(IList<TranscriptRow> rows, int start, int end)
    {
        if (rows.Count == 0) return (0, 0);
        start = Math.Clamp(start, 0, rows.Count);
        end = Math.Clamp(end, start, rows.Count);
        if (start == end) return (start, end);

        // 扩到完整 run 边界：相邻成员 / 既有截断组都算同一段。
        while (start > 0 && IsTruncationEdge(rows[start - 1])) start--;
        while (end < rows.Count && IsTruncationEdge(rows[end])) end++;

        for (var i = start; i < end; i++)
        {
            if (rows[i] is not TruncationRow group) continue;
            if (TruncationGroupIsCurrent(rows, i, group)) continue;
            var items = group.Items.ToList();
            rows.RemoveAt(i);
            group.Detach();
            var at = i;
            foreach (var item in items) rows.Insert(at++, item);
            end += items.Count - 1;
        }

        if (end <= start) return (start, end);
        var slots = new TruncationRunContract.Slot[end - start];
        for (var i = start; i < end; i++) slots[i - start] = TruncationSlot(rows[i]);
        var runs = TruncationRunContract.FindRuns(slots);
        // 从后往前收组：前面的下标不受已插入组头影响。
        for (var r = runs.Count - 1; r >= 0; r--)
            CollapseRun(rows, start + runs[r].Start, start + runs[r].End);
        return (start, end);
    }

    private static bool IsTruncationEdge(TranscriptRow row) =>
        row is TruncationRow || IsTruncationMember(row);

    /// <summary>组头是否仍与它所在的成员 run 一致：位置、参与者数、组外可见尾行都按引用核对。</summary>
    private static bool TruncationGroupIsCurrent(IList<TranscriptRow> rows, int index, TruncationRow group)
    {
        var items = group.Items;
        var run = items.Count;
        if (!TruncationRunContract.Collapses(run)) return false;
        if (group.Participants != run) return false;
        if (index > 0 && IsTruncationMember(rows[index - 1])) return false;

        var hidden = TruncationRunContract.HiddenCount(run);
        var visible = run - hidden;
        if (index + visible >= rows.Count) return false;
        for (var k = 0; k < visible; k++)
            if (!ReferenceEquals(rows[index + 1 + k], items[hidden + k])) return false;
        var after = index + 1 + visible;
        return after >= rows.Count || !IsTruncationMember(rows[after]);
    }

    private static bool DissolveTailTruncation(IList<TranscriptRow> rows, out bool wasOpen)
    {
        wasOpen = false;
        var i = rows.Count - 1;
        while (i >= 0 && IsTruncationMember(rows[i])) i--;
        if (i < 0 || rows[i] is not TruncationRow group) return false;

        wasOpen = group.IsOpen;
        rows.RemoveAt(i);
        var at = i;
        foreach (var item in group.Items.ToList()) rows.Insert(at++, item);
        group.Detach();
        return true;
    }

    internal static void DissolveAllTruncations(IList<TranscriptRow> rows)
    {
        for (var i = 0; i < rows.Count;)
        {
            if (rows[i] is not TruncationRow group) { i++; continue; }
            rows.RemoveAt(i);
            var at = i;
            foreach (var item in group.Items.ToList()) rows.Insert(at++, item);
            group.Detach();
        }
    }

    private static void CollapseRun(IList<TranscriptRow> rows, int start, int end, bool open = false)
    {
        var run = end - start;
        if (!TruncationRunContract.Collapses(run)) return;

        var hidden = TruncationRunContract.HiddenCount(run);
        var participants = new List<TranscriptRow>(run);
        for (var i = 0; i < run; i++) participants.Add(rows[start + i]);
        // 组头占据被隐藏区间的最早位置（到达序号取首条参与者）：折叠只藏行，不改行序。
        var group = new TruncationRow { Participants = run, IsOpen = open, Seq = rows[start].Seq };
        group.SetRunItems(participants);
        for (var i = 0; i < hidden; i++) group.Add(rows[start + i]);
        for (var i = 0; i < hidden; i++) rows.RemoveAt(start);
        rows.Insert(start, group);
        // 组起点带展开键（用户此前展开过这一组）：重建后保持展开（Grok 的 expanded_groups）。
        if (!group.IsOpen && group.Items.Count > 0 && group.Items[0].GroupOpen) group.IsOpen = true;
    }

    /// <summary>
    /// 截断扫描里的角色（Grok groups.rs 的 claimed 掩码）：动词组批行已经 claim 组内工具与思考，
    /// 既不入组也切断 run；窗口里剩下的折叠工具 / 独立思考参与截断。
    /// </summary>
    private static TruncationRunContract.Slot TruncationSlot(TranscriptRow row) => row switch
    {
        ToolBatchRow => TruncationRunContract.Slot.Claimed,
        ToolRow { FoldMode: FoldMode.Collapsed } => TruncationRunContract.Slot.Member,
        ThoughtRow { FoldMode: FoldMode.Collapsed } => TruncationRunContract.Slot.Member,
        // 压缩卡永远单列：截断组在卡片处断开，不得把它塞进「N more」。
        CompactionRow => TruncationRunContract.Slot.Break,
        _ => TruncationRunContract.Slot.Break,
    };

    private static bool IsTruncationMember(TranscriptRow row) =>
        TruncationSlot(row) == TruncationRunContract.Slot.Member;

    /// <summary>行被移出全集时，同步从渲染窗口移除（批行里的成员要从批里摘掉）。</summary>
    private static void RemoveDisplayRow(SessionRuntime runtime, TranscriptRow row)
    {
        var display = runtime.DisplayRows;
        var at = display.IndexOf(row);
        if (at >= 0)
        {
            display.RemoveAt(at);
            CollapseTruncation(display, Math.Max(0, at - 1), Math.Min(display.Count, at + 1));
            return;
        }

        foreach (var batch in display.OfType<ToolBatchRow>().ToList())
        {
            if (!batch.Entries.Contains(row)) continue;
            batch.Remove(row);
            // 组头还有工具：批行仍是 Claimed 边界，截断归属不变。
            if (batch.Items.Count > 0) return;
            // 工具都走光了：把组里剩下的思考还原成独立行，不能让它们随组头一起消失。
            var leftovers = batch.TakeEntries().OrderBy(item => item.Seq).ToList();
            var batchAt = display.IndexOf(batch);
            if (batchAt < 0) return;
            display.RemoveAt(batchAt);
            // 空批离开窗口：解除它对成员的订阅，旧批不再跟着工具行回调重算。
            batch.Dispose();
            foreach (var leftover in leftovers) display.Insert(batchAt++, leftover);
            CollapseTruncation(display, Math.Max(0, batchAt - leftovers.Count - 1),
                Math.Min(display.Count, batchAt + 1));
            return;
        }

        foreach (var group in display.OfType<TruncationRow>().ToList())
        {
            if (!group.Items.Contains(row)) continue;
            group.Remove(row);
            var groupAt = display.IndexOf(group);
            if (groupAt < 0) return;
            // 参与数变了：范围校验决定保留组头还是就地拆开重收。
            CollapseTruncation(display, groupAt, groupAt + 1);
            return;
        }
    }

    /// <summary>
    /// 清空渲染窗口前统一释放批行与截断组（Reset / 重建 / 会话释放共用）：
    /// 直接丢集合会漏掉 Dispose / Detach，留下订阅与成员引用。
    /// </summary>
    internal static void ReleaseDisplayRows(IEnumerable<TranscriptRow> rows)
    {
        foreach (var row in rows) ReleaseDisplayRow(row, permanent: true);
    }

    /// <summary>
    /// 渲染行离开显示窗口时的唯一释放口：
    /// <paramref name="permanent"/> 为 true（Reset / 永久丢弃）连成员行一起 Dispose；
    /// 为 false（随显示窗口转移）只解除旧组订阅——组内成员归 <see cref="SessionRuntime.Rows"/>，
    /// 下一拍会被重新投影，截断组头清掉订阅与 Items / Lines 后由重建结果接管。
    /// </summary>
    private static void ReleaseDisplayRow(TranscriptRow row, bool permanent)
    {
        switch (row)
        {
            case ToolBatchRow batch:
                if (permanent) batch.Discard();
                else batch.Dispose();
                break;
            case TruncationRow truncation:
                if (permanent) foreach (var item in truncation.Items) item.Dispose();
                truncation.Detach();
                break;
            case ThoughtRow thought when permanent:
                thought.Dispose();
                break;
            case ToolRow tool when permanent:
                tool.Dispose();
                break;
        }
    }

    /// <summary>把一段行按 nx 的分批规则折叠成渲染行（供「加载更早」补历史时复用）。</summary>
    private List<TranscriptRow> GroupToolRows(IReadOnlyList<TranscriptRow> slice, SessionRuntime runtime)
    {
        var groups = new List<TranscriptRow>();
        foreach (var row in slice)
        {
            if (row.IsAbsorbed) continue;
            if (!_host.ShowThinking && row is ThoughtRow) continue;
            AddDisplayRowCore(groups, row);
        }
        NormalizeDisplayRuns(groups, runtime);
        // 从平铺行整体重建时，整个窗口的每个长 run 都要重扫；只折尾段会让早期长工具串全部展开。
        CollapseTruncation(groups, fullScan: true);
        return groups;
    }

    /// <summary>批行在 <see cref="Rows"/> 里的首个来源下标（批取批内第一条，单行取自身）。</summary>
    internal int RowsIndexOf(TranscriptRow row)
    {
        if (row is ToolBatchRow batch && batch.Entries.Count > 0) return Rows.IndexOf(batch.Entries[0]);
        return Rows.IndexOf(row);
    }

    /// <summary>按当前窗口起点重建渲染窗口（回放收尾时重算首屏窗口，折叠 / 字号变化时沿用起点）。</summary>
    public void RebuildDisplayWindow(SessionRuntime runtime)
    {
        FlushPendingAppends();
        RebuildDisplay(runtime);
        // 索引未覆盖读页游标时横幅只报下界：后台建好后刷新一次（每个会话源只挂一次）。
        if (runtime.Transcript is { } log && !log.IsIndexed(runtime.TranscriptCursor) &&
            _indexRefreshRequested.Add(log))
        {
            _ = RefreshEarlierWhenIndexedAsync(runtime, log);
        }
    }

    private readonly HashSet<GrokTranscriptLog> _indexRefreshRequested = [];

    private async Task RefreshEarlierWhenIndexedAsync(SessionRuntime runtime, GrokTranscriptLog log)
    {
        try { await log.IndexReady.ConfigureAwait(false); }
        catch (Exception) { return; }
        await _host.Ui.InvokeAsync(() =>
        {
            if (ReferenceEquals(runtime, _host.ActiveSession)) NotifyEarlierChanged();
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// 载入历史时尾部窗口不足 3 个用户回合：从 <see cref="SessionRuntime.TranscriptCursor"/> 之前
    /// 继续读页并插回头部，直到锚点足够或补满 4 页（每页最多 400 行，避免一次读上百 MB）。
    /// 补回的行属于载入基线，不计入「显示更早」的复活预算。
    /// </summary>
    public void BackfillLoadedHistory(SessionRuntime runtime, int desiredUserTurns)
    {
        if (desiredUserTurns <= 0) return;
        for (var pass = 0; pass < 4 && runtime.TranscriptCursor > 0; pass++)
        {
            var users = 0;
            foreach (var row in runtime.Rows)
                if (row is UserRow) users++;
            if (users >= desiredUserTurns) break;
            var page = RevealTranscriptPage(runtime, SessionRuntime.HistoryRevealStep, reserveAsRevealed: false);
            if (page.Count == 0) break;
            runtime.SuppressRowEvents = true;
            try
            {
                for (var i = page.Count - 1; i >= 0; i--) runtime.Rows.Insert(0, page[i]);
            }
            finally
            {
                runtime.SuppressRowEvents = false;
            }
        }
    }

    /// <summary>
    /// 重建渲染窗口。旧批行只解除订阅，保留成员工具行与思考行——
    /// 切换「显示思考」不应顺带丢掉缩略图。
    /// </summary>
    internal void RebuildDisplay(SessionRuntime runtime)
    {
        FlushPendingAppends();
        if (ReferenceEquals(runtime, _host.ActiveSession)) ClearUnreadPending();
        else ForgetUnreadPendingFor(runtime);
        var start = runtime.RowWindowStart;
        if (start < 0)
        {
            start = ComputeWindowStart(runtime);
            runtime.RowWindowStart = start;
        }
        start = Math.Clamp(start, 0, runtime.Rows.Count);
        runtime.RowWindowStart = start;
        var take = runtime.Rows.Count - start;
        var slice = runtime.Rows.Skip(start).Take(take).ToList();
        var groups = GroupToolRows(slice, runtime);
        // 取证：重建窗口这一拍的首屏正文量决定原生渲染峰值（长会话回放的关键口径）。
        if (StartTrace.Enabled)
        {
            long chars = 0;
            var max = 0;
            var maxKind = "";
            foreach (var row in slice)
            {
                var c = row.EstimatedChars;
                chars += c;
                if (c <= max) continue;
                max = c;
                maxKind = row.GetType().Name;
            }
            StartTrace.Mark($"replay.window start={start} rows={take} groups={groups.Count} chars={chars} " +
                            $"max={max} maxKind={maxKind}");
        }
        foreach (var row in runtime.DisplayRows) ReleaseDisplayRow(row, permanent: false);
        runtime.DisplayRows.Clear();
        foreach (var row in groups) runtime.DisplayRows.Add(row);
        RefreshDisplaySnapshot(runtime);
        if (ReferenceEquals(runtime, _host.ActiveSession))
        {
            NotifyEarlierChanged();
            OnPropertyChanged(nameof(IsTranscriptEmpty));
        }
    }
    [RelayCommand]
    private Task LoadEarlierAsync() => _host.ActiveSession is { } runtime
        ? LoadEarlierForAsync(runtime)
        : Task.CompletedTask;

    /// <summary>
    /// C-23：为指定会话加载更早的一页（活动会话的「显示更早」命令与休眠后会话的延迟重载共用）。
    /// 活动会话命令在等待期间切走时丢弃这一页；后台休眠重载允许目标不在前台。
    /// 返回是否完成（读取失败 / 过期 / 丢弃时返回 false，供休眠重载保留待重试状态）。
    /// </summary>
    internal async Task<bool> LoadEarlierForAsync(SessionRuntime runtime)
    {
        FlushPendingAppends();
        if (runtime.Replaying) return false;
        var requireActive = ReferenceEquals(runtime, _host.ActiveSession);
        var display = runtime.DisplayRows;
        var start = runtime.RowWindowStart;
        if (display.Count == 0 && !runtime.HasTranscriptEarlier) return true;

        if (start <= 0)
        {
            // 数据层已到顶：从 Grok 源文件按字节游标向前读一页（唯一历史来源，没有第二份档案）。
            // 读取与 JSON 解析放后台线程；命中预取时点击只等行物化与插入。
            if (runtime.Transcript is not { } log || runtime.TranscriptCursor <= 0) return false;
            var cursor = runtime.TranscriptCursor;
            var fetchWatch = System.Diagnostics.Stopwatch.StartNew();
            var (read, error) = await FetchEarlierPageAsync(log, cursor);
            var fetchMs = fetchWatch.Elapsed.TotalMilliseconds;
            if (error is not null)
            {
                _host.AddLog($"读取 Grok 会话档案失败：{error}", "agent");
                return false;
            }
            if (read is null) return false;
            // 读取期间会话切换 / 预算裁剪推进了游标：这一页已经过期，丢弃后从新游标重读。
            if (!ReferenceEquals(runtime.Transcript, log) || runtime.TranscriptCursor != cursor) return false;
            var pageEndBefore = runtime.TranscriptPageEnd;
            var page = ApplyEarlierPage(runtime, read, SessionRuntime.HistoryRevealStep, false, fetchMs);
            PrefetchEarlierPage(runtime);
            if (page.Count == 0) return false;
            if ((requireActive && !ReferenceEquals(runtime, _host.ActiveSession)) || runtime.Replaying)
            {
                // 会话已切走 / 回放重开：源文件没有被消费，释放这一页即可，下次从同一游标重读。
                foreach (var row in page) row.Dispose();
                return false;
            }
            // 展开预算：超出硬上限时先把更早页滑动窗口之外、靠近尾部的一页交回 DiscardRevealed。
            var trimmedBefore = runtime.TrimmedRows;
            runtime.TrimRevealedTailForIncoming(page);
            var trimmedLost = runtime.TrimmedRows - trimmedBefore;
            var revealedRowsBefore = runtime.RevealedRows;
            var revealedCharsBefore = runtime.RevealedChars;
            runtime.ReserveRevealed(page);
            // 翻出的是比现有行更早的历史：读取时已经分好负数到达序号。
            runtime.SuppressRowEvents = true;
            try
            {
                for (var i = page.Count - 1; i >= 0; i--)
                {
                    BeforeRevealInsertForTest?.Invoke(i);
                    runtime.Rows.Insert(0, page[i]);
                }
            }
            catch (Exception ex)
            {
                // 插入失败：摘回已插入行并释放整页、回退本次预算记账；已裁行不可恢复，记诊断。
                for (var i = page.Count - 1; i >= 0; i--)
                {
                    var at = runtime.Rows.IndexOf(page[i]);
                    if (at < 0) continue;
                    try { runtime.Rows.RemoveAt(at); }
                    catch (Exception) { /* 回滚尽力而为，不掩盖原始异常 */ }
                }
                foreach (var row in page) row.Dispose();
                runtime.RollbackRevealed(revealedRowsBefore, revealedCharsBefore);
                // 这一页未进入会话流：游标回退，下一次「显示更早」重读同一页。
                runtime.TranscriptCursor = cursor;
                runtime.TranscriptPageEnd = pageEndBefore;
                RevealInsertFailuresForTest++;
                LastRevealInsertFailTraceForTest =
                    $"transcript.reveal.insert.fail rows={page.Count} type={ex.GetType().Name}: {ex.Message}";
                StartTrace.Mark(LastRevealInsertFailTraceForTest);
                if (trimmedLost > 0)
                {
                    RevealTrimLostRowsForTest += trimmedLost;
                    LastRevealTrimLostTraceForTest = $"transcript.reveal.trim.lost rows={trimmedLost}";
                    StartTrace.Mark(LastRevealTrimLostTraceForTest);
                }
                if (ReferenceEquals(runtime, _host.ActiveSession)) NotifyEarlierChanged();
                return false;
            }
            finally
            {
                runtime.SuppressRowEvents = false;
            }
            runtime.EnforceRevealedRowLimit();
            runtime.RowWindowStart = 0;
            // 用户点「显示更早」翻出的历史同样钉住窗口头：下一条输入不能把它重新折回
            // （R4；按 ChatACP 语义默认窗口会在下一条输入时重算，这里是有意差异）。
            runtime.RowWindowPinned = true;
            RebuildDisplay(runtime);
            if (ReferenceEquals(runtime, _host.ActiveSession))
            {
                NotifyEarlierChanged();
                OnPropertyChanged(nameof(IsTranscriptEmpty));
                _host.NotifyHistoryRevealed();
            }
            return true;
        }

        // ChatACP 的 showEarlier：把冻结的窗口头按固定步长前移（clamp 0），不按倍数翻。
        var from = Math.Max(0, start - SessionRuntime.HistoryRevealStep);
        if (from >= start) return true;

        // 只补窗口头到当前窗口起点之间还没进过渲染窗口的行；起点之后已经显示的部分不重复插入。
        var first = RowsIndexOf(display[0]);
        var upTo = first < 0 ? start : Math.Min(first, start);
        var inserted = upTo > from;
        if (inserted)
        {
            var groups = GroupToolRows(runtime.Rows.Skip(from).Take(upTo - from).ToList(), runtime);
            for (var i = groups.Count - 1; i >= 0; i--) display.Insert(0, groups[i]);
        }
        runtime.RowWindowStart = from;
        runtime.RowWindowPinned = true;

        // 窗口头部可能把同一 run 切在两段：补历史后统一重整，跨窗口边界也合并成一个组头；
        // 历史里可能还有未折叠的长 run，整窗重扫一次截断组（只扫尾段会漏掉它们）。
        NormalizeDisplayRuns(display, runtime);
        CollapseTruncation(display, fullScan: true);

        RefreshDisplaySnapshot(runtime);
        if (ReferenceEquals(runtime, _host.ActiveSession))
        {
            NotifyEarlierChanged();
            OnPropertyChanged(nameof(IsTranscriptEmpty));
            if (inserted) _host.NotifyHistoryRevealed();
        }
        return true;
    }

    /// <summary>
    /// 「显示更早」：从 Grok 的 <c>updates.jsonl</c> 按字节游标向前读一页，
    /// 在临时运行时里重建这一页的行（复用同一条 Apply 渲染路径），只把最后一段插回会话流。
    /// 源文件是唯一历史来源，COAX 不落盘自己的副本。
    /// </summary>
    private List<TranscriptRow> RevealTranscriptPage(SessionRuntime runtime, int keep, bool reserveAsRevealed = true)
    {
        if (runtime.Transcript is not { } log || runtime.TranscriptCursor <= 0) return [];
        var revealWatch = System.Diagnostics.Stopwatch.StartNew();
        TranscriptPageRead read;
        try
        {
            read = ReadEarlierPage(log, runtime.TranscriptCursor);
        }
        catch (Exception ex)
        {
            _host.AddLog($"读取 Grok 会话档案失败：{ex.Message}", "agent");
            return [];
        }
        var readMs = revealWatch.Elapsed.TotalMilliseconds;
        return ApplyEarlierPage(runtime, read, keep, reserveAsRevealed, readMs);
    }

    /// <summary>一页历史：源文件切片 + 逐条事件的 JSON 解析结果。只读源文件，不触碰运行时，可在后台线程执行。</summary>
    private sealed record TranscriptPageRead(
        TranscriptSlice Slice, GrokUpdate?[] Updates, double ReadMs, double ParseMs);

    private static TranscriptPageRead ReadEarlierPage(GrokTranscriptLog log, long cursor)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var slice = log.ReadBefore(cursor);
        var readMs = watch.Elapsed.TotalMilliseconds;
        watch.Restart();
        var updates = new GrokUpdate?[slice.Count];
        for (var i = 0; i < slice.Count; i++) updates[i] = slice.ParseAt(i);
        return new TranscriptPageRead(slice, updates, readMs, watch.Elapsed.TotalMilliseconds);
    }

    // 预取：载入 / 翻页后后台读下一页，点击「显示更早」时 UI 线程只做行物化与插入。
    // 失败页 / 空页不缓存：回退上限等策略可能随后改变，必须让下一次点击重新读。
    private Task<TranscriptPageRead?>? _earlierReadTask;
    private long _earlierReadCursor = -1;
    private GrokTranscriptLog? _earlierReadLog;

    /// <summary>取一页历史：命中预取（或预取在飞）就直接用，否则后台读取 + 解析，UI 线程不阻塞在 I/O 与 JSON 上。</summary>
    private async Task<(TranscriptPageRead? Read, string? Error)> FetchEarlierPageAsync(GrokTranscriptLog log, long cursor)
    {
        if (_earlierReadTask is { } task && _earlierReadCursor == cursor && ReferenceEquals(_earlierReadLog, log))
        {
            if (await task.ConfigureAwait(true) is { } cached)
            {
                _earlierReadTask = null;
                return (cached, null);
            }
        }
        try
        {
            return (await Task.Run(() => ReadEarlierPage(log, cursor)).ConfigureAwait(true), null);
        }
        catch (Exception ex)
        {
            return (null, ex.Message);
        }
    }

    internal async Task<bool> PrefetchEarlierPageForTest(SessionRuntime runtime)
    {
        PrefetchEarlierPage(runtime);
        if (_earlierReadTask is not { } task) return false;
        return await task.ConfigureAwait(false) is not null;
    }

    private void PrefetchEarlierPage(SessionRuntime runtime)
    {
        // 回放 / 载入期间游标还会被预算裁剪推进，预取必然作废；收尾后再取。
        if (runtime.Replaying || runtime.Transcript is not { } log || runtime.TranscriptCursor <= 0) return;
        var cursor = runtime.TranscriptCursor;
        if (_earlierReadCursor == cursor && ReferenceEquals(_earlierReadLog, log)) return;
        _earlierReadCursor = cursor;
        _earlierReadLog = log;
        _earlierReadTask = Task.Run<TranscriptPageRead?>(() =>
        {
            try
            {
                var read = ReadEarlierPage(log, cursor);
                return read.Slice.Failed || read.Slice.Count == 0 ? null : read;
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (ObjectDisposedException)
            {
                return null;
            }
            catch (Exception ex)
            {
                StartTrace.Mark($"transcript.prefetch.fail cursor={cursor} type={ex.GetType().Name}: {ex.Message}");
                return null;
            }
        });
    }

    /// <summary>
    /// 把已读好的一页物化成行：临时运行时承接渲染（不占进程额度、不动当前会话流），
    /// 只返回最后一截 <paramref name="keep"/> 行并推进游标。必须在 UI 线程调用。
    /// </summary>
    private List<TranscriptRow> ApplyEarlierPage(SessionRuntime runtime, TranscriptPageRead read,
        int keep, bool reserveAsRevealed, double fetchMs)
    {
        var slice = read.Slice;
        var uiWatch = System.Diagnostics.Stopwatch.StartNew();
        var applyMs = 0.0;
        if (slice.Failed)
        {
            // 回退扩读耗尽：StartOffset 是本次扫描起点（end−2 MB），不是进入本页前的游标。
            // 写回会跳过两者之间的内容，因此必须保持游标 / 页尾不变，让下一次重试从同一位点开始。
            _host.AddLog($"会话档案回退扩读失败：cursor={runtime.TranscriptCursor} " +
                         $"scanStart={slice.StartOffset} pageEnd={slice.PageEnd}", "agent");
            return [];
        }
        if (slice.Count == 0)
        {
            // 空页只会在真实文件头出现（读取器返回非零扫描起点时已标记 Failed 并在上面返回）。
            runtime.TranscriptPageEnd = runtime.TranscriptCursor;
            runtime.TranscriptCursor = slice.StartOffset;
            NotifyEarlierChanged();
            return [];
        }

        // 临时运行时承接这一页的渲染：不占进程额度、不动当前会话流；行对象随后搬到真实集合。
        // 身份从真实运行时一次性复制（CopyIdentityTo），新增身份字段不会在这里漏拷。
        var scratch = new SessionRuntime
        {
            LocalId = runtime.LocalId + ":transcript",
            Session = runtime.Session,
            Workspace = runtime.Workspace,
            Replaying = true,
        };
        runtime.CopyIdentityTo(scratch);
        var rowCounts = new int[slice.Count];
        for (var i = 0; i < slice.Count; i++)
        {
            if (read.Updates[i] is { } update)
            {
                _host.ApplyTranscriptUpdate(update, scratch);
                applyMs += uiWatch.Elapsed.TotalMilliseconds;
                uiWatch.Restart();
            }
            rowCounts[i] = scratch.Rows.Count;
        }
        scratch.AssistantRow?.FinalizeStreaming();
        var buildWatch = System.Diagnostics.Stopwatch.StartNew();
        var total = scratch.Rows.Count;
        if (total == 0)
        {
            runtime.TranscriptPageEnd = runtime.TranscriptCursor;
            runtime.TranscriptCursor = slice.StartOffset;
            NotifyEarlierChanged();
            return [];
        }

        // 这一页取离当前窗口最近的 keep 行：更早的半页留给下一次翻页。
        var take = Math.Min(keep, total);
        var firstKept = total - take;
        // 第一行被保留的事件：下一页从这个事件之前继续读。
        var cut = slice.Count - 1;
        for (var i = 0; i < rowCounts.Length; i++)
        {
            if (rowCounts[i] > firstKept)
            {
                cut = i;
                break;
            }
        }

        var rows = new List<TranscriptRow>(take);
        for (var i = 0; i < firstKept; i++) scratch.Rows[i].Dispose();
        for (var i = firstKept; i < total; i++)
        {
            var row = scratch.Rows[i];
            if (row is AssistantRow assistant) assistant.FinalizeStreaming();
            // 历史页没有后续状态更新：运行中的工具 / 思考按「历史回放」收尾，不留在转圈态。
            if (row is ToolRow tool && tool.IsRunning) tool.Status = "From history";
            if (row is ThoughtRow thought && thought.IsRunning) thought.MarkDone();
            row.FromTranscript = true;
            rows.Add(row);
        }
        // 每条保留行都记下源偏移：预算裁掉页头时，游标能推进到新的最早保留行。
        for (var i = 0; i < rowCounts.Length; i++)
        {
            var from = i == 0 ? 0 : rowCounts[i - 1];
            var to = rowCounts[i];
            var offset = slice.OffsetOf(i);
            for (var r = Math.Max(from, firstKept); r < to; r++) scratch.Rows[r].SourceOffset = offset;
        }
        // 这一页里的子代理旁观条目随行搬回真实会话：更早页的链接行点开仍能选中只读会话。
        // 只搬行还在窗口里的条目；被丢掉的页头条目跟着 scratch 一起释放。
        if (scratch.SubagentSpectators.Count > 0)
        {
            var kept = new HashSet<TranscriptRow>(rows);
            foreach (var pair in scratch.SubagentSpectators)
            {
                if (kept.Contains(pair.Value.Row)) runtime.SubagentSpectators.TryAdd(pair.Key, pair.Value);
            }
        }
        runtime.TranscriptPageEnd = runtime.TranscriptCursor;
        runtime.TranscriptCursor = slice.OffsetOf(cut);
        var uiMs = uiWatch.Elapsed.TotalMilliseconds;
        StartTrace.Mark($"transcript.reveal events={slice.Count} rows={rows.Count} " +
                        $"bytes={slice.ByteLength} ms={fetchMs + uiMs:0.0} fetch={fetchMs:0.0} ui={uiMs:0.0} " +
                        $"read={read.ReadMs:0.0} parse={read.ParseMs:0.0} apply={applyMs:0.0} " +
                        $"build={buildWatch.Elapsed.TotalMilliseconds:0.0}");

        var headSeq = runtime.TakeHeadSeq(rows.Count);
        for (var i = 0; i < rows.Count; i++) rows[i].Seq = headSeq + i;
        if (reserveAsRevealed) runtime.ReserveRevealed(rows);
        return rows;
    }

    /// <summary>
    /// Ctrl+E：只切思考块（Grok 的 ExpandAllThinking）。会话级粘性态同时改写，
    /// 之后结束的思考沿用该态；展开时一并展开截断组与动词组，收起时全部清空。
    /// </summary>
    [RelayCommand]
    private void ToggleAllThinking()
    {
        FlushPendingAppends();
        if (_host.ActiveSession is not { } runtime) return;
        var thinking = runtime.Rows.OfType<ThoughtRow>().ToList();

        // Grok 只在「存在 Collapsed 思考」时展开；否则一律收起（含没有思考的会话）。
        var expand = thinking.Any(t => t.FoldMode == FoldMode.Collapsed);
        var target = expand ? FoldMode.Expanded : FoldMode.Collapsed;
        runtime.ThinkingFoldMode = target;
        foreach (var thought in thinking) thought.SetFoldMode(target);
        if (expand)
        {
            // Grok 只展开截断组；普通动词组保持用户原来的展开态。
            foreach (var truncation in runtime.DisplayRows.OfType<TruncationRow>()) truncation.IsOpen = true;
        }
        else
        {
            // Grok 收起时清空 expanded_groups：截断组与动词组的展开键一起失效。
            foreach (var row in runtime.Rows) row.GroupOpen = false;
            foreach (var batch in runtime.DisplayRows.OfType<ToolBatchRow>()) batch.IsOpen = false;
            foreach (var truncation in runtime.DisplayRows.OfType<TruncationRow>()) truncation.IsOpen = false;
            NormalizeDisplayRuns(runtime.DisplayRows, runtime);
            // 收起后所有行都可能变成截断成员：整窗重扫，早期长 run 也要重新成组。
            CollapseTruncation(runtime.DisplayRows, fullScan: true);
        }
        RefreshDisplaySnapshot(runtime);
    }

    /// <summary>Shift+E：Grok 的 ToggleExpandAll（所有可折叠行一起展开 / 收起）。</summary>
    public void SetAllFolds(bool expand)
    {
        FlushPendingAppends();
        if (_host.ActiveSession is not { Replaying: false } runtime) return;
        var mode = expand ? FoldMode.Expanded : FoldMode.Collapsed;
        // Grok 的 expand_all / collapse_all 都清 expanded_groups：整会话切换后组从折叠态重新开始。
        foreach (var row in runtime.Rows) row.GroupOpen = false;
        foreach (var thought in runtime.Rows.OfType<ThoughtRow>()) thought.SetFoldMode(mode);
        foreach (var tool in runtime.Rows.OfType<ToolRow>()) tool.SetFoldMode(mode);
        // 原地整理：展开后组成员都是 Expanded，verb run / truncation 自然不再成组。
        // 不清空 DisplayRows 重建：Reset 会让 ScrollViewer 的 extent 归零，阅读位置跳到顶部。
        NormalizeDisplayRuns(runtime.DisplayRows, runtime);
        CollapseTruncation(runtime.DisplayRows, fullScan: true);
        RefreshDisplaySnapshot(runtime);
    }

    /// <summary>折叠状态变化后重整会话流：工具与已完成思考归并到同一条组头。</summary>
    public void NormalizeDisplayRuns()
    {
        FlushPendingAppends();
        if (_host.ActiveSession is not { Replaying: false } runtime) return;
        var display = runtime.DisplayRows;
        NormalizeDisplayRuns(display, runtime);
        // 截断组只重扫本次变化行所在的 run：与点击无关的组保持对象引用，容器不重建。
        var (lo, hi) = DiffDisplaySnapshot(runtime);
        LastTruncationDirty = (lo, hi);
        LastTruncationSpan = hi > lo ? CollapseTruncation(display, lo, hi) : (0, 0);
        RefreshDisplaySnapshot(runtime);
    }

    /// <summary>记下顶层行与其折叠签名；下一次归一用它定位变化区间。</summary>
    private void RefreshDisplaySnapshot(SessionRuntime runtime)
    {
        if (!ReferenceEquals(runtime, _host.ActiveSession)) return;
        _displaySnapshotRuntime = runtime;
        _displaySnapshotRows.Clear();
        _displaySnapshotSignatures.Clear();
        foreach (var row in runtime.DisplayRows)
        {
            _displaySnapshotRows.Add(row);
            _displaySnapshotSignatures.Add(DisplayRowSignature(row));
        }
    }

    /// <summary>休眠释放会话流后丢掉归一快照对行对象的引用：否则正文被快照拖住，托管堆不下降。</summary>
    public void ForgetDisplaySnapshot(SessionRuntime runtime)
    {
        ForgetUnreadPendingFor(runtime);
        if (!ReferenceEquals(runtime, _displaySnapshotRuntime)) return;
        _displaySnapshotRuntime = null;
        _displaySnapshotRows.Clear();
        _displaySnapshotSignatures.Clear();
    }

    /// <summary>变化区间（新窗口坐标）：前后缀按对象引用对齐，中间差异与同位置签名变化都算脏。</summary>
    private (int Lo, int Hi) DiffDisplaySnapshot(SessionRuntime runtime)
    {
        var now = runtime.DisplayRows;
        if (!ReferenceEquals(_displaySnapshotRuntime, runtime)) return (0, now.Count);
        var old = _displaySnapshotRows;
        var n = Math.Min(old.Count, now.Count);
        var prefix = 0;
        while (prefix < n && ReferenceEquals(old[prefix], now[prefix])) prefix++;
        var suffix = 0;
        while (suffix < n - prefix &&
               ReferenceEquals(old[old.Count - 1 - suffix], now[now.Count - 1 - suffix])) suffix++;

        var lo = prefix;
        var hi = now.Count - suffix;
        if (hi < lo) hi = lo;
        if (hi == lo && (old.Count != now.Count || prefix < n)) hi = Math.Min(now.Count, lo + 1);

        for (var i = 0; i < prefix; i++)
        {
            if (_displaySnapshotSignatures[i] == DisplayRowSignature(now[i])) continue;
            lo = Math.Min(lo, i);
            hi = Math.Max(hi, i + 1);
        }
        for (var i = 0; i < suffix; i++)
        {
            var oi = old.Count - 1 - i;
            var ni = now.Count - 1 - i;
            if (_displaySnapshotSignatures[oi] == DisplayRowSignature(now[ni])) continue;
            lo = Math.Min(lo, ni);
            hi = Math.Max(hi, ni + 1);
        }
        return (lo, hi);
    }

    /// <summary>顶层行签名：只含影响截断归属的状态（折叠态 / 组成员 / run 长度），不含组头开合。</summary>
    private static int DisplayRowSignature(TranscriptRow row) => row switch
    {
        ToolRow tool => HashCode.Combine(11, tool.Seq, (int)tool.FoldMode),
        ThoughtRow thought => HashCode.Combine(12, thought.Seq, (int)thought.FoldMode, thought.IsRunning),
        ToolBatchRow batch => BatchSignature(batch),
        TruncationRow group => HashCode.Combine(14, group.Seq, group.Participants, group.Items.Count),
        _ => HashCode.Combine(15, row.Seq),
    };

    private static int BatchSignature(ToolBatchRow batch)
    {
        var hash = new HashCode();
        hash.Add(13);
        hash.Add(batch.Seq);
        hash.Add(batch.Entries.Count);
        foreach (var entry in batch.Entries)
        {
            hash.Add(entry.GetHashCode());
            hash.Add(entry switch
            {
                ToolRow tool => (int)tool.FoldMode,
                ThoughtRow thought => (int)thought.FoldMode | (thought.IsRunning ? 8 : 0),
                _ => 0,
            });
        }
        return hash.ToHashCode();
    }

    private ObservableCollection<TranscriptRow> Rows => _host.ActiveSession?.Rows ?? EmptyDisplayRows;
}
