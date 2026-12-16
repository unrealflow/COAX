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
/// <item>限流：积压总量超过 <see cref="HardLimitBytes"/> 时，入队方（agent 读线程）等待消费方推进；
/// 等到上限仍没空间就继续入队并记一次 stall —— 协议事件一条都不丢。</item>
/// <item>磁盘溢出：内存积压超过 <see cref="SoftLimitBytes"/> 时把整段积压写进会话自己的
/// NDJSON 文件，之后的新事件也直接追加，消费方按顺序读回；读完即删文件。</item>
/// <item>异常：写盘失败时已写内容保留并继续读回，失败的这条进尾部队列排在文件内容之后；
/// 读盘失败保留文件并暴露 <see cref="SpillError"/>，下次排空重试；单行解析失败按原文
/// 合成一条正文，不让事件消失。</item>
/// </list>
/// </summary>
public sealed class PendingUpdateQueue : IDisposable
{
    /// <summary>
    /// 内存积压上限（UTF-16 字节）：超过就把积压落到磁盘。
    /// 放在硬上限之上：正常回放靠背压把生产方停在硬上限，不再为每条更新做一次
    /// 「克隆 + 序列化 + UTF-8 编码」的落盘开销；只有背压等待超时的大积压才走磁盘。
    /// 数值来自 <see cref="SessionMemoryBudget"/>，与会话其它层的预算同一来源。
    /// </summary>
    public const long SoftLimitBytes = SessionMemoryBudget.PendingUpdateSoftBytes;

    /// <summary>总积压上限（UTF-16 字节）：超过就让生产方等一会儿（背压），不丢事件。</summary>
    public const long HardLimitBytes = SessionMemoryBudget.PendingUpdateHardBytes;

    /// <summary>单次背压最多等这么久，避免 UI 长时间不排空时把 agent 读线程永久挂住。</summary>
    public static readonly TimeSpan BackpressureWait = TimeSpan.FromSeconds(5);

    /// <summary>一次从溢出文件读回内存的最大条数（与 64 KB 读块配合，单次忙等有界）。</summary>
    private const int SpillBatch = 512;

    /// <summary>读盘连续失败这么多次后不再重试，让后到的事件继续排空（文件保留待人工恢复）。</summary>
    private const int MaxSpillReadFailures = 3;

    /// <summary>
    /// 头索引攒到这么多条已出队项就压缩一次：一次 <c>RemoveRange(0, n)</c> 顶掉 n 次 <c>RemoveAt(0)</c>。
    /// 不压缩的话出队仍是 O(n²)（每条都搬移剩余元素）。
    /// </summary>
    private const int CompactHeadThreshold = 64;

    private readonly object _gate = new();
    private readonly List<GrokUpdate> _items = [];
    /// <summary>已出队前缀的长度：<see cref="_items"/> 的 <c>[0,_head)</c> 是消费过的项，出队只推进索引。</summary>
    private int _head;
    private readonly List<GrokUpdate> _spillTail = [];
    private readonly List<byte> _spillPending = [];
    private readonly string _spillPath;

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

    private FileStream? _spillWriter;
    private long _spillLength;
    private long _spillReadPos;
    private long _spillLinesWritten;
    private long _spillLinesRead;
    private bool _spillBroken;
    private long _spillParseErrors;
    private long _spillReadFailures;
    private string? _spillError;

    private long _stalls;
    private bool _disposed;

    public PendingUpdateQueue(string ownerKey)
    {
        var safe = new string((ownerKey ?? "").Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray());
        if (safe.Length == 0) safe = "session";
        if (safe.Length > 32) safe = safe[..32];
        var name = $"{safe}-{Environment.ProcessId}-{Guid.NewGuid().ToString("n")[..8]}.ndjson";
        _spillPath = Path.Combine(Path.GetTempPath(), "coax-spill", name);
    }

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
                return LiveCountLocked + _spillTail.Count + Math.Max(0, _spillLinesWritten - _spillLinesRead);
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

    /// <summary>已落盘未读回的字节数（诊断用）。</summary>
    public long SpillBytes
    {
        get
        {
            lock (_gate)
            {
                var length = _spillWriter is not null ? SafeSpillLengthLocked() : _spillLength;
                return Math.Max(0, length - _spillReadPos) + _spillPending.Count;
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
        get { lock (_gate) return _spillWriter is not null || _spillBroken; }
    }

    public bool IsEmpty
    {
        get
        {
            lock (_gate)
            {
                return LiveCountLocked == 0 && _spillTail.Count == 0 && _spillReadPos >= _spillLength
                       && _spillPending.Count == 0 && _spillWriter is null;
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

    /// <summary>入队一条更新（ACP 读线程）。必要时合并、落盘或短等消费方。</summary>
    public void Enqueue(GrokUpdate update)
    {
        var bytes = EstimateBytes(update);
        lock (_gate)
        {
            if (_disposed) return;
            _enqueued++;
            if (_oldestTicks == 0) _oldestTicks = Environment.TickCount64;

            // 1) 限流：积压总量超过硬上限时等消费方推进（最多 BackpressureWait）。
            WaitForRoomLocked(bytes);

            // 2) 已经溢出：后续事件按到达顺序直接追加；写盘坏掉后进尾部队列，
            //    排在文件里更早的事件之后，顺序不变。
            if (_spillWriter is not null)
            {
                AppendToSpillLocked(update);
                return;
            }
            if (_spillBroken)
            {
                AddToTailLocked(update);
                return;
            }

            // 3) 合并相邻的流式正文 / 思考分片：同一条消息的分片合成一条更长的更新。
            //    合并只作用于最后一个**还没被取走**的项（前 _head 条已经出队）。
            if (LiveCountLocked > 0 && TryMerge(_items[^1], update, out var merged))
            {
                _bytes += EstimateBytes(merged) - EstimateBytes(_items[^1]);
                _items[^1] = merged;
                return;
            }

            _items.Add(update);
            _bytes += bytes;

            // 4) 内存积压过软上限：把已有积压落到磁盘，内存只留正在排空的部分。
            if (_bytes >= SoftLimitBytes) StartSpillLocked();
        }
    }

    private void WaitForRoomLocked(long incoming)
    {
        var deadline = Environment.TickCount64 + (long)BackpressureWait.TotalMilliseconds;
        while (TotalBytesLocked() + incoming >= HardLimitBytes)
        {
            var left = deadline - Environment.TickCount64;
            if (left <= 0)
            {
                Interlocked.Increment(ref _stalls);
                return;
            }
            Monitor.Wait(_gate, (int)Math.Min(left, 200));
        }
    }

    private long TotalBytesLocked()
    {
        var length = _spillWriter is not null ? SafeSpillLengthLocked() : _spillLength;
        return _bytes + Math.Max(0, length - _spillReadPos) + _spillPending.Count;
    }

    private long SafeSpillLengthLocked()
    {
        try { return _spillWriter?.Length ?? _spillLength; }
        catch (Exception) { return _spillLength; }
    }

    /// <summary>相邻同类流式分片合并（只改 Text，其他字段取较新的一条）。</summary>
    private static bool TryMerge(GrokUpdate previous, GrokUpdate next, out GrokUpdate merged)
    {
        merged = next;
        if (previous.Kind != next.Kind) return false;
        if (previous.Kind is not (GrokUpdateKind.AgentMessageChunk or GrokUpdateKind.AgentThoughtChunk
            or GrokUpdateKind.UserMessageChunk)) return false;
        if (!string.Equals(previous.SessionId, next.SessionId, StringComparison.Ordinal)) return false;
        if (string.IsNullOrEmpty(previous.Text) || string.IsNullOrEmpty(next.Text)) return false;
        merged = previous with
        {
            Text = string.Concat(previous.Text, next.Text),
            Payload = next.Payload,
            Meta = next.Meta,
        };
        return true;
    }

    /// <summary>取一条：先取内存，内存空了再从溢出文件读一批（保持顺序）。</summary>
    public bool TryDequeue(out GrokUpdate update)
    {
        lock (_gate)
        {
            if (LiveCountLocked == 0 && (_spillWriter is not null || _spillBroken)) ReadSpillBatchLocked();
            if (LiveCountLocked == 0) DrainSpillTailLocked();

            if (LiveCountLocked == 0)
            {
                EndSpillIfDrainedLocked();
                update = null!;
                return false;
            }

            // 头索引出队：只推进 _head，攒够一批（或刚好排空）再压缩一次，避免每条都搬移剩余元素。
            update = _items[_head];
            _head++;
            _applied++;
            _appliedBytes += EstimateBytes(update);
            switch (update.Kind)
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
            _bytes -= EstimateBytes(update);
            if (_bytes < 0) _bytes = 0;
            if (LiveCountLocked == 0 && _spillTail.Count == 0 && _spillPending.Count == 0
                && _spillReadPos >= _spillLength && _spillLinesRead >= _spillLinesWritten) _oldestTicks = 0;

            EndSpillIfDrainedLocked();
            Monitor.PulseAll(_gate); // 叫醒因背压等待的生产方
            return true;
        }
    }

    /// <summary>丢弃全部积压并删除溢出文件（启动失败 / 会话关闭）。</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _items.Clear();
            _head = 0;
            _bytes = 0;
            _oldestTicks = 0;
            _spillTail.Clear();
            CloseSpillLocked(delete: true);
            Monitor.PulseAll(_gate);
        }
    }

    public string Describe() =>
        $"pending={PendingCount} bytes={Bytes} spill={SpillBytes}B spilling={(Spilling ? 1 : 0)} " +
        $"age={Age.TotalMilliseconds:0}ms stalls={Stalls} parseErrors={SpillParseErrors}" +
        (SpillError is null ? "" : $" spillError='{SpillError}'");

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _items.Clear();
            _head = 0;
            _bytes = 0;
            _spillTail.Clear();
            CloseSpillLocked(delete: true);
        }
    }

    // ───────────────────────────── 磁盘溢出 ─────────────────────────────

    /// <summary>把内存里的积压全部写进溢出文件；之后的新事件也追加到同一文件。</summary>
    private void StartSpillLocked()
    {
        var dir = Path.GetDirectoryName(_spillPath);
        try
        {
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            _spillWriter = new FileStream(_spillPath, FileMode.Create, FileAccess.Write, FileShare.Read);
        }
        catch (Exception)
        {
            // 落盘不可用（临时目录只读等）：保持内存积压，靠背压与合并兜底。
            _spillWriter = null;
            return;
        }

        _spillReadPos = 0;
        _spillLength = 0;
        _spillLinesWritten = 0;
        _spillLinesRead = 0;
        _spillBroken = false;
        _spillError = null;
        _spillTail.Clear();
        // 只搬还没被取走的部分：前 _head 条已经出队，落盘会让它们重放一遍。
        var carried = _items.GetRange(_head, LiveCountLocked);
        _items.Clear();
        _head = 0;
        _bytes = 0;
        foreach (var update in carried) AppendToSpillLocked(update);
    }

    private void AppendToSpillLocked(GrokUpdate update)
    {
        var writer = _spillWriter;
        if (writer is null)
        {
            AddToTailLocked(update);
            return;
        }

        if (FailNextAppendForTest)
        {
            FailNextAppendForTest = false;
            BreakSpillLocked(update, new IOException("注入的写盘失败"));
            return;
        }

        var line = SpillJson(update).ToJsonString();
        if (PartialNextAppendForTest)
        {
            PartialNextAppendForTest = false;
            // 模拟「写了一半就失败」：文件尾部留下无换行残行，事件本身进尾部队列。
            var half = Encoding.UTF8.GetBytes(line + "\n");
            try
            {
                writer.Write(half, 0, Math.Max(1, half.Length / 2));
                writer.Flush();
                _spillLength = writer.Length;
            }
            catch (Exception ex)
            {
                BreakSpillLocked(update, ex);
                return;
            }
            BreakSpillLocked(update, new IOException("注入的部分写入失败"));
            return;
        }

        try
        {
            var bytes = Encoding.UTF8.GetBytes(line + "\n");
            writer.Write(bytes, 0, bytes.Length);
            writer.Flush();
            _spillLength = writer.Length;
            _spillLinesWritten++;
        }
        catch (Exception ex)
        {
            BreakSpillLocked(update, ex);
        }
    }

    /// <summary>
    /// 写盘失败：关闭写句柄但保留文件，已写的事件照常从文件读回；
    /// 失败这条进尾部队列，排在文件内容之后，单独计数，不丢也不乱序。
    /// </summary>
    private void BreakSpillLocked(GrokUpdate update, Exception ex)
    {
        _spillError = $"溢出写入失败：{ex.Message}";
        _spillBroken = true;
        try { _spillLength = Math.Max(_spillLength, _spillWriter?.Length ?? 0); } catch (Exception) { /* 长度不可读 */ }
        try { _spillWriter?.Dispose(); } catch (Exception) { /* 已关闭 */ }
        _spillWriter = null;
        AddToTailLocked(update);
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

    /// <summary>从溢出文件读一批回内存（调用方持锁）。</summary>
    private void ReadSpillBatchLocked()
    {
        if (_spillWriter is null && !_spillBroken) return;
        var length = _spillWriter is not null ? SafeSpillLengthLocked() : _spillLength;

        // 缓冲区里可能已经攒了完整行（上次读到的块只解析到批量上限，或正好读到 EOF）。
        // 先解析它们：读到文件末尾时不会再有新字节触发解析，否则这些事件会一直滞留。
        DrainSpillLinesLocked();
        if (LiveCountLocked >= SpillBatch) return;
        if (_spillReadPos >= length && _spillPending.Count == 0) return;

        if (FailNextReadForTest)
        {
            FailNextReadForTest = false;
            OnSpillReadFailureLocked(new IOException("注入的读盘失败"));
            return;
        }

        try
        {
            using var reader = new FileStream(_spillPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            reader.Seek(_spillReadPos, SeekOrigin.Begin);
            var chunk = new byte[64 * 1024];
            while (LiveCountLocked < SpillBatch)
            {
                var read = reader.Read(chunk, 0, chunk.Length);
                if (read <= 0) break;
                _spillReadPos += read;
                for (var i = 0; i < read; i++) _spillPending.Add(chunk[i]);
                DrainSpillLinesLocked();
            }
            if (_spillWriter is not null)
            {
                try { _spillLength = Math.Max(_spillLength, _spillWriter.Length); } catch (Exception) { /* 长度不可读 */ }
            }
        }
        catch (Exception ex)
        {
            OnSpillReadFailureLocked(ex);
        }
    }

    /// <summary>
    /// 读盘失败：保留文件与读位置，下次排空重试；只有文件确实不见了才结束溢出。
    /// 连续失败达到上限后放行尾部队列（文件仍在磁盘上，事件没有丢，错误可从 <see cref="SpillError"/> 读到）。
    /// </summary>
    private void OnSpillReadFailureLocked(Exception ex)
    {
        _spillError = $"溢出读取失败：{ex.Message}";
        var failures = Interlocked.Increment(ref _spillReadFailures);
        if (!File.Exists(_spillPath) || failures >= MaxSpillReadFailures)
        {
            _spillBroken = true;
            try { _spillWriter?.Dispose(); } catch (Exception) { /* 已关闭 */ }
            _spillWriter = null;
        }
    }

    /// <summary>把缓冲里的完整行解析进内存；解析失败的行按原文合成一条正文。</summary>
    private void DrainSpillLinesLocked()
    {
        var pos = 0;
        while (LiveCountLocked < SpillBatch)
        {
            var nl = -1;
            for (var i = pos; i < _spillPending.Count; i++)
            {
                if (_spillPending[i] == (byte)'\n') { nl = i; break; }
            }
            if (nl < 0) break;
            if (nl > pos)
            {
                var line = Encoding.UTF8.GetString(_spillPending.GetRange(pos, nl - pos).ToArray());
                _spillLinesRead++;
                if (!TryParseSpillLine(line, out var parsed)) Interlocked.Increment(ref _spillParseErrors);
                _items.Add(parsed);
                _bytes += EstimateBytes(parsed);
            }
            else
            {
                _spillLinesRead++;
            }
            pos = nl + 1;
        }

        // 已解析的前缀一次挪走，避免逐行 RemoveRange 带来的平方级搬移。
        if (pos > 0) _spillPending.RemoveRange(0, pos);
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

    /// <summary>文件读完且内存为空时，把写盘失败后积压的尾部队列按顺序放出来。</summary>
    private void DrainSpillTailLocked()
    {
        if (_spillTail.Count == 0) return;
        if (_spillReadPos < _spillLength) return;
        // 文件尾部没有换行的残行属于一次中断的写入（文件里已没有后续字节补齐它）；
        // 对应事件已经在尾部队列里，残行直接丢弃，不能因此卡住后续事件。
        _spillPending.Clear();
        _items.AddRange(_spillTail);
        _spillTail.Clear();
        // 字节数在入尾部队列时已计入 _bytes，这里不重复加。
        CloseSpillLocked(delete: true);
    }

    private void EndSpillIfDrainedLocked()
    {
        if (_spillWriter is null && !_spillBroken) return;
        var length = _spillWriter is not null ? SafeSpillLengthLocked() : _spillLength;
        // 写句柄已关闭且文件读完时，残留的半个行没有后续字节可补，按残行处理。
        if (_spillBroken && _spillReadPos >= length) _spillPending.Clear();
        if (_spillReadPos < length || _spillPending.Count > 0 || _spillTail.Count > 0) return;
        if (LiveCountLocked > 0) return;
        CloseSpillLocked(delete: true);
        _oldestTicks = 0;
    }

    private void CloseSpillLocked(bool delete)
    {
        var writer = _spillWriter;
        _spillWriter = null;
        if (writer is not null)
        {
            try { writer.Dispose(); } catch (Exception) { /* 已关闭 */ }
        }
        if (!delete) return;
        try { if (File.Exists(_spillPath)) File.Delete(_spillPath); } catch (Exception) { /* 残留不致命 */ }
        _spillReadPos = 0;
        _spillLength = 0;
        _spillPending.Clear();
        _spillTail.Clear();
        _spillLinesWritten = 0;
        _spillLinesRead = 0;
        _spillBroken = false;
        _spillReadFailures = 0;
    }

    // ───────────────────── 定向回归的故障注入（仅测试用） ─────────────────────

    internal bool FailNextAppendForTest;

    internal bool PartialNextAppendForTest;

    internal bool FailNextReadForTest;

    internal string SpillPathForTest => _spillPath;

    /// <summary>压力场景诊断：溢出读写位置的内部快照（定位卡点用）。</summary>
    internal string DiagnoseForTest()
    {
        lock (_gate)
        {
            long writerLen = -1;
            try { writerLen = _spillWriter?.Length ?? -1; } catch (Exception) { /* 长度不可读 */ }
            long diskLen = -1;
            try { if (File.Exists(_spillPath)) diskLen = new FileInfo(_spillPath).Length; } catch (Exception) { /* 长度不可读 */ }
            var newlines = 0;
            foreach (var b in _spillPending) if (b == (byte)'\n') newlines++;
            return $"items={LiveCountLocked} tail={_spillTail.Count} readPos={_spillReadPos} " +
                   $"writerLen={writerLen} diskLen={diskLen} spillLen={_spillLength} " +
                   $"pending={_spillPending.Count}B/{newlines}nl written={_spillLinesWritten} " +
                   $"read={_spillLinesRead} broken={_spillBroken} writerOpen={_spillWriter is not null}";
        }
    }

    /// <summary>往溢出文件追加一行原文，用于验证解析失败的兜底路径。</summary>
    internal void InjectRawSpillLineForTest(string line)
    {
        lock (_gate)
        {
            var writer = _spillWriter;
            if (writer is null) return;
            var bytes = Encoding.UTF8.GetBytes(line + "\n");
            writer.Write(bytes, 0, bytes.Length);
            writer.Flush();
            _spillLength = writer.Length;
            _spillLinesWritten++;
        }
    }
}
