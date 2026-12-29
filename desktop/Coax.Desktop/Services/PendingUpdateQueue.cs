using System.Text;
using System.Text.Json.Nodes;
using Coax.Acp;

namespace Coax.Desktop.Services;

/// <summary>
/// 一个会话的「待应用 ACP 更新」积压队列（R6）：把生产（ACP 读线程）与消费（UI 线程）之间的
/// 无界队列换成有度量、能合并、能落盘的边界。
/// <list type="bullet">
/// <item>合并：相邻的同一类流式正文 / 思考分片并成一条，UI 侧少做一轮行写入，语义不变。</item>
/// <item>度量：字节数与最老一条的等待时长可从 <see cref="Bytes"/> / <see cref="Age"/> 读出。</item>
/// <item>磁盘溢出：内存积压达到 <see cref="SoftLimitBytes"/> 即把整段积压写进会话自己的
/// NDJSON 文件（先于背压），之后的新事件也交给后台写线程追加，消费方按顺序读回；读完即删文件。</item>
/// <item>限流：积压总量达到 <see cref="HardLimitBytes"/> 时入队方短暂让出（<see cref="BackpressureWait"/>），
/// 超时记一次 stall；溢出可用时事件已在磁盘上，不写穿内存。</item>
/// <item>异常：写盘失败时已写内容保留并继续读回，失败的这条进尾部队列排在文件内容之后；
/// 读盘失败保留文件并暴露 <see cref="SpillError"/>，下次排空重试；单行解析失败按原文
/// 合成一条正文，不让事件消失。</item>
/// </list>
/// <para>
/// B2-6（C-18 / C-19）：<c>_gate</c> 内只做短临界区（内存队列、计数与状态切换），溢出文件的
/// 写盘由后台写线程批量完成，读回 + JSON 解析由后台预取或同步入口在锁外完成；UI 排空入口
/// <see cref="TryDequeueReady"/> 只取内存 / 预取批次，不等待磁盘也不执行文件 IO。
/// </para>
/// </summary>
public sealed class PendingUpdateQueue : IDisposable
{
    /// <summary>
    /// 内存溢出阈值（UTF-16 字节）：内存积压达到它就先把整段积压落到磁盘（溢出先于背压）。
    /// 数值来自 <see cref="SessionMemoryBudget"/>，与会话其它层的预算同一来源。
    /// </summary>
    public const long SoftLimitBytes = SessionMemoryBudget.PendingUpdateSoftBytes;

    /// <summary>总积压硬上限（UTF-16 字节）：达到后让生产方短暂等一会儿（背压），不丢事件。</summary>
    public const long HardLimitBytes = SessionMemoryBudget.PendingUpdateHardBytes;

    /// <summary>单次背压最多让出这么久，避免 UI 长时间不排空时把 agent 读线程永久挂住。</summary>
    public static readonly TimeSpan BackpressureWait = TimeSpan.FromMilliseconds(250);

    /// <summary>溢出写累计这么多字节（或 SpillBatch 条）才 flush 一次。</summary>
    private const int SpillFlushBytes = 64 * 1024;

    /// <summary>一次从溢出文件读回内存的最大条数（与 64 KB 读块配合，单次忙等有界）。</summary>
    private const int SpillBatch = 512;

    /// <summary>消费到内存批次低于这个水位就提前预取下一批（UI 排空不等盘）。</summary>
    private const int PrefetchLowWatermark = SpillBatch / 2;

    /// <summary>读盘连续失败这么多次后不再重试，让后到的事件继续排空（文件保留待人工恢复）。</summary>
    private const int MaxSpillReadFailures = 3;

    /// <summary>
    /// 头索引攒到这么多条已出队项就压缩一次：一次 <c>RemoveRange(0, n)</c> 顶掉 n 次 <c>RemoveAt(0)</c>。
    /// 不压缩的话出队仍是 O(n²)（每条都搬移剩余元素）。
    /// </summary>
    private const int CompactHeadThreshold = 64;

    private readonly object _gate = new();
    private readonly object _enqueueGate = new();
    private readonly object _ioGate = new();
    private readonly object _readGate = new();

    private readonly List<GrokUpdate> _items = [];
    /// <summary>已出队前缀的长度：<see cref="_items"/> 的 <c>[0,_head)</c> 是消费过的项，出队只推进索引。</summary>
    private int _head;
    private readonly List<GrokUpdate> _spillTail = [];
    private readonly StringBuilder _mergeBuffer = new();
    private bool _mergeActive;

    private long _bytes;
    private long _oldestTicks;
    /// <summary>累计入队 / 出队条数（诊断：与分配 churn 对照）。</summary>
    private long _enqueued;
    private long _applied;
    /// <summary>累计应用的估算字节与按类计数（诊断：流式正文 / 工具 / 元数据的比例）。</summary>
    private long _appliedBytes;
    private long _updText;
    private long _updTool;
    private long _updMeta;
    private long _updCompact;

    // ── 溢出状态（全部由 _gate 保护；文件 IO 在锁外经 _ioGate / _readGate 完成）──
    private readonly List<SpillWrite> _writeQueue = [];
    private FileStream? _writerStream;
    private bool _writerStarted;
    private bool _writerStopRequested;
    private bool _writerIdle;
    /// <summary>启动溢出时正在锁外序列化内存积压（此时 UI 排空返回 false，不当作已空）。</summary>
    private bool _spillActivating;
    private int _activatingCount;
    private bool _spillActive;
    private bool _spillBroken;
    /// <summary>逻辑溢出字节（已入队给写线程的行字节总和，用于 SpillBytes / 背压度量）。</summary>
    private long _spillLength;
    /// <summary>写线程已写入并 flush 的字节数（读侧只能读到这个位置）。</summary>
    private long _spillDiskBytes;
    private long _spillReadPos;
    private long _spillLinesWritten;
    private long _spillLinesRead;
    private long _spillParseErrors;
    private long _spillReadFailures;
    private int _spillPendingLen;
    /// <summary>溢出文件里尚未读回的事件按内存形态估算的字节数（预算口径，与 <see cref="_bytes"/> 同单位）。</summary>
    private long _spillBudget;
    private string? _spillError;
    private long _spillGeneration;
    /// <summary>进行中的溢出清理数（_gate 保护）：大于 0 时激活需等待，避免新文件被旧清理删除。</summary>
    private int _spillClosers;

    // 单读者状态：只在 _readGate 内访问（读回 + 解析都在锁外）。
    private long _readGeneration = -1;
    private long _readPos;
    private byte[] _readBuf = [];
    private int _readLen;

    private bool _prefetchRunning;
    private long _stalls;
    private bool _disposed;
    private bool _closed;

    // 诊断 / 验收计数（C-18：无溢出积压时不打开 FileStream；UI 路径不走同步读）。
    private long _fileOpenCount;
    private long _syncReadCount;
    private long _backgroundReadCount;
    internal long SpillFileOpenCountForTest => Interlocked.Read(ref _fileOpenCount);
    internal long SyncSpillReadCountForTest => Interlocked.Read(ref _syncReadCount);
    internal long BackgroundSpillReadCountForTest => Interlocked.Read(ref _backgroundReadCount);

    public PendingUpdateQueue(string ownerKey)
    {
        var safe = new string((ownerKey ?? "").Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray());
        if (safe.Length == 0) safe = "session";
        if (safe.Length > 32) safe = safe[..32];
        var name = $"{safe}-{Environment.ProcessId}-{Guid.NewGuid().ToString("n")[..8]}.ndjson";
        _spillPath = Path.Combine(Path.GetTempPath(), "coax-spill", name);
    }

    private readonly string _spillPath;

    /// <summary>会话标识（溢出文件名的一部分，诊断用）。</summary>
    public string OwnerKey => Path.GetFileNameWithoutExtension(_spillPath);

    /// <summary>内存里待应用的条数（不含已经落在磁盘上、还没读回的部分）。</summary>
    public int Count
    {
        get { lock (_gate) return LiveCountLocked; }
    }

    /// <summary>内存里还没被取走的条数（<see cref="_items"/> 的前缀是已出队项）。调用方持锁。</summary>
    private int LiveCountLocked => _items.Count - _head;

    /// <summary>丢掉已出队的前缀。调用方持锁；只在出队后调用（不会影响未取走的项）。</summary>
    private void CompactHeadLocked()
    {
        if (_head == 0) return;
        if (_head >= _items.Count) _items.Clear();
        else _items.RemoveRange(0, _head);
        _head = 0;
    }

    /// <summary>积压总量（内存 + 已落盘未读回）。</summary>
    public long PendingCount
    {
        get
        {
            lock (_gate)
            {
                var lines = Math.Max(0, _spillLinesWritten - _spillLinesRead);
                return LiveCountLocked + _spillTail.Count + lines + _activatingCount;
            }
        }
    }

    /// <summary>内存积压的估算字节数（含写盘失败后排进尾部队列的事件）。</summary>
    public long Bytes
    {
        get { lock (_gate) return _bytes; }
    }

    /// <summary>累计入队条数（含合并进上一条的分片）。</summary>
    public long EnqueuedCount => Interlocked.Read(ref _enqueued);

    /// <summary>累计出队（应用到会话流）条数。</summary>
    public long AppliedCount => Interlocked.Read(ref _applied);

    /// <summary>累计应用的估算字节（正文 + 工具输入，UTF-16）。</summary>
    public long AppliedBytes => Interlocked.Read(ref _appliedBytes);

    /// <summary>按类累计：流式正文（消息 / 思考 / 用户分片）、工具调用、压缩、其余元数据。</summary>
    public long TextUpdates => Interlocked.Read(ref _updText);
    public long ToolUpdates => Interlocked.Read(ref _updTool);
    public long MetaUpdates => Interlocked.Read(ref _updMeta);
    public long CompactUpdates => Interlocked.Read(ref _updCompact);

    /// <summary>总积压（内存 + 溢出文件未读回），按内存形态估算、在锁内一次取齐；背压判定用的同一口径。</summary>
    public long BacklogBytes
    {
        get { lock (_gate) return TotalBytesLocked(); }
    }

    /// <summary>已落盘未读回的字节数（诊断用）。</summary>
    public long SpillBytes
    {
        get
        {
            lock (_gate)
            {
                return Math.Max(0, _spillLength - _spillReadPos) + _spillPendingLen;
            }
        }
    }

    /// <summary>连续积压持续了多久（从队列由空转非空算起）；空队列为 0。</summary>
    public TimeSpan Age
    {
        get
        {
            lock (_gate)
            {
                if (_oldestTicks == 0) return TimeSpan.Zero;
                var ms = Environment.TickCount64 - _oldestTicks;
                return ms <= 0 ? TimeSpan.Zero : TimeSpan.FromMilliseconds(ms);
            }
        }
    }

    /// <summary>是否正在把积压落在磁盘上。</summary>
    public bool Spilling
    {
        get { lock (_gate) return _spillActive || _spillBroken || _spillActivating; }
    }

    public bool IsEmpty
    {
        get
        {
            lock (_gate)
            {
                return !_spillActivating
                       && LiveCountLocked == 0 && _spillTail.Count == 0 && _spillPendingLen == 0
                       && _spillLinesRead >= _spillLinesWritten && _spillReadPos >= _spillLength
                       && !_spillActive && !_spillBroken;
            }
        }
    }

    /// <summary>等待生产方让出空间的次数（诊断：大于 0 说明消费慢到触发了背压）。</summary>
    public long Stalls => Interlocked.Read(ref _stalls);

    /// <summary>最近一次溢出读写的错误；为 null 表示溢出路径正常。</summary>
    public string? SpillError
    {
        get { lock (_gate) return _spillError; }
    }

    /// <summary>溢出回放里无法解析的行数；这些行按原文合成正文，不会消失。</summary>
    public long SpillParseErrors => Interlocked.Read(ref _spillParseErrors);

    /// <summary>单条更新的估算占用（正文 + 工具输入，按 UTF-16 两个字节／字符），用于积压度量与背压判定。</summary>
    public static long EstimateBytes(GrokUpdate update)
    {
        long bytes = 128 + 2L * (update.Text?.Length ?? 0);
        if (update.ToolCall is { } call) bytes += 2L * (call.InputJson?.Length ?? 0) + 256;
        return bytes;
    }

    /// <summary>入队一条更新（ACP 读线程）。锁内只做短临界区：合并 / 记账 / 切换溢出状态。</summary>
    public void Enqueue(GrokUpdate update)
    {
        var bytes = EstimateBytes(update);
        // 串行化生产方：保证溢出追加顺序与状态切换（Clear / 关闭）不交错。
        lock (_enqueueGate)
        {
            SpillAction action;
            List<GrokUpdate>? carried = null;
            lock (_gate)
            {
                if (_disposed || _closed) return;
                _enqueued++;
                if (_oldestTicks == 0) _oldestTicks = Environment.TickCount64;

                if (_spillActive)
                {
                    action = SpillAction.AppendSpill;
                }
                else if (_spillBroken)
                {
                    action = SpillAction.AppendTail;
                }
                else
                {
                    // 2) 合并相邻的流式正文 / 思考分片：增量缓冲（StringBuilder）累积，不做 string.Concat。
                    //    合并只作用于最后一个**还没被取走**的项（前 _head 条已经出队）。
                    if (LiveCountLocked > 0 && TryMergeIncrementalLocked(update))
                    {
                        if (_bytes >= SoftLimitBytes)
                        {
                            carried = TakeCarriedLocked();
                            _spillActivating = true;
                            _activatingCount = carried.Count;
                            action = SpillAction.ActivateSpill;
                        }
                        else
                        {
                            if (TotalBytesLocked() + bytes >= HardLimitBytes) WaitForRoomLocked(bytes);
                            return;
                        }
                    }
                    else
                    {
                        MaterializeMergeLocked();
                        _items.Add(update);
                        _bytes += bytes;

                        // 3) 溢出先于背压：内存积压达到软上限就把整段积压落到磁盘，内存只留正在排空的部分。
                        if (_bytes >= SoftLimitBytes)
                        {
                            carried = TakeCarriedLocked();
                            _spillActivating = true;
                            _activatingCount = carried.Count;
                            action = SpillAction.ActivateSpill;
                        }
                        else
                        {
                            // 4) 硬上限：短暂让出消费方；溢出可用时事件已在磁盘上，不写穿内存。
                            if (TotalBytesLocked() + bytes >= HardLimitBytes) WaitForRoomLocked(bytes);
                            return;
                        }
                    }
                }
            }

            if (action == SpillAction.ActivateSpill)
            {
                ActivateSpill(carried!);
                lock (_gate)
                {
                    if (!_disposed && !_closed && TotalBytesLocked() + bytes >= HardLimitBytes)
                        WaitForRoomLocked(bytes);
                }
                return;
            }

            if (action == SpillAction.AppendTail)
            {
                lock (_gate)
                {
                    if (_disposed || _closed) return;
                    if (TotalBytesLocked() + bytes >= HardLimitBytes) WaitForRoomLocked(bytes);
                    if (_disposed || _closed) return;
                    AddToTailLocked(update);
                    Monitor.PulseAll(_gate);
                }
                return;
            }

            // AppendSpill：锁外等待背压 + 序列化；串行生产方保证提交顺序不变。
            lock (_gate)
            {
                if (_disposed || _closed) return;
                if (!WaitForRoomLocked(bytes)) return;
                if (_disposed || _closed) return;
                if (_spillBroken || !_spillActive)
                {
                    if (_spillBroken)
                    {
                        AddToTailLocked(update);
                        Monitor.PulseAll(_gate);
                    }
                    else
                    {
                        MaterializeMergeLocked();
                        _items.Add(update);
                        _bytes += bytes;
                    }
                    return;
                }
            }

            var line = EncodeSpillLine(update);
            lock (_gate)
            {
                // 背压等待 / 序列化之后复查：已释放或已封口的队列不再写入。
                if (_disposed || _closed) return;
                if (_spillBroken)
                {
                    AddToTailLocked(update);
                    Monitor.PulseAll(_gate);
                    return;
                }
                if (!_spillActive)
                {
                    MaterializeMergeLocked();
                    _items.Add(update);
                    _bytes += bytes;
                    return;
                }
                if (PartialNextAppendForTest)
                {
                    PartialNextAppendForTest = false;
                    // 模拟「写了一半就失败」：写线程写半行后断开，事件本身进尾部队列。
                    _writeQueue.Add(new SpillWrite(update, line, Partial: true));
                    Monitor.PulseAll(_gate);
                    return;
                }
                if (FailNextAppendForTest)
                {
                    FailNextAppendForTest = false;
                    BreakSpillInjectedLocked(update, "注入的写盘失败");
                    return;
                }
                _writeQueue.Add(new SpillWrite(update, line, Partial: false));
                _spillLength += line.Length;
                // 预算按内存形态（EstimateBytes）记账：读回时同一事件从磁盘行转成内存对象，
                // 用文件行长度比对 8 MiB 会让读回瞬间凭空涨一倍。
                _spillBudget += bytes;
                _spillLinesWritten++;
                _writerIdle = false;
                Monitor.PulseAll(_gate);
            }
        }
    }
    private enum SpillAction { None, AppendSpill, AppendTail, ActivateSpill }

    private long TotalBytesLocked() => _bytes + Math.Max(0, _spillBudget) + _spillPendingLen;

    private static bool CanMerge(GrokUpdate previous, GrokUpdate next)
    {
        if (previous.Kind != next.Kind) return false;
        if (previous.Kind is not (GrokUpdateKind.AgentMessageChunk or GrokUpdateKind.AgentThoughtChunk
            or GrokUpdateKind.UserMessageChunk)) return false;
        if (!string.Equals(previous.SessionId, next.SessionId, StringComparison.Ordinal)) return false;
        if (string.IsNullOrEmpty(previous.Text) || string.IsNullOrEmpty(next.Text)) return false;
        return true;
    }

    /// <summary>把相邻同类流式分片追加进尾项的缓冲：只按新增正文增量记账，避免反复拼接 O(n²)。</summary>
    private bool TryMergeIncrementalLocked(GrokUpdate next)
    {
        var previous = _items[^1];
        if (!CanMerge(previous, next)) return false;
        if (!_mergeActive)
        {
            _mergeBuffer.Clear();
            _mergeBuffer.Append(previous.Text);
            _mergeActive = true;
        }
        _mergeBuffer.Append(next.Text);
        _items[^1] = previous with { Payload = next.Payload, Meta = next.Meta };
        _bytes += 2L * next.Text!.Length;
        return true;
    }

    /// <summary>把增量缓冲落盘到尾部记录（record 不可变，需 with 生成新实例）。</summary>
    private void MaterializeMergeLocked()
    {
        if (!_mergeActive) return;
        if (LiveCountLocked > 0)
            _items[^1] = _items[^1] with { Text = _mergeBuffer.ToString() };
        _mergeActive = false;
        _mergeBuffer.Clear();
    }

    private List<GrokUpdate> TakeCarriedLocked()
    {
        MaterializeMergeLocked();
        var carried = _items.GetRange(_head, LiveCountLocked);
        _items.Clear();
        _head = 0;
        _bytes = 0;
        return carried;
    }

    /// <summary>背压等待：释放 _gate 让消费方推进；被封口 / 释放时立即退出（返回 false）。</summary>
    private bool WaitForRoomLocked(long incoming)
    {
        if (_disposed || _closed) return false;
        var deadline = Environment.TickCount64 + (long)BackpressureWait.TotalMilliseconds;
        while (!_disposed && !_closed && TotalBytesLocked() + incoming >= HardLimitBytes)
        {
            var left = deadline - Environment.TickCount64;
            if (left <= 0)
            {
                Interlocked.Increment(ref _stalls);
                if (!_spillActive && !_spillBroken && !_spillActivating)
                    _spillError ??= "溢出不可用：背压超时后写穿内存";
                return true;
            }
            Monitor.Wait(_gate, (int)Math.Min(left, 50));
        }
        return !_disposed && !_closed;
    }

    // ───────────────────────────── 溢出写线程 ─────────────────────────────

    /// <summary>把已从内存取走的积压转入溢出文件：序列化在锁外，建文件与状态提交一次短临界区。</summary>
    private void ActivateSpill(List<GrokUpdate> carried)
    {
        List<SpillWrite>? entries = null;
        try
        {
            entries = new List<SpillWrite>(carried.Count);
            foreach (var update in carried)
                entries.Add(new SpillWrite(update, EncodeSpillLine(update), Partial: false));
        }
        catch (Exception)
        {
            entries = null;
        }

        lock (_gate)
        {
            while (_spillClosers > 0 && !_disposed && !_closed)
                Monitor.Wait(_gate);
            FileStream? created = null;
            if (entries is not null && !_disposed && !_closed)
            {
                try
                {
                    var dir = Path.GetDirectoryName(_spillPath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    created = new FileStream(_spillPath, FileMode.Create, FileAccess.Write,
                        FileShare.ReadWrite | FileShare.Delete);
                }
                catch (Exception)
                {
                    try { created?.Dispose(); } catch (Exception) { /* 已关闭 */ }
                    created = null;
                }
            }

            if (created is null || entries is null)
            {
                // 落盘不可用（临时目录只读等）或队列已终结：恢复内存积压 / 丢弃。
                _spillActivating = false;
                _activatingCount = 0;
                if (!_disposed && !_closed)
                {
                    _items.Clear();
                    _head = 0;
                    _bytes = 0;
                    foreach (var update in carried)
                    {
                        _items.Add(update);
                        _bytes += EstimateBytes(update);
                    }
                }
                Monitor.PulseAll(_gate);
                return;
            }

            lock (_ioGate) { _writerStream = created; }
            _spillActivating = false;
            _activatingCount = 0;
            _spillActive = true;
            _spillBroken = false;
            _spillError = null;
            _spillGeneration++;
            _spillReadPos = 0;
            _spillDiskBytes = 0;
            _spillLength = entries.Sum(e => (long)e.Bytes.Length);
            _spillBudget = carried.Sum(EstimateBytes);
            _spillLinesWritten = entries.Count;
            _spillLinesRead = 0;
            _spillReadFailures = 0;
            _spillPendingLen = 0;
            _writeQueue.Clear();
            _writeQueue.AddRange(entries);
            _spillTail.Clear();
            _writerStopRequested = false;
            _writerIdle = false;
            if (!_writerStarted)
            {
                _writerStarted = true;
                var writer = new Thread(WriterLoop)
                {
                    IsBackground = true,
                    Name = "coax-spill-writer",
                };
                writer.Start();
            }
            Monitor.PulseAll(_gate);
        }
    }

    private static byte[] EncodeSpillLine(GrokUpdate update) =>
        Encoding.UTF8.GetBytes(SpillJson(update).ToJsonString() + "\n");

    private void WriterLoop()
    {
        try
        {
            while (true)
            {
                List<SpillWrite>? batch = null;
                long generation;
                lock (_gate)
                {
                    while (_writeQueue.Count == 0 && !_disposed && !_closed && !_writerStopRequested)
                        Monitor.Wait(_gate);
                    if ((_disposed || _closed || _writerStopRequested) && _writeQueue.Count == 0)
                        break;
                    if (_writeQueue.Count > 0)
                    {
                        batch = new List<SpillWrite>(_writeQueue);
                        _writeQueue.Clear();
                        generation = _spillGeneration;
                    }
                    else
                    {
                        generation = _spillGeneration;
                    }
                }
                if (batch is null) continue;
                WriteBatch(batch, generation);
                lock (_gate)
                {
                    if ((_disposed || _closed || _writerStopRequested) && _writeQueue.Count == 0)
                        break;
                    if (_writeQueue.Count == 0) _writerIdle = true;
                }
            }
        }
        finally
        {
            lock (_ioGate)
            {
                var stream = _writerStream;
                _writerStream = null;
                if (stream is not null)
                {
                    try { stream.Flush(); } catch (Exception) { /* 已关闭 */ }
                    try { stream.Dispose(); } catch (Exception) { /* 已关闭 */ }
                }
            }
            lock (_gate)
            {
                    _writerIdle = true;
                Monitor.PulseAll(_gate);
            }
        }
    }

    private static long SumBytes(List<SpillWrite> batch)
    {
        long sum = 0;
        foreach (var entry in batch) sum += entry.Bytes.Length;
        return sum;
    }

    private void WriteBatch(List<SpillWrite> batch, long generation)
    {
        int failedIndex = -1;
        Exception? failure = null;
        var partialStop = false;
        long physicalLen = -1;
        var writtenEntries = batch.Count;

        lock (_ioGate)
        {
            var stream = _writerStream;
            if (stream is null)
            {
                failedIndex = 0;
                failure = new IOException("溢出流已关闭");
                writtenEntries = 0;
            }
            else
            {
                try
                {
                    for (var i = 0; i < batch.Count; i++)
                    {
                        var entry = batch[i];
                        if (entry.Partial)
                        {
                            var half = Math.Max(1, entry.Bytes.Length / 2);
                            stream.Write(entry.Bytes, 0, half);
                            stream.Flush();
                            writtenEntries = i;
                            partialStop = true;
                            failedIndex = i;
                            break;
                        }
                        stream.Write(entry.Bytes, 0, entry.Bytes.Length);
                        writtenEntries = i + 1;
                    }
                    if (!partialStop) stream.Flush();
                    try { physicalLen = stream.Position; } catch (Exception) { /* 不可读位置 */ }
                }
                catch (Exception ex)
                {
                    failure = ex;
                    if (failedIndex < 0) failedIndex = writtenEntries;
                    try { stream.Flush(); } catch (Exception) { /* 已关闭 */ }
                    try { physicalLen = stream.Position; } catch (Exception) { /* 不可读位置 */ }
                }
            }
        }

        lock (_gate)
        {
            if (_disposed || _closed || _spillGeneration != generation) return;
            if (!partialStop && failure is null)
            {
                _spillDiskBytes = physicalLen >= 0 ? physicalLen : _spillDiskBytes + SumBytes(batch);
                Monitor.PulseAll(_gate);
                return;
            }

            _spillBroken = true;
            _spillError = $"溢出写入失败：{(failure ?? new IOException("注入的部分写入失败")).Message}";
            if (physicalLen >= 0) _spillDiskBytes = physicalLen;
            _spillLength = _spillDiskBytes;
            if (failedIndex < 0) failedIndex = writtenEntries;
            for (var i = failedIndex; i < batch.Count; i++)
            {
                var entry = batch[i];
                if (!entry.Partial && _spillLinesWritten > 0) _spillLinesWritten--;
                if (entry.Update is { } update) AddToTailLocked(update);
            }
            if (_writeQueue.Count > 0)
            {
                foreach (var entry in _writeQueue)
                {
                    if (_spillLinesWritten > 0) _spillLinesWritten--;
                    if (entry.Update is { } update) AddToTailLocked(update);
                }
                _writeQueue.Clear();
            }
            // 写盘失败：关闭写句柄但保留文件，失败与后续事件进尾部队列排在文件内容之后。
            lock (_ioGate)
            {
                var closing = _writerStream;
                _writerStream = null;
                if (closing is not null)
                {
                    try { closing.Dispose(); } catch (Exception) { /* 已关闭 */ }
                }
            }
            _writerIdle = true;
            Monitor.PulseAll(_gate);
        }
    }

    /// <summary>写盘失败注入：关闭写句柄但保留文件，失败这条进尾部队列（排在文件内容之后）。</summary>
    private void BreakSpillInjectedLocked(GrokUpdate update, string reason)
    {
        _spillError = $"溢出写入失败：{reason}";
        _spillBroken = true;
        AddToTailLocked(update);
        Monitor.PulseAll(_gate);
    }

    private void AddToTailLocked(GrokUpdate update)
    {
        _spillTail.Add(update);
        _bytes += EstimateBytes(update);
    }

    /// <summary>溢出行的可回读形态：与原 session/update 参数同形，交给 <see cref="GrokUpdate.Parse"/>。</summary>
    private static JsonObject SpillJson(GrokUpdate update) => new()
    {
        ["sessionId"] = update.SessionId,
        ["update"] = update.Payload.DeepClone(),
        ["_meta"] = update.Meta.DeepClone(),
    };

    // ───────────────────────────── 读回 / 解析（锁外） ─────────────────────────────

    private bool HasUnreadSpillLocked() =>
        (_spillActive || _spillBroken) &&
        (_spillLinesRead < _spillLinesWritten || _spillReadPos < _spillDiskBytes || _spillPendingLen > 0);

    /// <summary>同步入口等写线程把已入队的行落盘（带超时），避免读到半批。</summary>
    private void WaitForSpillCommitted()
    {
        var deadline = Environment.TickCount64 + 5000;
        lock (_gate)
        {
            while (!_disposed && !_closed && (_spillActive || _spillBroken) && !_spillActivating
                   && _spillDiskBytes < _spillLength)
            {
                var left = deadline - Environment.TickCount64;
                if (left <= 0) return;
                Monitor.Wait(_gate, (int)Math.Min(left, 50));
            }
        }
    }

    /// <summary>
    /// 从溢出文件读一批回内存（调用方不得持 _gate；内部经 _readGate 串行）。
    /// 文件 IO 与 JSON 解析全部在 _gate 之外；只在提交批次时短暂入锁。
    /// </summary>
    private bool ReadSpillBatchCore(bool background)
    {
        lock (_readGate)
        {
            long generation;
            long target;
            lock (_gate)
            {
                if (_disposed || _closed) return false;
                generation = _spillGeneration;
                target = _spillDiskBytes;
                if (!_spillActive && !_spillBroken) return false;
                if (_readGeneration != generation)
                {
                    _readGeneration = generation;
                    _readPos = _spillReadPos;
                    _readLen = 0;
                }
            }

            if (FailNextReadForTest)
            {
                FailNextReadForTest = false;
                var exists = File.Exists(_spillPath);
                lock (_gate)
                {
                    OnSpillReadFailureLocked(new IOException("注入的读盘失败"), !exists);
                    Monitor.PulseAll(_gate);
                }
                return false;
            }

            var parsed = new List<GrokUpdate>();
            long linesRead = 0;
            var parseErrors = 0;
            long bytesRead = 0;

            ParseBuffered(parsed, ref linesRead, ref parseErrors);
            if (parsed.Count < SpillBatch && _readPos < target)
            {
                FileStream? reader = null;
                try
                {
                    Interlocked.Increment(ref _fileOpenCount);
                    if (background) Interlocked.Increment(ref _backgroundReadCount);
                    else Interlocked.Increment(ref _syncReadCount);
                    reader = new FileStream(_spillPath, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete);
                    reader.Seek(_readPos, SeekOrigin.Begin);
                    var chunk = new byte[64 * 1024];
                    while (parsed.Count < SpillBatch && _readPos < target)
                    {
                        var want = (int)Math.Min(chunk.Length, target - _readPos);
                        var read = reader.Read(chunk, 0, want);
                        if (read <= 0) break;
                        AppendReadBytes(chunk, read);
                        _readPos += read;
                        bytesRead += read;
                        ParseBuffered(parsed, ref linesRead, ref parseErrors);
                    }
                }
                catch (Exception ex)
                {
                    var exists = File.Exists(_spillPath);
                    lock (_gate)
                    {
                        OnSpillReadFailureLocked(ex, !exists);
                        Monitor.PulseAll(_gate);
                    }
                    return false;
                }
                finally
                {
                    reader?.Dispose();
                }
            }

            lock (_gate)
            {
                if (_disposed || _closed || _readGeneration != _spillGeneration) return false;
                if (parsed.Count > 0)
                {
                    long moved = 0;
                    foreach (var update in parsed)
                    {
                        _items.Add(update);
                        var estimate = EstimateBytes(update);
                        _bytes += estimate;
                        moved += estimate;
                    }
                    // 读回的事件从「溢出预算」转进内存预算，避免同一批事件两处同时计数。
                    _spillBudget = Math.Max(0, _spillBudget - moved);
                }
                _spillReadPos = _readPos;
                _spillPendingLen = _readLen;
                _spillLinesRead += linesRead;
                if (parseErrors > 0) Interlocked.Add(ref _spillParseErrors, parseErrors);
                if (linesRead > 0) _spillReadFailures = 0;
                Monitor.PulseAll(_gate);
            }
            return parsed.Count > 0 || linesRead > 0 || bytesRead > 0;
        }
    }

    private void AppendReadBytes(byte[] chunk, int count)
    {
        var needed = _readLen + count;
        if (needed > _readBuf.Length)
        {
            var size = Math.Max(64 * 1024, _readBuf.Length);
            while (size < needed) size *= 2;
            Array.Resize(ref _readBuf, size);
        }
        Buffer.BlockCopy(chunk, 0, _readBuf, _readLen, count);
        _readLen += count;
    }

    private void ParseBuffered(List<GrokUpdate> parsed, ref long linesRead, ref int parseErrors)
    {
        var pos = 0;
        while (parsed.Count < SpillBatch && pos < _readLen)
        {
            var nlRel = _readBuf.AsSpan(pos, _readLen - pos).IndexOf((byte)'\n');
            if (nlRel < 0) break;
            var nl = pos + nlRel;
            if (nl > pos)
            {
                var line = Encoding.UTF8.GetString(_readBuf, pos, nl - pos);
                linesRead++;
                if (!TryParseSpillLine(line, out var update)) parseErrors++;
                parsed.Add(update);
            }
            else
            {
                linesRead++;
            }
            pos = nl + 1;
        }
        if (pos > 0)
        {
            var remaining = _readLen - pos;
            if (remaining > 0) Buffer.BlockCopy(_readBuf, pos, _readBuf, 0, remaining);
            _readLen = remaining;
        }
    }

    private static bool TryParseSpillLine(string line, out GrokUpdate update)
    {
        try
        {
            if (JsonNode.Parse(line) is JsonObject obj)
            {
                update = GrokUpdate.Parse(obj);
                return true;
            }
        }
        catch (Exception)
        {
            // 落到下面的原文兜底。
        }

        update = new GrokUpdate(GrokUpdateKind.AgentMessageChunk, "spill/recovered", null,
            "溢出回放：无法解析的记录，原文保留\n" + line, null, [], new JsonObject(), new JsonObject());
        return false;
    }

    private void OnSpillReadFailureLocked(Exception ex, bool fileMissing)
    {
        _spillError = $"溢出读取失败：{ex.Message}";
        var failures = Interlocked.Increment(ref _spillReadFailures);
        if (fileMissing || failures >= MaxSpillReadFailures)
        {
            _spillBroken = true;
        }
    }

    /// <summary>文件读完且内存为空时，把写盘失败后积压的尾部队列按顺序放出来。</summary>
    private bool ReleaseSpillTailIfReadyLocked()
    {
        if (_spillTail.Count == 0) return false;
        if (_spillLinesRead < _spillLinesWritten) return false;
        if (_spillReadPos < _spillLength || _spillPendingLen > 0) return false;
        _items.AddRange(_spillTail);
        _spillTail.Clear();
        return true;
    }

    /// <summary>把所有溢出状态收口并删除文件（调用方不持 _gate；Flush / Dispose / Delete 在 _gate 之外）。</summary>
    private void CompleteCloseSpill()
    {
        FileStream? closing;
        lock (_gate)
        {
            // 先把溢出状态置为结束：新入队走内存路径，写线程的旧批次按代次丢弃。
            _spillGeneration++;
            _spillActive = false;
            _spillBroken = false;
            _writeQueue.Clear();
            _spillLength = 0;
            _spillBudget = 0;
            _spillReadPos = 0;
            _spillDiskBytes = 0;
            _spillPendingLen = 0;
            _spillLinesWritten = 0;
            _spillLinesRead = 0;
            _spillReadFailures = 0;
            _spillTail.Clear();
            _writerIdle = false;
            closing = BeginSpillCloseLocked();
            Monitor.PulseAll(_gate);
        }
        FinishSpillClose(closing);
    }

    // ───────────────────────────── 出队 ─────────────────────────────

    /// <summary>
    /// 取一条（同步入口，测试 / 探针与必须同步拿结果的调用方）：
    /// 先取内存 / 预取批次，内存空且有未读溢出时在锁外同步读一批（等待写线程落盘后才读）。
    /// </summary>
    public bool TryDequeue(out GrokUpdate update) => TryDequeueCore(allowSyncSpillRead: true, out update);

    /// <summary>
    /// UI 排空入口：只取内存 / 后台预取批次，不等待写线程、不执行文件 IO；
    /// 溢出批次未就绪时返回 false（同时触发后台预取），由下一片排空继续。
    /// </summary>
    public bool TryDequeueReady(out GrokUpdate update) => TryDequeueCore(allowSyncSpillRead: false, out update);

    private bool TryDequeueCore(bool allowSyncSpillRead, out GrokUpdate update)
    {
        update = null!;
        for (var pass = 0; pass < 8; pass++)
        {
            var syncRead = false;
            var closeSpill = false;
            var popped = false;
            GrokUpdate? item = null;

            lock (_gate)
            {
                if (_disposed || _closed)
                {
                    update = null!;
                    return false;
                }
                MaterializeMergeLocked();

                if (LiveCountLocked == 0 && !_spillActivating)
                {
                    // 写盘失败的残行没有后续字节可补：丢弃残行才能放行尾部队列。
                    if (_spillBroken && _spillReadPos >= _spillLength && _spillLinesRead >= _spillLinesWritten)
                        _spillPendingLen = 0;

                    if (ReleaseSpillTailIfReadyLocked())
                    {
                        closeSpill = true;
                    }
                    else if ((_spillActive || _spillBroken) && HasUnreadSpillLocked())
                    {
                        if (allowSyncSpillRead) syncRead = true;
                        else
                        {
                            SchedulePrefetchLocked();
                            update = null!;
                            return false;
                        }
                    }
                }

                if (!syncRead && !closeSpill)
                {
                    if (LiveCountLocked == 0)
                    {
                        item = null;
                    }
                    else
                    {
                        item = _items[_head];
                        _head++;
                        _applied++;
                        _appliedBytes += EstimateBytes(item);
                        switch (item.Kind)
                        {
                            case GrokUpdateKind.AgentMessageChunk:
                            case GrokUpdateKind.AgentThoughtChunk:
                            case GrokUpdateKind.UserMessageChunk:
                                _updText++;
                                break;
                            case GrokUpdateKind.ToolCall:
                            case GrokUpdateKind.ToolCallUpdate:
                                _updTool++;
                                break;
                            case GrokUpdateKind.AutoCompactCompleted:
                            case GrokUpdateKind.CompactionCheckpoint:
                                _updCompact++;
                                break;
                            default:
                                _updMeta++;
                                break;
                        }
                        if (_head == _items.Count || _head >= CompactHeadThreshold) CompactHeadLocked();
                        _bytes -= EstimateBytes(item);
                        if (_bytes < 0) _bytes = 0;
                        popped = true;

                        // 已出队最后一条且溢出也读完 / 尾部队列空：收口溢出（删文件在锁外）。
                        if (LiveCountLocked == 0 && _spillTail.Count == 0 && _spillPendingLen == 0
                            && _spillReadPos >= _spillLength && _spillLinesRead >= _spillLinesWritten)
                        {
                            if (_spillBroken && _spillLinesRead >= _spillLinesWritten) _spillPendingLen = 0;
                            if (_spillActive || _spillBroken) closeSpill = true;
                            _oldestTicks = 0;
                        }
                        if (!allowSyncSpillRead && LiveCountLocked < PrefetchLowWatermark)
                            SchedulePrefetchLocked();
                    }
                    Monitor.PulseAll(_gate); // 叫醒因背压等待的生产方
                }
            }

            if (syncRead)
            {
                WaitForSpillCommitted();
                var got = ReadSpillBatchCore(background: false);
                if (!got)
                {
                    // 读失败或没有可读字节：尝试放行尾部队列 / 收口，避免死循环。
                    lock (_gate)
                    {
                        if (_disposed || _closed) return false;
                        if (_spillBroken && _spillReadPos >= _spillLength && _spillLinesRead >= _spillLinesWritten)
                            _spillPendingLen = 0;
                        if (ReleaseSpillTailIfReadyLocked()) closeSpill = true;
                        else if (LiveCountLocked == 0 && (_spillActive || _spillBroken)
                                 && (_spillDiskBytes <= _spillReadPos && _writeQueue.Count == 0))
                        {
                            // 无进展且无可等数据：避免死循环，直接返回。
                        }
                    }
                    if (!closeSpill) return false;
                }
                continue;
            }

            if (closeSpill)
            {
                CompleteCloseSpill();
                if (popped) { update = item!; return true; }
                continue;
            }

            if (popped)
            {
                update = item!;
                return true;
            }
            update = null!;
            return false;
        }
        return false;
    }

    private void SchedulePrefetchLocked()
    {
        if (_prefetchRunning || _disposed || _closed || _spillActivating) return;
        if (!_spillActive && !_spillBroken) return;
        if (!HasUnreadSpillLocked()) return;
        _prefetchRunning = true;
        _ = Task.Run(PrefetchLoop);
    }

    private void PrefetchLoop()
    {
        try
        {
            while (true)
            {
                var waitForWriter = false;
                lock (_gate)
                {
                    if (_disposed || _closed) return;
                    if (LiveCountLocked >= SpillBatch) return;
                    if (_spillBroken && _spillReadPos >= _spillLength && _spillLinesRead >= _spillLinesWritten)
                    {
                        _spillPendingLen = 0;
                        return;
                    }
                    if (!HasUnreadSpillLocked()) return;
                    if (_spillDiskBytes <= _spillReadPos && _spillActive && !_spillBroken)
                        waitForWriter = true;
                }
                if (waitForWriter)
                {
                    lock (_gate)
                    {
                        var deadline = Environment.TickCount64 + 200;
                        while (!_disposed && !_closed && _spillActive && !_spillBroken
                               && _spillDiskBytes <= _spillReadPos && HasUnreadSpillLocked())
                        {
                            var left = deadline - Environment.TickCount64;
                            if (left <= 0) return;
                            Monitor.Wait(_gate, (int)Math.Min(left, 10));
                        }
                    }
                    continue;
                }
                var got = ReadSpillBatchCore(background: true);
                if (!got) return;
                lock (_gate)
                {
                    if (LiveCountLocked >= SpillBatch || !HasUnreadSpillLocked()) return;
                }
            }
        }
        finally
        {
            lock (_gate) _prefetchRunning = false;
        }
    }

    // ───────────────────────────── 清空 / 封口 / 释放 ─────────────────────────────

    /// <summary>
    /// 丢弃全部积压并删除溢出文件；队列保持可用（后续 Enqueue 仍可写入）。
    /// 若需要关闭会话，使用 <see cref="ClearAndClose"/>。
    /// </summary>
    public void Clear()
    {
        FileStream? closing;
        lock (_gate)
        {
            if (_disposed || _closed) return;
            ResetStateLocked(stopWriter: false);
            closing = BeginSpillCloseLocked();
            Monitor.PulseAll(_gate);
        }
        FinishSpillClose(closing);
    }

    /// <summary>封口式清空：丢弃积压并标记关闭，后续 Enqueue / TryDequeue 不再处理任何数据。</summary>
    public void ClearAndClose()
    {
        FileStream? closing;
        lock (_gate)
        {
            if (_closed || _disposed) return;
            _closed = true;
            ResetStateLocked(stopWriter: true);
            closing = BeginSpillCloseLocked();
            Monitor.PulseAll(_gate);
        }
        FinishSpillClose(closing);
    }

    public void Dispose()
    {
        FileStream? closing;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            ResetStateLocked(stopWriter: true);
            closing = BeginSpillCloseLocked();
            Monitor.PulseAll(_gate);
        }
        FinishSpillClose(closing);
    }

    private void ResetStateLocked(bool stopWriter)
    {
        _items.Clear();
        _head = 0;
        _bytes = 0;
        _oldestTicks = 0;
        _spillTail.Clear();
        _mergeActive = false;
        _mergeBuffer.Clear();
        _spillActivating = false;
        _activatingCount = 0;
        _spillActive = false;
        _spillBroken = false;
        _writeQueue.Clear();
        _spillGeneration++;
        _spillReadPos = 0;
        _spillLength = 0;
        _spillBudget = 0;
        _spillDiskBytes = 0;
        _spillPendingLen = 0;
        _spillLinesWritten = 0;
        _spillLinesRead = 0;
        _spillReadFailures = 0;
        _writerIdle = false;
        if (stopWriter) _writerStopRequested = true;
    }

    /// <summary>
    /// 调用方持 _gate：置空写句柄并登记一次溢出清理，返回待关闭的句柄。
    /// 释放 _gate 后必须调用 <see cref="FinishSpillClose"/>，磁盘 IO 不占 _gate。
    /// </summary>
    private FileStream? BeginSpillCloseLocked()
    {
        _spillClosers++;
        lock (_ioGate)
        {
            var stream = _writerStream;
            _writerStream = null;
            return stream;
        }
    }

    /// <summary>调用方不持 _gate：关闭写句柄并删除溢出文件（Flush / Dispose / Delete 都在 _gate 之外；仅终结 / 清空路径）。</summary>
    private void FinishSpillClose(FileStream? stream)
    {
        try
        {
            SpillCloseIoProbeForTest?.Invoke();
            lock (_ioGate)
            {
                if (stream is not null)
                {
                    try { stream.Flush(); } catch (Exception) { /* 已关闭 */ }
                    try { stream.Dispose(); } catch (Exception) { /* 已关闭 */ }
                }
            }
            try { if (File.Exists(_spillPath)) File.Delete(_spillPath); } catch (Exception) { /* 残留不致命 */ }
        }
        finally
        {
            lock (_gate)
            {
                if (_spillClosers > 0) _spillClosers--;
                Monitor.PulseAll(_gate);
            }
        }
    }

    public string Describe() =>
        $"pending={PendingCount} bytes={Bytes} spill={SpillBytes}B spilling={(Spilling ? 1 : 0)} " +
        $"age={Age.TotalMilliseconds:0}ms stalls={Stalls} parseErrors={SpillParseErrors}" +
        (SpillError is null ? "" : $" spillError='{SpillError}'");

    // ───────────────────── 定向回归的故障注入（仅测试用） ─────────────────────

    /// <summary>测试缝：溢出清理执行 Flush / Dispose / Delete 前回调（断言此时未持 _gate）。</summary>
    internal Action? SpillCloseIoProbeForTest;

    internal bool GateEnteredForTest => Monitor.IsEntered(_gate);

    internal bool FailNextAppendForTest;

    internal bool PartialNextAppendForTest;

    internal bool FailNextReadForTest;

    internal string SpillPathForTest => _spillPath;

    /// <summary>测试 / 探针：等后台写线程把已入队的行 flush 到磁盘（最多 timeoutMs）。</summary>
    internal bool WaitForSpillWriterForTest(int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        lock (_gate)
        {
            while (!_disposed && !_closed && (_spillActive)
                   && _spillDiskBytes < _spillLength)
            {
                var left = deadline - Environment.TickCount64;
                if (left <= 0) return false;
                Monitor.Wait(_gate, (int)Math.Min(left, 20));
            }
            return _spillDiskBytes >= _spillLength;
        }
    }

    /// <summary>压力场景诊断：溢出读写位置的内部快照（定位卡点用）。</summary>
    internal string DiagnoseForTest()
    {
        long diskLen = -1;
        try { if (File.Exists(_spillPath)) diskLen = new FileInfo(_spillPath).Length; }
        catch (Exception) { /* 长度不可读 */ }
        lock (_gate)
        {
            long writerLen = -1;
            try { lock (_ioGate) { writerLen = _writerStream?.Length ?? -1; } }
            catch (Exception) { /* 长度不可读 */ }
            var newlines = 0;
            for (var i = 0; i < _spillPendingLen; i++) newlines++;
            return $"items={LiveCountLocked} tail={_spillTail.Count} readPos={_spillReadPos} " +
                   $"writerLen={writerLen} diskLen={diskLen} spillLen={_spillLength} " +
                   $"pending={_spillPendingLen}B written={_spillLinesWritten} " +
                   $"read={_spillLinesRead} broken={_spillBroken} writerOpen={_writerStream is not null} writerIdle={_writerIdle}";
        }
    }

    /// <summary>往溢出文件追加一行原文，用于验证解析失败的兜底路径。</summary>
    internal void InjectRawSpillLineForTest(string line)
    {
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        lock (_enqueueGate)
        {
            lock (_gate)
            {
                if (_disposed || _closed || !_spillActive || _spillBroken) return;
                _writeQueue.Add(new SpillWrite(null, bytes, Partial: false));
                _spillLength += bytes.Length;
                _spillLinesWritten++;
                _writerIdle = false;
                Monitor.PulseAll(_gate);
            }
        }
    }

    private readonly record struct SpillWrite(GrokUpdate? Update, byte[] Bytes, bool Partial);
}
