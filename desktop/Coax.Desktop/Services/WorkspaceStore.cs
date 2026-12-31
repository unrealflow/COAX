using System.Security.Cryptography;
using System.Text;
using ChatACP.WorkerServer.Core.Text;
using Coax.Acp.Remote;
using Coax.AgentProtocol;

namespace Coax.Desktop.Services;

/// <summary>工作区内一条文件/目录项（本机与远端统一形状）。</summary>
public readonly record struct WorkspaceItem(string FullPath, string Name, bool IsDir, long Length, long LastWriteUtcTicks);

/// <summary>
/// 工作区级存储的统一入口（<c>&lt;workspace&gt;/.wci/...</c> 及工作区内文件）：
/// 本机模式走本地文件系统 + <see cref="AtomicFile"/>，SSH 模式经 <see cref="SshRemote"/> 落到远端工作区。
/// 远端没有跨进程锁，<see cref="Acquire"/> 在远端退化为进程内按路径互斥。
/// </summary>
public static class WorkspaceStore
{
    private static readonly object LockGate = new();
    private static readonly Dictionary<string, SemaphoreSlim> RemoteLocks =
        new(StringComparer.OrdinalIgnoreCase);

    public static bool IsRemote => RemoteFs.IsRemote;

    private static void InvalidateRemoteCache()
    {
        RemoteFs.InvalidateStatCache();
        RemoteFs.InvalidateWalk();
    }

    public static bool FileExists(string path) =>
        IsRemote ? RemoteFs.FileExists(path) : File.Exists(path);

    public static bool DirectoryExists(string path) =>
        IsRemote ? RemoteFs.DirectoryExists(path) : Directory.Exists(path);

    public static WorkspaceItem Stat(string path)
    {
        var name = Path.GetFileName(path);
        if (IsRemote)
        {
            var st = RemoteFs.Stat(path);
            return new WorkspaceItem(path, name, st.IsDir, st.Length, st.LastWriteUtcTicks);
        }
        if (Directory.Exists(path))
            return new WorkspaceItem(path, name, true, 0, Directory.GetLastWriteTimeUtc(path).Ticks);
        if (File.Exists(path))
        {
            var info = new FileInfo(path);
            return new WorkspaceItem(path, name, false, info.Length, info.LastWriteTimeUtc.Ticks);
        }
        return new WorkspaceItem(path, name, false, 0, 0);
    }

    public static string? ReadAllText(string path)
    {
        var bytes = ReadAllBytes(path);
        return bytes is null ? null : TextCodec.Decode(bytes).Text;
    }

    public static byte[]? ReadAllBytes(string path)
    {
        if (IsRemote) return RemoteFs.ReadAllBytesOrNull(path);
        return File.Exists(path) ? File.ReadAllBytes(path) : null;
    }

    public static void WriteAllText(string path, string text) =>
        WriteAllBytes(path, Encoding.UTF8.GetBytes(text));

    public static void WriteAllBytes(string path, byte[] bytes)
    {
        if (IsRemote)
        {
            RemoteFs.Remote!.WriteBytes(path, bytes);
            RemoteFs.InvalidateStatCache();
            return;
        }
        AtomicFile.WriteAllBytes(path, bytes);
    }

    public static void AppendText(string path, string text) =>
        AppendBytes(path, Encoding.UTF8.GetBytes(text));

    public static void AppendBytes(string path, byte[] bytes)
    {
        if (IsRemote)
        {
            RemoteFs.Remote!.AppendBytes(path, bytes);
            RemoteFs.InvalidateStatCache();
            return;
        }
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        stream.Write(bytes, 0, bytes.Length);
    }

    public static void CreateDirectory(string path)
    {
        if (IsRemote) RemoteFs.CreateDirectory(path);
        else Directory.CreateDirectory(path);
    }

    public static void Delete(string path)
    {
        if (IsRemote)
        {
            RemoteFs.Delete(path);
            InvalidateRemoteCache();
        }
        else if (Directory.Exists(path)) Directory.Delete(path, true);
        else if (File.Exists(path)) File.Delete(path);
    }

    public static void Move(string from, string to)
    {
        if (IsRemote)
        {
            RemoteFs.Move(from, to);
            InvalidateRemoteCache();
            return;
        }
        if (Directory.Exists(from)) Directory.Move(from, to);
        else File.Move(from, to, overwrite: true);
    }

    public static IReadOnlyList<WorkspaceItem> ListEntries(string dir)
    {
        var list = new List<WorkspaceItem>();
        if (IsRemote)
        {
            foreach (var entry in RemoteFs.ListDirectory(dir) ?? [])
            {
                list.Add(new WorkspaceItem(Path.Combine(dir, entry.Name), entry.Name, entry.IsDir,
                    entry.Length, entry.LastWriteUtcTicks));
            }
            return list;
        }
        foreach (var full in Directory.EnumerateFileSystemEntries(dir))
        {
            var isDir = Directory.Exists(full);
            long length = 0;
            long ticks;
            try
            {
                if (!isDir) length = new FileInfo(full).Length;
                ticks = isDir ? Directory.GetLastWriteTimeUtc(full).Ticks : File.GetLastWriteTimeUtc(full).Ticks;
            }
            catch (Exception)
            {
                continue;
            }
            list.Add(new WorkspaceItem(full, Path.GetFileName(full), isDir, length, ticks));
        }
        return list;
    }

    /// <summary>本机走 <see cref="AtomicFile.Acquire"/> 的跨进程锁；远端退化为进程内按路径互斥。</summary>
    public static IDisposable Acquire(string path, TimeSpan timeout)
    {
        if (!IsRemote) return AtomicFile.Acquire(path, timeout);
        SemaphoreSlim gate;
        lock (LockGate)
        {
            if (!RemoteLocks.TryGetValue(path, out gate!))
            {
                gate = new SemaphoreSlim(1, 1);
                RemoteLocks[path] = gate;
            }
        }
        if (!gate.Wait(timeout)) throw new TimeoutException("remote workspace lock timeout: " + path);
        return new SemaphoreLease(gate);
    }

    private sealed class SemaphoreLease(SemaphoreSlim gate) : IDisposable
    {
        private int _released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            gate.Release();
        }
    }

    /// <summary>损坏文件改名隔离（<c>.corrupt-时间戳</c>）；文件不存在返回 null。</summary>
    public static string? TryQuarantine(string path)
    {
        if (!FileExists(path)) return null;
        var target = path + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmssfff");
        try
        {
            Move(path, target);
            return target;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static (bool Truncated, long LatestTicks) LatestWriteTicks(string root, string skipCsv, int maxEntries)
    {
        if (IsRemote) return RemoteFs.Remote!.LatestWriteTicks(root, skipCsv, maxEntries);
        var skip = new HashSet<string>(
            skipCsv.Split(',', StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);
        long latest = 0;
        var visited = 0;
        var truncated = false;
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0 && !truncated)
        {
            var dir = pending.Pop();
            IEnumerable<string> entries;
            try { entries = Directory.EnumerateFileSystemEntries(dir); }
            catch (Exception) { continue; }
            foreach (var entry in entries)
            {
                if (++visited > maxEntries) { truncated = true; break; }
                if (skip.Contains(Path.GetFileName(entry))) continue;
                if (Directory.Exists(entry)) { pending.Push(entry); continue; }
                try
                {
                    var ticks = File.GetLastWriteTimeUtc(entry).Ticks;
                    if (ticks > latest) latest = ticks;
                }
                catch (Exception) { /* 文件在枚举期间消失 */ }
            }
        }
        return (truncated, latest);
    }

    public static string ShortHash(params string[] parts)
    {
        var text = string.Join('|', parts).ToLowerInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..8].ToLowerInvariant();
    }
}

/// <summary>
/// 工作区记忆目录：2026-12-31 起统一收口到 <c>&lt;workspace&gt;/.wci/memory</c>；
/// 旧目录 <c>.vscode/.wci/memory</c> 首次访问时把缺失文件复制到新目录（保留旧文件不删）。
/// </summary>
public static class WorkspaceMemory
{
    public const string DirRel = ".wci/memory";
    public const string CompactionsRel = ".wci/memory/compactions.md";

    private static readonly object Gate = new();
    private static readonly HashSet<string> Migrated = new(StringComparer.OrdinalIgnoreCase);

    public static string Dir(string workspaceRoot) => Path.Combine(workspaceRoot, ".wci", "memory");

    public static string StorePath(string workspaceRoot) => Path.Combine(Dir(workspaceRoot), "store.json");

    public static string CompactionsPath(string workspaceRoot) => Path.Combine(Dir(workspaceRoot), "compactions.md");

    public static void EnsureMigrated(string? workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot)) return;
        var root = workspaceRoot.Trim();
        lock (Gate)
        {
            if (!Migrated.Add(root)) return;
        }
        try
        {
            var legacy = Path.Combine(root, ".vscode", ".wci", "memory");
            if (!WorkspaceStore.DirectoryExists(legacy)) return;
            var targetRoot = Dir(root);
            CopyMissingFiles(legacy, targetRoot, 0);
        }
        catch (Exception)
        {
            // 迁移失败不阻塞读取：调用方会因目标缺失按空目录处理。
        }
    }

    private static void CopyMissingFiles(string fromDir, string toDir, int depth)
    {
        if (depth > 4) return;
        foreach (var entry in WorkspaceStore.ListEntries(fromDir))
        {
            var target = Path.Combine(toDir, entry.Name);
            if (entry.IsDir)
            {
                CopyMissingFiles(entry.FullPath, target, depth + 1);
                continue;
            }
            if (WorkspaceStore.FileExists(target)) continue;
            var bytes = WorkspaceStore.ReadAllBytes(entry.FullPath);
            if (bytes is null) continue;
            WorkspaceStore.WriteAllBytes(target, bytes);
        }
    }
}
