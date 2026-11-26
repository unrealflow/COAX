using Avalonia.Media.Imaging;

namespace Coax.Desktop.Services;

/// <summary>
/// agent 内容的解码边界（G8）：扩展名白名单、体积上限、工作区根白名单。
/// 只作用于 agent 给出的路径（Markdown 图片、工具输出里的图片）；用户自己选的文件走各自的入口。
/// </summary>
public static class AgentContentPolicy
{
    /// <summary>单图体积上限：超过就不解码（缩略图收益小于一次性内存峰值）。</summary>
    public const long MaxImageBytes = 16L * 1024 * 1024;

    /// <summary>解码宽度上限：按宽度缩放解码，内存与源图尺寸无关。</summary>
    public const int DecodeWidth = 1600;

    /// <summary>源图像素上限（G8）：超过就拒绝，避免小文件解码出巨大位图。</summary>
    public const long MaxImagePixels = 40_000_000;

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
        if (!File.Exists(full))
        {
            reason = "文件不存在";
            return false;
        }
        try
        {
            var length = new FileInfo(full).Length;
            if (length > MaxImageBytes)
            {
                reason = $"超过 {MaxImageBytes / 1024 / 1024} MB";
                return false;
            }
        }
        catch (Exception)
        {
            reason = "读不到文件长度";
            return false;
        }
        if (!IsUnder(full, workspaceRoot) && !IsUnder(full, Path.GetTempPath())
            && !IsUnder(full, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)))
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
            using var stream = File.OpenRead(path);
            return AllowPixelSize(stream, out reason);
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
    private const int SharedCacheMaxEntries = 12;

    /// <summary>共享缓存解码后像素内存上限（估算 w*h*4）。</summary>
    private const long SharedCacheMaxBytes = 96L * 1024 * 1024;

    private readonly record struct CacheKey(string Path, int Width, long Length, DateTime WriteTimeUtc);

    private sealed class CacheEntry(Bitmap bitmap, long bytes)
    {
        public Bitmap Bitmap { get; } = bitmap;
        public long Bytes { get; } = bytes;
    }

    private static readonly Dictionary<CacheKey, LinkedListNode<(CacheKey Key, CacheEntry Entry)>> SharedCache = new();
    private static readonly LinkedList<(CacheKey Key, CacheEntry Entry)> SharedOrder = new();
    private static long _sharedCacheBytes;
    private static long _sharedHits;
    private static long _sharedMisses;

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
            SharedCache.Clear();
            SharedOrder.Clear();
            _sharedCacheBytes = 0;
            _sharedHits = 0;
            _sharedMisses = 0;
        }
    }

    /// <summary>
    /// 共享（只读）缩略图：命中缓存直接返回，未命中解码后按预算入缓存。
    /// 同一张图在正文里出现多次、会话重渲染都只解一次。**调用方不得 Dispose 返回值。**
    /// </summary>
    public static async Task<Bitmap?> DecodeSharedToWidthAsync(
        string path, int width = AgentContentPolicy.DecodeWidth, CancellationToken ct = default)
    {
        CacheKey key;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > AgentContentPolicy.MaxImageBytes) return null;
            key = new CacheKey(info.FullName, width, info.Length, info.LastWriteTimeUtc);
        }
        catch (Exception)
        {
            return null;
        }

        lock (SharedCache)
        {
            if (SharedCache.TryGetValue(key, out var node))
            {
                SharedOrder.Remove(node);
                SharedOrder.AddFirst(node);
                _sharedHits++;
                return node.Value.Entry.Bitmap;
            }

            _sharedMisses++;
        }

        var bitmap = await DecodeOwnedAsync(path, width, ct).ConfigureAwait(false);
        if (bitmap is null || ct.IsCancellationRequested) return null;

        // 估算位图内存：超过单条预算的图不入缓存（大图更容易把常驻内存撑满）。
        var bytes = (long)bitmap.PixelSize.Width * bitmap.PixelSize.Height * 4;
        lock (SharedCache)
        {
            if (bytes > SharedCacheMaxBytes / 2)
            {
                return bitmap; // 未入缓存：本次调用方拿到的是「共享」语义，但只此一份，不 Dispose 也会被 GC 回收
            }

            if (SharedCache.TryGetValue(key, out var raced))
            {
                // 并发解码撞上同一张图：保留先入缓存的那份，本次结果直接丢弃（不 Dispose，交给 GC）。
                SharedOrder.Remove(raced);
                SharedOrder.AddFirst(raced);
                return raced.Value.Entry.Bitmap;
            }

            _sharedCacheBytes += bytes;
            SharedCache[key] = SharedOrder.AddFirst((key, new CacheEntry(bitmap, bytes)));
            while (SharedCache.Count > SharedCacheMaxEntries || _sharedCacheBytes > SharedCacheMaxBytes)
            {
                var last = SharedOrder.Last;
                if (last is null) break;
                SharedOrder.RemoveLast();
                SharedCache.Remove(last.Value.Key);
                _sharedCacheBytes -= last.Value.Entry.Bytes;
                // 不 Dispose 被淘汰的位图：界面上的 Image 可能还持有它，释放交给 GC。
            }
        }

        return bitmap;
    }

    /// <summary>解码到指定宽度；文件不存在 / 超上限 / 解码失败都返回 null，不抛。</summary>
    public static async Task<Bitmap?> DecodeToWidthAsync(
        string path, int width = AgentContentPolicy.DecodeWidth, CancellationToken ct = default)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > AgentContentPolicy.MaxImageBytes) return null;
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
            if (!AgentContentPolicy.AllowImagePixels(path, out _)) return null;
            await Gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return await Task.Run(() =>
                {
                    ct.ThrowIfCancellationRequested();
                    using var stream = File.OpenRead(path);
                    return (Bitmap)Bitmap.DecodeToWidth(stream, width);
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
            return (Bitmap)Bitmap.DecodeToWidth(stream, width);
        }
        catch (Exception)
        {
            return null;
        }
    }
}
