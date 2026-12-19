using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Coax.Desktop.Services;

/// <summary>
/// A1：终端输出的单一读者 + 分发。
/// <para>
/// 宿主泵线程把原始字节交给 <see cref="Push"/>：这里解码成文本、追加进有界日志，
/// 并转发给当前挂上的终端控件读端。控件分离（页签关闭 / 重启）后日志继续累积，
/// 重新附着时先回放日志再读实时流，进程与输出因此都能保留。
/// </para>
/// <para>
/// 原始流始终只有泵线程一个读者，控件读的是这里复制出来的字节，不会再出现两个读者拆散同一份流。
/// </para>
/// </summary>
public sealed class PtyOutputFanout
{
    /// <summary>日志上限（字符数）。超过后按 VT 安全断点裁掉头部。</summary>
    public const int MaxJournalChars = 2 * 1024 * 1024;

    /// <summary>读端实时队列上限（字节）：慢读端时丢最旧块，并在流中插入一次截断标记。</summary>
    public const int MaxQueuedBytes = 4 * 1024 * 1024;

    /// <summary>读端实时队列上限（块数）。</summary>
    public const int MaxQueuedChunks = 4096;

    /// <summary>单次推送按块切分的上限：超大输出不会以单块绕过队列字节上限。</summary>
    private const int MaxChunkBytes = 64 * 1024;

    /// <summary>找不到安全断点时的硬上限：到这一步只能硬切并补一次属性复位。</summary>
    private const int HardTrimChars = 8 * 1024 * 1024;

    /// <summary>硬切后补的复位序列：清属性并恢复光标显示，避免回放时继承半截状态。</summary>
    private const string ResetSequence = "\u001b[0m\u001b[?25h";

    private readonly object _gate = new();
    private readonly StringBuilder _journal = new();
    private readonly Queue<int> _safeCuts = new();
    private readonly TerminalTextDecoder _decoder = new();
    private FanoutStream? _reader;
    private int _scanPos;
    private VtState _state;
    private VtState _stringReturn = VtState.Osc;

    /// <summary>取证：泵交给分发的字节段数与字节数。</summary>
    public static long TotalPushes;
    public static long TotalBytes;

    /// <summary>取证：分发内部异常（泵线程会因此退出，必须能看见）。</summary>
    public static long TotalErrors;
    public static string? LastError;

    /// <summary>取证：解出的文本字符数与「解码为空」的推送次数。</summary>
    public static long TotalTextChars;
    public static long TotalEmptyDecodes;

    /// <summary>取证：控件读端实际取走的字节数与读次数；读端被摘下 / 完成时递增。</summary>
    public static long TotalConsumerReads;
    public static long TotalConsumerBytes;
    public static long TotalConsumerCompletes;

    /// <summary>取证：慢读端队列溢出丢弃的字节 / 块数与插入的截断标记次数（只影响实时读端，日志仍完整裁剪）。</summary>
    public static long TotalConsumerDroppedBytes;
    public static long TotalConsumerDroppedChunks;
    public static long TotalTruncationMarkers;

    /// <summary>取证：最近一次 <see cref="Attach"/> 的日志长度与累计附着次数。</summary>
    public static long TotalAttaches;
    public static long LastAttachJournalChars;

    /// <summary>取证：当前读端标识（每次 Attach 新建一个）。</summary>
    public static long CurrentReaderId;
    public static long CurrentReaderReads;

    /// <summary>当前是否有控件读端挂着（挂上时日志与实时字节都转发）。</summary>
    public bool Attached
    {
        get { lock (_gate) return _reader is not null; }
    }

    /// <summary>日志快照（不含实时流之后的内容）。</summary>
    public string Journal
    {
        get { lock (_gate) return _journal.ToString(); }
    }

    /// <summary>
    /// 挂上新的控件读端：旧读端收到 EOF。日志作为读端的第一个数据块入队（同一把锁内，
    /// 与实时字节严格有序），返回值是**已单点净化**的回放文本，供文本源（OSC 133 等）回放。
    /// <para><paramref name="includeJournal"/> 为假时只回实时字节：净化后的回放由调用方单独转交
    /// （独立宿主把回放放进自己的帧，避免同一份日志被客户端渲染两遍）。</para>
    /// </summary>
    public (Stream Reader, string Journal) Attach(bool includeJournal = true) =>
        AttachCore(includeJournal, out _);

    /// <summary>同 <see cref="Attach(bool)"/>，另返回未净化的原始日志（诊断 / 探针需要原文时用）。</summary>
    public (Stream Reader, string Journal) Attach(bool includeJournal, out string rawJournal) =>
        AttachCore(includeJournal, out rawJournal);

    private (Stream Reader, string Journal) AttachCore(bool includeJournal, out string rawJournal)
    {
        lock (_gate)
        {
            // 替换读端：旧流先完成并释放（残留块归零），再新建，避免旧读端继续占着大块积压。
            _reader?.Complete();
            _reader?.Dispose();
            var reader = new FanoutStream();
            _reader = reader;
            rawJournal = _journal.ToString();
            // A1 / T-04：查询序列在重放时会让新解析器再回答一次，应答会被 shell 当成键入；
            // 回放文本只在这里净化一次，宿主与客户端都直接使用本返回值（不再二次 Clean）。
            var replay = TerminalReplaySanitizer.Clean(rawJournal);
            if (includeJournal && replay.Length > 0) reader.Enqueue(Encoding.UTF8.GetBytes(replay));
            TotalAttaches++;
            LastAttachJournalChars = replay.Length;
            CurrentReaderId = reader.Id;
            CurrentReaderReads = 0;
            return (reader, replay);
        }
    }

    /// <summary>摘下控件读端：日志继续累积，实时字节不再复制。</summary>
    public void Detach()
    {
        lock (_gate)
        {
            _reader?.Complete();
            _reader = null;
        }
    }

    /// <summary>泵线程入口（数组形态，直接作为 <c>Action&lt;byte[], int&gt;</c> 传入）。</summary>
    public void Push(byte[] bytes, int count) => Push(bytes.AsSpan(0, Math.Min(count, bytes.Length)));

    /// <summary>泵线程入口：一段原始 VT 字节。</summary>
    public void Push(ReadOnlySpan<byte> bytes)
    {
        try
        {
            TotalPushes++;
            TotalBytes += bytes.Length;
            PushCore(bytes);
        }
        catch (Exception ex)
        {
            TotalErrors++;
            LastError = ex.GetType().Name + ": " + ex.Message;
            throw;
        }
    }

    private void PushCore(ReadOnlySpan<byte> bytes)
    {        string text;
        try
        {
            text = _decoder.Push(bytes);
        }
        catch (Exception)
        {
            // 解码失败不能带走泵线程：按 UTF-8 出替换字符，终端至少还能用。
            text = Encoding.UTF8.GetString(bytes);
        }
        if (text.Length == 0)
        {
            TotalEmptyDecodes++;
            return;
        }
        TotalTextChars += text.Length;
        byte[] payload = Encoding.UTF8.GetBytes(text);
        lock (_gate)
        {
            _journal.Append(text);
            Scan();
            Trim();
            var reader = _reader;
            if (reader is null) return;
            if (payload.Length <= MaxChunkBytes)
            {
                reader.Enqueue(payload);
            }
            else
            {
                for (var offset = 0; offset < payload.Length; offset += MaxChunkBytes)
                {
                    var len = Math.Min(MaxChunkBytes, payload.Length - offset);
                    reader.Enqueue(payload.AsSpan(offset, len).ToArray());
                }
            }
        }
    }

    /// <summary>新进程（重启）：旧日志对应的是已经结束的那一代，清空。</summary>
    public void ResetJournal()
    {
        lock (_gate)
        {
            _journal.Clear();
            _safeCuts.Clear();
            _scanPos = 0;
            _state = VtState.Normal;
            _stringReturn = VtState.Osc;
            // T-04：新进程首段不能继承上一代残留的半截多字节序列。
            _decoder.Reset();
        }
    }

    /// <summary>单测：当前 VT 扫描状态名（验证 OSC / DCS 内的 StringEscape 前态）。</summary>
    internal string ScanStateForTest
    {
        get { lock (_gate) return _state.ToString(); }
    }

    /// <summary>扫描新增文本，记录「VT 状态回到 Normal」的安全断点。</summary>
    private void Scan()
    {
        for (; _scanPos < _journal.Length; _scanPos++)
        {
            var c = _journal[_scanPos];
            var before = _state;
            switch (_state)
            {
                case VtState.Normal:
                    if (c == '\u001b') _state = VtState.Escape;
                    else if (c == '\n') _safeCuts.Enqueue(_scanPos + 1);
                    break;
                case VtState.Escape:
                    _state = c switch
                    {
                        '[' => VtState.Csi,
                        ']' => VtState.Osc,
                        'P' or 'X' or '^' or '_' => VtState.Dcs,
                        '7' or '8' => VtState.EscSingle,
                        _ => VtState.Normal,
                    };
                    break;
                case VtState.EscSingle:
                    _state = VtState.Normal;
                    break;
                case VtState.Csi:
                    if (c is >= '\u0040' and <= '\u007e') _state = VtState.Normal;
                    break;
                case VtState.Osc:
                    if (c == '\u0007') _state = VtState.Normal;
                    else if (c == '\u001b')
                    {
                        _stringReturn = VtState.Osc;
                        _state = VtState.StringEscape;
                    }
                    break;
                case VtState.Dcs:
                    if (c == '\u001b')
                    {
                        _stringReturn = VtState.Dcs;
                        _state = VtState.StringEscape;
                    }
                    break;
                case VtState.StringEscape:
                    // T-04：ESC 后不是 `\` 时回到进入 StringEscape 之前的状态（OSC 或 DCS）。
                    _state = c == '\\' ? VtState.Normal : _stringReturn;
                    break;
            }
            if (_state == VtState.Normal)
            {
                // 只在「序列刚结束」或「普通换行」处记断点，普通文本逐字符记会撑爆队列表。
                if (c == '\n' || before != VtState.Normal) _safeCuts.Enqueue(_scanPos + 1);
            }
        }
    }

    /// <summary>超上限时从最早的安全断点裁掉头部。</summary>
    private void Trim()
    {
        var length = _journal.Length;
        if (length <= MaxJournalChars) return;
        var floor = length - MaxJournalChars;
        while (_safeCuts.Count > 0 && _safeCuts.Peek() <= floor) _safeCuts.Dequeue();
        if (_safeCuts.Count > 0)
        {
            var cut = _safeCuts.Dequeue();
            _journal.Remove(0, cut);
            _scanPos = Math.Max(0, _scanPos - cut);
            var shifted = new Queue<int>(_safeCuts.Count);
            foreach (var offset in _safeCuts) shifted.Enqueue(offset - cut);
            _safeCuts.Clear();
            while (shifted.Count > 0) _safeCuts.Enqueue(shifted.Dequeue());
            return;
        }
        if (length <= HardTrimChars) return;
        // 没有安全断点（超长单行 / 未知序列）：硬切并补一次复位，宁可带一点残片也不能让日志无限涨。
        _journal.Remove(0, floor);
        _journal.Insert(0, ResetSequence);
        _safeCuts.Clear();
        _scanPos = 0;
        _state = VtState.Normal;
        _stringReturn = VtState.Osc;
        Scan();
    }

    private enum VtState
    {
        Normal,
        Escape,
        EscSingle,
        Csi,
        Osc,
        Dcs,
        StringEscape,
    }

    /// <summary>给控件读的一路字节流：无数据时阻塞，<see cref="Complete"/> 后读出 0（EOF）。</summary>
    internal sealed class FanoutStream : Stream
    {
        private static long _nextId;
        public long Id { get; } = ++_nextId;
        private long _reads;

        private readonly object _truncGate = new();
        private readonly BlockingCollection<byte[]> _chunks = new(new ConcurrentQueue<byte[]>());
        private byte[]? _current;
        private int _offset;
        private volatile bool _completed;
        private volatile bool _released;
        private long _queuedBytes;
        private int _queuedChunks;
        private long _droppedBytes;
        private int _droppedChunks;
        private long _pendingDropBytes;
        private int _pendingDropChunks;
        private bool _pendingTruncation;

        internal int QueuedChunks => Volatile.Read(ref _queuedChunks);
        internal long QueuedBytes => Interlocked.Read(ref _queuedBytes);
        internal long DroppedBytes => Interlocked.Read(ref _droppedBytes);
        internal long DroppedChunks => Volatile.Read(ref _droppedChunks);
        internal bool HasPendingTruncation
        {
            get { lock (_truncGate) return _pendingTruncation; }
        }

        internal void Enqueue(byte[] chunk)
        {
            if (_completed || _released || chunk.Length == 0) return;
            while (true)
            {
                var queuedBytes = Interlocked.Read(ref _queuedBytes);
                var queuedChunks = Volatile.Read(ref _queuedChunks);
                if (queuedBytes + chunk.Length <= MaxQueuedBytes && queuedChunks < MaxQueuedChunks) break;
                if (!_chunks.TryTake(out var dropped)) break;
                Interlocked.Add(ref _queuedBytes, -dropped.Length);
                Interlocked.Decrement(ref _queuedChunks);
                RecordDrop(dropped.Length);
            }
            if (_completed || _released) return;
            try
            {
                _chunks.Add(chunk);
                Interlocked.Add(ref _queuedBytes, chunk.Length);
                Interlocked.Increment(ref _queuedChunks);
            }
            catch (InvalidOperationException) { /* 读端已摘 / 已释放 */ }
        }

        private void RecordDrop(int bytes)
        {
            Interlocked.Add(ref _droppedBytes, bytes);
            Interlocked.Increment(ref _droppedChunks);
            Interlocked.Add(ref TotalConsumerDroppedBytes, bytes);
            Interlocked.Increment(ref TotalConsumerDroppedChunks);
            lock (_truncGate)
            {
                _pendingDropBytes += bytes;
                _pendingDropChunks++;
                _pendingTruncation = true;
            }
        }

        internal void Complete()
        {
            if (_completed) return;
            _completed = true;
            TotalConsumerCompletes++;
            try { _chunks.CompleteAdding(); }
            catch (ObjectDisposedException) { /* 已释放 */ }
        }

        private void ReleaseQueued()
        {
            _released = true;
            try
            {
                while (_chunks.TryTake(out var chunk))
                {
                    Interlocked.Add(ref _queuedBytes, -chunk.Length);
                    Interlocked.Decrement(ref _queuedChunks);
                }
            }
            catch (ObjectDisposedException) { /* 已释放 */ }
            Interlocked.Exchange(ref _queuedBytes, 0);
            Volatile.Write(ref _queuedChunks, 0);
        }

        public override int Read(byte[] buffer, int offset, int count) => ReadCore(buffer.AsSpan(offset, count));

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            // 控件按同步读循环取数据（SupportsCancellableRead=false）：这里同步取块并直接返回，
            // 阻塞发生在读线程本身，不占 UI 线程。
            if (cancellationToken.IsCancellationRequested) return ValueTask.FromCanceled<int>(cancellationToken);
            try { return new ValueTask<int>(ReadCore(buffer.Span)); }
            catch (Exception ex) { return ValueTask.FromException<int>(ex); }
        }

        private int ReadCore(Span<byte> buffer)
        {
            if (buffer.Length == 0) return 0;
            if (_released) return 0;
            while (true)
            {
                if (_current is { } chunk && _offset < chunk.Length)
                {
                    var n = Math.Min(buffer.Length, chunk.Length - _offset);
                    chunk.AsSpan(_offset, n).CopyTo(buffer);
                    _offset += n;
                    _reads++;
                    TotalConsumerReads++;
                    TotalConsumerBytes += n;
                    if (Id == CurrentReaderId) CurrentReaderReads = _reads;
                    return n;
                }
                if (TryTakeTruncationMarker(out var marker))
                {
                    _current = marker;
                    _offset = 0;
                    continue;
                }
                try
                {
                    if (_completed && _chunks.Count == 0) return 0;
                }
                catch (ObjectDisposedException) { return 0; }
                byte[]? next = null;
                var taken = false;
                try { taken = _chunks.TryTake(out next, Timeout.Infinite); }
                catch (ObjectDisposedException) { return 0; }
                catch (InvalidOperationException) { return 0; }
                if (!taken || next is null) return 0;
                Interlocked.Add(ref _queuedBytes, -next.Length);
                Interlocked.Decrement(ref _queuedChunks);
                _current = next;
                _offset = 0;
                continue;
            }
        }

        /// <summary>取一次累积的截断标记（从最近一次标记后累计丢弃的字节数），并按 VT 安全格式出串。</summary>
        private bool TryTakeTruncationMarker(out byte[] marker)
        {
            lock (_truncGate)
            {
                if (!_pendingTruncation || _pendingDropBytes <= 0)
                {
                    marker = null!;
                    return false;
                }
                var bytes = _pendingDropBytes;
                _pendingTruncation = false;
                _pendingDropBytes = 0;
                _pendingDropChunks = 0;
                Interlocked.Increment(ref TotalTruncationMarkers);
                marker = Encoding.UTF8.GetBytes($"\r\n\u001b[0m[coax: 输出已截断 {bytes} 字节]\r\n");
                return true;
            }
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Complete();
                ReleaseQueued();
                try { _chunks.Dispose(); } catch (ObjectDisposedException) { /* 已释放 */ }
            }
            base.Dispose(disposing);
        }
    }
}
