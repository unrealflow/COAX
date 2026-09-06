namespace ChatACP.WorkerServer.Core;

/// <summary>
/// 面板「浏览工作区」用的目录列举。只返回子目录（不含文件）；
/// path 为空时返回盘符（Windows）或 <c>/</c>（其它系统）。
/// </summary>
public static class DirBrowser
{
    public const int DefaultLimit = 400;

    public sealed record Entry(string Name, string Path, bool IsDir);

    public sealed record Listing(string Path, string? Parent, IReadOnlyList<Entry> Entries, bool IsRoots);

    public static Listing List(string? path, int limit = DefaultLimit)
    {
        if (limit <= 0) limit = DefaultLimit;
        if (string.IsNullOrWhiteSpace(path)) return ListRoots();

        var full = Normalize(path);
        if (!Directory.Exists(full))
            throw new WorkerServerException(ErrorCodes.NotFound, $"directory not found: {full}");

        var parent = Directory.GetParent(full)?.FullName;
        var entries = new List<Entry>();
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(full))
            {
                if (entries.Count >= limit) break;
                string name;
                try { name = System.IO.Path.GetFileName(dir); }
                catch { continue; }
                if (string.IsNullOrEmpty(name) || ShouldHide(name)) continue;
                entries.Add(new Entry(name, dir, true));
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or DirectoryNotFoundException)
        {
            return new Listing(full, parent, Array.Empty<Entry>(), IsRoots: false);
        }

        entries.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        return new Listing(full, parent, entries, IsRoots: false);
    }

    public static Listing ListRoots()
    {
        if (OperatingSystem.IsWindows())
        {
            var entries = new List<Entry>();
            foreach (var d in DriveInfo.GetDrives())
            {
                if (!d.IsReady) continue;
                var root = d.RootDirectory.FullName;
                var label = root.TrimEnd('\\', '/');
                try
                {
                    if (!string.IsNullOrWhiteSpace(d.VolumeLabel))
                        label = $"{d.Name.TrimEnd('\\', '/')} ({d.VolumeLabel})";
                }
                catch { /* volume label 可能不可读 */ }
                entries.Add(new Entry(label, root, true));
            }
            return new Listing("", null, entries, IsRoots: true);
        }

        const string unixRoot = "/";
        var listing = List(unixRoot);
        return listing with { Path = unixRoot, Parent = null };
    }

    internal static string Normalize(string path)
    {
        var p = path.Trim().Trim('"');
        if (OperatingSystem.IsWindows()
            && p.Length == 2
            && char.IsLetter(p[0])
            && p[1] == ':')
        {
            p += "\\";
        }
        try
        {
            return System.IO.Path.GetFullPath(p);
        }
        catch (Exception ex)
        {
            throw new WorkerServerException(ErrorCodes.InvalidParam, $"invalid path: {ex.Message}");
        }
    }

    internal static bool ShouldHide(string name) =>
        name.Equals("$Recycle.Bin", StringComparison.OrdinalIgnoreCase)
        || name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Recovery", StringComparison.OrdinalIgnoreCase)
        || name.Equals("DumpStack.log.tmp", StringComparison.OrdinalIgnoreCase);
}
