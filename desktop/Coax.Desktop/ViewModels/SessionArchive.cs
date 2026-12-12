using System.Text;
using System.Text.Json;
using Coax.Acp;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// 会话裁剪档案的磁盘投影（2026-12-08 内存对照 P2 / P4 / §4-2）。
/// <para>
/// 被行预算裁掉的行按 NDJSON 追加到磁盘，内存里只留段索引（路径、行数、字符数），
/// 「显示更早」从已封口的段尾部按页异步读回。档案因此不再占用托管堆里的 150 万字符预算。
/// </para>
/// <para>
/// 写入是异步写链：<see cref="Append"/> 只做引用入链，序列化与落盘在后台串行执行；
/// 回读前先封口当前段并等待写链，读的因此都是不再追加的文件，UI 线程不为裁剪付序列化代价。
/// </para>
/// </summary>
public sealed class SessionArchive : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    // 序列化走 RowSnapshotJsonContext（源生成），属性名保持原样：这是本进程内部格式，
    // 改名会牵动探针与单测；AOT / trim 下也不走反射。

    private readonly string _root;
    private readonly object _lock = new();
    private readonly List<Segment> _segments = [];
    private readonly List<(string Path, RowSnapshot Snapshot)> _pendingWrites = [];
    /// <summary>取出时的段集合：归还页按它定位插回位置，避免排到等待期间新归档的行之后。</summary>
    private readonly List<Segment> _takeSegments = [];
    /// <summary>上一次归还页的落点：连续归还（逐行 / 分批）按它保持顺序。</summary>
    private Segment? _restoreAnchor;
    private long _pendingChars;
    private int _backpressureWaits;
    private int _readFailures;
    private Task _writeTail = Task.CompletedTask;
    private FileStream? _writerStream;
    private string? _writerPath;
    private int _count;
    private long _chars;
    private int _segmentCount;
    private int _nextSegmentIndex;
    private int _generation;
    private bool _writeScheduled;
    private bool _reading;
    private bool _disposed;

    public SessionArchive(string? root = null)
    {
        _root = root ?? Path.Combine(
            Path.GetTempPath(), "coax", "session-archive", Guid.NewGuid().ToString("N"));
    }

    /// <summary>
    /// 启动时清理上次进程遗留的档案目录。只删一天前的目录：单实例下不会碰到当前会话，
    /// 崩溃遗留的文件也不会永久堆在临时目录里。
    /// </summary>
    public static void SweepStale(TimeSpan? olderThan = null)
    {
        var root = Path.Combine(Path.GetTempPath(), "coax", "session-archive");
        if (!Directory.Exists(root)) return;
        var cutoff = DateTime.UtcNow - (olderThan ?? TimeSpan.FromHours(24));
        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            try
            {
                if (Directory.GetLastWriteTimeUtc(directory) >= cutoff) continue;
                Directory.Delete(directory, recursive: true);
            }
            catch (Exception) { /* 被占用 / 无权限：留到下次启动 */ }
        }
    }

    /// <summary>档案里可回看的行数（「显示更早」的剩余量）。</summary>
    public int Count => Volatile.Read(ref _count);

    /// <summary>档案正文总量（字符，用于预算与诊断）。</summary>
    public long Chars => Interlocked.Read(ref _chars);

    /// <summary>诊断：已落成的段数（不含写缓冲）。</summary>
    public int SegmentCount => Volatile.Read(ref _segmentCount);

    /// <summary>
    /// 追加一条被裁掉的行：只入写链，序列化与落盘都在后台。
    /// 写链积压到上限时异步等它排空（回压），慢盘只让后台任务多等一会儿，历史不丢。
    /// </summary>
    public async Task AppendAsync(RowSnapshot snapshot)
    {
        snapshot = AdoptOutput(snapshot);
        while (true)
        {
            Task wait;
            lock (_lock)
            {
                if (_disposed) return;
                if (!PendingOverflowLocked())
                {
                    AppendLocked(snapshot);
                    TrimLocked();
                    return;
                }
                wait = _writeTail;
                _backpressureWaits++;
            }
            try { await wait.ConfigureAwait(false); }
            catch (Exception) { /* 写链各步自己兜底；排空后重试 */ }
        }
    }

    private bool PendingOverflowLocked() =>
        _pendingWrites.Count >= Coax.Acp.SessionMemoryBudget.ArchivePendingRows ||
        _pendingChars >= Coax.Acp.SessionMemoryBudget.ArchivePendingChars;

    /// <summary>批量归档的一项：追加到尾部，或按原位置归还（复活页再被裁）。</summary>
    public readonly record struct ArchiveBatchItem(RowSnapshot Snapshot, bool Restore);

    private Task _batchTail = Task.CompletedTask;

    /// <summary>
    /// 批量归档入口：UI 线程只交付快照，序列化、正文所有权移交与落盘都在后台按提交顺序执行。
    /// 慢盘背压（<see cref="Append"/> 里的等待）也因此不再挂在 UI 线程上。
    /// </summary>
    public void ApplyBatch(IReadOnlyList<ArchiveBatchItem> items)
    {
        if (items.Count == 0) return;
        lock (_lock)
        {
            if (_disposed)
            {
                foreach (var item in items)
                    if (item.Snapshot.OutputPath is { Length: > 0 } output) TryDelete(output);
                return;
            }
            var previous = _batchTail;
            _batchTail = Task.Run(async () =>
            {
                try { await previous.ConfigureAwait(false); } catch (Exception) { /* 上一批已兜底 */ }
                await ApplyBatchCoreAsync(items).ConfigureAwait(false);
            });
        }
    }

    private async Task ApplyBatchCoreAsync(IReadOnlyList<ArchiveBatchItem> items)
    {
        foreach (var item in items)
        {
            if (item.Restore) RestoreTail([item.Snapshot]);
            else await AppendAsync(item.Snapshot).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 工具正文全文的文件移进档案目录：归档后由本档案负责删除，
    /// 行对象 Dispose 时不再删（所有权已经转移）。
    /// </summary>
    private RowSnapshot AdoptOutput(RowSnapshot snapshot)
    {
        if (string.IsNullOrEmpty(snapshot.OutputPath)) return snapshot;
        var target = Path.Combine(_root, "out-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            Directory.CreateDirectory(_root);
            File.Move(snapshot.OutputPath, target);
            return snapshot with { OutputPath = target };
        }
        catch (Exception)
        {
            // 文件仍在写 / 已被删除：保留原路径，段淘汰时按原路径删除。
            return snapshot;
        }
    }

    /// <summary>
    /// 把已经读出、但没插回会话的一页归还档案（「显示更早」等待期间切换了会话）。
    /// 归还页排在「取出时仍存在的最后一段」之后、等待期间新归档的行之前：
    /// 期间后台会话继续归档的是更新行，直接追加到末尾会把旧页排到它们之后。
    /// </summary>
    public void RestoreTail(IReadOnlyList<RowSnapshot> snapshots)
    {
        if (snapshots.Count == 0) return;
        var adopted = new List<RowSnapshot>(snapshots.Count);
        foreach (var snapshot in snapshots) adopted.Add(AdoptOutput(snapshot));
        lock (_lock)
        {
            if (_disposed) return;

            // 插到「取出时的最后一段 / 上次归还的落点」之后：连续归还按调用顺序排列，
            // 也不会排到等待期间新归档的行之后。
            var insertAt = 0;
            for (var i = 0; i < _segments.Count; i++)
                if (_takeSegments.Contains(_segments[i]) ||
                    ReferenceEquals(_segments[i], _restoreAnchor))
                    insertAt = i + 1;

            var segment = new Segment(NextSegmentPathLocked());
            foreach (var snapshot in adopted)
            {
                segment.Rows++;
                segment.Chars += snapshot.Chars;
                if (snapshot.OutputPath is { Length: > 0 } output) segment.Outputs.Add(output);
                _count++;
                _chars += snapshot.Chars;
            }
            _segments.Insert(Math.Min(insertAt, _segments.Count), segment);
            _restoreAnchor = segment;
            _segmentCount = _segments.Count;
            var path = segment.Path;
            _writeTail = _writeTail.ContinueWith(
                _ => WriteSnapshots(path, adopted), CancellationToken.None,
                TaskContinuationOptions.None, TaskScheduler.Default);
            TrimLocked();
        }
    }

    /// <summary>追加一条并挂进写链。调用方持锁，且已确认写链没有越过积压上限。</summary>
    private void AppendLocked(RowSnapshot snapshot)
    {
        var segment = EnsureSegmentLocked();
        segment.Rows++;
        segment.Chars += snapshot.Chars;
        if (snapshot.OutputPath is { Length: > 0 } output) segment.Outputs.Add(output);
        _count++;
        _chars += snapshot.Chars;
        ScheduleWriteLocked(segment.Path, snapshot);
    }

    /// <summary>
    /// 从最新一端取一页（最多 <paramref name="count"/> 行），返回按到达顺序（旧 → 新）。
    /// 读走的行为从档案中移除：整段读完删文件，部分读完重写剩余前缀。
    /// </summary>
    public async Task<IReadOnlyList<RowSnapshot>> TakeTailAsync(int count, CancellationToken ct = default)
    {
        if (count <= 0) return [];

        // 先让已排队的批量归档落地：它们会继续向 _writeTail 追加，封口前必须等完。
        Task pendingBatch;
        lock (_lock) pendingBatch = _batchTail;
        try { await pendingBatch.ConfigureAwait(false); } catch (Exception) { /* 批任务自兜底 */ }

        List<Segment> sealedSegments;
        Task writes;
        int generation;
        lock (_lock)
        {
            if (_disposed || _count == 0 || _segments.Count == 0) return [];
            if (_reading) return [];

            // 记下取出时的段集合：归还页要插到这些段的末尾、等待期间新段之前。
            // 末尾的空段是「下一次追加的落点」，等待期间的新归档会写进它，
            // 不能当成取出时的锚点，否则归还页会被排到这些新行之后。
            _takeSegments.Clear();
            _takeSegments.AddRange(_segments);
            if (_segments.Count > 0 && _segments[^1].Rows == 0)
                _takeSegments.RemoveAt(_takeSegments.Count - 1);
            // 新的一页开始：上一次归还的落点不再作为插入锚点。
            _restoreAnchor = null;

            // 封口：新行进新段，旧段不再追加。已经在链上的写入各自带路径，不受影响。
            if (_segments[^1].Rows > 0)
            {
                _segments.Add(new Segment(NextSegmentPathLocked()));
                _segmentCount = _segments.Count;
            }
            // 关掉写流并等所有已排队的写入落盘，随后读到的都是稳定文件。
            var close = _writeTail.ContinueWith(
                _ => CloseWriter(), CancellationToken.None,
                TaskContinuationOptions.None, TaskScheduler.Default);
            _writeTail = close;
            writes = close;
            generation = _generation;
            _reading = true;
            sealedSegments = _segments.GetRange(0, _segments.Count - 1);
        }

        try
        {
            try { await writes.ConfigureAwait(false); }
            catch (Exception) { /* 写链已兜底 */ }

            int remaining;
            lock (_lock) remaining = Math.Min(count, _count);
            var pages = new List<List<RowSnapshot>>();
            var mutations = new List<(Segment Segment, string[]? Keep, int Rows, long Chars,
                List<string>? KeepOutputs)>();
            var consumedRows = 0;
            long consumedChars = 0;

            // 从最新段往回读；pages 的顺序因此是「新 → 旧」，最后反转拼回「旧 → 新」。
            for (var i = sealedSegments.Count - 1; i >= 0 && remaining > 0; i--)
            {
                var segment = sealedSegments[i];
                string[] lines;
                try { lines = await File.ReadAllLinesAsync(segment.Path, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { throw; }
                catch (Exception)
                {
                    // 读失败（占用 / 瞬时 IO）：这一段先不消费，留着下次再读。
                    // 把异常当空文件会让整段计数被扣掉并删文件，等于永久丢历史。
                    Interlocked.Increment(ref _readFailures);
                    continue;
                }

                var take = Math.Min(remaining, lines.Length);
                var keep = lines.Length - take;
                var page = new List<RowSnapshot>(take);
                long keepChars = 0;
                var keepOutputs = new List<string>();
                for (var j = 0; j < keep; j++)
                    if (TryParse(lines[j], out var kept))
                    {
                        keepChars += kept.Chars;
                        if (kept.OutputPath is { Length: > 0 } keptOutput) keepOutputs.Add(keptOutput);
                    }
                for (var j = keep; j < lines.Length; j++)
                    if (TryParse(lines[j], out var snapshot)) page.Add(snapshot);

                pages.Add(page);
                if (keep == 0)
                {
                    mutations.Add((segment, null, segment.Rows, segment.Chars, null));
                    consumedRows += segment.Rows;
                    consumedChars += segment.Chars;
                }
                else
                {
                    var kept = new string[keep];
                    Array.Copy(lines, kept, keep);
                    // 未读走的是前缀：剩余行数是「原行数 - 本次取走」，不是「原行数 - 保留行数」。
                    // 后者会把段元数据写成实际取走的条数，下一次整段读完时计数就少扣了。
                    // 字符同理：keptChars 就是保留前缀的字符合计，消耗量是「总字符 - 保留字符」。
                    var keptRows = Math.Max(0, segment.Rows - take);
                    var keptChars = Math.Min(keepChars, segment.Chars);
                    mutations.Add((segment, kept, keptRows, keptChars, keepOutputs));
                    consumedRows += segment.Rows - keptRows;
                    consumedChars += segment.Chars - keptChars;
                }
                remaining -= take;
            }

            lock (_lock)
            {
                if (generation != _generation)
                {
                    // 读盘期间档案被清空 / 重载：这一页已经离开旧档案，直接丢弃。
                    return [];
                }

                _count = Math.Max(0, _count - consumedRows);
                _chars = Math.Max(0, _chars - consumedChars);
                foreach (var (segment, keep, rows, chars, keepOutputs) in mutations)
                {
                    segment.Rows = rows;
                    segment.Chars = chars;
                    if (keep is null)
                    {
                        _segments.Remove(segment);
                        // 整段被读走：全文文件的所有权随行转给恢复出来的 ToolRow，
                        // 这里只删 NDJSON 段文件。
                        segment.Outputs.Clear();
                        ChainDeleteLocked(segment.Path);
                        continue;
                    }
                    segment.Outputs.Clear();
                    if (keepOutputs is { Count: > 0 }) segment.Outputs.AddRange(keepOutputs);
                    if (keep.Length == 0) continue;
                    var path = segment.Path;
                    var lines = keep;
                    _writeTail = _writeTail.ContinueWith(
                        _ => WriteLines(path, lines), CancellationToken.None,
                        TaskContinuationOptions.None, TaskScheduler.Default);
                }
                _segmentCount = _segments.Count;
                _reading = false;
                TrimLocked();
            }

            var result = new List<RowSnapshot>(pages.Sum(p => p.Count));
            for (var i = pages.Count - 1; i >= 0; i--) result.AddRange(pages[i]);
            return result;
        }
        finally
        {
            lock (_lock) _reading = false;
        }
    }

    /// <summary>重置档案（会话重新载入时调用）：删掉段文件，对象仍可继续追加。</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _generation++;
            foreach (var segment in _segments)
            {
                ChainDeleteLocked(segment.Path);
                foreach (var output in segment.Outputs) ChainDeleteLocked(output);
            }
            _segments.Clear();
            _takeSegments.Clear();
            _restoreAnchor = null;
            _pendingWrites.Clear();
            _pendingChars = 0;
            _count = 0;
            _chars = 0;
            _segmentCount = 0;
        }
    }

    /// <summary>测试 / 诊断：等当前写链（批量提交 + 落盘）排空。</summary>
    internal async Task WhenSettledAsync()
    {
        Task batch;
        lock (_lock) batch = _batchTail;
        try { await batch.ConfigureAwait(false); } catch (Exception) { /* 写链各步自己兜底 */ }
        Task write;
        lock (_lock) write = _writeTail;
        try { await write.ConfigureAwait(false); } catch (Exception) { }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _generation++;
            foreach (var segment in _segments)
            {
                ChainDeleteLocked(segment.Path);
                foreach (var output in segment.Outputs) ChainDeleteLocked(output);
            }
            _segments.Clear();
            _takeSegments.Clear();
            _restoreAnchor = null;
            _pendingWrites.Clear();
            _pendingChars = 0;
            _count = 0;
            _chars = 0;
            _segmentCount = 0;
            var root = _root;
            _writeTail = _writeTail.ContinueWith(_ =>
            {
                CloseWriter();
                try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
                catch (Exception) { /* 残留目录在临时目录，不致命 */ }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
    }

    /// <summary>当前（可追加）段；满了就封口并新建一段。只能从锁内调用。</summary>
    private Segment EnsureSegmentLocked()
    {
        if (_segments.Count > 0)
        {
            var current = _segments[^1];
            if (current.Rows < Coax.Acp.SessionMemoryBudget.ArchiveSegmentRows &&
                current.Chars < Coax.Acp.SessionMemoryBudget.ArchiveSegmentChars)
                return current;
        }
        var next = new Segment(NextSegmentPathLocked());
        _segments.Add(next);
        _segmentCount = _segments.Count;
        return next;
    }

    /// <summary>
    /// 新段文件名用单调递增序号。此前按 <see cref="_segments"/> 的当前条数取名，
    /// 淘汰旧段后条数下降，新段会和仍在使用的段重名，导致重复读取与误删。
    /// 序号只增不减；<see cref="Clear"/> 之后继续递增，避免与被删文件抢同一路径。
    /// </summary>
    private string NextSegmentPathLocked() =>
        Path.Combine(_root, $"seg-{_nextSegmentIndex++:D4}.ndjson");

    /// <summary>
    /// 写入按批合并：同一批里的快照在一个后台任务里连续落盘，不为每条追加都挂一个任务。
    /// 慢盘或连续更新时，链上最多只有一批待写项，不会逐条积压。
    /// </summary>
    private void ScheduleWriteLocked(string path, RowSnapshot snapshot)
    {
        _pendingWrites.Add((path, snapshot));
        _pendingChars += snapshot.Chars;
        if (_writeScheduled) return;
        _writeScheduled = true;
        _writeTail = _writeTail.ContinueWith(
            _ => FlushWrites(), CancellationToken.None,
            TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private void FlushWrites()
    {
        while (true)
        {
            (string Path, RowSnapshot Snapshot)[] batch;
            lock (_lock)
            {
                if (_pendingWrites.Count == 0)
                {
                    _writeScheduled = false;
                    return;
                }
                batch = _pendingWrites.ToArray();
                _pendingWrites.Clear();
                _pendingChars = 0;
            }
            foreach (var (path, snapshot) in batch) WriteSnapshot(path, snapshot);
        }
    }

    /// <summary>删除排在写链之后：同一段的写一定先于删除，写流也先关掉。</summary>
    private void ChainDeleteLocked(string path)
    {
        _writeTail = _writeTail.ContinueWith(_ =>
        {
            if (string.Equals(_writerPath, path, StringComparison.OrdinalIgnoreCase)) CloseWriter();
            TryDelete(path);
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private void TrimLocked()
    {
        // 回读进行中不动段文件；当前（最新）段也可能还有未刷出的行。
        if (_reading) return;
        while (_segments.Count > 1 &&
               (_count > Coax.Acp.SessionMemoryBudget.ArchiveRows ||
                (_chars > Coax.Acp.SessionMemoryBudget.ArchiveChars && _count > 0)))
        {
            var oldest = _segments[0];
            _segments.RemoveAt(0);
            _count = Math.Max(0, _count - oldest.Rows);
            _chars = Math.Max(0, _chars - oldest.Chars);
            ChainDeleteLocked(oldest.Path);
            foreach (var output in oldest.Outputs) ChainDeleteLocked(output);
            oldest.Outputs.Clear();
        }
        _segmentCount = _segments.Count;
    }

    /// <summary>写链上的一次序列化 + 追加；同一时刻只有一个任务在写，不需要额外加锁。</summary>
    private void WriteSnapshot(string path, RowSnapshot snapshot)
    {
        try
        {
            if (WriteDelayForTest > TimeSpan.Zero) Thread.Sleep(WriteDelayForTest);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, RowSnapshotJsonContext.Default.RowSnapshot);
            var stream = EnsureWriter(path);
            stream.Write(bytes);
            stream.WriteByte((byte)'\n');
            if (stream.Length >= 64 * 1024) stream.Flush();
        }
        catch (Exception)
        {
            // 落盘失败时丢掉这一条：裁剪本身不能因此中断，可回看历史少一段。
        }
    }

    /// <summary>归还页整段重写成独立段文件：不经过待写列表，页大小本身有界。</summary>
    private void WriteSnapshots(string path, IReadOnlyList<RowSnapshot> snapshots)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
            foreach (var snapshot in snapshots)
            {
                if (WriteDelayForTest > TimeSpan.Zero) Thread.Sleep(WriteDelayForTest);
                JsonSerializer.Serialize(stream, snapshot, RowSnapshotJsonContext.Default.RowSnapshot);
                stream.WriteByte((byte)'\n');
            }
        }
        catch (Exception) { /* 重写失败：下次整段读回时仍按原文件消费，计数已扣 */ }
    }

    /// <summary>探针：模拟慢盘，验证待写列表在持续追加时仍有界。</summary>
    internal TimeSpan WriteDelayForTest { get; set; }

    private FileStream EnsureWriter(string path)
    {
        if (_writerStream is not null &&
            string.Equals(_writerPath, path, StringComparison.OrdinalIgnoreCase))
            return _writerStream;

        CloseWriter();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _writerStream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        _writerPath = path;
        return _writerStream;
    }

    private void CloseWriter()
    {
        try { _writerStream?.Flush(); } catch (Exception) { /* 已关闭 */ }
        try { _writerStream?.Dispose(); } catch (Exception) { /* 已关闭 */ }
        _writerStream = null;
        _writerPath = null;
    }

    private static void WriteLines(string path, string[] lines)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllLines(path, lines, Utf8NoBom);
        }
        catch (Exception) { /* 重写失败：下次整段读回时仍按原文件消费，计数已扣 */ }
    }

    private static bool TryParse(string line, out RowSnapshot snapshot)
    {
        snapshot = null!;
        if (string.IsNullOrWhiteSpace(line)) return false;
        try
        {
            var parsed = JsonSerializer.Deserialize(line, RowSnapshotJsonContext.Default.RowSnapshot);
            if (parsed is null) return false;
            snapshot = parsed;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception) { /* 文件被占用：临时目录里的残留，不致命 */ }
    }

    private sealed class Segment(string path)
    {
        public string Path { get; } = path;
        public int Rows { get; set; }
        public long Chars { get; set; }
        /// <summary>本段引用的工具正文全文文件：段被淘汰 / 清空时一起删除。</summary>
        public List<string> Outputs { get; } = [];
    }

    /// <summary>探针：当前待写快照条数 / 字符量与回压等待次数。</summary>
    internal (int Rows, long Chars, int Waits) PendingForTest()
    {
        lock (_lock) return (_pendingWrites.Count, _pendingChars, _backpressureWaits);
    }

    /// <summary>探针：段文件路径（按归档顺序），用于模拟读失败。</summary>
    internal IReadOnlyList<string> SegmentPathsForTest()
    {
        lock (_lock) return _segments.Select(s => s.Path).ToList();
    }

    /// <summary>探针：读失败被跳过的次数（这些段没有被消费）。</summary>
    internal int ReadFailuresForTest => Volatile.Read(ref _readFailures);

    /// <summary>探针：段元数据与实际文件行数；两者偏离说明写链或淘汰有缺陷。</summary>
    internal string DiagnoseForTest()
    {
        lock (_lock)
        {
            var parts = _segments.Select((s, i) =>
            {
                var lines = -1;
                try { lines = File.Exists(s.Path) ? File.ReadAllLines(s.Path).Length : 0; }
                catch (Exception) { /* 未落盘 / 已删除 */ }
                return $"{i}:{Path.GetFileName(s.Path)}=rows{s.Rows}/lines{lines}";
            });
            return $"count={_count} chars={_chars} segs={_segments.Count} pending={_pendingWrites.Count} " +
                   $"pendingChars={_pendingChars} waits={_backpressureWaits} " +
                   $"readFailures={_readFailures} " +
                   string.Join(" ", parts);
        }
    }
}
