using System.Text;

namespace Coax.Acp;

/// <summary>
/// 工具正文的完整保留：内存上限内直接持有原文，超过上限落到临时文件，按需回填。
/// 「查看全文 / 复制全文」取 <see cref="Read"/> / <see cref="ReadAsync"/>，不会拿到被截断的前缀
/// （Grok 的 block 正文全量保留）。
/// <para>
/// 落盘后内存里只保留首尾各 <see cref="PreviewSliceChars"/> 字符的预览片段：
/// 旧实现把整段正文交给预览控件，落盘并没有真正释放内存（2026-12-08 内存对照 P4）。
/// 写盘走单条后台链，调用线程不被大文件阻塞；预览片段按需缓存，正文仍从文件完整回读。
/// </para>
/// </summary>
public sealed class ToolOutputStore : IDisposable
{
    public const int DefaultMemoryLimit = SessionMemoryBudget.ToolOutputMemoryChars;

    /// <summary>落盘后预览片段的首 / 尾字符预算：512 列 × 8 视觉行约 4K 字符，留 4 倍余量。</summary>
    public const int PreviewSliceChars = SessionMemoryBudget.ToolOutputPreviewChars;

    /// <summary>首尾片段之间的省略标记；预览契约按行处理，标记自身不占首尾行预算。</summary>
    public const string PreviewMarker = "\n…\n";

    /// <summary>无 BOM 的 UTF-8：预览按原始字节取首尾，BOM 会被当成正文首字符。</summary>
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly int _memoryLimit;
    private readonly string? _directory;
    private readonly object _gate = new();
    private string _memory = "";
    private string? _path;
    private Task? _pendingWrite;
    private string? _previewSource;
    /// <summary>单槽待写正文：连续更新只保留最新一份，旧正文随更新被覆盖，不各挂一个后台任务。</summary>
    private (string Path, string Text, long Generation)? _queuedWrite;
    /// <summary>写线程把队列排空后完成的信号；<see cref="_pendingWrite"/> 指向它。</summary>
    private TaskCompletionSource? _drainTcs;
    private bool _writerRunning;
    private long _generation;
    private bool _disposed;

    /// <param name="memoryLimit">内存里直接持有的字符上限；更大时落盘。</param>
    /// <param name="directory">落盘目录；为空时用进程临时目录下的 <c>coax/tool-output</c>。</param>
    public ToolOutputStore(int memoryLimit = DefaultMemoryLimit, string? directory = null)
    {
        _memoryLimit = Math.Max(0, memoryLimit);
        _directory = directory;
    }

    /// <summary>最近一次写入的正文长度（包含落盘部分）。</summary>
    public int Length { get; private set; }

    /// <summary>正文已落盘（内存里只有空串）。</summary>
    public bool IsSpilled
    {
        get
        {
            lock (_gate) return _path is not null;
        }
    }

    /// <summary>内存里持有的那一段：落盘时为空串，供不需要完整正文的路径快速判断。</summary>
    public string InMemoryText
    {
        get
        {
            lock (_gate) return _memory;
        }
    }

    /// <summary>全文落盘位置；未落盘时为 null。</summary>
    public string? SpilledPath
    {
        get
        {
            lock (_gate) return _path;
        }
    }

    /// <summary>接管一个已有落盘文件（诊断快照恢复工具行）：只记路径与长度，全文按需回读。</summary>
    public void AdoptSpilled(string path, int length)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _generation++;
            _path = path;
            _memory = "";
            _previewSource = null;
            _queuedWrite = null;
            // 接管了新路径：旧写任务与它对应的等待信号都不再描述当前正文。
            _pendingWrite = null;
            _drainTcs = null;
            Length = length;
        }
    }

    /// <summary>预览源当前持有的字符数（探针核对落盘后不再持有全文）。</summary>
    public int PreviewSourceLength
    {
        get
        {
            lock (_gate) return _previewSource?.Length ?? 0;
        }
    }

    /// <summary>写入正文；超过内存上限时由后台链落盘，本方法不阻塞调用线程。</summary>
    public void Set(string? text) => SetCore(text);

    /// <summary>
    /// 会话级工具正文合计超限时，把还没落盘的小正文也强制落盘。
    /// 预览片段在这里就从内存折好，落盘后 UI 不用等读文件；
    /// 写入仍走单槽写线程，调用线程只付一次首尾切片。
    /// </summary>
    public void ForceSpill()
    {
        lock (_gate)
        {
            if (_disposed || _path is not null || _memory.Length == 0) return;
            var text = _memory;
            // 不超过预览预算的正文落盘省不下内存：缓存会把它整份留下。
            if (text.Length <= 2 * PreviewSliceChars + PreviewMarker.Length) return;
            var path = Path.Combine(
                _directory ?? Path.Combine(Path.GetTempPath(), "coax", "tool-output"),
                Guid.NewGuid().ToString("N") + ".txt");
            _path = path;
            _memory = "";
            _previewSource = BuildPreviewSource(text);
            var generation = ++_generation;
            _queuedWrite = (path, text, generation);
            _drainTcs ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingWrite = _drainTcs.Task;
            if (!_writerRunning)
            {
                _writerRunning = true;
                _ = Task.Run(DrainWritesAsync);
            }
        }
    }

    /// <summary>写入正文并返回本次落盘任务（小正文返回已完成任务）。</summary>
    public Task SetAsync(string? text)
    {
        SetCore(text);
        lock (_gate) return _pendingWrite ?? Task.CompletedTask;
    }

    private void SetCore(string? text)
    {
        text ??= "";
        lock (_gate)
        {
            if (_disposed) return;
            var generation = ++_generation;
            Length = text.Length;
            _previewSource = null;

            // 预览预算下限：不超过首尾预览源的正文落盘也省不下托管堆，反而让缓存持有第二份全文。
            if (text.Length <= _memoryLimit ||
                text.Length <= 2 * PreviewSliceChars + PreviewMarker.Length)
            {
                _memory = text;
                // 新的小正文已取代排队中的落盘内容：写线程排空即结束。
                _queuedWrite = null;
                var oldPipe = _path;
                _path = null;
                var stale = _pendingWrite;
                if (oldPipe is not null) ScheduleDelete(stale, oldPipe);
                return;
            }

            _memory = "";
            // 排队写盘时先把首尾预览折好：UI 不必等后台写完成，缓存也不持有全文。
            _previewSource = BuildPreviewSource(text);
            var path = _path ??= Path.Combine(
                _directory ?? Path.Combine(Path.GetTempPath(), "coax", "tool-output"),
                Guid.NewGuid().ToString("N") + ".txt");
            // 单槽合并写盘：连续更新只保留最新一份正文，旧正文直接丢弃，不再各挂一个
            // 捕获全文的 Task.Run。慢盘 + 流式更新时不会同时驻留多份 8M+ 字符的字符串。
            _queuedWrite = (path, text, generation);
            _drainTcs ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingWrite = _drainTcs.Task;
            if (!_writerRunning)
            {
                _writerRunning = true;
                _ = Task.Run(DrainWritesAsync);
            }
        }
    }

    /// <summary>取完整正文：落盘时从临时文件回填，读失败退回内存段。</summary>
    public string Read()
    {
        string? path;
        Task? pending;
        lock (_gate)
        {
            path = _path;
            pending = _pendingWrite;
        }
        Wait(pending);
        if (path is not { } file) return InMemoryText;
        try
        {
            return File.ReadAllText(file, Encoding.UTF8);
        }
        catch (Exception)
        {
            // 完整正文不可读时退回内存段（落盘后为空串）；预览缓存只服务预览 API。
            return InMemoryText;
        }
    }

    /// <summary>异步取完整正文（大文件不阻塞 UI 线程）。</summary>
    public async Task<string> ReadAsync(CancellationToken ct = default)
    {
        string? path;
        Task? pending;
        lock (_gate)
        {
            path = _path;
            pending = _pendingWrite;
        }
        if (pending is not null)
            await pending.ConfigureAwait(false);
        if (path is not { } file) return InMemoryText;
        try
        {
            return await File.ReadAllTextAsync(file, Encoding.UTF8, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 完整正文不可读时退回内存段（落盘后为空串）；预览缓存只服务预览 API。
            return InMemoryText;
        }
    }

    /// <summary>缓存按默认预算折好；调用方要求更小预算时直接在片段上再折一次。</summary>
    private string? CachedPreviewSource(int headChars, int tailChars)
    {
        if (_previewSource is not { } cached) return null;
        if (headChars >= PreviewSliceChars && tailChars >= PreviewSliceChars) return cached;
        return BuildPreviewSource(
            cached,
            Math.Clamp(headChars, 0, PreviewSliceChars),
            Math.Clamp(tailChars, 0, PreviewSliceChars));
    }

    /// <summary>诊断 / 探针用：优先返回已折好的缓存；没有缓存时等待落盘后读取。UI 路径用 <see cref="TryReadPreviewSource"/> / <see cref="ReadPreviewSourceAsync"/>。</summary>
    public string ReadPreviewSource(
        int headChars = PreviewSliceChars, int tailChars = PreviewSliceChars)
    {
        string? path;
        Task? pending;
        lock (_gate)
        {
            if (CachedPreviewSource(headChars, tailChars) is { } cached) return cached;
            path = _path;
            pending = _pendingWrite;
            if (path is null) return _previewSource = _memory;
        }

        Wait(pending);
        lock (_gate) path = _path;
        if (path is null)
        {
            lock (_gate) return _previewSource ?? _memory;
        }
        var source = ReadPreviewFromFile(path, headChars, tailChars);
        lock (_gate) return _previewSource ??= source;
    }

    /// <summary>
    /// 预览源的非阻塞读取：正文刚改动、后台写任务还没完成时返回排队前折好的缓存；
    /// 不在 UI 线程等文件。
    /// </summary>
    public string? TryReadPreviewSource(
        int headChars = PreviewSliceChars, int tailChars = PreviewSliceChars)
    {
        string path;
        lock (_gate)
        {
            if (CachedPreviewSource(headChars, tailChars) is { } cached) return cached;
            if (_path is not { } spilled) return _previewSource = _memory;
            // 排队写盘前已折好预览；若缓存仍缺失则说明当前正文不属于这次 pending，返回 null。
            if (_pendingWrite is { IsCompleted: false }) return _previewSource;
            path = spilled;
        }
        var source = ReadPreviewFromFile(path, headChars, tailChars);
        lock (_gate) return _previewSource ??= source;
    }

    /// <summary>异步取预览源：等落盘与读文件都在后台线程，不阻塞调用方。</summary>
    public async Task<string> ReadPreviewSourceAsync(
        int headChars = PreviewSliceChars, int tailChars = PreviewSliceChars,
        CancellationToken ct = default)
    {
        string? path;
        Task? pending;
        lock (_gate)
        {
            if (CachedPreviewSource(headChars, tailChars) is { } cached) return cached;
            path = _path;
            pending = _pendingWrite;
            if (path is null) return _previewSource = _memory;
        }

        if (pending is not null) await pending.ConfigureAwait(false);
        lock (_gate) path = _path;
        if (path is null)
        {
            lock (_gate) return _previewSource ?? _memory;
        }
        var source = await Task.Run(
            () => ReadPreviewFromFile(path, headChars, tailChars), ct).ConfigureAwait(false);
        lock (_gate) return _previewSource ??= source;
    }

    /// <summary>把一段正文折成预览源：小正文原样返回，大正文只留首尾。</summary>
    public static string BuildPreviewSource(
        string text, int headChars = PreviewSliceChars, int tailChars = PreviewSliceChars)
    {
        headChars = Math.Max(0, headChars);
        tailChars = Math.Max(0, tailChars);
        if (text.Length <= headChars + tailChars + PreviewMarker.Length) return text;
        return string.Concat(
            text.AsSpan(0, headChars),
            PreviewMarker,
            text.AsSpan(text.Length - tailChars, tailChars));
    }

    private static void Wait(Task? pending)
    {
        if (pending is null) return;
        try
        {
            pending.GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            // 写盘失败已由写任务自己处理（退回内存）；读取方按内存段返回。
        }
    }

    /// <summary>
    /// 单写线程：取出最新一份待写正文落盘，写完再看是否又有更新。
    /// 一次只持有一份正文（被新更新覆盖的旧正文直接丢掉），慢盘或流式更新时
    /// 不会积压多个全文副本，也不会为每条更新各挂一个后台任务。
    /// </summary>
    private async Task DrainWritesAsync()
    {
        while (true)
        {
            (string Path, string Text, long Generation) write;
            lock (_gate)
            {
                if (_queuedWrite is not { } queued)
                {
                    _writerRunning = false;
                    var done = _drainTcs;
                    _drainTcs = null;
                    done?.TrySetResult();
                    return;
                }
                _queuedWrite = null;
                write = queued;
            }

            try
            {
                var dir = Path.GetDirectoryName(write.Path);
                if (dir is { Length: > 0 }) Directory.CreateDirectory(dir);
                await File.WriteAllTextAsync(write.Path, write.Text, Utf8NoBom).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 落盘失败时退回内存：仅当没有更新的写入覆盖它。
                lock (_gate)
                {
                    if (!_disposed && _generation == write.Generation)
                    {
                        _memory = write.Text;
                        if (ReferenceEquals(_path, write.Path)) _path = null;
                    }
                }
                DeleteFile(write.Path);
            }
        }
    }

    /// <summary>旧文件在本轮写入结束后删除，避免与仍持有句柄的写任务抢文件。</summary>
    private static void ScheduleDelete(Task? pending, string path)
    {
        if (pending is null)
        {
            DeleteFile(path);
            return;
        }
        _ = pending.ContinueWith(_ => DeleteFile(path), TaskScheduler.Default);
    }

    /// <summary>从文件首尾各读一段，尾部按 UTF-8 续字节边界对齐，避免半个字符。</summary>
    private static string ReadPreviewFromFile(string path, int headChars, int tailChars)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var length = stream.Length;
            if (length == 0) return "";

            var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);
            var headBytes = (int)Math.Min(length, (long)headChars * 4 + 4);
            var head = new byte[headBytes];
            stream.ReadExactly(head, 0, headBytes);

            if (length <= headBytes)
                return encoding.GetString(head);

            var tailStart = Math.Max(headBytes, length - ((long)tailChars * 4 + 4));
            stream.Seek(tailStart, SeekOrigin.Begin);
            var tail = new byte[length - tailStart];
            stream.ReadExactly(tail, 0, tail.Length);

            // 尾部起点可能落在多字节字符中间：跳到第一个非续字节。
            var skip = 0;
            while (skip < tail.Length && (tail[skip] & 0xC0) == 0x80) skip++;
            var tailText = encoding.GetString(tail, skip, tail.Length - skip);

            var headText = encoding.GetString(head);
            headText = TakeFirstChars(headText, headChars);
            tailText = TakeLastChars(tailText, tailChars);
            return headText + PreviewMarker + tailText;
        }
        catch (Exception)
        {
            return "";
        }
    }

    private static string TakeFirstChars(string text, int count) =>
        text.Length <= count ? text : text[..count];

    private static string TakeLastChars(string text, int count) =>
        text.Length <= count ? text : text[^count..];

    public void Dispose()
    {
        string? path;
        Task? pending;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _generation++;
            path = _path;
            pending = _pendingWrite;
            _path = null;
            _memory = "";
            _previewSource = null;
            _queuedWrite = null;
            Length = 0;
        }
        Wait(pending);
        if (path is not null) DeleteFile(path);
    }

    private static void DeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // 临时文件删不掉不影响正文已释放；系统会清理临时目录。
        }
        catch (UnauthorizedAccessException)
        {
            // 同上。
        }
    }
}
