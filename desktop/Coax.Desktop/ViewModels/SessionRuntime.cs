using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using Coax.Acp;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Coax.Desktop.ViewModels;

/// <summary>回合链收尾时挂起的主输出；影子快照写完后再触发 turn 作业。</summary>
public sealed record PrimaryTurnTrigger(string AgentText, int TurnId, string? SessionId, string? AgentName);

/// <summary>
/// 一个可并行的 ACP 会话：独立连接、独立会话流与运行态。
/// 主窗口只渲染 <c>ActiveSession</c> 的集合，后台会话继续收流并累计未读。
/// </summary>
public sealed class SessionRuntime
{
    private readonly IUiDispatcher _ui;
    /// <summary>工作区局部标签 id（与 ACP 的 sessionId 分开：会话早期还没有 sessionId；跨工作区可能重名）。</summary>
    public required string LocalId { get; init; }

    /// <summary>
    /// C-25：进程内唯一会话键（GUID 十六进制，不含 <c>:</c>，满足
    /// <see cref="ReviewMessageIds.SessionOf"/> 的三段格式）。MemoryGuard 收尾、复核回路与
    /// 用户消息 id 等跨工作区协调统一用它；<see cref="LocalId"/> 只作工作区局部显示 / 标签用途。
    /// </summary>
    public string SessionKey { get; } = Guid.NewGuid().ToString("N");

    /// <summary>
    /// 创建这条会话的工作区状态。后台会话写盘台账、权限卡、历史回包、用量门控都按它找属主，
    /// 不读切换后窗口「当前」的那份状态。
    /// </summary>
    public WorkspaceState? Workspace { get; set; }

    /// <summary>本会话自己的实时用量节流门：后台回合的实时值不推进当前会话的去重基线。</summary>
    public ContextBudget.LiveUsageGate LiveUsageGate { get; } = new();

    /// <summary>
    /// 本会话的 ACP 连接。Agent 的全局会话没有 ACP 连接（<see cref="IsAgent"/> 为 true 时为 null），
    /// 读取它之前按表面判定。
    /// </summary>
    public GrokSession? Session { get; init; }

    /// <summary>
    /// 会话控制层（更新入队 / 排空 / 回放收尾）。Super 全局会话由自己的运行时驱动，这里为 null。
    /// </summary>
    public SessionController? Controller { get; set; }

    /// <summary>
    /// Agent 的全局会话（设计文档 §3.1）：不进任何 <see cref="WorkspaceState.Sessions"/>、
    /// 不走会话注册与 <c>Hook</c>、不占进程额度；只借用会话流的渲染与分页能力。
    /// </summary>
    public bool IsAgent { get; init; }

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

    /// <summary>
    /// 本会话 agent 上报的有效上下文窗口（tokens）：<c>session/new</c> 模型元数据给下限，
    /// <c>_x.ai/session/info</c> 反映 context-window override。null = agent 未上报，分母回落缺省 250000。
    /// </summary>
    public int? ContextWindowTokens { get; set; }

    /// <summary>单会话保留的行上限；超出后从头部丢弃（G4：此前无上限）。
    /// 真实会话回放实测 663 行就占约 42 MB 托管堆（每行约 63 KB 的对象图），
    /// 400 行既覆盖首屏回顾，也让真实会话的私有提交留在 300 MB 以内。</summary>
    public const int MaxRows = Coax.Acp.SessionMemoryBudget.LiveRows;

    /// <summary>切走时保留的行数：与前台同为 400；受保护前缀（折叠底 / 已展开页）
    /// 仍由 ProtectedStart 硬承诺，不随该值折回。</summary>
    public const int InactiveRows = Coax.Acp.SessionMemoryBudget.InactiveRows;

    /// <summary>因上限被丢弃的行数（诊断 / 取证）。</summary>
    public int TrimmedRows { get; private set; }

    // ── Grok 会话档案（唯一历史来源） ──

    /// <summary>
    /// 本会话在 Grok 磁盘上的更新流：载入时读尾部窗口，翻页时按游标继续向前读。
    /// COAX 不保存自己的历史正文，档案就是 <c>~/.grok/sessions/.../updates.jsonl</c>。
    /// </summary>
    public GrokTranscriptLog? Transcript
    {
        get => _transcript;
        set
        {
            if (ReferenceEquals(_transcript, value)) return;
            // 换源（重载 / 切会话）时释放上一份的后台索引与数据句柄，不让扫描跟着旧文件跑。
            _transcript?.Dispose();
            _transcript = value;
        }
    }

    private GrokTranscriptLog? _transcript;

    /// <summary>当前窗口第一行的绝对字节偏移：「显示更早」从这里向前读，0 表示已到档案头。</summary>
    public long TranscriptCursor { get; set; }

    /// <summary>
    /// 已读回页的源文件尾偏移：预算把整页行都裁掉时，游标推到这里，
    /// 下一次「显示更早」仍能读回这一页（而不是永久跳过）。
    /// </summary>
    internal long TranscriptPageEnd { get; set; }

    /// <summary>档案里游标之前还有更早的事件。</summary>
    public bool HasTranscriptEarlier => Transcript is not null && TranscriptCursor > 0;

    /// <summary>
    /// 磁盘读尾失败后的分页边界。若随后采信 agent 全量回放，正文由 agent 推送，
    /// 游标必须归 0：否则「显示更早」会从文件尾再读一遍，把已回放的尾部事件重复插入。
    /// 不采信 agent 正文时保留尾页游标（<see cref="TranscriptPageEnd"/>）作为磁盘重试点。
    /// </summary>
    internal void OnTranscriptTailReadFailed(bool agentReplaysBody)
    {
        if (!agentReplaysBody) return;
        TranscriptCursor = 0;
        TranscriptPageEnd = 0;
    }

    /// <summary>重置档案游标（会话关闭 / 行集合清空）。</summary>
    public void ResetTranscript()
    {
        var previous = Transcript;
        if (previous is not null)
            Services.StartTrace.Mark($"transcript.reset cursor={TranscriptCursor} rows={Rows.Count} local={LocalId}");
        // 置空经 setter 释放上一份的后台索引与数据句柄。
        Transcript = null;
        TranscriptCursor = 0;
        TranscriptPageEnd = 0;
    }

    // ── 摘要（第三态） ──
    // 行对象被预算裁掉时在这里留一份有界的提取式摘要：
    // 轮数 / 工具调用计数 / 早期用户请求片段。它不替代历史，只让「被折叠的那段」在 UI 上
    // 有一个可读的落点；模型侧上下文压缩由 agent 负责，协议 seam 见 GrokProtocol.Vendor.SessionCompact。

    /// <summary>被预算裁掉的用户回合数。</summary>
    public int CompactedTurns => _compaction.Turns;

    /// <summary>被压缩的工具调用数。</summary>
    public int CompactedTools => _compaction.Tools;

    /// <summary>被压缩的行正文合计（字符）。</summary>
    public long CompactedChars => _compaction.Chars;

    /// <summary>摘要正文上限：只留早期请求片段与工具计数，不随历史长度增长。</summary>
    public const int SummaryChars = Coax.Acp.SessionMemoryBudget.SummaryChars;

    /// <summary>供 UI 显示的一段摘要；没有压缩历史时为空串。</summary>
    public string CompactionSummary => _compaction.Text;

    private readonly SessionCompactionSummary _compaction = new();

    /// <summary>把一行被裁掉的内容计入摘要（在 <see cref="TrimToCore"/> 真正丢弃前调用）。</summary>
    private void NoteCompacted(TranscriptRow row) => _compaction.Note(row);
    /// <summary>重置摘要（会话重放 / 清空时）。</summary>
    public void ResetCompactionSummary()
    {
        _compaction.Reset();
        _lastCompactionTurns = 0;
        _compactionFailures = 0;
        _compactionRetryAt = 0;
        _compactionUnsupported = false;
    }

    /// <summary>用户展开历史可保留的行数硬上限（20 页 × 400 行）：超限后保留更早页的滑动窗口并裁掉靠近尾部的一页。</summary>
    public const int MaxRevealedRows = RevealedRowBudget.MaxRows;

    /// <summary>从源文件翻回并重新插回 <see cref="Rows"/> 的行数（位于 <see cref="Rows"/> 头部）。</summary>
    public int RevealedRows => _revealed.Rows;

    /// <summary>复活行占用的正文量：行数 / 正文字符预算都按它临时抬高，翻页后不会立刻被裁回去。</summary>
    public long RevealedChars => _revealed.Chars;

    private readonly RevealedRowBudget _revealed = new();
    /// <summary>当前行数上限 = 常规上限 + 用户已翻出的历史（封顶 <see cref="MaxRevealedRows"/>）。</summary>
    private int RowLimit => MaxRows + Math.Min(RevealedRows, MaxRevealedRows);

    /// <summary>测试缝：当前行数上限。</summary>
    internal int RowLimitForTest => RowLimit;

    /// <summary>当前正文字符上限 = 常规上限 + 用户已翻出的历史正文。</summary>
    private long CharLimit => MaxRowCharsTotal + RevealedChars;

    /// <summary>
    /// 折叠底：倒数第 <see cref="HistoryProtectedTurns"/> 个用户行及其之后整段（ChatACP <c>keepFrom</c>），
    /// 与「尾部至少保留 <see cref="HistoryWindowKeep"/> 行」取更靠前者。起点之前的行才可以被预算裁掉。
    /// </summary>
    public int FoldFloor
    {
        get
        {
            var len = Rows.Count;
            if (len == 0) return 0;
            var budget = Math.Max(0, len - HistoryWindowKeep);
            // 不足 3 个用户回合时取最早的那个（首回合也不折），这与 ChatACP 的 anchor=-1 有意不同，
            // 依据是方案 §4.6：用户明确要求「最近几个回合」不折叠，首回合本身就是最近的回合。
            var anchor = -1;
            var seen = 0;
            for (var i = len - 1; i >= 0 && seen < HistoryProtectedTurns; i--)
            {
                if (Rows[i] is not Coax.Desktop.ViewModels.UserRow) continue;
                seen++;
                anchor = i;
            }
            return Math.Clamp(anchor >= 0 ? Math.Min(anchor, budget) : budget, 0, len);
        }
    }

    /// <summary>
    /// 裁剪下限（<see cref="Rows"/> 下标）：常规目标是尾部 <see cref="ProtectedRowCeiling"/> 行，
    /// 但任何裁剪都不得越过 <see cref="FoldFloor"/>——最近 <see cref="HistoryProtectedTurns"/> 个用户回合
    /// 是硬承诺，即使它们合计超过上限也整段保留（文档 §4.1 / §4.7）。
    /// 用户已展开历史（<see cref="RevealedRows"/> / <see cref="RowWindowPinned"/>）时下限为 0：
    /// 已展开页不回收是用户明确要求（R4），裁剪在本会话内冻结，只留 <c>memory.trim.protected</c> 诊断。
    /// </summary>
    public int ProtectedStart
    {
        get
        {
            var len = Rows.Count;
            if (len == 0) return 0;
            if (RevealedRows > 0 || RowWindowPinned) return 0;
            var ceilingStart = Math.Max(0, len - ProtectedRowCeiling);
            return Math.Clamp(Math.Min(FoldFloor, ceilingStart), 0, len);
        }
    }

    /// <summary>虚拟化面板实际实现渲染的行数（视图每帧布局收尾写入；0 = 视图未就绪）。</summary>
    public int RealizedRenderRows { get; set; }



    private int _nextRowSeq;
    private int _headRowSeq;

    /// <summary>给新追加到 <see cref="Rows"/> 的行分配会话内单调递增的到达序号。</summary>
    public int NextRowSeq() => ++_nextRowSeq;

    /// <summary>
    /// 给插回 <see cref="Rows"/> 头部的复活行分配序号：返回第一行的序号，后续行依次 +1。
    /// 头部行比现有所有行更早到达，用负数区间与追加序号分开，避免与已分配序号冲突。
    /// </summary>
    public int TakeHeadSeq(int count)
    {
        _headRowSeq -= count;
        return _headRowSeq;
    }

    /// <summary>把一页从 Grok 档案读回的行计入复活预算：翻页后不会立刻被裁回去；超出硬上限的部分不再累加。</summary>
    public void ReserveRevealed(IReadOnlyList<TranscriptRow> rows) => _revealed.Reserve(rows);
    /// <summary>翻页插入失败时回退本次 <see cref="ReserveRevealed"/> 记账（已裁行不恢复）。</summary>
    internal void RollbackRevealed(int rowsBefore, long charsBefore) => _revealed.Rollback(rowsBefore, charsBefore);

    /// <summary>
    /// 展开预算兜底：翻入新一页前从已展开历史靠近尾部的一端裁掉溢出页，给新页腾出预算；
    /// 保留更早的一页作为窗口头（滑动分页投影），裁下的行交回 <see cref="DiscardRevealed"/>。
    /// </summary>
    internal void TrimRevealedTailForIncoming(IReadOnlyList<TranscriptRow> incoming)
    {
        var overflow = RevealedRows + incoming.Count - MaxRevealedRows;
        if (overflow <= 0) return;
        TrimRevealedTail(Math.Min(overflow, Math.Min(RevealedRows, Rows.Count)));
    }

    /// <summary>从已展开历史靠近尾部的一端裁掉 <paramref name="count"/> 行（不是最早的页头）。</summary>
    internal void TrimRevealedTail(int count)
    {
        if (count <= 0 || RevealedRows <= 0 || Rows.Count == 0) return;
        count = Math.Min(count, Math.Min(RevealedRows, Rows.Count));
        var start = Math.Min(RevealedRows, Rows.Count) - count;
        if (start < 0) return;
        var removed = new List<TranscriptRow>(count);
        for (var i = 0; i < count; i++) removed.Add(Rows[start + i]);
        _rows.RemoveRange(start, count);
        foreach (var row in removed)
            if (row is ToolRow tool) DropToolRowIndex(tool);
        if (RowWindowStart >= start + count) RowWindowStart -= count;
        else if (RowWindowStart > start) RowWindowStart = start;
        TrimmedRows += count;
        DiscardRevealed(removed);
        StartTrace.Mark($"transcript.reveal.trim rows={count} start={start} revealed={RevealedRows} " +
                        $"cursor={TranscriptCursor}");
    }

    /// <summary>已展开历史超出硬上限 / 行数上限时的兜底裁剪。</summary>
    internal void EnforceRevealedRowLimit()
    {
        if (RevealedRows > MaxRevealedRows)
            TrimRevealedTail(RevealedRows - MaxRevealedRows);
        if (Rows.Count > RowLimit)
            TrimToCore(RowLimit, keepProtected: false);
    }

    /// <summary>会话清空 / 重建后重置到达序号。</summary>
    public void ResetRowSeq()
    {
        _nextRowSeq = 0;
        _headRowSeq = 0;
    }

    /// <summary>
    /// 丢弃已从源文件翻出、但还没插回会话流的一页（等待期间切走会话 / 回放重开）。
    /// 源文件本身不消费，下次还能从同一字节游标重读，因此这里只释放行对象与复活预算。
    /// </summary>
    public void DiscardRevealed(IReadOnlyList<TranscriptRow> rows)
    {
        if (rows.Count == 0) return;
        var chars = rows.Sum(r => (long)r.EstimatedChars);
        foreach (var row in rows) row.Dispose();
        _revealed.Release(rows.Count, chars);
    }

    /// <summary>
    /// 会话行写入时的显示同步挂起：复活历史是「整页插回 + 重建窗口」，
    /// 不能让逐行 Add 走正常的追加 / 未读 / 追底路径。
    /// </summary>
    public bool SuppressRowEvents { get; set; }

    /// <summary>
    /// 相邻思考在显示归一里合并后，把被吸收的一行从全量集合摘掉，保证「重建窗口 → 再归一」幂等。
    /// 事件派发或批量归一挂起期间只登记到待摘除列表，事件结束 / flush 末尾统一摘除（不依赖 dispatcher 异步）。
    /// </summary>
    public void DropAbsorbedThought(ThoughtRow absorbed, ThoughtRow owner)
    {
        if (ReferenceEquals(this.ThoughtRow, absorbed)) this.ThoughtRow = owner;
        if (!Rows.Contains(absorbed)) return;
        if (absorbed.IsAbsorbed) return;
        absorbed.IsAbsorbed = true;
        // 成功吸收即让会话流丢掉该行的未读待补计条目（调用方可能在归一 / 事件回调里）。
        ForgetUnreadPendingRow?.Invoke(absorbed);
        lock (_rowsWriteGate)
        {
            if (_rowsDetached) return;
            // 事件的派发区间里不能改同一个集合（ObservableCollection 会抛重入异常）：
            // 挂起期间先登记，事件结束或集合外由 FlushAbsorbedRemovals 统一摘除。
            if (!_rows.IsRaisingEvents && !SuspendAbsorbedRemoval)
            {
                Rows.Remove(absorbed);
                return;
            }
            lock (_pendingRemovalGate) _pendingAbsorbedRemovals.Add(absorbed);
        }
    }

    /// <summary>行写入与摘行的同步门：FlushPendingAppends 复查-写入与 DetachRows 串行化。</summary>
    private readonly object _rowsWriteGate = new();

    /// <summary>待摘除被吸收思考的队列锁（UI 归一与终结路径可能并发触达）。</summary>
    private readonly object _pendingRemovalGate = new();

    private readonly List<ThoughtRow> _pendingAbsorbedRemovals = [];

    /// <summary>
    /// 在摘行同步门内执行显示窗口写入：已摘行或条件不满足时不执行，检查与写入同一临界区。
    /// 写回调内只做同步内存写入，不得同步等待其他线程或 InvokeAsync，否则会与摘行门互相等待。
    /// </summary>
    internal bool TryWriteRows(Func<bool> canWrite, Action write)
    {
        lock (_rowsWriteGate)
        {
            if (_rowsDetached || !canWrite()) return false;
            write();
            return true;
        }
    }

    private void ClearPendingAbsorbedRemovals()
    {
        lock (_pendingRemovalGate) _pendingAbsorbedRemovals.Clear();
    }

    /// <summary>统一摘除已并入更早思考的待摘除行；集合事件派发或挂起期间保持排队。</summary>
    internal void FlushAbsorbedRemovals()
    {
        if (_rows.IsRaisingEvents || SuspendAbsorbedRemoval) return;
        lock (_rowsWriteGate)
        {
            if (_rowsDetached)
            {
                ClearPendingAbsorbedRemovals();
                return;
            }
            while (!_rows.IsRaisingEvents && !SuspendAbsorbedRemoval)
            {
                ThoughtRow[] pending;
                lock (_pendingRemovalGate)
                {
                    if (_pendingAbsorbedRemovals.Count == 0) return;
                    pending = _pendingAbsorbedRemovals.ToArray();
                    // 取快照只移除本次快照项：并发新登记的行留给下一轮，不被 Clear 吞掉。
                    _pendingAbsorbedRemovals.RemoveRange(0, pending.Length);
                }
                for (var i = 0; i < pending.Length; i++)
                {
                    var absorbed = pending[i];
                    if (absorbed.IsAbsorbed && Rows.Contains(absorbed)) Rows.Remove(absorbed);
                }
            }
        }
    }

    /// <summary>裁剪：超过行 / 正文预算的行从头部直接丢弃（源文件仍在，可重新翻页）。</summary>
    private void TrimToCore(int keep, bool keepProtected = true)
    {
        // 裁剪前先落完合并尾追加，避免 Remove 事件分支重新处理待落显示 / 待摘除的行。
        FlushPendingRowAppends?.Invoke();
        var target = Math.Max(0, keep);
        // 折叠底与已展开页构成受保护前缀：行数 / 正文任一超限都只裁它之前的行。
        var floor = ProtectedStart;
        var protectedCount = keepProtected ? Rows.Count - floor : 0;
        var trimmedBefore = TrimmedRows;
        const int trimBatch = 256;
        var batch = new List<TranscriptRow>(trimBatch);
        // 批量删除：收集一批待删行后发一次 Remove（带 OldItems，不发 Reset），
        // 避免逐行 RemoveAt 触发 N 次 CollectionChanged 与 O(n) 预算扫描。
        while (Rows.Count > protectedCount && (Rows.Count > target || RowChars > CharLimit))
        {
            var charsBefore = RowChars;
            long removedChars = 0;
            batch.Clear();
            while (batch.Count < trimBatch &&
                   Rows.Count - batch.Count > protectedCount &&
                   (Rows.Count - batch.Count > target || charsBefore - removedChars > CharLimit))
            {
                var row = Rows[batch.Count];
                // 已并入更早思考的行：正文不再重复计入摘要，直接丢弃。
                if (row.IsAbsorbed)
                {
                    if (RowWindowStart > 0) RowWindowStart--;
                    batch.Add(row);
                    removedChars += row.EstimatedChars;
                    continue;
                }
                var fromReveal = RevealedRows > 0;
                if (fromReveal)
                {
                    // 头部先是被「显示更早」翻出的历史（RevealedRows 行）：裁到它们时只撤回预算。
                    _revealed.ReleaseOne(row.EstimatedChars);
                }
                else
                {
                    // 复活行第一次裁剪时已经计入摘要；反复翻页不会把同一段历史重复计数。
                    NoteCompacted(row);
                }
                RemoveFromDisplay(DisplayRows, row);
                if (row is ToolRow tool) DropToolRowIndex(tool);
                // 窗口起点是绝对下标：从头部丢一行，起点跟着左移，否则下次重建会多跳过一行。
                if (RowWindowStart > 0) RowWindowStart--;
                batch.Add(row);
                removedChars += row.EstimatedChars;
            }
            if (batch.Count == 0) break;
            _rows.RemoveRange(0, batch.Count);
            var trimmed = 0;
            foreach (var row in batch)
            {
                if (row.IsAbsorbed) continue;
                row.Dispose();
                trimmed++;
            }
            TrimmedRows += trimmed;
        }
        // 受保护段自己也放不下正文预算：不静默折回，留诊断（方案 §4.2 第 4 步）。
        if (Rows.Count == protectedCount && RowChars > CharLimit)
            StartTrace.Mark($"memory.trim.protected floor={floor} rows={Rows.Count} chars={RowChars} limit={CharLimit}");
        if (TrimmedRows != trimmedBefore)
        {
            // 页内行被预算裁掉时把源游标推进到新的最早保留行：这些行不在 Rows 里，
            // 但 LinesBefore(cursor) 仍把它们计入「显示更早」，下一次翻页也能读回，不再永久跳过。
            if (Rows.Count > 0)
            {
                var earliest = Rows[0].SourceOffset;
                if (earliest > TranscriptCursor) TranscriptCursor = earliest;
            }
            else if (TranscriptPageEnd > TranscriptCursor) TranscriptCursor = TranscriptPageEnd;
            StartTrace.Mark($"memory.trim rows={Rows.Count} chars={RowChars} trimmed={TrimmedRows} " +
                            $"cursor={TranscriptCursor}");
        }
    }

    /// <summary>行集合清空时撤回复活预算（会话重开 / 重置）。</summary>
    public void ResetRevealed() => _revealed.Reset();

    /// <summary>当前保留行的正文总量（字符，诊断 / 取证）。</summary>
    public long RowChars => Interlocked.Read(ref _rowChars);

    private long _rowChars;

    /// <summary>工具正文仍留在内存中的字符数（按行增删 / 落盘增量记账；全量校正见 <see cref="RecomputeOwnedOutputChars"/>）。</summary>
    private long _ownedOutputChars;

    /// <summary>门控版预算累计的片数；到 <see cref="BudgetReconcileSlices"/> 做一次全表校正。</summary>
    private int _budgetSlices;
    private long _budgetFullScans;

    /// <summary>门控版预算每 N 片做一次全表校正（8 ms 片 × 32 ≈ 256 ms）。</summary>
    private const int BudgetReconcileSlices = 32;

    internal long BudgetFullScansForTest => Interlocked.Read(ref _budgetFullScans);

    /// <summary>
    /// 全会话保留的正文总量上限（字符）：行数达标也可能被几行大工具输出撑爆。
    /// 真实会话回放（117 MB / 2.4 万条更新）实测：4M 字符时托管活堆到 184 MB，
    /// 收尾重建渲染窗口后又涨 50 MB，直接撞 240 MB 硬上限 OOM；压到 1.6M 后活堆约 75 MB。
    /// 超过上限的旧行在这里丢弃；「显示更早」从 Grok 源文件的字节游标重新翻页。
    /// </summary>
    public const int MaxRowCharsTotal = (int)Coax.Acp.SessionMemoryBudget.LiveChars;

    /// <summary>全量会话流（分页窗口的数据源）。</summary>
    public ObservableCollection<TranscriptRow> Rows => _rows;

    /// <summary>批量追加尾部行：走一次 Add 通知，避免逐行触发 CollectionChanged 与预算扫描（仅供测试 / 回放夹具使用，生产追加走逐行 Add 以复用合并窗口）。</summary>
    public void AddRows(IReadOnlyList<TranscriptRow> rows) => _rows.AddRange(rows);

    private readonly TranscriptRowCollection _rows;

    private readonly Lazy<PendingUpdateQueue> _pendingUpdates;

    public SessionRuntime(IUiDispatcher? ui = null)
    {
        _ui = ui ?? UiDefaults.Ui;
        _rows = new TranscriptRowCollection(FlushAbsorbedRemovals);
        _rows.CollectionChanged += OnRowsChanged;
        // 懒建 + 线程安全：读线程（入队）与 UI 线程（排空）可能同时首次触达，
        // 而溢出文件名要用构造后才赋值的 LocalId。
        _pendingUpdates = new Lazy<PendingUpdateQueue>(
            () => new PendingUpdateQueue(LocalId!), LazyThreadSafetyMode.ExecutionAndPublication);
    }

    private bool _trimScheduled;

    /// <summary>待应用更新队列已封口（会话终结）：后续入队丢弃。</summary>
    public bool PendingUpdatesClosed { get; private set; }

    /// <summary>视图模型挂在行集合上的 CollectionChanged 处理器（会话终结时成对退订）。</summary>
    internal System.Collections.Specialized.NotifyCollectionChangedEventHandler? RowsChangedHandler;

    /// <summary>会话事件（GrokSession 事件等）的退订动作；UnhookSession 逐项执行后清空。</summary>
    internal List<Action>? SessionUnhooks;

    /// <summary>自身对行集合的订阅是否已解绑（会话终结）。</summary>
    internal bool RowsDetached => _rowsDetached;

    private volatile bool _rowsDetached;

    /// <summary>会话终结：解绑自身对行集合的记账订阅。</summary>
    public void DetachRows()
    {
        Action? forgetUnread;
        lock (_rowsWriteGate)
        {
            if (_rowsDetached) return;
            // 先置摘除标记，让并发 flush 立即失效；再同步清掉尚未落显示的合并尾追加。
            _rowsDetached = true;
            DiscardPendingRowAppends?.Invoke();
            ClearPendingAbsorbedRemovals();
            _rows.CollectionChanged -= OnRowsChanged;
            FlushPendingRowAppends = null;
            DiscardPendingRowAppends = null;
            forgetUnread = ForgetUnreadPending;
            ForgetUnreadPending = null;
            ForgetUnreadPendingRow = null;
        }
        forgetUnread?.Invoke();
    }

    /// <summary>
    /// 在 UI 线程摘行并重置档案（终结 / 替换收尾）；非 UI 线程排队等待，避免与 UI 写入并发。
    /// UI 调度器已关闭 / 不可用时直接收尾，不让关窗、替换与删除链路挂起或把异常抛回调用方。
    /// </summary>
    internal async Task DetachRowsAndResetTranscriptAsync()
    {
        if (!_ui.CheckAccess())
        {
            try
            {
                await _ui.InvokeAsync(() =>
                {
                    DetachRows();
                    ResetTranscript();
                }).ConfigureAwait(false);
                return;
            }
            catch (Exception)
            {
                // 调度器不可用（窗口已关闭）：落到下方直接收尾。
            }
        }
        DetachRows();
        ResetTranscript();
    }

    /// <summary>裁剪会话流前由视图模型登记的合并尾追加 flush 回调。</summary>
    internal Action? FlushPendingRowAppends { get; set; }

    /// <summary>释放 / 终结会话流前丢弃合并尾追加的回调。</summary>
    internal Action? DiscardPendingRowAppends { get; set; }

    /// <summary>释放 / 摘行时通知会话流清掉本运行时的未读待补计条目（由窗口注册）。</summary>
    internal Action? ForgetUnreadPending { get; set; }

    /// <summary>思考行被吸收时通知会话流同步移除该行的未读待补计条目（由窗口注册）。</summary>
    internal Action<TranscriptRow>? ForgetUnreadPendingRow { get; set; }

    /// <summary>
    /// 批量显示归一期间暂停同步摘除被吸收思考：延迟到下一拍，避免在归一途中重入集合变更。
    /// </summary>
    internal bool SuspendAbsorbedRemoval { get; set; }

    /// <summary>
    /// 超出上限时丢最旧的行。汇总一次（只排一次），并且不能在 CollectionChanged 事件里
    /// 改同一个集合（ObservableCollection 会抛重入），所以排到 UI 队列的下一拍再裁。
    /// </summary>
    private void OnRowsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
        {
            Interlocked.Exchange(ref _rowChars, 0);
            Interlocked.Exchange(ref _ownedOutputChars, 0);
            ClearPendingAbsorbedRemovals();
            ResetRevealed();
            ResetRowSeq();
            ResetTranscript();
            ResetCompactionSummary();
            return;
        }

        if (e.NewItems is { } added)
            foreach (TranscriptRow row in added)
            {
                Interlocked.Add(ref _rowChars, row.EstimatedChars);
                if (row is ToolRow addedTool) Interlocked.Add(ref _ownedOutputChars, addedTool.OutputMemoryChars);
            }
        if (e.OldItems is { } removed)
            foreach (TranscriptRow row in removed)
            {
                Interlocked.Add(ref _rowChars, -row.EstimatedChars);
                if (row is ToolRow removedTool) Interlocked.Add(ref _ownedOutputChars, -removedTool.OutputMemoryChars);
            }
        // 新行范围插在流式行之后：范围内每个位置的前一行这一段正文到此结束，释放它的累积缓冲，
        // 正文只留 Text 一份（M1）。迟到的分片会从 Text 懒重建缓冲。
        if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Add
            && e.NewItems is { } streamingAdded && e.NewStartingIndex >= 0)
        {
            var start = e.NewStartingIndex;
            var end = Math.Min(Rows.Count, start + streamingAdded.Count);
            for (var i = Math.Max(start, 1); i < end; i++)
            {
                if (Rows[i - 1] is IStreamingRow streaming) streaming.EndStreaming();
            }
        }
        // 工具全文在行创建后还会增长：集合事件只按增删增量记账。
        // 合计超预算时的落盘与全表校正走 EnforceRowBudget（强制版 / 每 32 片周期校正）。
        var chars = RowChars + OwnedOutputChars();
        var granted = ReportMemoryUsage(chars);

        if (e.Action != System.Collections.Specialized.NotifyCollectionChangedAction.Add) return;
        // 行数 / 正文字符超限，或进程租约授予的字节放不下当前估算占用，都要裁最旧行。
        if (_trimScheduled) return;
        if (Rows.Count <= RowLimit && RowChars <= CharLimit &&
            EstimateBytes(chars, Rows.Count) <= granted) return;
        _trimScheduled = true;
        _ui.Post(TrimToLimit, UiDispatchPriority.Background);
    }

    /// <summary>行被裁掉时同时摘掉工具行索引与它的旁观条目（时间线不能常驻在没人看的行上）。</summary>
    private void DropToolRowIndex(ToolRow tool)
    {
        ToolRows.Remove(tool.CallId);
        if (SubagentSpectators.Count == 0) return;
        string? stale = null;
        foreach (var pair in SubagentSpectators)
        {
            if (!ReferenceEquals(pair.Value.Row, tool)) continue;
            stale = pair.Key;
            break;
        }
        if (stale is not null) SubagentSpectators.Remove(stale);
    }

    /// <summary>把最旧的行裁到上限内：先从渲染窗口摘掉，再释放行内图片与工具行索引。</summary>
    private void TrimToLimit()
    {
        _trimScheduled = false;
        EnforceRowBudget(force: true);
    }

    /// <summary>
    /// 按当前行内容重算正文总量并裁剪。工具正文在行创建后才增长，增量记账会低估，
    /// 所以回合收尾 / 回放收尾走 <paramref name="force"/>；每 8 ms 片走门控版（越限即收口，
    /// 否则每 32 片做一次全表校正）。必须在 UI 线程执行。
    /// </summary>
    public void EnforceRowBudget(bool force = false)
    {
        if (!force)
        {
            var probeChars = RowChars + OwnedOutputChars();
            var probeGranted = ReportMemoryUsage(probeChars);
            var over = Rows.Count > RowLimit || RowChars > CharLimit ||
                       EstimateBytes(probeChars, Rows.Count) > probeGranted;
            var slices = Interlocked.Increment(ref _budgetSlices);
            if (!over && slices < BudgetReconcileSlices)
            {
                RequestAgentCompaction();
                return;
            }
        }
        Interlocked.Exchange(ref _budgetSlices, 0);
        Interlocked.Increment(ref _budgetFullScans);
        RecomputeRowChars();
        RecomputeOwnedOutputChars();
        EnforceToolOutputBudget();
        if (Rows.Count > RowLimit || RowChars > CharLimit) TrimToCore(RowLimit);

        var chars = RowChars + OwnedOutputChars();
        var granted = ReportMemoryUsage(chars);
        if (EstimateBytes(chars, Rows.Count) > granted) TrimToBytes(granted);
        RequestAgentCompaction();
    }

    /// <summary>
    /// 回合收尾时把本地摘要交给 agent（压缩协议 seam）。
    /// 同一份摘要只发一次，且最多 30s 一次；agent 不支持时请求失败，本地摘要态不受影响。
    /// </summary>
    private void RequestAgentCompaction()
    {
        if (CompactionSummary.Length == 0) return;
        if (_compactionUnsupported) return;
        var session = Session;
        var compactOverride = CompactOverrideForTest;
        if (session is null && compactOverride is null) return;
        if (CompactedTurns == _lastCompactionTurns) return;
        var now = Environment.TickCount64;
        if (now - _lastCompactionSentAt < 30_000) return;
        if (_compactionFailures > 0 && now < _compactionRetryAt) return;
        _lastCompactionSentAt = now;
        var summary = CompactionSummary;
        var turns = CompactedTurns;
        _ = Task.Run(async () =>
        {
            var outcome = GrokCompactOutcome.Failed;
            try
            {
                outcome = compactOverride is { } compact
                    ? await compact(summary, CancellationToken.None).ConfigureAwait(false)
                    : await session!.CompactAsync(summary).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                var stage = $"compaction.error turns={turns} type={ex.GetType().Name}";
                LastCompactionTraceForTest = stage;
                StartTrace.Mark(stage);
            }
            if (outcome == GrokCompactOutcome.Compacted)
            {
                _lastCompactionTurns = turns;
                _compactionFailures = 0;
                _compactionRetryAt = 0;
                return;
            }
            if (outcome == GrokCompactOutcome.Unsupported)
            {
                // Terminal: the agent / session does not support compaction; stop retrying.
                _compactionUnsupported = true;
                _compactionFailures = 0;
                _compactionRetryAt = 0;
                var skipStage = $"compaction.unsupported turns={turns}";
                LastCompactionTraceForTest = skipStage;
                StartTrace.Mark(skipStage);
                return;
            }
            _compactionFailures++;
            var backoffMs = _compactionFailures switch { 1 => 30_000, 2 => 60_000, _ => 120_000 };
            _compactionRetryAt = Environment.TickCount64 + backoffMs;
            var retryStage = $"compaction.retry turns={turns} fails={_compactionFailures} next={backoffMs}ms";
            LastCompactionTraceForTest = retryStage;
            StartTrace.Mark(retryStage);
        });
    }

    internal int CompactionFailuresForTest => _compactionFailures;

    internal string? LastCompactionTraceForTest { get; private set; }

    internal long CompactionRetryAtForTest => _compactionRetryAt;

    internal long LastCompactionSentAtForTest => _lastCompactionSentAt;

    internal int LastCompactionTurnsForTest => _lastCompactionTurns;

    /// <summary>测试缝：替换真实压缩调用（Session 为 init 且无接口，与 PromptOverride 同口径）。</summary>
    internal Func<string, CancellationToken, Task<GrokCompactOutcome>>? CompactOverrideForTest { get; set; }

    internal bool CompactionUnsupportedForTest => _compactionUnsupported;

    internal void RequestAgentCompactionForTest() => RequestAgentCompaction();

    internal void SetCompactionStateForTest(int turns, string summary)
    {
        _compaction.Restore(turns, summary);
        _lastCompactionSentAt = 0;
    }

    internal void ClearCompactionRetryForTest() => _compactionRetryAt = 0;

    private long _lastCompactionSentAt;
    private int _lastCompactionTurns;
    private int _compactionFailures;
    private long _compactionRetryAt;
    private bool _compactionUnsupported;

    /// <summary>
    /// 会话内工具正文合计超过 <see cref="Coax.Acp.SessionMemoryBudget.ToolOutputSessionChars"/> 时，
    /// 从最旧的行开始把还留在内存的正文落盘；落盘后的行只保留首尾预览片段。
    /// 调用前增量缓存需已校正（<see cref="EnforceRowBudget(bool)"/> 全量路径先做 Recompute）。
    /// </summary>
    private void EnforceToolOutputBudget() =>
        EnforceToolOutputBudget(Coax.Acp.SessionMemoryBudget.ToolOutputSessionChars);

    private void EnforceToolOutputBudget(long limit)
    {
        var total = OwnedOutputChars();
        if (total <= limit) return;
        var spilled = 0;
        foreach (var row in Rows)
        {
            if (total <= limit) break;
            if (row is not ToolRow tool || tool.OutputMemoryChars == 0) continue;
            var before = tool.OutputMemoryChars;
            tool.SpillOutputToDisk();
            total -= before - tool.OutputMemoryChars;
            spilled++;
        }
        if (spilled > 0)
        {
            Interlocked.Exchange(ref _ownedOutputChars, total);
            StartTrace.Mark($"tool.output.spill rows={spilled} owned={total} limit={limit}");
        }
    }

    /// <summary>测试缝：按给定上限走一次工具正文落盘，验证增量记账与全量扫描一致。</summary>
    internal void EnforceToolOutputBudgetForTest(long limit) => EnforceToolOutputBudget(limit);

    /// <summary>重算保留行的正文总量；工具正文在行创建后增长，增量记账会低估。</summary>
    private void RecomputeRowChars()
    {
        long total = 0;
        foreach (var row in Rows) total += row.EstimatedChars;
        Interlocked.Exchange(ref _rowChars, total);
    }

    /// <summary>工具全文仍由 <see cref="Coax.Acp.ToolOutputStore"/> 在内存里持有的字符数（落盘后为 0），供 M8 观测。</summary>
    public long ToolOutputChars => OwnedOutputChars();

    /// <summary>
    /// 工具全文仍由 store 持有的字符数（落盘后为 0）：行正文预算只算内联段（≤64K），这里补上全文。
    /// 落盘后输出段改挂的是独立内联前缀，已计入 <see cref="EstimatedChars"/>。
    /// </summary>
    private long OwnedOutputChars() => Interlocked.Read(ref _ownedOutputChars);

    /// <summary>全量重算工具正文占用并写回增量缓存（强制预算 / 周期校正）。</summary>
    private void RecomputeOwnedOutputChars()
    {
        long owned = 0;
        foreach (var row in Rows)
            if (row is ToolRow tool) owned += tool.OutputMemoryChars;
        Interlocked.Exchange(ref _ownedOutputChars, owned);
    }

    /// <summary>测试缝：全量重算当前工具正文占用（不写回缓存），用于核对增量记账。</summary>
    internal long OwnedOutputCharsCachedForTest => OwnedOutputChars();

    internal long OwnedOutputCharsRecomputedForTest()
    {
        long owned = 0;
        foreach (var row in Rows)
            if (row is ToolRow tool) owned += tool.OutputMemoryChars;
        return owned;
    }

    /// <summary>视图未回报已实现行数时的兜底：视口 + 少量 overscan 的量级。</summary>
    private const int UnmeasuredRenderRows = 32;

    /// <summary>
    /// 本会话估算的托管占用：正文 UTF-16 + 保留行的对象图 + 已实现渲染行的布局树。
    /// 设计文档实测 663 行 ≈ 42 MiB（约 63 KiB／行）；虚拟化面板 CacheLength=0，离屏行不保留布局树，
    /// 所以只按 <see cref="RealizedRenderRows"/>（视图每帧回报）计，不把整窗列表放大。
    /// </summary>
    private long EstimateBytes(long chars, int rows)
    {
        var rendered = RealizedRenderRows > 0
            ? Math.Min(RealizedRenderRows, rows)
            : Math.Min(rows, UnmeasuredRenderRows);
        return chars * 2 +
               rows * Coax.Acp.SessionMemoryBudget.RowObjectBytes +
               rendered * Coax.Acp.SessionMemoryBudget.RowRenderBytes;
    }

    /// <summary>
    /// 独立字节上限：Super 全局会话不占进程租约，用这一份常量承接行预算（否则
    /// <see cref="ReportMemoryUsage"/> 恒为 <see cref="long.MaxValue"/>，裁行路径永不触发）。
    /// 0 表示该会话走进程租约。
    /// </summary>
    public long StandaloneByteBudget { get; init; }

    /// <summary>
    /// 把本会话的实际正文占用上报进程额度：租约预留随用量升降，空闲会话因此让出字节额度。
    /// 返回租约实际授予的字节数；小于估算占用时由调用方继续裁行。
    /// </summary>
    private long ReportMemoryUsage(long chars)
    {
        if (StandaloneByteBudget > 0) return StandaloneByteBudget;
        if (ProcessLease is not { } lease) return long.MaxValue;
        return lease.ReportBytes(EstimateBytes(chars, Rows.Count));
    }

    /// <summary>
    /// 进程额度放不下当前估算占用时，继续裁最旧的行直到落回授予值。
    /// 每行释放的是「对象图 + 布局树」两份估算，按两份合计换算还要再裁多少行；
    /// 头部行未必都在渲染窗口里，多轮收敛即可，避免按单份估算一次裁过头。
    /// </summary>
    private int _trimToBytesPasses;

    internal int TrimToBytesPassesForTest => _trimToBytesPasses;

    private void TrimToBytes(long budget)
    {
        _trimToBytesPasses = 0;
        // 合并估算后一次裁够，最多复查 2 轮（受保护前缀拦住时早退）。
        for (var pass = 0; pass < 2 && Rows.Count > 0; pass++)
        {
            _trimToBytesPasses++;
            var chars = RowChars + OwnedOutputChars();
            var excess = EstimateBytes(chars, Rows.Count) - budget;
            if (excess <= 0) return;
            var rendered = RealizedRenderRows > 0
                ? Math.Min(RealizedRenderRows, Rows.Count)
                : Math.Min(Rows.Count, UnmeasuredRenderRows);
            var rows = Rows.Count;
            // 头部离屏行只释放对象图估算；裁到渲染窗口以内后每行再多释放一份布局树估算。
            var offscreen = Math.Max(0, rows - rendered);
            var perOff = Coax.Acp.SessionMemoryBudget.RowObjectBytes;
            var perOn = Coax.Acp.SessionMemoryBudget.RowObjectBytes +
                        Coax.Acp.SessionMemoryBudget.RowRenderBytes;
            var remove = (int)Math.Ceiling(excess / (double)perOff);
            if (remove > offscreen)
            {
                var remaining = excess - offscreen * perOff;
                var extra = remaining > 0 ? (int)Math.Ceiling(remaining / (double)perOn) : 0;
                remove = offscreen + extra;
            }
            remove = Math.Clamp(remove, 1, rows);
            var before = rows;
            TrimToCore(Math.Max(0, rows - remove));
            // 受保护前缀拦住了：再算也不会少一行，超限留给诊断日志，不空转。
            if (Rows.Count == before) return;
        }
    }

    /// <summary>
    /// 切到后台时收缩到最近 <paramref name="keep"/> 行，但受保护前缀（折叠底 + 已展开页）不折回：
    /// 切走再切回来时画面与切走前一致。被丢掉的行仍可从磁盘档案向前翻。
    /// </summary>
    public void TrimInactive(int keep = InactiveRows)
    {
        // 切走前先落完合并尾追加（即使本次无需裁剪），避免 pending 留在后台会话。
        FlushPendingRowAppends?.Invoke();
        var target = Math.Max(keep, Rows.Count - ProtectedStart);
        if (Rows.Count <= target) return;
        if (!_ui.CheckAccess())
        {
            _ui.Post(() => TrimToCore(target),
                UiDispatchPriority.Background);
            return;
        }
        TrimToCore(target);
    }

    /// <summary>F7: rows dropped by hibernation, for the probe / diagnostics.</summary>
    public int HibernationReleasedRows { get; private set; }

    /// <summary>F7: true while the transcript is released and a wake reload is pending.</summary>
    public bool HibernationReleased { get; private set; }

    /// <summary>休眠释放代次：重载成功（<see cref="MarkTranscriptRestored"/>）会让在途释放回调失效。</summary>
    private long _hibernationGeneration;

    /// <summary>正在重载被休眠释放的会话流（单飞；失败后复位允许重试）。</summary>
    private readonly object _restoreGate = new();
    private Task? _restoreTask;

    /// <summary>
    /// F7: drop every visible row (protection ignored) and release the collections.
    /// 历史只有 Grok 源文件这一份：不落第二份正文；唤醒时把游标放到当前文件尾，
    /// 「显示更早」从源文件重读被释放的那一页。
    /// C-23：释放统一在 UI 线程同步完成；非 UI 线程的投递回调带代次校验，过期不清重载后的行。
    /// </summary>
    public void ReleaseTranscriptForHibernation()
    {
        if (HibernationReleased) return;
        HibernationReleased = true;
        HibernationReleasedRows = Rows.Count;
        var generation = Interlocked.Increment(ref _hibernationGeneration);
        if (!_ui.CheckAccess())
        {
            _ui.Post(() =>
            {
                if (generation != Volatile.Read(ref _hibernationGeneration) || !HibernationReleased) return;
                ReleaseTranscriptCore();
            }, UiDispatchPriority.Background);
            return;
        }
        ReleaseTranscriptCore();
    }

    /// <summary>C-24：回收时释放行与显示窗口（复用休眠释放的集合收口），保留 TranscriptCursor 供恢复重载。</summary>
    public void ReleaseTranscriptForReclaim()
    {
        Interlocked.Increment(ref _hibernationGeneration);
        ReleaseTranscriptCore();
    }

    /// <summary>
    /// 运行时被丢弃（重启 / 替换）前清理行内存：丢弃待落显示追加、释放全部行与显示窗口。
    /// </summary>
    public void ReleaseRowsForDispose()
    {
        Action? forgetUnread;
        lock (_rowsWriteGate)
        {
            DiscardPendingRowAppends?.Invoke();
            FlushPendingRowAppends = null;
            DiscardPendingRowAppends = null;
            forgetUnread = ForgetUnreadPending;
            ForgetUnreadPending = null;
            ForgetUnreadPendingRow = null;
            var released = Rows.Count;
            TrimToCore(0, keepProtected: false);
            SessionStreamViewModel.ReleaseDisplayRows(DisplayRows);
            DisplayRows.Clear();
            ToolRows.Clear();
            ClearSubagentState();
            ClearPendingAbsorbedRemovals();
            RowWindowStart = 0;
            RowWindowPinned = false;
            ResetRevealed();
            ResetRowSeq();
            ResetCompactionSummary();
            Interlocked.Exchange(ref _rowChars, 0);
            Interlocked.Exchange(ref _ownedOutputChars, 0);
            StartTrace.Mark($"transcript.dispose rows={released}");
        }
        forgetUnread?.Invoke();
    }

    private void ReleaseTranscriptCore()
    {
        Action? forgetUnread;
        lock (_rowsWriteGate)
        {
            // 释放会话流前丢弃尚未落显示的合并尾追加，延迟 flush 不得写入已释放对象。
            DiscardPendingRowAppends?.Invoke();
            // 与 ReleaseRowsForDispose 一致：释放后清空全部四个回调，避免延迟 flush / 迟到的未读清理碰到已释放对象。
            FlushPendingRowAppends = null;
            DiscardPendingRowAppends = null;
            forgetUnread = ForgetUnreadPending;
            ForgetUnreadPending = null;
            ForgetUnreadPendingRow = null;
            TrimToCore(0, keepProtected: false);
            SessionStreamViewModel.ReleaseDisplayRows(DisplayRows);
            DisplayRows.Clear();
            ClearSubagentState();
            ClearPendingAbsorbedRemovals();
            RowWindowStart = 0;
            // 唤醒时从源文件尾重读被释放的那一页：游标放到当前文件长度。
            if (Transcript is { } log)
            {
                try { TranscriptCursor = log.Length; }
                catch (Exception) { /* 源文件被删：保持原游标 */ }
            }
            StartTrace.Mark($"hibernate.release rows={HibernationReleasedRows} left={Rows.Count} chars={RowChars}");
        }
        forgetUnread?.Invoke();
    }

    /// <summary>F7: mark the run as reloaded; the stream fetches a page from the source file.</summary>
    public void MarkTranscriptRestored()
    {
        // 让在途的释放回调过期：重载后的行不能被迟到的 Background 回调清掉。
        Interlocked.Increment(ref _hibernationGeneration);
        HibernationReleased = false;
    }

    /// <summary>
    /// C-23：把休眠释放的会话流从源文件重载回来，成功后才 <see cref="MarkTranscriptRestored"/>；
    /// 失败保留 <see cref="HibernationReleased"/> 供再次唤醒重试。并发调用共用同一任务。
    /// </summary>
    public Task EnsureTranscriptRestoredAsync(Func<Task>? reloadEarlier = null)
    {
        TaskCompletionSource<bool> owned;
        lock (_restoreGate)
        {
            if (!HibernationReleased) return Task.CompletedTask;
            if (_restoreTask is { } inflight) return inflight;
            owned = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _restoreTask = owned.Task;
        }
        _ = RunTranscriptRestoreAsync(reloadEarlier, owned);
        return owned.Task;
    }

    private async Task RunTranscriptRestoreAsync(Func<Task>? reloadEarlier, TaskCompletionSource<bool> owned)
    {
        var ok = false;
        Exception? failure = null;
        try
        {
            if (reloadEarlier is not null && HasTranscriptEarlier)
                await reloadEarlier().ConfigureAwait(true);
            MarkTranscriptRestored();
            ok = true;
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            lock (_restoreGate) _restoreTask = null;
        }
        if (failure is not null) owned.TrySetException(failure);
        else owned.TrySetResult(ok);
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
                    if (batch.Items.Count > 0) return;
                    // 工具都裁掉了：把组里剩下的思考还原成独立行，避免随组头一起消失。
                    var leftovers = batch.TakeEntries().OrderBy(item => item.Seq).ToList();
                    var at = display.IndexOf(batch);
                    if (at >= 0) display.RemoveAt(at);
                    batch.Dispose();
                    if (at < 0) return;
                    foreach (var leftover in leftovers) display.Insert(at++, leftover);
                    return;
                case TruncationRow truncation when truncation.Remove(row):
                    if (truncation.Items.Count == 0) display.Remove(truncation);
                    return;
            }
        }
    }

    /// <summary>渲染窗口：从 <see cref="RowWindowStart"/> 起显示到尾部（窗口头在用户输入时冻结）。</summary>
    public TranscriptDisplayCollection DisplayRows { get; } = new();

    /// <summary>回合代次：新回合开始时递增；快照在真正扫描前比对，避免把下一回合的改动记到上一轮。</summary>
    public int TurnStamp { get; set; }

    /// <summary>成功用户回合的主输出：等本轮影子快照写完再触发 turn 作业。</summary>
    public PrimaryTurnTrigger? PendingPrimaryTurn { get; set; }

    /// <summary>本轮 OnTurnIdle 触发的影子快照任务；修复回合要等它写完再复检。</summary>
    public Task? SnapshotTask { get; set; }

    /// <summary>发送时拍下的回合基线（base→end 的起点）；回合收尾后清空。</summary>
    public Services.TurnBaseline? TurnBaseline { get; set; }

    public Dictionary<string, ToolRow> ToolRows { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// 子代理旁观条目：child session id → 只读会话（C1）。子会话的流按 id 只进这里，
    /// 不进主会话行；工作台「旁观」节按它列出可切换的会话。
    /// </summary>
    internal Dictionary<string, SubagentSpectator> SubagentSpectators { get; } = new(StringComparer.Ordinal);

    /// <summary>没有条目可落的子会话帧数（spawn 晚于子流 / 非本端发起的子代理；诊断用）。</summary>
    internal int SubagentFramesUnrouted { get; set; }

    /// <summary>
    /// 已到达、还没等到 <c>subagent_spawned</c> 的 spawn 工具帧（历史回放期）：prompt 暂存到
    /// 旁观条目建立时再绑过去。实时会话的输入由子会话自己的 user_message_chunk 回显，不入这里。
    /// </summary>
    internal List<PendingSubagentSpawn> PendingSubagentSpawns { get; } = [];

    /// <summary>
    /// 换会话 / 释放行时清空子代理状态：attempt 归并、旁观条目与暂存 spawn 都按会话存活，
    /// 留着会让同一条会话二次载入时的 spawn 被当成重复事件丢掉。
    /// </summary>
    internal void ClearSubagentState()
    {
        SubagentTracker.Reset();
        SubagentSpectators.Clear();
        PendingSubagentSpawns.Clear();
    }

    public AssistantRow? AssistantRow { get; set; }

    /// <summary>最后一段正文定稿后的文本（分段收尾时回写；段落引用置空后供回合结算读取）。</summary>
    public string TurnFinalText { get; set; } = "";

    /// <summary>
    /// 当前段的思考行（ACP 的 thought 分片按它聚合）：段内正文 / 工具不切段，后续思考续写同一行；
    /// 用户消息 / 新工具行 / 计划 / 压缩卡 / 回合结束才收起并另起一段。
    /// </summary>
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
#if COAX_PROBE
    /// <summary>探针：最近一次实际送入 PromptAsync 的文本（含宿主身份注入；回合结束后 LastPrompt 会清空）。</summary>
    public string ProbeLastAgentText { get; set; } = "";
#endif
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

    /// <summary>本运行时已向 leader 发出过关闭（幂等）：重复关闭路径直接跳过。</summary>
    public bool LeaderClosed { get; set; }

    /// <summary>
    /// 本窗口已为这条运行时发起过 ClaimLeaderSession（claim 文件可能还在异步写入途中）。
    /// 仅用于「claim 为 null 且本窗口持有」的竞态判定（设计 2026-12-18 §4.1）。
    /// </summary>
    public bool LeaderClaimed { get; set; }

    /// <summary>被别的窗口接管后已脱离驱动：永不再向 leader 发 session/close。</summary>
    public bool LeaderDetached { get; set; }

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
    /// 受保护前缀的行数上限（最近 3 个用户回合 + 已展开页）：单个巨型回合也不能把会话无界撑大。
    /// 超限时折叠底后移到「尾部这么多行」，更早的行仍可从磁盘档案向前翻。
    /// 默认值依据见 docs/design/done/2026-12-09-history-fold-retention-chatacp-parity.md §4.7 / §6.1。
    /// </summary>
    public const int ProtectedRowCeiling = 1600;

    /// <summary>
    /// 渲染窗口起点（<see cref="Rows"/> 的下标）：0 表示从保留的最早一行显示。
    /// 用户输入 / 回放收尾时按「尾部 400 行 + 倒数第 3 个用户回合起」重算，流式更新期间冻结；
    /// -1 是回放收尾的哨兵，由视图在重建时重算。
    /// <see cref="RowWindowPinned"/> 为 true 表示起点是用户点「显示更早」显式前移的：新输入只允许继续前移；
    /// 默认窗口头（未 pin）随新用户回合正常重算（可以变大），两者不能混用同一条 min()。
    /// </summary>
    public int RowWindowStart { get; set; }

    /// <summary>窗口头是否由用户显式展开（「显示更早」）钉住。切会话 / 重开 / 回放收尾清零。</summary>
    public bool RowWindowPinned { get; set; }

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
    public string ReplayLabel { get; set; } = "Loading session history";

    /// <summary>回放已应用的条数（状态栏进度用）。</summary>
    public int ReplayCount { get; set; }

    /// <summary>
    /// 待应用的 ACP 更新。回放时一次推送可达上万条，逐条 Post 会排在 Normal 优先级上，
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

    /// <summary>
    /// 封口并释放待应用更新队列（会话终结）：之后 Enqueue 丢弃、TryDequeue 返回 false，
    /// 溢出文件删除并唤醒阻塞的背压等待者（C-19）。
    /// </summary>
    public void ClosePendingUpdates()
    {
        PendingUpdatesClosed = true;
        Controller?.CancelPendingWork();
        var queue = _pendingUpdates.Value;
        queue.ClearAndClose();
        queue.Dispose();
    }

    /// <summary>除行数上限外，再给单行 / 单个工具正文设字符上限（行数不约束单行字节数）。
    /// 真实会话里的 ReadFile / diff 段很容易顶满旧上限，回放时按行放大整套样式对象；
    /// 96k 单行能完整容纳较大的文件片段与长回答，64k 工具正文覆盖绝大多数命令输出。</summary>
    public const int MaxRowChars = Coax.Acp.SessionMemoryBudget.RowChars;

    public const int MaxToolBodyChars = Coax.Acp.SessionMemoryBudget.ToolBodyChars;

    /// <summary>
    /// 该会话自己的回合中输入队列：后台会话完成后排空它自己的队列，
    /// 不会把别的会话排队消息发到当前会话上。
    /// </summary>
    public ObservableCollection<QueuedMessage> Queue { get; } = [];

    private readonly object _turnGate = new();
    private bool _turnBusy;
    private long _turnToken;
    private string? _wakeTurnId;
    private long _wakeTurnSeenTicks;
    private int _wakeTurnSeq;

    /// <summary>
    /// agent 自发回合（后台任务 auto-wake / 其他订阅者的 prompt）的独立锁存（ChatACP <c>wakeTurnId</c> 口径）：
    /// 不占回合槽，由 <see cref="Busy"/> 一并计入；该回合的 <c>turn_completed</c> 按 promptId 清空。
    /// 强制释放（<see cref="Busy"/> = false / <see cref="EndTurn()"/>）会清零。
    /// </summary>
    public string? WakeTurnId
    {
        get { lock (_turnGate) return _wakeTurnId; }
        set
        {
            lock (_turnGate)
            {
                _wakeTurnId = string.IsNullOrEmpty(value) ? null : value;
                _wakeTurnSeenTicks = Environment.TickCount64;
            }
        }
    }

    /// <summary>wake 锁存最近一次收到该回合帧的时刻（<see cref="Environment.TickCount64"/> 毫秒）。</summary>
    public long WakeTurnSeenTicks
    {
        get { lock (_turnGate) return _wakeTurnSeenTicks; }
        set { lock (_turnGate) _wakeTurnSeenTicks = value; }
    }

    /// <summary>注入块没有 promptId 时给 wake 锁存一个可区分的替身 id。</summary>
    public int NextWakeTurnSeq() => Interlocked.Increment(ref _wakeTurnSeq);

    /// <summary>客户端 / 宿主回合槽是否被占用：回显判定只看它，wake 锁存不算自己的回合。</summary>
    public bool HasTurnSlot
    {
        get { lock (_turnGate) return _turnBusy; }
    }

    /// <summary>清空 wake 锁存；返回此前是否有锁存。</summary>
    public bool ClearWakeTurn()
    {
        lock (_turnGate)
        {
            if (_wakeTurnId is null) return false;
            _wakeTurnId = null;
            return true;
        }
    }

    /// <summary>
    /// 本会话是否正在跑回合：回合槽或 wake 锁存任一占用即为忙碌。
    /// 外部写点用于释放 / 恢复槽：同值写入是 no-op，不推进代次，避免切表面快照等写入使在途回合令牌失效。
    /// </summary>
    public bool Busy
    {
        get
        {
            lock (_turnGate) return _turnBusy || _wakeTurnId is not null;
        }
        set
        {
            lock (_turnGate)
            {
                if ((_turnBusy || _wakeTurnId is not null) == value) return;
                _turnBusy = value;
                _turnToken++;
                if (!value) _wakeTurnId = null;
            }
        }
    }

    /// <summary>
    /// 原子占用回合槽：空闲返回 true 并给出本代令牌；已占用（含 wake 锁存 / 重连 / 宿主回合）返回 false。
    /// 令牌用于 owner 校验：外部释放（<see cref="Busy"/> = false）或后继回合换代后，
    /// 旧回合的 <see cref="EndTurn(long)"/> 不会清掉别人的槽。
    /// </summary>
    public bool TryBeginTurn(out long token)
    {
        lock (_turnGate)
        {
            if (_turnBusy || _wakeTurnId is not null)
            {
                token = 0;
                return false;
            }
            _turnBusy = true;
            token = ++_turnToken;
            return true;
        }
    }

    /// <summary>兼容入口：只占槽不要令牌。</summary>
    public bool TryBeginTurn() => TryBeginTurn(out _);

    /// <summary>只释放自己那一代令牌占用的回合槽（幂等）。</summary>
    public bool EndTurn(long token)
    {
        lock (_turnGate)
        {
            if (!_turnBusy || token == 0 || _turnToken != token) return false;
            _turnBusy = false;
            _turnToken++;
            return true;
        }
    }

    /// <summary>外部 / 兼容释放入口：直接释放回合槽与 wake 锁存并使在途令牌失效；返回此前是否处于占用状态。</summary>
    public bool EndTurn()
    {
        lock (_turnGate)
        {
            var was = _turnBusy || _wakeTurnId is not null;
            _turnBusy = false;
            _turnToken++;
            _wakeTurnId = null;
            return was;
        }
    }

    /// <summary>
    /// 测试缝：替换真实 ACP prompt 调用，仅 <c>Coax.Desktop.Tests</c>（InternalsVisibleTo）可见；
    /// 生产与 AOT 路径恒为 null，走真实 <c>session.PromptAsync</c>，避免为测试抽取额外接口。
    /// </summary>
    internal Func<IReadOnlyList<JsonObject>, CancellationToken, Task<GrokPromptResult>>? PromptOverride { get; set; }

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
    /// 回放期整条丢弃的更新种类：磁盘档案已按真实时序回填会话流时，agent 的 session/load 会把
    /// 整段历史（正文 / 工具 / 计划 / 压缩事件）再推一遍。压缩事件必须一起丢：放行会把重复卡片
    /// 追加到末尾，并让重放的标记配走后续 live 完成事件的 checkpoint。
    /// </summary>
    public static bool DropsDuringReplay(GrokUpdateKind kind) =>
        kind is GrokUpdateKind.UserMessageChunk
            or GrokUpdateKind.AgentMessageChunk or GrokUpdateKind.AgentThoughtChunk
            or GrokUpdateKind.ToolCall or GrokUpdateKind.ToolCallUpdate or GrokUpdateKind.Plan
            or GrokUpdateKind.CompactionCheckpoint or GrokUpdateKind.AutoCompactCompleted
            or GrokUpdateKind.SubagentLifecycle;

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

    /// <summary>本次运行分配给宿主注入行的消息 id 序号（<c>h:{SessionKey}:{seq}</c>）。</summary>
    public int HostMessageSeq { get; set; }

    /// <summary>
    /// 本回合结束是否让复核回路捕获。按发送链记：用户在链首回合决定，
    /// auto-continue 的中间续跑沿用该值，捕获只在链尾的 <c>OnTurnIdle</c> 结算。
    /// </summary>
    public bool ReviewChainPending { get; set; }

    /// <summary>链尾结算时取走的捕获标记；auto-continue 与普通宿主注入不触发。</summary>
    public bool LastTurnReview { get; set; }

    /// <summary>创建会话时选定的 agent 预设：回收后的恢复按原配置重建，不跟随当前下拉。</summary>
    public AgentPreset? AgentPreset { get; set; }

    /// <summary>
    /// 这个会话实际使用的启动配置（可执行文件 / 参数 / 模型 / 强度 / 环境 / 能力位）。
    /// 回收后恢复时按它重建进程：期间改了页头强度、MCP 白名单或预设都不影响原会话。
    /// </summary>
    public GrokSessionOptions? LaunchProfile { get; set; }

    /// <summary>客户端级进程配额租约；回收 / 关闭时释放（幂等）。</summary>
    public ProcessBudget.Lease? ProcessLease { get; set; }

    private int _lifecycle;
    private const int LifecycleLive = 0;
    private const int LifecycleReclaiming = 1;
    private const int LifecycleReclaimed = 2;

    /// <summary>C-24：回收进行中（原子占位，阻止并发回收与发送 / 激活）。</summary>
    public bool Reclaiming => Volatile.Read(ref _lifecycle) == LifecycleReclaiming;

    /// <summary>
    /// E1：空闲 / 超额回收后进程已退出，但会话项仍留在列表里。
    /// 再激活时按 <see cref="SessionId"/> 走 <c>session/load</c> 恢复，而不是丢掉用户的页签。
    /// </summary>
    public bool Reclaimed => Volatile.Read(ref _lifecycle) == LifecycleReclaimed;

    /// <summary>C-24：原子把会话从 Live 转为 Reclaiming；已在回收 / 已回收返回 false。</summary>
    public bool TryBeginReclaim() =>
        Interlocked.CompareExchange(ref _lifecycle, LifecycleReclaiming, LifecycleLive) == LifecycleLive;

    /// <summary>回收完成：Reclaiming → Reclaimed。</summary>
    public void CompleteReclaim() => Volatile.Write(ref _lifecycle, LifecycleReclaimed);

    /// <summary>回收中止：Reclaiming → Live（异常回滚）。</summary>
    public void CancelReclaim() => Interlocked.CompareExchange(ref _lifecycle, LifecycleLive, LifecycleReclaiming);

    /// <summary>正在按 session/load 恢复（防止重复激活起两个 agent）。</summary>
    public bool Rehydrating { get; set; }

    /// <summary>最近一次成为当前会话的时间（进程上限的回收顺序，不参与列表排序）。</summary>
    public DateTimeOffset LastUsedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// 这条会话自己的 ↑/↓ 输入历史（dsh 0.2.3-alpha.1：召回「本会话」已发送文本）。
    /// 挂在会话上而不是窗口上：切到别的会话再按 ↑ 不该冒出另一条会话的提问。
    /// </summary>
    public Coax.Desktop.Services.InputHistory InputHistory { get; } = new();

    /// <summary>页头 / 标签显示标题；历史会话用磁盘标题，新会话为空。</summary>
    public string Title { get; set; } = "";

    /// <summary>
    /// 当前会话 id。写入只走 <see cref="SetSessionId"/> / <see cref="BeginLoad"/> / <see cref="CommitLoaded"/> /
    /// <see cref="FailLoad"/>，路由判定统一从 <see cref="SessionRouting"/> 读取这三个字段。
    /// </summary>
    public string SessionId { get; private set; } = "";

    /// <summary>
    /// 派发会话绑定的 TODO（设计文档 §3.3.1）：非空表示本会话是该条目的执行者。
    /// 只用于回合结束回收；认领与置位在窗口的 <c>create_session(todoId)</c> 路径里。
    /// </summary>
    public string? BoundTodoId { get; set; }

    /// <summary>
    /// 主从工作区槽位：master（工作区根目录）/ worker（.vscode/.wci/worktrees/devN）；空串 = 普通会话。
    /// </summary>
    public string SlotRole { get; set; } = "";

    /// <summary>槽位名：master / dev0 / dev1…；空串 = 普通会话。</summary>
    public string SlotName { get; set; } = "";

    /// <summary>会话绑定的执行目录（主从工作区 Worker 为槽位目录；空 = 借用工作区根目录）。</summary>
    public string BoundDirectory { get; set; } = "";

    /// <summary>会话实际执行 / 转录 / agent 启动 cwd。</summary>
    public string ExecutionCwd => string.IsNullOrEmpty(BoundDirectory)
        ? Workspace?.Cwd ?? ""
        : BoundDirectory;

    /// <summary>后台建会话（主从 Worker）时不抢占当前视图。</summary>
    public bool SuppressActivation { get; set; }

    /// <summary>
    /// 本次运行时要载入的历史会话 id（`session/load` 在飞期间 <see cref="SessionId"/> 还是空串或旧会话）；
    /// 同一会话被重复点开时靠它命中已有运行时。写入只走载入生命周期方法。
    /// </summary>
    public string LoadingSessionId { get; private set; } = "";

    /// <summary>载入在飞（目标会话已登记、agent 尚未返回）。</summary>
    public bool IsLoading => LoadingSessionId.Length > 0;

    /// <summary>进入载入：登记目标会话 id。旧 <see cref="SessionId"/> 保留到 <see cref="CommitLoaded"/>。</summary>
    public void BeginLoad(string targetSessionId)
    {
        if (string.IsNullOrEmpty(targetSessionId))
            throw new ArgumentException("Load target session id must not be empty", nameof(targetSessionId));
        LoadingSessionId = targetSessionId;
    }

    /// <summary>载入成功：以 agent 返回的 id 为准落定当前会话，并撤销在飞标记。</summary>
    public void CommitLoaded(string liveSessionId)
    {
        if (!string.IsNullOrEmpty(liveSessionId)) SessionId = liveSessionId;
        LoadingSessionId = "";
    }

    /// <summary>载入失败 / 取消：撤销在飞标记；旧 <see cref="SessionId"/> 保留（连接仍停在旧会话）。</summary>
    public void FailLoad() => LoadingSessionId = "";

    /// <summary>新建 / 恢复 / 跨工作区交接：直接落定当前会话 id。</summary>
    public void SetSessionId(string sessionId) => SessionId = sessionId ?? "";

    /// <summary>把本会话的身份复制给回放用的 scratch 运行时（直接注入路径统一从这里取）。</summary>
    public void CopyIdentityTo(SessionRuntime scratch)
    {
        scratch.SetSessionId(SessionId);
        if (LoadingSessionId.Length > 0) scratch.BeginLoad(LoadingSessionId);
    }

    public string AgentName { get; set; } = "";

    public string ModelName { get; set; } = "";

    public string StatusPill { get; set; } = "Ready";

    public string StatusText { get; set; } = "";

    public string StatusState { get; set; } = "ready";

    public string UsageText { get; set; } = "";

    public string TrajectoryTitle => string.IsNullOrWhiteSpace(Title) ? LocalId : Title;

    /// <summary>
    /// 全量行集合：在 CollectionChanged 的派发区间上挂标记，
    /// 让「相邻思考合并」能在事件回调里安全延后摘行、在事件外同步摘行。
    /// </summary>
    private sealed class TranscriptRowCollection : ObservableCollection<TranscriptRow>
    {
        private readonly Action _eventsCompleted;

        public TranscriptRowCollection(Action eventsCompleted) => _eventsCompleted = eventsCompleted;

        public bool IsRaisingEvents { get; private set; }

        /// <summary>
        /// 批量追加尾部区间：只发一次带 NewItems 的 Add 通知与一次 Count / Item[] 变更。
        /// 不能发 Reset：<see cref="OnRowsChanged"/> 的 Reset 分支会清空字符账并复位复活 / 行序号 / 转录 / 摘要。
        /// </summary>
        internal void AddRange(IReadOnlyList<TranscriptRow> rows)
        {
            if (rows.Count == 0) return;
            CheckReentrancy();
            var start = Items.Count;
            for (var i = 0; i < rows.Count; i++) Items.Add(rows[i]);
            OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new System.Collections.Specialized.NotifyCollectionChangedEventArgs(
                System.Collections.Specialized.NotifyCollectionChangedAction.Add,
                new List<TranscriptRow>(rows), start));
        }

        /// <summary>
        /// 批量移除头部区间：只发一次带 OldItems 的 Remove 通知。
        /// 不能发 Reset：<see cref="OnRowsChanged"/> 的 Reset 分支会清空字符账并复位复活 / 行序号 / 转录 / 摘要。
        /// </summary>
        internal void RemoveRange(int index, int count)
        {
            if (count <= 0) return;
            CheckReentrancy();
            var changed = new List<TranscriptRow>(count);
            for (var i = 0; i < count; i++) changed.Add(Items[index + i]);
            for (var i = 0; i < count; i++) Items.RemoveAt(index);
            OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new System.Collections.Specialized.NotifyCollectionChangedEventArgs(
                System.Collections.Specialized.NotifyCollectionChangedAction.Remove, changed, index));
        }

        protected override void OnCollectionChanged(
            System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            IsRaisingEvents = true;
            try
            {
                base.OnCollectionChanged(e);
            }
            finally
            {
                IsRaisingEvents = false;
                // 事件派发结束（所有订阅者已返回）后再摘除归一期间累积的被吸收思考行。
                _eventsCompleted();
            }
        }
    }
}

/// <summary>
/// 会话流渲染窗口集合：提供批量的尾部 AddRange（一次 Add 通知 + 一次 Count / Item[] 变更），
/// 避免流式追加在显示窗口逐行触发 CollectionChanged。
/// </summary>
public sealed class TranscriptDisplayCollection : ObservableCollection<TranscriptRow>
{
    internal void AddRange(IReadOnlyList<TranscriptRow> rows)
    {
        if (rows.Count == 0) return;
        CheckReentrancy();
        var start = Items.Count;
        for (var i = 0; i < rows.Count; i++) Items.Add(rows[i]);
        OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new System.Collections.Specialized.NotifyCollectionChangedEventArgs(
            System.Collections.Specialized.NotifyCollectionChangedAction.Add,
            new List<TranscriptRow>(rows), start));
    }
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

    private bool _isWorkspaceCurrent;

    /// <summary>该行所属工作区是否是当前工作区（由左栏 WorkspaceRow 维护）。</summary>
    public bool IsWorkspaceCurrent
    {
        get => _isWorkspaceCurrent;
        set
        {
            if (SetProperty(ref _isWorkspaceCurrent, value))
                OnPropertyChanged(nameof(IsSidebarActive));
        }
    }

    /// <summary>左栏绿框只给当前 Chat 面板展示的那条会话：当前工作区的活动会话。</summary>
    public bool IsSidebarActive => IsActive && _isWorkspaceCurrent;

    partial void OnIsActiveChanged(bool value) => OnPropertyChanged(nameof(IsSidebarActive));

    /// <summary>X-07：左栏过滤后本会话行是否可见（由所属 <see cref="WorkspaceRow.ApplyFilter"/> 维护）。</summary>
    [ObservableProperty]
    private bool _isFilterVisible = true;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private int _unread;

    [ObservableProperty]
    private string _status = "Idle";

    /// <summary>主从工作区槽位徽标：Master / dev0 / dev1…；空 = 普通会话。</summary>
    [ObservableProperty]
    private string _slotBadge = "";

    public bool HasSlotBadge => SlotBadge.Length > 0;

    /// <summary>Master 槽位徽章（侧栏实底高亮样式）。</summary>
    public bool IsMasterSlot => string.Equals(SlotBadge, "Master", StringComparison.Ordinal);

    /// <summary>Worker 槽位徽章（侧栏描边淡底样式）。</summary>
    public bool IsWorkerSlot => SlotBadge.StartsWith("dev", StringComparison.Ordinal);

    partial void OnSlotBadgeChanged(string value)
    {
        OnPropertyChanged(nameof(HasSlotBadge));
        OnPropertyChanged(nameof(IsMasterSlot));
        OnPropertyChanged(nameof(IsWorkerSlot));
    }

    /// <summary>派发会话的回报状态图标（等待 / 取消 / 已回报，空 = 不显示）。</summary>
    [ObservableProperty]
    private string _reportGlyph = "";

    /// <summary>回报状态悬停文案。</summary>
    [ObservableProperty]
    private string _reportTip = "";

    public bool HasReport => ReportGlyph.Length > 0;

    partial void OnReportGlyphChanged(string value) => OnPropertyChanged(nameof(HasReport));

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

/// <summary>历史回放中已到达的 spawn 工具帧：prompt / description 等 <c>subagent_spawned</c> 再绑给旁观条目。</summary>
internal sealed record PendingSubagentSpawn(string ToolCallId, string Prompt, string Description);

