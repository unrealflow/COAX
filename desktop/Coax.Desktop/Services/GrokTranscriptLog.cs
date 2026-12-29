using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;
using Coax.Acp;

namespace Coax.Desktop.Services;

/// <summary>
/// Grok 侧的权威会话历史：<c>~/.grok/sessions/&lt;urlencoded-cwd&gt;/&lt;sessionId&gt;/updates.jsonl</c>。
/// 每行一个 <c>session/update</c> 信封。历史读取 = 稀疏行索引（<c>updates.idx</c>）+ 分块随机读：
/// 普通页窗口最多 <see cref="WindowBytes"/> / <see cref="WindowLines"/>；窗口整体落在一条超长行内部时
/// 按行边界向文件头扩读，扩读与重复扫描的字节计入 <see cref="TranscriptSlice.ExtraBytes"/>。
/// 不再整段 <c>new byte[24MB]</c>。
/// </summary>
public sealed class GrokTranscriptLog : IAsyncDisposable, IDisposable
{
    /// <summary>单页字节上限：视口 ± 1 屏，同时低于 LOH 阈值（4 MB）。</summary>
    public const int WindowBytes = 2 * 1024 * 1024;

    /// <summary>单页最多行数。</summary>
    public const int WindowLines = 800;

    /// <summary>稀疏索引步长：每 64 行记一条 <c>(lineNo, byteOffset, seq)</c>。</summary>
    public const int IndexStride = 64;

    /// <summary>建索引 / 分块读取的单块字节上限。</summary>
    public const int ChunkBytes = 256 * 1024;

    private readonly TranscriptFileProbe _lengthProbe;
    private readonly TranscriptLineIndex _index;
    private readonly Task _indexTask;
    private readonly CancellationTokenSource _cancel = new();
    private readonly Lazy<SafeFileHandle> _dataHandle;
    private int _peakRentBytes;
    private int _indexWake;
    private int _disposed;
    private Task? _wakeTask;

    private GrokTranscriptLog(string sessionId, string path)
    {
        SessionId = sessionId;
        Path = path;
        var dir = System.IO.Path.GetDirectoryName(path) ?? ".";
        _lengthProbe = new TranscriptFileProbe(path);
        _index = new TranscriptLineIndex(path, System.IO.Path.Combine(dir, "updates.idx"), RentBlock, _lengthProbe);
        // C-15：释放后再读不得重新打开句柄（未落地数据句柄时关闭操作无事可做，旧实现会在
        // 下一次读页时静默新开一个句柄直到 GC）。打开后复查 disposed，覆盖与 Dispose 的竞态。
        _dataHandle = new Lazy<SafeFileHandle>(() =>
        {
            var handle = System.IO.File.OpenHandle(Path,
                System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite);
            if (Volatile.Read(ref _disposed) != 0)
            {
                handle.Dispose();
                throw new ObjectDisposedException(nameof(GrokTranscriptLog));
            }
            return handle;
        }, LazyThreadSafetyMode.ExecutionAndPublication);
        // 首次对已有文件做一次顺序扫描建索引：后台、可取消；读页不依赖它（有锚点就对齐，
        // 没有锚点就按 SplitLines 残行规则跳过首行半行）。
        _indexTask = Task.Run(() => _index.EnsureBuilt(_cancel.Token));
    }

    /// <summary>单测 / 探针：本实例租用过的最大单块字节数（含 ArrayPool 桶取整）。</summary>
    internal int PeakRentBytes => Volatile.Read(ref _peakRentBytes);

    /// <summary>单测：注入回退步数上限以模拟防御上限耗尽；null 时按文件大小推导。</summary>
    internal int? BackoffLimitOverride { get; set; }

    /// <summary>
    /// 租一块 ≤ <see cref="ChunkBytes"/> 的缓冲；读页扫描、行解析与索引扫描共用它记录峰值
    /// （<paramref name="minimum"/> 是本次至少需要的字节数，池化后可能更大但不超过单块上限）。
    /// </summary>
    private byte[] RentBlock(int minimum = ChunkBytes)
    {
        var request = Math.Clamp(minimum, 1, ChunkBytes);
        var block = ArrayPool<byte>.Shared.Rent(request);
        var seen = Volatile.Read(ref _peakRentBytes);
        while (block.Length > seen)
        {
            var prior = Interlocked.CompareExchange(ref _peakRentBytes, block.Length, seen);
            if (prior == seen) break;
            seen = prior;
        }
        return block;
    }

    public string SessionId { get; }

    public string Path { get; }

    /// <summary>稀疏索引建完（探针 / 单测等待；产品读页不等待）。</summary>
    public Task IndexReady => _indexTask;

    /// <summary>
    /// 取消后台建索引 / 增量补尾：会话关闭、重载或应用退出时调用。
    /// 取消只停扫描，不抛错；sidecar 保留已完成部分，重开时从断点继续。
    /// </summary>
    public void Cancel()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try { _cancel.Cancel(); }
        catch (ObjectDisposedException) { /* 已取消 */ }
    }

    private const int IndexDisposeWaitMs = 2_000;

    /// <summary>
    /// 释放会话档案读取器：取消后台索引、关闭懒打开的数据句柄、观察索引任务并释放 CTS。
    /// 幂等；索引任务超时只记诊断，不阻塞调用方。
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        var first = Interlocked.Exchange(ref _disposed, 1) == 0;
        if (first)
        {
            try { _cancel.Cancel(); } catch (ObjectDisposedException) { /* 已释放 */ }
        }
        CloseDataHandle();
        try
        {
            var wake = Volatile.Read(ref _wakeTask);
            var pending = wake is null ? new[] { _indexTask } : new[] { _indexTask, wake };
            var all = Task.WhenAll(pending);
            var done = await Task.WhenAny(all, Task.Delay(IndexDisposeWaitMs)).ConfigureAwait(false);
            if (done == all)
            {
                try { await all.ConfigureAwait(false); }
                catch (OperationCanceledException) { /* 正常取消 */ }
                catch (Exception ex)
                {
                    StartTrace.Mark($"transcript.dispose index-error={ex.GetType().Name}");
                }
            }
            else
            {
                StartTrace.Mark("transcript.dispose index-timeout");
                // 超时不阻塞调用方，但仍观察后台任务的迟到异常，避免未观察任务异常。
                _ = all.ContinueWith(t =>
                {
                    if (t.IsFaulted)
                        StartTrace.Mark($"transcript.dispose index-error={t.Exception?.GetBaseException().GetType().Name}");
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        catch (Exception ex)
        {
            StartTrace.Mark($"transcript.dispose observe-error={ex.GetType().Name}");
        }
        if (first)
        {
            try { _cancel.Dispose(); } catch (ObjectDisposedException) { /* 已释放 */ }
        }
    }

    /// <summary>同步释放：取消 + 关闭句柄 + 释放 CTS；索引任务的观察放到后台。</summary>
    public void Dispose()
    {
        var first = Interlocked.Exchange(ref _disposed, 1) == 0;
        if (first)
        {
            try { _cancel.Cancel(); } catch (ObjectDisposedException) { /* 已释放 */ }
        }
        CloseDataHandle();
        var wake = Volatile.Read(ref _wakeTask);
        var pending = wake is null ? new[] { _indexTask } : new[] { _indexTask, wake };
        _ = Task.WhenAll(pending).ContinueWith(t =>
        {
            if (t.IsFaulted)
                StartTrace.Mark($"transcript.dispose index-error={t.Exception?.GetBaseException().GetType().Name}");
            if (first)
            {
                try { _cancel.Dispose(); } catch (ObjectDisposedException) { /* 已释放 */ }
            }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void CloseDataHandle()
    {
        if (!_dataHandle.IsValueCreated) return;
        try { _dataHandle.Value.Dispose(); }
        catch (Exception) { /* 已释放 / 未成功打开 */ }
    }

    /// <summary>单测 / 探针：把索引补到当前文件长度并等待完成。</summary>
    internal Task EnsureIndexedAsync(CancellationToken ct = default) =>
        Task.Run(() => _index.EnsureBuilt(ct), ct);

    /// <summary>单测：锚点快照 (lineNo, byteOffset)。</summary>
    internal IReadOnlyList<(int Line, long Offset)> IndexAnchors => _index.AnchorSnapshot();

    /// <summary>单测：索引已扫完的完整行数。</summary>
    internal int IndexedLines => _index.LinesScanned;

    /// <summary>单测：sidecar 是否可写（目录不可写时退化为内存索引）。</summary>
    internal bool IndexPersisted => _index.Persisted;

    /// <summary>
    /// 当前文件长度：Grok 进程外部追加，必须每次刷新元数据才能随读随取，
    /// 同时保留「档案被删后读取抛 FileNotFoundException」的既有语义；
    /// 复用同一 <see cref="TranscriptFileProbe"/> / <see cref="FileInfo"/> 实例避免重复分配。
    /// </summary>
    public long Length => _lengthProbe.Length;

    /// <summary>按会话 id 找 Grok 的 updates.jsonl；会话没有该文件时返回 null。</summary>
    public static GrokTranscriptLog? Open(string sessionId, string? cwd)
    {
        if (string.IsNullOrEmpty(sessionId)) return null;
        var dir = SessionDiscovery.FindSessionDirectory(sessionId, cwd);
        if (dir is null) return null;
        var file = System.IO.Path.Combine(dir, "updates.jsonl");
        return System.IO.File.Exists(file) ? new GrokTranscriptLog(sessionId, file) : null;
    }

    /// <summary>游标之前有多少行源事件；索引尚未覆盖该位置时返回已完成前缀的下界。</summary>
    public int LinesBefore(long offset) => _index.LinesBefore(offset);

    /// <summary>索引是否已覆盖该字节位置（否则 <see cref="LinesBefore"/> 是下界）。</summary>
    public bool IsIndexed(long offset) => _index.IsIndexed(offset);

    /// <summary>文件尾部的窗口（首屏载入）。</summary>
    public TranscriptSlice ReadTail() => ReadTail(Length);

    /// <summary>
    /// 用调用方已取得的文件长度读尾：控制器在 <c>catch</c> 里不再二次读取
    /// <see cref="Length"/>（档案可能已被删除 / 权限变化，长度读取本身会抛错）。
    /// </summary>
    internal TranscriptSlice ReadTail(long length) => ReadSlice(length);

    /// <summary>严格早于 <paramref name="beforeOffset"/> 的一页（「显示更早」）。</summary>
    public TranscriptSlice ReadBefore(long beforeOffset) => ReadSlice(Math.Max(0, beforeOffset));

    private TranscriptSlice ReadSlice(long end) => ReadSlice(end, backoffLimit: BackoffLimitOverride);

    /// <summary>单测：注入回退步数上限，验证耗尽时不会构造 <c>StartOffset=0</c> 的假文件头。</summary>
    internal TranscriptSlice ReadSliceWithBackoff(long end, int backoffLimit) => ReadSlice(end, backoffLimit);

    private TranscriptSlice ReadSlice(long end, int? backoffLimit)
    {
        var fileLength = Length;
        end = Math.Clamp(end, 0, fileLength);
        var target = Math.Max(0, end - WindowBytes);
        var aligned = _index.TryAnchorAtOrAfter(target, end, out var anchor);
        var start = aligned ? anchor : target;
        var lines = new List<(long Start, long Length)>(WindowLines);
        var meter = new ReadMeter();
        ScanLines(start, end, aligned, lines, meter);
        // 窗口整个落在一条超长行内部时没有换行：向文件头回退到这条行的行首再扫，
        // 直到拿到至少一行；只有到真实文件头（start=0）才停，不能把游标误清 0。
        // 每次回退至少减小一个块，上限按文件大小推导；耗尽只可能是读取异常，
        // 此时保留非零 start 并标记 failed。失败页的 StartOffset 是扫描起点，不能当页首游标回写；
        // 分页边界由控制器按「是否改用 agent 全量回放」决定（见 SessionRuntime.OnTranscriptTailReadFailed）。
        var maxSteps = backoffLimit ??
            (int)Math.Min(int.MaxValue, fileLength / ChunkBytes + 2);
        for (var step = 0; lines.Count == 0 && start > 0; step++)
        {
            if (step >= maxSteps) break;
            var next = FindLineStartBefore(start, meter);
            if (next >= start) break;
            start = next;
            lines.Clear();
            ScanLines(start, end, true, lines, meter);
        }
        var failed = lines.Count == 0 && start > 0;
        var slice = new TranscriptSlice(this, start, lines, end, meter.Bytes, meter.Chunks, meter.MaxChunk, failed);
        if (failed)
            StartTrace.Mark($"transcript.page error=backoff-exhausted start={start} end={end} " +
                            $"bytes={meter.Bytes} steps={maxSteps}");
        StartTrace.Mark($"transcript.page start={start} end={end} bytes={slice.ByteLength} " +
                        $"window={slice.WindowBytes} extra={slice.ExtraBytes} lines={slice.Count} " +
                        $"chunks={slice.ChunkCount} maxChunk={slice.MaxChunkBytes} " +
                        $"peakRent={PeakRentBytes} failed={failed}");
        WakeIndex();
        return slice;
    }

    /// <summary>每次读页后让索引把新追加的尾部补上（增量、后台、同一时刻只跑一个）。</summary>
    private void WakeIndex()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (_cancel.IsCancellationRequested) return;
        if (Interlocked.CompareExchange(ref _indexWake, 1, 0) != 0) return;
        // 先取令牌再起任务：与 Dispose 并发时不会在后台任务里读已释放的 CTS。
        CancellationToken token;
        try { token = _cancel.Token; }
        catch (ObjectDisposedException)
        {
            Interlocked.Exchange(ref _indexWake, 0);
            return;
        }
        if (Volatile.Read(ref _disposed) != 0)
        {
            Interlocked.Exchange(ref _indexWake, 0);
            return;
        }
        _wakeTask = Task.Run(() =>
        {
            try { _index.EnsureBuilt(token); }
            finally { Interlocked.Exchange(ref _indexWake, 0); }
        });
    }

    /// <summary>一次读页内所有 <c>RandomAccess.Read</c> 的累计：前向扫描、回退找行首、重复扫描都计入。</summary>
    private sealed class ReadMeter
    {
        public long Bytes;
        public int Chunks;
        public int MaxChunk;

        public void Add(int got)
        {
            if (got <= 0) return;
            Bytes += got;
            Chunks++;
            if (got > MaxChunk) MaxChunk = got;
        }
    }

    /// <summary>
    /// 从 <paramref name="start"/> 顺序扫到 <paramref name="end"/>，只收集行区间（最后 800 行），
    /// 全程复用一块 ≤256 KB 的租用缓冲，不产生页级大块。
    /// </summary>
    private void ScanLines(long start, long end, bool aligned, List<(long Start, long Length)> lines,
        ReadMeter meter)
    {
        if (end <= start) return;
        var handle = _dataHandle.Value;
        var block = RentBlock();
        try
        {
            var queue = new Queue<(long Start, long Length)>(WindowLines + 1);
            var pos = start;
            var skipping = start > 0 && !aligned;
            long? open = null;
            while (pos < end)
            {
                var want = (int)Math.Min(ChunkBytes, end - pos);
                var got = ReadExact(handle, block, want, pos);
                if (got <= 0) break;
                meter.Add(got);
                var chunkStart = pos;
                var i = 0;
                if (skipping)
                {
                    var firstNewline = Array.IndexOf(block, (byte)'\n', 0, got);
                    if (firstNewline < 0)
                    {
                        pos += got;
                        if (got < want) break;
                        continue;
                    }
                    skipping = false;
                    i = firstNewline + 1;
                }
                while (i < got)
                {
                    open ??= chunkStart + i;
                    var nl = Array.IndexOf(block, (byte)'\n', i, got - i);
                    if (nl < 0)
                    {
                        i = got;
                        break;
                    }
                    var stop = chunkStart + nl;
                    AddLine(queue, open.Value, stop - open.Value);
                    open = null;
                    i = nl + 1;
                }
                pos += got;
                if (got < want) break;
            }
            // 尾部半行照旧保留（SplitLines 残行行为）；索引不计它，下次读页从它继续。
            if (open is { } tail && pos > tail) AddLine(queue, tail, pos - tail);
            lines.AddRange(queue);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(block);
        }
    }

    private static void AddLine(Queue<(long Start, long Length)> lines, long start, long length)
    {
        if (length <= 0) return;
        if (lines.Count >= WindowLines) lines.Dequeue();
        lines.Enqueue((start, length));
    }

    /// <summary>向前找包含 <paramref name="offset"/> 的行的行首（返回换行后一字节；文件头返回 0）。</summary>
    private long FindLineStartBefore(long offset, ReadMeter meter)
    {
        var handle = _dataHandle.Value;
        var block = RentBlock();
        try
        {
            var pos = offset;
            while (pos > 0)
            {
                var from = Math.Max(0, pos - ChunkBytes);
                var got = ReadExact(handle, block, (int)(pos - from), from);
                meter.Add(got);
                for (var i = got - 1; i >= 0; i--)
                    if (block[i] == (byte)'\n') return from + i + 1;
                pos = from;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(block);
        }
        return 0;
    }

    private static int ReadExact(SafeFileHandle handle, byte[] buffer, int length, long offset)
    {
        var read = 0;
        while (read < length)
        {
            var n = System.IO.RandomAccess.Read(handle, buffer.AsSpan(read, length - read), offset + read);
            if (n <= 0) break;
            read += n;
        }
        return read;
    }

    private static readonly HashSet<string> ParamsMetaKeys = new()
    {
        "totalTokens", "requestTrimmedTokens", "eventId", "agentTimestampMs", "promptId",
        "streamStartMs", "turnStartMs", "updateType", "chunkId", "hideFromScrollback",
    };

    private static readonly HashSet<string> UpdateMetaKeys = new()
    {
        "hideFromScrollback", "modelId", "promptIndex", "syntheticPrompt",
    };

    private readonly record struct FastChunk(
        GrokUpdateKind Kind, string RawKind, string Text, JsonObject Payload);

    /// <summary>
    /// 三类文本分片的快路径：完整行已在单块租用缓冲里时直接消费 span。
    /// 只有键全部命中白名单且字段类型正确才返回；其余情况返回 null 交给 DOM 路径。
    /// </summary>
    internal static GrokUpdate? TryParseTextChunkFast(ReadOnlySpan<byte> utf8)
    {
        try
        {
            var reader = new Utf8JsonReader(utf8, isFinalBlock: true, state: default);
            return TryParseTextChunkRoot(ref reader);
        }
        catch (Exception)
        {
            // 快路径只做优化：任何异常都交回 DOM 路径，不能在外层吞掉整行。
            return null;
        }
    }

    /// <summary>大行：各 256 KB 租块拼成的序列，直接交给 <see cref="Utf8JsonReader"/>，不复制整行。</summary>
    internal static GrokUpdate? TryParseTextChunkFast(ReadOnlySequence<byte> sequence)
    {
        try
        {
            var reader = new Utf8JsonReader(sequence, isFinalBlock: true, state: default);
            return TryParseTextChunkRoot(ref reader);
        }
        catch (Exception)
        {
            // 快路径只做优化：任何异常都交回 DOM 路径，不能在外层吞掉整行。
            return null;
        }
    }

    private static GrokUpdate? TryParseTextChunkRoot(ref Utf8JsonReader reader)
    {
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return null;
        string? method = null;
        string? sessionId = null;
        JsonObject? meta = null;
        FastChunk? chunk = null;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var name = reader.GetString();
            if (!reader.Read()) return null;
            switch (name)
            {
                case "method":
                    if (reader.TokenType != JsonTokenType.String) return null;
                    method = reader.GetString();
                    break;
                case "timestamp":
                case "timestamp_us":
                    if (reader.TokenType != JsonTokenType.Number) return null;
                    break;
                case "params":
                    if (!TryReadParams(ref reader, out sessionId, out meta, out chunk)) return null;
                    break;
                default:
                    return null;
            }
        }
        if (reader.TokenType != JsonTokenType.EndObject || reader.Read()) return null;
        if (method is null || !method.EndsWith("session/update", StringComparison.Ordinal)) return null;
        if (sessionId is null || meta is null || chunk is not { } parsed) return null;
        return new GrokUpdate(parsed.Kind, parsed.RawKind, sessionId, parsed.Text, null, [], parsed.Payload, meta);
    }

    private static bool TryReadParams(ref Utf8JsonReader reader, out string? sessionId,
        out JsonObject? meta, out FastChunk? chunk)
    {
        sessionId = null;
        meta = null;
        chunk = null;
        if (reader.TokenType != JsonTokenType.StartObject) return false;
        var sawSession = false;
        var sawUpdate = false;
        var sawMeta = false;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var name = reader.GetString();
            if (!reader.Read()) return false;
            switch (name)
            {
                case "sessionId":
                    if (reader.TokenType != JsonTokenType.String) return false;
                    sessionId = reader.GetString();
                    sawSession = true;
                    break;
                case "update":
                    if (!TryReadUpdate(ref reader, out var parsed)) return false;
                    chunk = parsed;
                    sawUpdate = true;
                    break;
                case "_meta":
                    if (!TryReadMeta(ref reader, ParamsMetaKeys, out var parsedMeta)) return false;
                    meta = parsedMeta;
                    sawMeta = true;
                    break;
                default:
                    return false;
            }
        }
        return reader.TokenType == JsonTokenType.EndObject && sawSession && sawUpdate && sawMeta;
    }

    private static bool TryReadUpdate(ref Utf8JsonReader reader, out FastChunk parsed)
    {
        parsed = default;
        if (reader.TokenType != JsonTokenType.StartObject) return false;
        string? raw = null;
        string? contentText = null;
        string? updateText = null;
        JsonObject? content = null;
        JsonObject? updateMeta = null;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var name = reader.GetString();
            if (!reader.Read()) return false;
            switch (name)
            {
                case "sessionUpdate":
                    if (reader.TokenType != JsonTokenType.String) return false;
                    raw = reader.GetString();
                    break;
                case "content":
                    if (!TryReadContent(ref reader, out content, out contentText)) return false;
                    break;
                case "text":
                    if (reader.TokenType != JsonTokenType.String) return false;
                    updateText = reader.GetString();
                    break;
                case "_meta":
                    if (!TryReadMeta(ref reader, UpdateMetaKeys, out var parsedMeta)) return false;
                    updateMeta = parsedMeta;
                    break;
                default:
                    return false;
            }
        }
        if (reader.TokenType != JsonTokenType.EndObject || raw is null) return false;
        if (raw is not (GrokProtocol.UpdateKind.AgentMessageChunk
            or GrokProtocol.UpdateKind.AgentThoughtChunk
            or GrokProtocol.UpdateKind.UserMessageChunk)) return false;
        var text = contentText ?? updateText;
        if (text is null) return false;
        var payload = new JsonObject { ["sessionUpdate"] = raw };
        if (content is not null) payload["content"] = content;
        if (updateText is not null) payload["text"] = updateText;
        if (updateMeta is not null) payload["_meta"] = updateMeta;
        parsed = new FastChunk(GrokUpdate.ToKind(raw), raw, text, payload);
        return true;
    }

    /// <summary>只接受单块文本对象：键限 type / text，text 必须是字符串；其他形状回落 DOM。</summary>
    private static bool TryReadContent(ref Utf8JsonReader reader, out JsonObject? content, out string? text)
    {
        content = null;
        text = null;
        if (reader.TokenType != JsonTokenType.StartObject) return false;
        string? type = null;
        string? value = null;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var name = reader.GetString();
            if (name is not ("type" or "text")) return false;
            if (!reader.Read() || reader.TokenType != JsonTokenType.String) return false;
            if (name == "type") type = reader.GetString();
            else value = reader.GetString();
        }
        if (reader.TokenType != JsonTokenType.EndObject || value is null) return false;
        var obj = new JsonObject();
        if (type is not null) obj["type"] = type;
        obj["text"] = value;
        content = obj;
        text = value;
        return true;
    }

    /// <summary>白名单对象的原始值：字符串 / 数字 / 布尔 / null；出现对象或数组即回落。</summary>
    private static bool TryReadMeta(ref Utf8JsonReader reader, HashSet<string> allowed, out JsonObject meta)
    {
        meta = new JsonObject();
        if (reader.TokenType != JsonTokenType.StartObject) return false;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var name = reader.GetString();
            if (name is null || !allowed.Contains(name)) return false;
            if (!reader.Read() || !TryReadPrimitive(ref reader, out var value)) return false;
            meta[name] = value;
        }
        return reader.TokenType == JsonTokenType.EndObject;
    }

    private static bool TryReadPrimitive(ref Utf8JsonReader reader, out JsonNode? value)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.String:
                value = JsonValue.Create(reader.GetString());
                return true;
            case JsonTokenType.Number:
                if (reader.TryGetInt64(out var l)) value = JsonValue.Create(l);
                else if (reader.TryGetDouble(out var d)) value = JsonValue.Create(d);
                else
                {
                    value = null;
                    return false;
                }
                return true;
            case JsonTokenType.True:
                value = JsonValue.Create(true);
                return true;
            case JsonTokenType.False:
                value = JsonValue.Create(false);
                return true;
            case JsonTokenType.Null:
                value = null;
                return true;
            default:
                value = null;
                return false;
        }
    }

    /// <summary>
    /// 解析单条事件行：≤256 KB 租一块 256 KB 缓冲一次读入；大行按固定 256 KB 租块分次读，
    /// 拼 <see cref="ReadOnlySequence{T}"/> 交给 <see cref="JsonDocument"/>，任何单块都不超过 256 KB。
    /// </summary>
    internal GrokUpdate? ParseLine(long start, int length)
    {
        if (length <= 0) return null;
        try
        {
            var handle = _dataHandle.Value;
            if (length <= ChunkBytes)
            {
                var block = RentBlock();
                try
                {
                    if (ReadExact(handle, block, length, start) < length) return null;
                    var span = block.AsSpan(0, length);
                    if (TryParseTextChunkFast(span) is { } fast) return fast;
                    return ParseRoot(JsonNode.Parse(span) as JsonObject);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(block);
                }
            }
            var blocks = new List<byte[]>((length + ChunkBytes - 1) / ChunkBytes);
            Segment? first = null;
            Segment? last = null;
            try
            {
                var read = 0;
                while (read < length)
                {
                    var want = Math.Min(ChunkBytes, length - read);
                    var block = RentBlock();
                    blocks.Add(block);
                    var got = ReadExact(handle, block, want, start + read);
                    if (got < want) return null;
                    var memory = block.AsMemory(0, got);
                    if (first is null) first = last = new Segment(memory);
                    else last = last!.Append(memory);
                    read += got;
                }
                var sequence = new ReadOnlySequence<byte>(first!, 0, last!, last!.Memory.Length);
                if (TryParseTextChunkFast(sequence) is { } fast) return fast;
                using var document = JsonDocument.Parse(sequence);
                // Clone 脱离 document 生命周期：GrokUpdate 会延迟访问 JsonObject（曾因此崩溃）。
                return ParseRoot(JsonObject.Create(document.RootElement.Clone()));
            }
            finally
            {
                foreach (var block in blocks) ArrayPool<byte>.Shared.Return(block);
            }
        }
        catch
        {
            return null;
        }
    }

    /// <summary>把会话更新信封归一成 <see cref="GrokUpdate"/>；非会话更新、用量与坏行返回 null。</summary>
    internal static GrokUpdate? ParseRoot(JsonObject? root)
    {
        if (root is null) return null;
        // 压缩事件走 xAI 扩展方法名 `_x.ai/session/update`；其余仍是 ACP `session/update`。
        // 方法名只约束「是不是会话更新」，具体 kind 由 GrokUpdate.Parse 归一后再过滤 Unknown。
        if (!(Json.StrOf(root, "method") ?? "").EndsWith("session/update", StringComparison.Ordinal))
            return null;
        if (Json.Obj(root["params"]) is not JsonObject parameters) return null;
        var update = GrokUpdate.Parse(parameters);
        return update.Kind is GrokUpdateKind.Unknown or GrokUpdateKind.UsageUpdate ? null : update;
    }

    /// <summary><see cref="ReadOnlySequence{T}"/> 的分段节点：各块是独立租用缓冲，不复制整行。</summary>
    private sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        public Segment(ReadOnlyMemory<byte> memory) => Memory = memory;

        public Segment Append(ReadOnlyMemory<byte> memory)
        {
            var next = new Segment(memory) { RunningIndex = RunningIndex + Memory.Length };
            Next = next;
            return next;
        }
    }
}

/// <summary>一段按行对齐的 <c>updates.jsonl</c> 字节窗口：只存每行绝对偏移与长度，正文解析时才读。</summary>
public sealed class TranscriptSlice
{
    private readonly GrokTranscriptLog? _owner;
    private readonly byte[]? _inline;
    private readonly long _inlineStart;
    private readonly List<(long Start, long Length)> _lines;

    internal TranscriptSlice(GrokTranscriptLog owner, long start, List<(long Start, long Length)> lines,
        long windowEnd, long bytes, int chunks, int maxChunk, bool failed)
    {
        _owner = owner;
        _lines = lines;
        PageEnd = windowEnd;
        // 空页带出的 start 即本次扫描起点：只有真实文件头才是 0；回退耗尽时保留非零位置。
        StartOffset = lines.Count == 0 ? start : lines[0].Start;
        WindowBytes = Math.Max(0, windowEnd - start);
        ByteLength = bytes;
        ChunkCount = chunks;
        MaxChunkBytes = maxChunk;
        Failed = failed;
    }

    /// <summary>单测 / 诊断构造：一段连续缓冲（不读文件，直接按行区间解析）。</summary>
    internal TranscriptSlice(long startOffset, byte[] buffer, List<(int Offset, int Length)> spans)
    {
        _inline = buffer;
        _inlineStart = startOffset;
        _lines = spans.Select(s => (startOffset + s.Offset, (long)s.Length)).ToList();
        PageEnd = startOffset + buffer.Length;
        StartOffset = _lines.Count == 0 ? startOffset : _lines[0].Start;
        WindowBytes = buffer.Length;
        ByteLength = buffer.Length;
        ChunkCount = 1;
        MaxChunkBytes = buffer.Length;
    }

    /// <summary>窗口第一行的绝对字节偏移（下一次「显示更早」的游标）；空页保留本次扫描起点，真实文件头为 0。</summary>
    public long StartOffset { get; }

    /// <summary>这次读页覆盖到的源文件位置（页尾）：整页被预算裁掉时游标推到这里。</summary>
    public long PageEnd { get; }

    public int Count => _lines.Count;

    /// <summary>这次读页实际从源文件读到的字节数：前向扫描 + 回退找行首 + 重复扫描，全部计入。</summary>
    public long ByteLength { get; }

    /// <summary>页窗口覆盖的字节数（扫描终点 − 最终扫描起点）；巨行扩窗时可能超过 2 MB。</summary>
    public long WindowBytes { get; }

    /// <summary>超出窗口的额外源读取（回退探测与重复扫描）：<see cref="ByteLength"/> − <see cref="WindowBytes"/>。</summary>
    public long ExtraBytes => Math.Max(0, ByteLength - WindowBytes);

    /// <summary>
    /// 回退扩读未能拿到任何行（非真实文件头）。失败页的 <see cref="StartOffset"/> 是扫描起点，
    /// 调用方不得据此回写游标；分页边界由控制器按 agent 回放策略决定。
    /// </summary>
    public bool Failed { get; }

    /// <summary>本次读页累计的逻辑块数（含回退探测与重复扫描）。</summary>
    public int ChunkCount { get; }

    /// <summary>本次读页累计的单块最大实际字节数（≤ 256 KB）。</summary>
    public int MaxChunkBytes { get; }

    /// <summary>第 <paramref name="index"/> 行的绝对字节偏移（相对源文件）。</summary>
    public long OffsetOf(int index) => _lines[index].Start;

    /// <summary>解析第 <paramref name="index"/> 行为 <see cref="GrokUpdate"/>；非会话更新或坏行返回 null。</summary>
    public GrokUpdate? ParseAt(int index)
    {
        var (start, length) = _lines[index];
        if (length <= 0 || length > int.MaxValue) return null;
        if (_owner is { } owner) return owner.ParseLine(start, (int)length);
        if (_inline is null) return null;
        try
        {
            return GrokTranscriptLog.ParseRoot(
                JsonNode.Parse(_inline.AsSpan((int)(start - _inlineStart), (int)length)) as JsonObject);
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>
/// <c>updates.jsonl</c> 的稀疏行索引：每 <see cref="GrokTranscriptLog.IndexStride"/> 行记一条
/// <c>(lineNo, byteOffset, seq)</c>。sidecar <c>updates.idx</c> 只存偏移不存正文；
/// 目录不可写时退化为内存索引，不抛错。首次对已有文件顺序扫描，之后按文件增长只追加尾部。
/// </summary>
internal sealed class TranscriptLineIndex
{
    private readonly string _source;
    private readonly TranscriptFileProbe _lengthProbe;
    private readonly string _sidecar;
    /// <summary>租块入口：由 <see cref="GrokTranscriptLog"/> 注入，索引扫描与读页共用峰值计量。</summary>
    private readonly Func<int, byte[]> _rent;
    private readonly object _lock = new();
    private readonly object _buildLock = new();
    private readonly List<Anchor> _anchors = [new(0, 0, 0)];
    /// <summary>最后一个完整行的起点（行对齐）：sidecar 的恢复位置。</summary>
    private long _scanOffset;
    /// <summary>已读到的字节位置：可能停在行中间（超大行），下次从这里接着扫。</summary>
    private long _scanCursor;
    private int _scanLine;
    private int _flushed;
    private bool _loaded;
    private bool _persist;
    private int _nextSeq = 1;
    // 锚点主体（header 之后各行）的滚动 CRC32 原始状态（B1-4-8 v2 头校验）。
    private uint _crcState = Crc32Seed;

    private readonly record struct Anchor(int Line, long Offset, int Seq);

    public TranscriptLineIndex(string source, string sidecar, Func<int, byte[]> rent, TranscriptFileProbe lengthProbe)
    {
        _source = source;
        _lengthProbe = lengthProbe;
        _sidecar = sidecar;
        _rent = rent;
    }

    /// <summary>索引覆盖的字节位置（已完成扫描到这里的行）。</summary>
    public bool IsIndexed(long offset)
    {
        lock (_lock) return _loaded && offset <= _scanOffset;
    }

    /// <summary>索引里圈定的目标页起点（行首）：取 ≥ <paramref name="target"/> 的最小锚点。</summary>
    public bool TryAnchorAtOrAfter(long target, long end, out long offset)
    {
        lock (_lock)
        {
            offset = 0;
            if (target <= 0) return true;
            foreach (var anchor in _anchors)
            {
                if (anchor.Offset < target) continue;
                if (anchor.Offset >= end) return false;
                offset = anchor.Offset;
                return true;
            }
            return false;
        }
    }

    /// <summary>
    /// 游标之前的行数：从最近的前置锚点数到 <paramref name="offset"/>。
    /// 索引还只扫到 <see cref="_scanOffset"/> 时返回已完成前缀的下界。
    /// </summary>
    public int LinesBefore(long offset)
    {
        int line;
        long from;
        bool exact;
        lock (_lock)
        {
            line = 0;
            from = 0;
            for (var i = _anchors.Count - 1; i >= 0; i--)
            {
                if (_anchors[i].Offset > offset) continue;
                line = _anchors[i].Line;
                from = _anchors[i].Offset;
                break;
            }
            exact = _loaded && offset <= _scanOffset;
        }
        // 索引还没扫到该位置：按契约返回已完成前缀的下界，不在 UI 线程读盘补算——
        // 实时尾部游标常落在扫描位置之后，而每次 flush 的横幅刷新都会问一次。
        if (!exact || from >= offset) return line;
        // 锚点之后最多跨 64 个完整行；分块数换行，不把整段读进托管堆。
        var counted = 0;
        using var handle = System.IO.File.OpenHandle(_source, System.IO.FileMode.Open,
            System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite);
        var pending = offset - from;
        var cursor = from;
        while (pending > 0)
        {
            var want = (int)Math.Min(GrokTranscriptLog.ChunkBytes, pending);
            var chunk = _rent(want);
            try
            {
                var n = System.IO.RandomAccess.Read(handle, chunk.AsSpan(0, want), cursor);
                if (n <= 0) break;
                for (var i = 0; i < n; i++)
                    if (chunk[i] == (byte)'\n') counted++;
                cursor += n;
                pending -= n;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(chunk);
            }
        }
        return line + counted;
    }

    /// <summary>后台顺序扫描：先恢复已有 sidecar，再按文件增长只追加尾部（块尾残行留到下次）。</summary>
    public void EnsureBuilt(CancellationToken ct)
    {
        // 初始建索引与读页后的增量补尾可能同时触发：串行化，后来者直接看到已扫完。
        lock (_buildLock)
        {
            try
            {
                ScanLocked(ct);
            }
            catch (OperationCanceledException)
            {
                // 取消是正常生命周期（会话关闭 / 应用退出），不向 IndexReady 传播异常。
                FlushLocked();
            }
        }
    }

    private void ScanLocked(CancellationToken ct)
    {
        lock (_lock) { if (!_loaded) LoadLocked(); }
        var sinceFlush = 0;
        while (true)
        {
            if (ct.IsCancellationRequested) { FlushLocked(); return; }
            long length;
            try { length = _lengthProbe.Length; }
            catch (Exception) { FlushLocked(); return; }
            lock (_lock)
            {
                // 源文件运行中被截短：旧锚点全部失效，清空后从头重建。
                if (_scanCursor > length)
                {
                    var stale = _scanCursor;
                    ResetLocked();
                    StartTrace.Mark($"transcript.index truncated cursor={stale} length={length}");
                }
                if (_scanCursor >= length) { FlushLocked(); return; }
            }
            if (!ScanChunk(ct, length))
            {
                FlushLocked();
                return;
            }
            sinceFlush++;
            if (sinceFlush >= 16)
            {
                FlushLocked();
                sinceFlush = 0;
            }
        }
    }

    /// <summary>源文件截短 / sidecar 失效：清空内存索引、截断 sidecar 并从头扫。</summary>
    private void ResetLocked()
    {
        _anchors.Clear();
        _anchors.Add(new Anchor(0, 0, 0));
        _scanOffset = 0;
        _scanCursor = 0;
        _scanLine = 0;
        _flushed = 1;
        _nextSeq = 1;
        _crcState = Crc32Seed;
        if (!_persist) return;
        try
        {
            // B1-4-8：重建走原子替换，避免 FileMode.Create 中途崩溃留下空 / 半截 sidecar。
            AtomicFile.WriteAllBytes(_sidecar, Encoding.ASCII.GetBytes(Header(0, 0, 1, 0)));
        }
        catch (Exception) { _persist = false; }
    }

    /// <summary>读一块（≤ 256 KB），登记跨过的行；跨块的大行在下次扫描里继续。</summary>
    private bool ScanChunk(CancellationToken ct, long length)
    {
        long from;
        int want;
        lock (_lock)
        {
            from = _scanCursor;
            want = (int)Math.Min(GrokTranscriptLog.ChunkBytes, Math.Max(0, length - from));
        }
        if (want <= 0) return false;
        var chunk = _rent(want);
        try
        {
            using var handle = System.IO.File.OpenHandle(_source, System.IO.FileMode.Open,
                System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite);
            var read = 0;
            while (read < want)
            {
                var n = System.IO.RandomAccess.Read(handle, chunk.AsSpan(read, want - read), from + read);
                if (n <= 0) break;
                read += n;
            }
            if (read <= 0) return false;
            ct.ThrowIfCancellationRequested();
            var line = 0;
            var lineStart = -1L;
            var cursor = 0;
            var newAnchors = new List<Anchor>();
            lock (_lock) line = _scanLine;
            while (cursor < read)
            {
                var nl = Array.IndexOf(chunk, (byte)'\n', cursor, read - cursor);
                if (nl < 0) break;
                line++;
                var next = from + nl + 1;
                lineStart = next;
                if (line % GrokTranscriptLog.IndexStride == 0)
                    newAnchors.Add(new Anchor(line, next, 0));
                cursor = nl + 1;
            }
            lock (_lock)
            {
                foreach (var anchor in newAnchors)
                    _anchors.Add(anchor with { Seq = _nextSeq++ });
                _scanLine = line;
                _scanCursor = from + read;
                if (lineStart >= 0) _scanOffset = lineStart;
            }
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    /// <summary>把新增锚点追加到 sidecar，并原地改写定宽头（行对齐长度 / 行号 / 序号）。</summary>
    private void FlushLocked()
    {
        if (!_persist) return;
        Anchor[] pending;
        long scanOffset;
        int scanLine;
        int nextSeq;
        lock (_lock)
        {
            if (_flushed >= _anchors.Count) return;
            // 第一条锚点 (0,0) 是隐含的，不写进 sidecar。
            var start = Math.Max(1, _flushed);
            if (start >= _anchors.Count) { _flushed = _anchors.Count; return; }
            pending = _anchors.Skip(start).ToArray();
            scanOffset = _scanOffset;
            scanLine = _scanLine;
            nextSeq = _nextSeq;
        }
        try
        {
            var text = new StringBuilder();
            foreach (var anchor in pending)
                text.Append(anchor.Line).Append(',').Append(anchor.Offset).Append(',')
                    .Append(anchor.Seq).Append('\n');
            var body = Encoding.ASCII.GetBytes(text.ToString());
            uint nextState;
            uint nextCrc;
            lock (_lock)
            {
                nextState = Crc32Update(_crcState, body);
                nextCrc = Crc32Final(nextState);
            }
            using var stream = new System.IO.FileStream(_sidecar, System.IO.FileMode.OpenOrCreate,
                System.IO.FileAccess.ReadWrite, System.IO.FileShare.ReadWrite);
            var header = Encoding.ASCII.GetBytes(Header(scanOffset, scanLine, nextSeq, nextCrc));
            stream.Seek(0, System.IO.SeekOrigin.Begin);
            stream.Write(header);
            stream.Seek(0, System.IO.SeekOrigin.End);
            stream.Write(body);
            // v2 头 + 追加锚点：落盘刷盘，崩溃后由 CRC / 锚点校验触发重建。
            stream.Flush(flushToDisk: true);
            lock (_lock)
            {
                _crcState = nextState;
                _flushed = _anchors.Count;
            }
        }
        catch (Exception)
        {
            // 目录被收回 / 只读：本次起退化为内存索引，历史读取不受影响。
            lock (_lock) _persist = false;
        }
    }

    private static string Header(long offset, int lines, int nextSeq, uint crc) =>
        $"coax-idx 2 len={offset:D20} lines={lines:D10} seq={nextSeq:D10} crc={crc:x8}\n";

    /// <summary>读 sidecar；缺失 / 格式不符 / 源文件被截断时从头重建（内存索引，尽量落盘）。</summary>
    private void LoadLocked()
    {
        _loaded = true;
        try
        {
            var sourceLength = _lengthProbe.Length;
            if (System.IO.File.Exists(_sidecar))
            {
                var lines = System.IO.File.ReadAllLines(_sidecar);
                if (lines.Length > 0 &&
                    (lines[0].StartsWith("coax-idx 1 ", StringComparison.Ordinal) ||
                     lines[0].StartsWith("coax-idx 2 ", StringComparison.Ordinal)))
                {
                    var isV1 = lines[0].StartsWith("coax-idx 1 ", StringComparison.Ordinal);
                    var header = ParseHeader(lines[0]);
                    var anchors = new List<Anchor>(lines.Length);
                    var ok = header is { } h && h.Offset <= sourceLength;
                    var bodyText = new StringBuilder();
                    uint bodyState = Crc32Seed;
                    if (ok)
                    {
                        for (var i = 1; i < lines.Length; i++)
                        {
                            var parts = lines[i].Split(',');
                            if (parts.Length != 3) { ok = false; break; }
                            if (!int.TryParse(parts[0], out var lineNo) ||
                                !long.TryParse(parts[1], out var offset) ||
                                !int.TryParse(parts[2], out var seq))
                            { ok = false; break; }
                            anchors.Add(new Anchor(lineNo, offset, seq));
                            bodyText.Append(lines[i]).Append('\n');
                        }
                        if (ok)
                        {
                            bodyState = Crc32Update(Crc32Seed, Encoding.ASCII.GetBytes(bodyText.ToString()));
                            // v2 头带锚点主体 CRC32：不匹配视为损坏并重建；v1 头兼容（按锚点校验）。
                            if (header!.Value.Crc is { } expected && Crc32Final(bodyState) != expected) ok = false;
                        }
                        // 锚点单调、序号递增、每一条都落在真实行首，且不越过 header 的扫描位置。
                        if (ok && !ValidateAnchors(anchors,
                                (header!.Value.Offset, header.Value.Lines, header.Value.NextSeq), sourceLength)) ok = false;
                    }
                    if (ok && header is { } parsed)
                    {
                        _anchors.Clear();
                        _anchors.Add(new Anchor(0, 0, 0));
                        foreach (var anchor in anchors)
                            if (anchor.Offset > 0) _anchors.Add(anchor);
                        _scanOffset = parsed.Offset;
                        _scanCursor = parsed.Offset;
                        _scanLine = parsed.Lines;
                        _nextSeq = Math.Max(parsed.NextSeq, _anchors[^1].Seq + 1);
                        _flushed = _anchors.Count;
                        _crcState = bodyState;
                        _persist = TryPersist();
                        if (_persist && isV1)
                        {
                            // v1 → v2 升级：新头比旧头宽，整份原子重写（旧头后紧跟锚点主体）。
                            try
                            {
                                var head = Encoding.ASCII.GetBytes(
                                    Header(parsed.Offset, parsed.Lines, parsed.NextSeq, Crc32Final(bodyState)));
                                var body = Encoding.ASCII.GetBytes(bodyText.ToString());
                                var combined = new byte[head.Length + body.Length];
                                head.CopyTo(combined, 0);
                                body.CopyTo(combined, head.Length);
                                AtomicFile.WriteAllBytes(_sidecar, combined);
                            }
                            catch (Exception)
                            {
                                _persist = false;
                            }
                        }
                        return;
                    }
                }
            }
        }
        catch (Exception)
        {
            // sidecar 坏掉：按没有索引处理，下面重建（内存）。
        }
        _anchors.Clear();
        _anchors.Add(new Anchor(0, 0, 0));
        _scanOffset = 0;
        _scanCursor = 0;
        _scanLine = 0;
        _flushed = 1;
        _nextSeq = 1;
        _crcState = Crc32Seed;
        _persist = TryPersist();
        if (_persist)
        {
            try
            {
                AtomicFile.WriteAllBytes(_sidecar, Encoding.ASCII.GetBytes(Header(0, 0, 1, 0)));
            }
            catch (Exception) { _persist = false; }
        }
    }

    /// <summary>
    /// sidecar 锚点校验：行号 / 偏移 / 序号严格递增，偏移不越过 header，且每条锚点前一字节确实是换行。
    /// 源文件被替换成等长的另一份内容时，旧锚点会在这里失效并从源重建。
    /// </summary>
    private bool ValidateAnchors(List<Anchor> anchors, (long Offset, int Lines, int NextSeq) header, long sourceLength)
    {
        if (header.Offset > sourceLength) return false;
        var previous = new Anchor(0, 0, 0);
        try
        {
            using var handle = System.IO.File.OpenHandle(_source, System.IO.FileMode.Open,
                System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite);
            foreach (var anchor in anchors)
            {
                if (anchor.Line <= previous.Line || anchor.Offset <= previous.Offset) return false;
                if (anchor.Seq <= previous.Seq || anchor.Seq >= header.NextSeq) return false;
                if (anchor.Line % GrokTranscriptLog.IndexStride != 0) return false;
                if (anchor.Offset <= 0 || anchor.Offset > header.Offset) return false;
                if (anchor.Line > header.Lines) return false;
                var byteAt = new byte[1];
                if (System.IO.RandomAccess.Read(handle, byteAt, anchor.Offset - 1) != 1) return false;
                if (byteAt[0] != (byte)'\n') return false;
                previous = anchor;
            }
            if (header.Offset > 0)
            {
                var byteAt = new byte[1];
                if (System.IO.RandomAccess.Read(handle, byteAt, header.Offset - 1) != 1) return false;
                if (byteAt[0] != (byte)'\n') return false;
            }
        }
        catch (Exception)
        {
            return false;
        }
        return true;
    }

    /// <summary>测试 / 诊断：当前锚点快照 (lineNo, byteOffset)。</summary>
    public IReadOnlyList<(int Line, long Offset)> AnchorSnapshot()
    {
        lock (_lock) return _anchors.Select(a => (a.Line, a.Offset)).ToList();
    }

    /// <summary>测试 / 诊断：索引已扫完的完整行数。</summary>
    public int LinesScanned
    {
        get { lock (_lock) return _scanLine; }
    }

    /// <summary>测试 / 诊断：sidecar 是否可写。</summary>
    public bool Persisted
    {
        get { lock (_lock) return _persist; }
    }

    /// <summary>目录可写才落 sidecar；不可写时静默退化为内存索引。</summary>
    private bool TryPersist()
    {
        try
        {
            using var probe = new System.IO.FileStream(_sidecar, System.IO.FileMode.OpenOrCreate,
                System.IO.FileAccess.ReadWrite, System.IO.FileShare.ReadWrite);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static (long Offset, int Lines, int NextSeq, uint? Crc)? ParseHeader(string line)
    {
        // 定宽头：v1 = coax-idx 1 len=<20> lines=<10> seq=<10>；v2 追加 crc=<8 hex>。
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 5 || parts[0] != "coax-idx") return null;
        int version;
        if (parts[1] == "1") version = 1;
        else if (parts[1] == "2") version = 2;
        else return null;
        var offset = 0L;
        var lines = 0;
        var seq = 1;
        uint crc = 0;
        var hasCrc = false;
        foreach (var part in parts)
        {
            if (!part.Contains('=')) continue;
            var kv = part.Split('=', 2);
            if (kv.Length != 2) continue;
            switch (kv[0])
            {
                case "len": if (!long.TryParse(kv[1], out offset)) return null; break;
                case "lines": if (!int.TryParse(kv[1], out lines)) return null; break;
                case "seq": if (!int.TryParse(kv[1], out seq)) return null; break;
                case "crc":
                    if (!uint.TryParse(kv[1], System.Globalization.NumberStyles.HexNumber,
                            System.Globalization.CultureInfo.InvariantCulture, out crc)) return null;
                    hasCrc = true;
                    break;
            }
        }
        if (version == 2 && !hasCrc) return null;
        return (offset, lines, seq, version == 2 ? crc : null);
    }

    private const uint Crc32Seed = 0xFFFFFFFFu;
    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            var value = i;
            for (var bit = 0; bit < 8; bit++)
                value = (value & 1) != 0 ? 0xEDB88320u ^ (value >> 1) : value >> 1;
            table[i] = value;
        }
        return table;
    }

    private static uint Crc32Update(uint state, ReadOnlySpan<byte> bytes)
    {
        foreach (var b in bytes) state = Crc32Table[(state ^ b) & 0xFF] ^ (state >> 8);
        return state;
    }

    private static uint Crc32Final(uint state) => state ^ 0xFFFFFFFFu;
}

/// <summary>
/// 源文件长度探针：复用单个 <see cref="FileInfo"/> 并在每次读取前刷新，
/// 既避免重复分配，又保留外部追加随读随取与文件被删抛错的语义。
/// </summary>
internal sealed class TranscriptFileProbe
{
    private readonly FileInfo _info;
    private readonly object _lock = new();

    public TranscriptFileProbe(string path) => _info = new FileInfo(path);

    public long Length
    {
        get
        {
            lock (_lock)
            {
                _info.Refresh();
                return _info.Length;
            }
        }
    }
}
