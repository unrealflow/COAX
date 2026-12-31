using Avalonia.Media.Imaging;

namespace Coax.Desktop.Services;

/// <summary>
/// agent 内容的解码边界（G8）：扩展名白名单、体积上限、工作区根白名单。
/// 只作用于 agent 给出的路径（Markdown 图片、工具输出里的图片）；用户自己选的文件走各自的入口。
/// </summary>
public static class AgentContentPolicy
{
    /// <summary>单图体积上限：超过就不解码（缩略图收益小于一次性内存峰值）。</summary>
    public const long MaxImageBytes = Coax.Acp.SessionMemoryBudget.ImageFileBytes;

    /// <summary>解码宽度上限：按宽度缩放解码，内存与源图尺寸无关。
    /// 会话正文与工具缩略图的显示宽度在 1160 以内，1200 保留约 1:1 的清晰度；
    /// 1600 时单图解码后约 6.4 MB，多图页面的私有提交会顶到 300 附近。</summary>
    public const int DecodeWidth = 1200;

    /// <summary>源图像素上限（G8）：超过就拒绝，避免小文件解码出巨大位图。</summary>
    public const long MaxImagePixels = 40_000_000;

    /// <summary>工具行缩略图解码宽度：模板里 MaxWidth 360 / MaxHeight 220。400 在 1x 下已经超出
    /// 显示尺寸，够覆盖 2x 的常见缩放。早先这里用 <see cref="DecodeWidth"/>（1200），单图 3 MB 起步；
    /// 真实会话回放的 82 张内嵌图同时解码时原生提交多出 200 MB 以上。480 时这批缩略图
    /// 仍占约 40 MB 原生内存，收到 400 再省三成（2026-12-03 实测）。</summary>
    public const int ToolThumbnailWidth = 400;

    private static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp"];

    /// <summary>扩展名是否在允许解码的图片集合内。</summary>
    public static bool IsImageExtension(string path) =>
        Array.IndexOf(ImageExtensions, Path.GetExtension(path).ToLowerInvariant()) >= 0;

    /// <summary>
    /// agent 给出的图片路径是否允许解码。
    /// 允许：工作区根之下、临时目录之下、用户目录之下；拒绝：UNC、其它盘的路径、超体积、非图片扩展名。
    /// </summary>
    public static bool AllowImagePath(string path, string? workspaceRoot, out string reason)
    {
        reason = "";
        if (string.IsNullOrWhiteSpace(path))
        {
            reason = "空路径";
            return false;
        }
        if (!IsImageExtension(path))
        {
            reason = "扩展名不在白名单";
            return false;
        }
        if (path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            reason = "拒绝 UNC 路径";
            return false;
        }
        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception)
        {
            reason = "路径无法规范化";
            return false;
        }
        if (!RemoteFs.TryFileInfo(full, out var length, out _, out var isRemote))
        {
            reason = "文件不存在";
            return false;
        }
        if (length > MaxImageBytes)
        {
            reason = $"超过 {MaxImageBytes / 1024 / 1024} MB";
            return false;
        }
        var allowed = IsUnder(full, workspaceRoot) || IsUnder(full, Path.GetTempPath())
            || IsUnder(full, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        if (!allowed && isRemote && RemoteFs.Remote is { } remote)
        {
            allowed = IsUnder(full, remote.Profile.Home)
                || IsUnder(full, Path.Combine(remote.Profile.LocalAppData, "Temp"));
        }
        if (!allowed)
        {
            reason = "在工作区 / 临时目录 / 用户目录之外";
            return false;
        }
        return true;
    }

    /// <summary>
    /// 源图像素是否在上限内。读不出尺寸（未知格式 / 头被截断）时放行，
    /// 交给解码器自己失败；这里只拦「尺寸已知且过大」的文件。
    /// </summary>
    public static bool AllowImagePixels(string path, out string reason)
    {
        reason = "";
        try
        {
            var head = RemoteFs.TryReadHead(path, 64 * 1024);
            if (head is null) return true;
            return AllowPixelSize(new ReadOnlySpan<byte>(head), out reason);
        }
        catch (Exception)
        {
            return true;
        }
    }

    /// <summary>同上，流式版本；读前 64 KB 足够覆盖常见图片头。</summary>
    public static bool AllowPixelSize(Stream stream, out string reason)
    {
        reason = "";
        var head = new byte[64 * 1024];
        var read = 0;
        while (read < head.Length)
        {
            var n = stream.Read(head, read, head.Length - read);
            if (n <= 0) break;
            read += n;
        }
        return AllowPixelSize(new ReadOnlySpan<byte>(head, 0, read), out reason);
    }

    /// <summary>同上，字节版本（data URI 解码前用）。</summary>
    public static bool AllowPixelSize(ReadOnlySpan<byte> head, out string reason)
    {
        reason = "";
        if (!TryReadPixelSize(head, out var width, out var height)) return true;
        if ((long)width * height <= MaxImagePixels) return true;
        reason = $"源图 {width}x{height} 超过 {MaxImagePixels / 1_000_000} MP";
        return false;
    }

    /// <summary>从文件头读像素尺寸：PNG / JPEG / GIF / BMP。WebP 需要解容器，暂不识别。</summary>
    public static bool TryReadPixelSize(ReadOnlySpan<byte> b, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (b.Length >= 24
            && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47
            && b[12] == (byte)'I' && b[13] == (byte)'H' && b[14] == (byte)'D' && b[15] == (byte)'R')
        {
            width = BE32(b[16..20]);
            height = BE32(b[20..24]);
            return width > 0 && height > 0;
        }
        if (b.Length >= 26 && b[0] == 0xFF && b[1] == 0xD8)
        {
            // JPEG：按段走，SOFn（除 DHT / JPG / DAC）里带宽高。
            var i = 2;
            while (i + 9 <= b.Length)
            {
                if (b[i] != 0xFF) { i++; continue; }
                var marker = b[i + 1];
                if (marker == 0xD8 || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7)) { i += 2; continue; }
                if (marker == 0xD9 || marker == 0xDA) break;
                var length = (b[i + 2] << 8) | b[i + 3];
                if (length < 2) break;
                if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
                {
                    height = (b[i + 5] << 8) | b[i + 6];
                    width = (b[i + 7] << 8) | b[i + 8];
                    return width > 0 && height > 0;
                }
                i += 2 + length;
            }
            return false;
        }
        if (b.Length >= 10 && b[0] == (byte)'G' && b[1] == (byte)'I' && b[2] == (byte)'F')
        {
            width = b[6] | (b[7] << 8);
            height = b[8] | (b[9] << 8);
            return width > 0 && height > 0;
        }
        if (b.Length >= 26 && b[0] == (byte)'B' && b[1] == (byte)'M')
        {
            width = LE32(b[18..22]);
            height = Math.Abs(LE32(b[22..26]));
            return width > 0 && height > 0;
        }
        return false;
    }

    private static int BE32(ReadOnlySpan<byte> s) => (s[0] << 24) | (s[1] << 16) | (s[2] << 8) | s[3];

    private static int LE32(ReadOnlySpan<byte> s) => s[0] | (s[1] << 8) | (s[2] << 16) | (s[3] << 24);

    /// <summary>路径是否落在某个根之下（根为空时视为不匹配）。</summary>
    public static bool IsUnder(string path, string? root)
    {
        if (string.IsNullOrWhiteSpace(root)) return false;
        string fullRoot;
        try
        {
            fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception)
        {
            return false;
        }
        return path.Equals(fullRoot, StringComparison.OrdinalIgnoreCase)
               || path.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// 有界图片解码（G3 / G4 / G8）：并发上限 2、按宽度缩放解码、体积前置检查。
/// 解码在后台线程完成，调用方先给占位尺寸，再在 UI 线程换入结果。
/// <para>
/// 两种所有权：<see cref="DecodeToWidthAsync"/> 返回的位图归调用方（可 Dispose）；
/// <see cref="DecodeSharedToWidthAsync"/> 返回缓存里的共享位图，调用方只读、**不得 Dispose**。
/// 共享缓存按「路径 + 宽度 + 文件长度 + 修改时间」命中，供 Markdown 正文这类会重复渲染
/// 同一张图的控件使用。
/// </para>
/// </summary>
public static class ImageDecoder
{
    private static readonly SemaphoreSlim Gate = new(2, 2);

    /// <summary>共享缓存条目上限。</summary>
    private const int SharedCacheMaxEntries = Coax.Acp.SessionMemoryBudget.ImageCacheEntries;

    /// <summary>共享缓存解码后像素内存上限（估算 w*h*4）。
    /// 1200 宽解码单图约 3.5 MB；上限 16 MB 约合 4 张，落选的图下次滚回来重解。
    /// 真实会话回放的活堆就有 128 MB（Avalonia 样式 + 正文），32 MB 的缓存会把收尾峰值顶过 300。</summary>
    private const long SharedCacheMaxBytes = Coax.Acp.SessionMemoryBudget.ImageCacheBytes;

    /// <summary>取证：人为拉长解码，让控件在解码完成前离屏，量离屏解码与换代取消。默认 0。</summary>
    private static readonly int DecodeDelayMs = ReadEnvInt("COAX_IMAGE_DECODE_DELAY_MS", 0);

    private static int ReadEnvInt(string name, int fallback)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        return int.TryParse(raw, out var value) ? Math.Max(0, value) : fallback;
    }

    private readonly record struct CacheKey(string Path, int Width, long Length, DateTime WriteTimeUtc);

    internal sealed class CacheEntry(Bitmap bitmap, long bytes)
    {
        public Bitmap Bitmap { get; } = bitmap;
        public long Bytes { get; } = bytes;
        /// <summary>当前借用该位图的控件 / 灯箱数量。大于 0 时缓存不淘汰、不释放。</summary>
        public int Leases { get; set; }
        /// <summary>已从缓存移除；最后一个租约归还时释放位图。</summary>
        public bool Evicted { get; set; }
    }

    /// <summary>共享位图租约：借用期间缓存不淘汰、不释放；Dispose 归还引用。</summary>
    public sealed class ImageLease : IDisposable
    {
        private readonly CacheEntry _entry;
        private int _disposed;

        internal ImageLease(CacheEntry entry, Bitmap bitmap)
        {
            _entry = entry;
            Bitmap = bitmap;
            Interlocked.Increment(ref _activeLeases);
        }

        public Bitmap Bitmap { get; }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
            Interlocked.Decrement(ref _activeLeases);
            Release(_entry);
        }
    }

    private static readonly Dictionary<CacheKey, LinkedListNode<(CacheKey Key, CacheEntry Entry)>> SharedCache = new();
    private static readonly LinkedList<(CacheKey Key, CacheEntry Entry)> SharedOrder = new();
    private static long _sharedCacheBytes;
    private static long _sharedHits;
    private static long _sharedMisses;
    private static long _decodes;
    private static long _offscreenDecodes;
    private static long _cacheEvictions;
    private static long _evictionBlocked;
    private static long _cacheRejected;
    private static long _lightboxHolds;
    private static int _activeLeases;

    /// <summary>测试缝：当前未归还的共享位图租约数量。</summary>
    internal static int ActiveLeasesForTest => Volatile.Read(ref _activeLeases);

    /// <summary>预算内没有可淘汰条目时被拒绝入缓存的新图数（硬上限生效的证据）。</summary>
    public static long CacheRejected => Interlocked.Read(ref _cacheRejected);

    /// <summary>解码与所有权计数：解码、离屏完成、缓存淘汰、灯箱持有、因租约推迟的淘汰。</summary>
    public static (long Decodes, long OffscreenDecodes, long CacheEvictions, long LightboxHolds, long EvictionBlocked)
        DescribeOwnership() => (
            Interlocked.Read(ref _decodes),
            Interlocked.Read(ref _offscreenDecodes),
            Interlocked.Read(ref _cacheEvictions),
            Interlocked.Read(ref _lightboxHolds),
            Interlocked.Read(ref _evictionBlocked));

    /// <summary>解码完成时控件已经离开可视树：计一次离屏解码，不把位图挂回控件。</summary>
    public static void NoteOffscreenDecode() => Interlocked.Increment(ref _offscreenDecodes);

    /// <summary>灯箱打开 / 关闭：打开期间对应位图不允许淘汰。</summary>
    public static void NoteLightboxOpen() => Interlocked.Increment(ref _lightboxHolds);

    public static void NoteLightboxClose() => Interlocked.Decrement(ref _lightboxHolds);

    /// <summary>共享缓存命中 / 未命中次数（取证用）。</summary>
    public static (long Hits, long Misses, int Entries, long Bytes) DescribeSharedCache()
    {
        lock (SharedCache) return (_sharedHits, _sharedMisses, SharedCache.Count, _sharedCacheBytes);
    }

    /// <summary>清空共享缓存（主题切换 / 取证重置）。不 Dispose：界面上可能还挂着这些位图。</summary>
    public static void ClearSharedCache()
    {
        lock (SharedCache)
        {
            foreach (var node in SharedOrder)
            {
                var entry = node.Entry;
                if (entry.Leases == 0) entry.Bitmap.Dispose();
                else entry.Evicted = true;
            }
            SharedCache.Clear();
            SharedOrder.Clear();
            _sharedCacheBytes = 0;
            _sharedHits = 0;
            _sharedMisses = 0;
        }
    }

    /// <summary>
    /// 取共享位图并持有一份租约：命中缓存直接返回；未命中解码后入缓存。
    /// 超过单条预算的大图返回 <c>Lease=null</c>，调用方只读、不得 Dispose。
    /// </summary>
    public static async Task<(Bitmap? Bitmap, ImageLease? Lease)> AcquireSharedToWidthAsync(
        string path, int width = AgentContentPolicy.DecodeWidth, CancellationToken ct = default)
    {
        var key = TryKey(path, width);
        if (key is null) return (null, null);

        lock (SharedCache)
        {
            if (SharedCache.TryGetValue(key.Value, out var hit))
            {
                SharedOrder.Remove(hit);
                SharedOrder.AddFirst(hit);
                hit.Value.Entry.Leases++;
                _sharedHits++;
                return (hit.Value.Entry.Bitmap, new ImageLease(hit.Value.Entry, hit.Value.Entry.Bitmap));
            }

            _sharedMisses++;
        }

        var bitmap = await DecodeOwnedAsync(path, width, ct).ConfigureAwait(false);
        if (bitmap is null) return (null, null);
        if (ct.IsCancellationRequested)
        {
            // 解码在取消请求之后才完成：这里拿到的是已建好的原生位图，
            // 调用方看到 (null,null) 不会再持有它，必须在本方法内释放。
            bitmap.Dispose();
            return (null, null);
        }

        // 估算位图内存：超过单条预算的图不入缓存（大图更容易把常驻内存撑满）。
        var bytes = (long)bitmap.PixelSize.Width * bitmap.PixelSize.Height * 4;
        lock (SharedCache)
        {
            // 大图 / 预算已满时交临时租约：调用方归还时释放，不把位图留在共享缓存里。
            ImageLease TemporaryLease() =>
                new(new CacheEntry(bitmap, bytes) { Leases = 1, Evicted = true }, bitmap);

            if (bytes > SharedCacheMaxBytes / 2) return (bitmap, TemporaryLease());

            if (SharedCache.TryGetValue(key.Value, out var raced))
            {
                // 并发解码撞上同一张图：保留先入缓存的那份，本次结果直接释放。
                bitmap.Dispose();
                SharedOrder.Remove(raced);
                SharedOrder.AddFirst(raced);
                raced.Value.Entry.Leases++;
                return (raced.Value.Entry.Bitmap, new ImageLease(raced.Value.Entry, raced.Value.Entry.Bitmap));
            }

            // 16 MB / 10 条是硬上限：先按 LRU 淘汰无租约条目；仍放不下就不入缓存。
            EvictLocked();
            if (SharedCache.Count >= SharedCacheMaxEntries ||
                _sharedCacheBytes + bytes > SharedCacheMaxBytes)
            {
                _cacheRejected++;
                return (bitmap, TemporaryLease());
            }

            var entry = new CacheEntry(bitmap, bytes) { Leases = 1 };
            _sharedCacheBytes += bytes;
            SharedCache[key.Value] = SharedOrder.AddFirst((key.Value, entry));
            return (bitmap, new ImageLease(entry, bitmap));
        }
    }

    /// <summary>灯箱按图持有：路径命中缓存时加一份租约，关闭时归还。</summary>
    public static ImageLease? AcquireByPath(string path)
    {
        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception) { return null; }
        lock (SharedCache)
        {
            foreach (var node in SharedOrder)
            {
                if (!string.Equals(node.Key.Path, full, StringComparison.OrdinalIgnoreCase)) continue;
                SharedOrder.Remove(node);
                SharedOrder.AddFirst(node);
                node.Entry.Leases++;
                return new ImageLease(node.Entry, node.Entry.Bitmap);
            }
            return null;
        }
    }

    /// <summary>缓存淘汰：只移除没有租约的条目；全是租约时停止淘汰并计数。</summary>
    private static void EvictLocked()
    {
        while (SharedCache.Count > SharedCacheMaxEntries || _sharedCacheBytes > SharedCacheMaxBytes)
        {
            var node = SharedOrder.Last;
            while (node is not null && node.Value.Entry.Leases > 0)
            {
                _evictionBlocked++;
                node = node.Previous;
            }
            if (node is null) return;
            SharedOrder.Remove(node);
            SharedCache.Remove(node.Value.Key);
            _sharedCacheBytes -= node.Value.Entry.Bytes;
            node.Value.Entry.Evicted = true;
            _cacheEvictions++;
            // 没有租约说明界面不再引用它：这里可以安全释放。
            node.Value.Entry.Bitmap.Dispose();
        }
    }

    private static CacheKey? TryKey(string path, int width)
    {
        try
        {
            if (!RemoteFs.TryFileInfo(path, out var length, out var writeTimeUtc, out _)) return null;
            if (length > AgentContentPolicy.MaxImageBytes) return null;
            string full;
            try { full = Path.GetFullPath(path); }
            catch (Exception) { full = path; }
            return new CacheKey(full, width, length, writeTimeUtc);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void Release(CacheEntry entry)
    {
        lock (SharedCache)
        {
            if (entry.Leases > 0) entry.Leases--;
            if (entry.Leases == 0 && entry.Evicted) entry.Bitmap.Dispose();
        }
    }

    /// <summary>解码到指定宽度；文件不存在 / 超上限 / 解码失败都返回 null，不抛。</summary>
    public static async Task<Bitmap?> DecodeToWidthAsync(
        string path, int width = AgentContentPolicy.DecodeWidth, CancellationToken ct = default)
    {
        try
        {
            if (!RemoteFs.TryFileInfo(path, out var length, out _, out _)) return null;
            if (length > AgentContentPolicy.MaxImageBytes) return null;
            return await DecodeOwnedAsync(path, width, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>正常解码（归调用方所有）。取消只影响未开始的解码，不抛给调用方。</summary>
    private static async Task<Bitmap?> DecodeOwnedAsync(string path, int width, CancellationToken ct)
    {
        try
        {
            if (DecodeDelayMs > 0) await Task.Delay(DecodeDelayMs, ct).ConfigureAwait(false);
            var remoteBytes = RemoteFs.IsRemote
                && RemoteFs.TryFileInfo(path, out _, out _, out var isRemoteFile) && isRemoteFile
                ? RemoteFs.TryReadBytes(path, AgentContentPolicy.MaxImageBytes, out _)
                : null;
            if (remoteBytes is not null)
            {
                var headLen = Math.Min(remoteBytes.Length, 64 * 1024);
                if (!AgentContentPolicy.AllowPixelSize(new ReadOnlySpan<byte>(remoteBytes, 0, headLen), out _))
                    return null;
                await Gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    return await Task.Run(() =>
                    {
                        ct.ThrowIfCancellationRequested();
                        using var stream = new MemoryStream(remoteBytes, writable: false);
                        var bitmap = (Bitmap)Bitmap.DecodeToWidth(stream, width);
                        Interlocked.Increment(ref _decodes);
                        return bitmap;
                    }, ct).ConfigureAwait(false);
                }
                finally
                {
                    Gate.Release();
                }
            }
            if (!AgentContentPolicy.AllowImagePixels(path, out _)) return null;
            await Gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return await Task.Run(() =>
                {
                    ct.ThrowIfCancellationRequested();
                    using var stream = File.OpenRead(path);
                    var bitmap = (Bitmap)Bitmap.DecodeToWidth(stream, width);
                    Interlocked.Increment(ref _decodes);
                    return bitmap;
                }, ct).ConfigureAwait(false);
            }
            finally
            {
                Gate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            // 位图是原生内存：解完一张就探一次私有提交，不等 0.5 s 巡检。
            MemoryGuard.Poll();
        }
    }

    /// <summary>从 data URI 的 base64 正文解码；调用方已限定正文长度。</summary>
    public static Bitmap? DecodeBase64(string base64, int width = AgentContentPolicy.DecodeWidth)
    {
        try
        {
            var bytes = Convert.FromBase64String(base64);
            if (bytes.LongLength > AgentContentPolicy.MaxImageBytes) return null;
            if (!AgentContentPolicy.AllowPixelSize(bytes, out _)) return null;
            using var stream = new MemoryStream(bytes);
            var bitmap = (Bitmap)Bitmap.DecodeToWidth(stream, width);
            Interlocked.Increment(ref _decodes);
            return bitmap;
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            MemoryGuard.Poll();
        }
    }
}
