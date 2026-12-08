using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Coax.Acp;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// 会话历史的持久投影（2026-12-08 内存对照 P2：磁盘历史可读回，替代 session/load 重放）。
/// <para>
/// 每行以 NDJSON 追加到 <c>%LOCALAPPDATA%\Coax\session-journal\&lt;会话键&gt;\</c>；
/// 同一条到达序号可以出现多次（流式正文在回合收尾时会补一份快照），读取按 Seq 保留最后一份。
/// 索引（段文件 / 行数 / 字符数）写在 <c>journal.json</c>，进程重启后先读索引，索引缺失再扫文件重建。
/// </para>
/// <para>
/// 与 <see cref="SessionArchive"/> 的分工：档案只放当前进程内被裁掉的行、读走即删；
/// 日志是跨重启的完整投影，「显示更早」在档案为空时改读日志，页不会被消费。
/// 段数 / 字符数有上限，超出从最旧段开始删；目录本身按 30 天 + 总容量清理。
/// </para>
/// </summary>
public sealed class SessionJournal : IDisposable
{
    private const string ManifestName = "journal.json";
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = null,
        WriteIndented = false,
    };

    private readonly string _root;
    private readonly object _lock = new();
    private readonly List<Segment> _segments = [];
    private readonly List<(string Path, RowSnapshot Snapshot)> _pending = [];
    private Task _writeTail = Task.CompletedTask;
    private FileStream? _writer;
    private string? _writerPath;
    private int _count;
    private long _chars;
    private int _nextSegment;
    private bool _writeScheduled;
    private bool _disposed;
    private bool _loading;

    private SessionJournal(string root)
    {
        _root = root;
    }

    /// <summary>打开（或新建）一条会话的持久日志；索引只读文件头，不把历史读进内存。</summary>
    public static SessionJournal Open(string key) => OpenAt(RootFor(key));

    /// <summary>指定目录打开（探针 / 单测用）。</summary>
    public static SessionJournal OpenAt(string root)
    {
        var journal = new SessionJournal(root);
        journal.Load();
        return journal;
    }

    /// <summary>会话键 → 目录。会话 id 做一次 SHA-256 截断，避免非法字符与超长路径。</summary>
    public static string RootFor(string key)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16].ToLowerInvariant();
        var safe = new string(key.Where(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_').Take(32).ToArray());
        if (safe.Length == 0) safe = "session";
        return Path.Combine(CoaxPaths.LocalAppData, "Coax", "session-journal", safe + "-" + hash);
    }

    /// <summary>日志里可回看的行数（含当前进程内的行）。</summary>
    public int Count => Volatile.Read(ref _count);

    public long Chars => Interlocked.Read(ref _chars);

    public string Root => _root;

    /// <summary>追加一条快照；同一 Seq 的后写快照在读取时覆盖前一份。</summary>
    public void Append(RowSnapshot snapshot)
    {
        lock (_lock)
        {
            if (_disposed || _loading) return;
            var segment = EnsureSegmentLocked(snapshot.Chars);
            segment.Rows++;
            segment.Chars += snapshot.Chars;
            _count++;
            _chars += snapshot.Chars;
            _pending.Add((segment.Path, snapshot));
            // 待写批次可能指向最旧段：等它落盘后再淘汰，避免写回一个已从索引删掉的文件。
            if (_pending.Count == 0 && (_count > Coax.Acp.SessionMemoryBudget.JournalRows ||
                _chars > Coax.Acp.SessionMemoryBudget.JournalChars)) TrimLocked();
            if (_writeScheduled) return;
            _writeScheduled = true;
            _writeTail = _writeTail.ContinueWith(_ => FlushWrites(),
                CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
    }

    /// <summary>等待写链落盘并关闭写流；回读前调用，保证读到的文件不再追加。</summary>
    public async Task FlushAsync()
    {
        Task tail;
        lock (_lock)
        {
            // 先把当前待写批次排进链，再等链尾。
            if (_pending.Count > 0)
            {
                if (!_writeScheduled)
                {
                    _writeScheduled = true;
                    _writeTail = _writeTail.ContinueWith(_ => FlushWrites(),
                        CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
                }
            }
            tail = _writeTail.ContinueWith(_ => CloseWriter(),
                CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            _writeTail = tail;
        }
        try { await tail.ConfigureAwait(false); }
        catch (Exception) { /* 写链已兜底 */ }
    }

    /// <summary>读最近 <paramref name="count"/> 条（按 Seq 去重、旧→新）。不消费日志。</summary>
    public Task<List<RowSnapshot>> ReadTailAsync(int count, CancellationToken ct = default) =>
        ReadBeforeAsync(int.MaxValue, count, ct);

    /// <summary>
    /// 读「到达序号 &lt; <paramref name="seqExclusive"/>」的最近 <paramref name="count"/> 条（旧→新）。
    /// 从最新段往前扫，凑够就去重收口；页不会被删除。
    /// </summary>
    public async Task<List<RowSnapshot>> ReadBeforeAsync(int seqExclusive, int count,
        CancellationToken ct = default)
    {
        if (count <= 0) return [];
        await FlushAsync().ConfigureAwait(false);

        List<Segment> segments;
        lock (_lock) segments = [.. _segments];

        // 同一 Seq 的快照按「最后写入」优先：从新到旧扫，先见到的就是最终版本。
        var bySeq = new Dictionary<int, RowSnapshot>();
        var order = new List<int>();
        for (var i = segments.Count - 1; i >= 0 && order.Count < count; i--)
        {
            string[] lines;
            try { lines = await File.ReadAllLinesAsync(segments[i].Path, ct).ConfigureAwait(false); }
            catch (Exception) { continue; }
            for (var j = lines.Length - 1; j >= 0 && order.Count < count; j--)
            {
                if (!TryParse(lines[j], out var snapshot)) continue;
                if (snapshot.Seq >= seqExclusive) continue;
                if (bySeq.ContainsKey(snapshot.Seq)) continue;
                bySeq[snapshot.Seq] = snapshot;
                order.Add(snapshot.Seq);
            }
        }
        var result = new List<RowSnapshot>(order.Count);
        for (var i = order.Count - 1; i >= 0; i--) result.Add(bySeq[order[i]]);
        return result;
    }

    /// <summary>用户显式删除这条会话：删掉整个目录。</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _pending.Clear();
            foreach (var segment in _segments) TryDelete(segment.Path);
            _segments.Clear();
            _count = 0;
            _chars = 0;
            _nextSegment = 0;
            TryDelete(Path.Combine(_root, ManifestName));
        }
    }

    public void Dispose()
    {
        Task tail;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            WriteManifestLocked();
            tail = _writeTail = _writeTail.ContinueWith(_ => CloseWriter(),
                CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
        try { tail.GetAwaiter().GetResult(); }
        catch (Exception) { /* 退出路径不阻塞 */ }
    }

    /// <summary>删除一条会话的磁盘历史（用户显式删除会话时）。</summary>
    public static void Delete(string key) => DeleteAt(RootFor(key));

    /// <summary>删除指定目录（探针 / 单测用）。</summary>
    public static void DeleteAt(string root)
    {
        try
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
        catch (Exception) { /* 下次启动 Sweep 兜底 */ }
    }

    /// <summary>启动清理：30 天前的目录删掉；总量超过 512 MiB 时按最后写入时间从旧到新删。</summary>
    public static void Sweep(TimeSpan? maxAge = null, long maxBytes = 512L * 1024 * 1024)
    {
        var root = Path.Combine(CoaxPaths.LocalAppData, "Coax", "session-journal");
        if (!Directory.Exists(root)) return;
        var cutoff = DateTime.UtcNow - (maxAge ?? TimeSpan.FromDays(30));
        var dirs = new List<(string Path, DateTime Last, long Bytes)>();
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            try
            {
                var last = Directory.GetLastWriteTimeUtc(dir);
                if (last < cutoff)
                {
                    Directory.Delete(dir, recursive: true);
                    continue;
                }
                var bytes = Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly)
                    .Sum(file => new FileInfo(file).Length);
                dirs.Add((dir, last, bytes));
            }
            catch (Exception) { /* 被占用 / 无权限：留到下次启动 */ }
        }
        var total = dirs.Sum(d => d.Bytes);
        foreach (var dir in dirs.OrderBy(d => d.Last))
        {
            if (total <= maxBytes) break;
            try
            {
                Directory.Delete(dir.Path, recursive: true);
                total -= dir.Bytes;
            }
            catch (Exception) { /* 同上 */ }
        }
    }

    // ───────────────────────────── 索引 ─────────────────────────────

    private void Load()
    {
        lock (_lock)
        {
            _loading = true;
            try
            {
                if (File.Exists(Path.Combine(_root, ManifestName)) && TryLoadManifestLocked()) return;
                RebuildIndexLocked();
            }
            finally { _loading = false; }
        }
    }

    private bool TryLoadManifestLocked()
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(_root, ManifestName)));
            var segments = new List<Segment>();
            foreach (var item in document.RootElement.GetProperty("segments").EnumerateArray())
            {
                var file = item.GetProperty("file").GetString();
                if (string.IsNullOrEmpty(file)) continue;
                var path = Path.Combine(_root, file);
                if (!File.Exists(path)) continue;
                segments.Add(new Segment(path)
                {
                    Rows = item.GetProperty("rows").GetInt32(),
                    Chars = item.GetProperty("chars").GetInt64(),
                });
            }
            _segments.AddRange(segments);
            _count = _segments.Sum(s => s.Rows);
            _chars = _segments.Sum(s => s.Chars);
            _nextSegment = document.RootElement.TryGetProperty("next", out var next)
                ? next.GetInt32() : _segments.Count;
            return _segments.Count > 0;
        }
        catch (Exception)
        {
            _segments.Clear();
            return false;
        }
    }

    private void RebuildIndexLocked()
    {
        _segments.Clear();
        _count = 0;
        _chars = 0;
        _nextSegment = 0;
        if (!Directory.Exists(_root)) return;
        foreach (var path in Directory.EnumerateFiles(_root, "seg-*.ndjson").OrderBy(p => p, StringComparer.Ordinal))
        {
            var rows = 0;
            long chars = 0;
            try
            {
                foreach (var line in File.ReadLines(path))
                    if (TryParse(line, out var snapshot))
                    {
                        rows++;
                        chars += snapshot.Chars;
                    }
            }
            catch (Exception) { continue; }
            _segments.Add(new Segment(path) { Rows = rows, Chars = chars });
            _count += rows;
            _chars += chars;
            var name = Path.GetFileNameWithoutExtension(path);
            if (name.StartsWith("seg-", StringComparison.Ordinal)
                && int.TryParse(name.AsSpan(4), out var index)) _nextSegment = Math.Max(_nextSegment, index + 1);
        }
    }

    private void WriteManifestLocked()
    {
        try
        {
            Directory.CreateDirectory(_root);
            var json = new StringBuilder("{\"next\":").Append(_nextSegment).Append(",\"segments\":[");
            for (var i = 0; i < _segments.Count; i++)
            {
                if (i > 0) json.Append(',');
                json.Append("{\"file\":\"").Append(Path.GetFileName(_segments[i].Path))
                    .Append("\",\"rows\":").Append(_segments[i].Rows)
                    .Append(",\"chars\":").Append(_segments[i].Chars).Append('}');
            }
            json.Append("]}");
            File.WriteAllText(Path.Combine(_root, ManifestName), json.ToString(), Utf8NoBom);
        }
        catch (Exception) { /* 索引只是加速；缺失时下次启动扫文件重建 */ }
    }

    // ───────────────────────────── 写链 ─────────────────────────────

    private Segment EnsureSegmentLocked(int chars)
    {
        if (_segments.Count > 0)
        {
            var current = _segments[^1];
            if (current.Rows < Coax.Acp.SessionMemoryBudget.JournalSegmentRows &&
                current.Chars + chars < Coax.Acp.SessionMemoryBudget.JournalSegmentChars)
                return current;
            WriteManifestLocked();
        }
        var next = new Segment(Path.Combine(_root, $"seg-{_nextSegment++:D4}.ndjson"));
        _segments.Add(next);
        return next;
    }

    private void FlushWrites()
    {
        while (true)
        {
            (string Path, RowSnapshot Snapshot)[] batch;
            lock (_lock)
            {
                if (_pending.Count == 0)
                {
                    _writeScheduled = false;
                    if (_count > Coax.Acp.SessionMemoryBudget.JournalRows ||
                        _chars > Coax.Acp.SessionMemoryBudget.JournalChars) TrimLocked();
                    return;
                }
                batch = [.. _pending];
                _pending.Clear();
            }
            foreach (var (path, snapshot) in batch) WriteSnapshot(path, snapshot);
        }
    }

    private void WriteSnapshot(string path, RowSnapshot snapshot)
    {
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, JsonOptions);
            var stream = EnsureWriter(path);
            stream.Write(bytes);
            stream.WriteByte((byte)'\n');
            if (stream.Length >= 64 * 1024) stream.Flush();
        }
        catch (Exception) { /* 落盘失败：这一行在重启后不可见，不影响运行 */ }
    }

    private FileStream EnsureWriter(string path)
    {
        if (_writer is not null && string.Equals(_writerPath, path, StringComparison.OrdinalIgnoreCase))
            return _writer;
        CloseWriter();
        Directory.CreateDirectory(_root);
        _writer = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        _writerPath = path;
        return _writer;
    }

    private void CloseWriter()
    {
        try { _writer?.Flush(); } catch (Exception) { /* 已关闭 */ }
        try { _writer?.Dispose(); } catch (Exception) { /* 已关闭 */ }
        _writer = null;
        _writerPath = null;
    }

    /// <summary>超出日志预算从最旧段开始删；最后一段保留（正在写）。</summary>
    private void TrimLocked()
    {
        while (_segments.Count > 1 &&
               (_count > Coax.Acp.SessionMemoryBudget.JournalRows ||
                _chars > Coax.Acp.SessionMemoryBudget.JournalChars))
        {
            var oldest = _segments[0];
            _segments.RemoveAt(0);
            _count = Math.Max(0, _count - oldest.Rows);
            _chars = Math.Max(0, _chars - oldest.Chars);
            TryDelete(oldest.Path);
        }
        WriteManifestLocked();
    }

    private static bool TryParse(string line, out RowSnapshot snapshot)
    {
        snapshot = null!;
        if (string.IsNullOrWhiteSpace(line)) return false;
        try
        {
            var parsed = JsonSerializer.Deserialize<RowSnapshot>(line, JsonOptions);
            if (parsed is null) return false;
            snapshot = parsed;
            return true;
        }
        catch (Exception) { return false; }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception) { /* 下次启动清理 */ }
    }

    private sealed class Segment(string path)
    {
        public string Path { get; } = path;
        public int Rows { get; set; }
        public long Chars { get; set; }
    }
}

/// <summary>会话日志的根目录：跟应用数据走，不跟 TEMP；用户目录只增不删由 <see cref="SessionJournal.Sweep"/> 控量。</summary>
internal static class CoaxPaths
{
    public static string LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
}
