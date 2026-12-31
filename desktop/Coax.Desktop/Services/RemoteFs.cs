using ChatACP.WorkerServer.Core.Text;
using Coax.Acp.Remote;

namespace Coax.Desktop.Services;

/// <summary>
/// 工作区文件访问的远端分流：SSH 模式下走 <see cref="SshRemote"/>（远端主机守护进程），
/// 本机模式保持直接 System.IO。远端路径沿用 Windows 风格（远端为 Windows）。
/// </summary>
public static class RemoteFs
{
    private static readonly object WalkGate = new();
    private static readonly Dictionary<string, (long At, string[] Files)> WalkCache =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly object StatGate = new();
    private static readonly Dictionary<string, (long At, SshStatInfo Info)> StatCache =
        new(StringComparer.OrdinalIgnoreCase);
    private const int StatTtlMs = 3000;

    public static SshRemote? Remote => SshRemote.Current is { IsConnected: true } r ? r : null;

    public static bool IsRemote => Remote is not null;

    public static bool DirectoryExists(string path) => Remote is { } r
        ? SafeStat(r, path) is { Exists: true, IsDir: true }
        : Directory.Exists(path);

    public static bool FileExists(string path) => Remote is { } r
        ? SafeStat(r, path) is { Exists: true, IsDir: false }
        : File.Exists(path);

    public static bool Exists(string path) => Remote is { } r
        ? SafeStat(r, path).Exists
        : File.Exists(path) || Directory.Exists(path);

    /// <summary>文件信息：SSH 模式优先远端（存在时），否则回退本机文件系统。</summary>
    public static bool TryFileInfo(string path, out long length, out DateTime writeTimeUtc, out bool isRemote)
    {
        isRemote = false;
        if (Remote is { } r)
        {
            try
            {
                var st = r.Stat(path);
                if (st.Exists && !st.IsDir)
                {
                    length = st.Length;
                    writeTimeUtc = new DateTime(st.LastWriteUtcTicks, DateTimeKind.Utc);
                    isRemote = true;
                    return true;
                }
            }
            catch (Exception)
            {
                // 远端不可达时回退本机判断。
            }
        }
        length = 0;
        writeTimeUtc = default;
        try
        {
            var info = new FileInfo(path);
            if (info.Exists)
            {
                length = info.Length;
                writeTimeUtc = info.LastWriteTimeUtc;
                return true;
            }
        }
        catch (Exception)
        {
            // 路径非法 / 无权限按不存在处理。
        }
        return false;
    }

    /// <summary>读整份文件字节：SSH 模式优先远端，否则本机；超上限 / 不存在返回 null。</summary>
    public static byte[]? TryReadBytes(string path, long maxBytes, out bool isRemote)
    {
        isRemote = false;
        if (Remote is { } r)
        {
            try
            {
                var st = r.Stat(path);
                if (st.Exists && !st.IsDir)
                {
                    if (st.Length > maxBytes || st.Length > 64L * 1024 * 1024) return null;
                    var bytes = r.ReadBytes(path, (int)Math.Max(1, Math.Min(maxBytes, 64L * 1024 * 1024)));
                    isRemote = true;
                    return bytes;
                }
            }
            catch (Exception)
            {
                // 回退本机。
            }
        }
        try
        {
            if (!File.Exists(path)) return null;
            var info = new FileInfo(path);
            if (info.Length > maxBytes) return null;
            return File.ReadAllBytes(path);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>读文件头部若干字节（图片头探测）：SSH 模式走远端 fs.head，否则本机流读。</summary>
    public static byte[]? TryReadHead(string path, int maxBytes)
    {
        if (Remote is { } r)
        {
            try
            {
                var st = r.Stat(path);
                if (st.Exists && !st.IsDir)
                    return r.ReadHeadBytes(path, maxBytes);
            }
            catch (Exception)
            {
                // 回退本机。
            }
        }
        try
        {
            if (!File.Exists(path)) return null;
            using var stream = File.OpenRead(path);
            var buffer = new byte[maxBytes];
            var read = 0;
            while (read < maxBytes)
            {
                var n = stream.Read(buffer, read, maxBytes - read);
                if (n <= 0) break;
                read += n;
            }
            if (read == maxBytes) return buffer;
            var slice = new byte[read];
            Buffer.BlockCopy(buffer, 0, slice, 0, read);
            return slice;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static SshStatInfo SafeStat(SshRemote remote, string path)
    {
        lock (StatGate)
        {
            if (StatCache.TryGetValue(path, out var hit) && Environment.TickCount64 - hit.At <= StatTtlMs)
                return hit.Info;
        }
        SshStatInfo info;
        try { info = remote.Stat(path); }
        catch (Exception) { info = new SshStatInfo(false, false, 0, 0); }
        lock (StatGate)
        {
            if (StatCache.Count > 4096) StatCache.Clear();
            StatCache[path] = (Environment.TickCount64, info);
        }
        return info;
    }

    public static void InvalidateStatCache(string? path = null)
    {
        lock (StatGate)
        {
            if (path is null) StatCache.Clear();
            else StatCache.Remove(path);
        }
    }

    public static SshStatInfo Stat(string path) => Remote is { } r ? r.Stat(path)
        : File.Exists(path)
            ? new SshStatInfo(true, false, new FileInfo(path).Length, new FileInfo(path).LastWriteTimeUtc.Ticks)
            : Directory.Exists(path)
                ? new SshStatInfo(true, true, 0, Directory.GetLastWriteTimeUtc(path).Ticks)
                : new SshStatInfo(false, false, 0, 0);

    public static byte[]? ReadAllBytesOrNull(string path) =>
        Remote is { } r ? r.ReadBytes(path) : File.Exists(path) ? File.ReadAllBytes(path) : null;

    public static string ReadAllText(string path)
    {
        if (Remote is { } r)
        {
            var bytes = r.ReadBytes(path) ?? throw new FileNotFoundException("File not found: " + path, path);
            return TextCodec.Decode(bytes).Text;
        }
        return File.ReadAllText(path);
    }

    public static SshDirEntry[]? ListDirectory(string path) =>
        Remote is { } r ? r.ListDirectory(path) : null;

    public static void CreateDirectory(string path)
    {
        if (Remote is { } r)
        {
            r.CreateDirectory(path);
            InvalidateStatCache();
        }
        else Directory.CreateDirectory(path);
    }

    public static void CreateFile(string path)
    {
        if (Remote is { } r)
        {
            r.WriteBytes(path, []);
            InvalidateStatCache();
        }
        else using (File.Create(path)) { }
    }

    public static void Move(string src, string dst)
    {
        if (Remote is { } r)
        {
            r.Move(src, dst);
            InvalidateStatCache();
        }
        else if (Directory.Exists(src)) Directory.Move(src, dst);
        else File.Move(src, dst);
    }

    public static void Delete(string path)
    {
        if (Remote is { } r)
        {
            r.Delete(path);
            InvalidateStatCache();
        }
        else if (Directory.Exists(path)) Directory.Delete(path, true);
        else if (File.Exists(path)) File.Delete(path);
    }

    /// <summary>远端批量文件清单（相对路径，/ 分隔），短 TTL 缓存避免过滤器每次敲远端。</summary>
    public static string[] WalkFilesCached(string root, int limit, int ttlMs = 30_000)
    {
        if (Remote is not { } r) return [];
        var key = root + "|" + limit;
        lock (WalkGate)
        {
            if (WalkCache.TryGetValue(key, out var hit) &&
                Environment.TickCount64 - hit.At <= ttlMs)
                return hit.Files;
        }
        var files = r.WalkFiles(root, limit);
        lock (WalkGate) WalkCache[key] = (Environment.TickCount64, files);
        return files;
    }

    public static void InvalidateWalk(string? root = null)
    {
        lock (WalkGate)
        {
            if (root is null) WalkCache.Clear();
            else
            {
                foreach (var key in WalkCache.Keys.Where(k =>
                             k.StartsWith(root + "|", StringComparison.OrdinalIgnoreCase)).ToList())
                    WalkCache.Remove(key);
            }
        }
    }
}
