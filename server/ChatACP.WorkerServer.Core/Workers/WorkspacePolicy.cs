using System;

namespace ChatACP.WorkerServer.Core.Workers;

/// <summary>
/// 工作区路径策略（B1-2 / S-05）：把绝对 / 相对路径解析到工作区根之内，做词法包含判断后
/// 再逐段解析 junction / 符号链接判一次真实路径；任何一步失败按越界拒绝（fail-closed）。
/// 供宿主工具桥（<c>HostToolBridge</c>）、<c>GrokTerminalPolicy</c> 与 <c>SuperagentPaths</c> 共用。
/// </summary>
public static class WorkspacePolicy
{
    /// <summary>标准入口：解析并校验路径落在 <paramref name="root"/> 之内。</summary>
    public static bool TryResolveInWorkspace(string root, string? path, bool allowAbsolute,
        bool requireExists, out string full, out string? error) =>
        TryResolveInWorkspace(root, path, allowAbsolute, requireExists, rejectParentSegments: false,
            out full, out error);

    /// <summary>
    /// 解析并校验路径：
    /// <paramref name="allowAbsolute"/> 为 false 时拒绝绝对路径；
    /// <paramref name="rejectParentSegments"/> 为 true 时任何 <c>..</c> 段直接拒绝；
    /// <paramref name="requireExists"/> 为 true 时要求目标目录已存在。
    /// </summary>
    public static bool TryResolveInWorkspace(string root, string? path, bool allowAbsolute,
        bool requireExists, bool rejectParentSegments, out string full, out string? error)
    {
        full = "";
        error = null;
        if (string.IsNullOrWhiteSpace(root) || !HostIo.DirectoryExists(root))
        {
            error = "工作区目录不存在";
            return false;
        }

        var raw = string.IsNullOrWhiteSpace(path) ? "." : path.Trim();
        if (!allowAbsolute && Path.IsPathRooted(raw))
        {
            error = "只接受工作区内的相对路径";
            return false;
        }
        if (rejectParentSegments)
        {
            foreach (var segment in raw.Split('/', '\\'))
            {
                if (segment == "..")
                {
                    error = "路径不得包含 ..";
                    return false;
                }
            }
        }

        string normalizedRoot;
        try { normalizedRoot = Normalize(Path.GetFullPath(root)); }
        catch (Exception ex)
        {
            error = "工作区路径无效：" + ex.Message;
            return false;
        }

        string candidate;
        try
        {
            candidate = Path.IsPathRooted(raw)
                ? Normalize(Path.GetFullPath(raw))
                : Normalize(Path.GetFullPath(Path.Combine(normalizedRoot, raw)));
        }
        catch (Exception ex)
        {
            error = "路径无效：" + ex.Message;
            return false;
        }

        if (!IsInside(normalizedRoot, candidate))
        {
            error = "路径越出工作区";
            return false;
        }
        if (requireExists && !HostIo.DirectoryExists(candidate))
        {
            error = "路径不存在";
            return false;
        }

        // junction / 符号链接：逐段解析工作区根与目标的真实路径后再判一次包含关系；失败按拒绝处理。
        var realRoot = ResolveReal(normalizedRoot);
        var realCandidate = ResolveReal(candidate);
        if (realRoot is null || realCandidate is null)
        {
            error = "路径无法解析（符号链接或权限），按越界拒绝";
            return false;
        }
        if (!IsInside(realRoot, realCandidate))
        {
            error = "路径经符号链接越出工作区";
            return false;
        }

        full = candidate;
        return true;
    }

    /// <summary>解析工作区根的真实路径（目录遍历时缓存一次，避免逐项重复解析根）；失败返回 null。</summary>
    public static string? RealRoot(string workspaceRoot)
    {
        try
        {
            if (!HostIo.DirectoryExists(workspaceRoot)) return null;
            return ResolveReal(Path.GetFullPath(workspaceRoot));
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// 遍历用逐项校验：条目词法上在根内、且真实路径也在已解析的根内（符号链接逃逸拒绝）。
    /// 根的真实路径由调用方用 <see cref="RealRoot"/> 解析一次后传入。
    /// </summary>
    public static bool IsEntryInside(string workspaceRoot, string realRoot, string entry)
    {
        try
        {
            var root = Normalize(Path.GetFullPath(workspaceRoot));
            var candidate = Path.GetFullPath(entry);
            if (!IsInside(root, candidate)) return false;
            var real = ResolveReal(candidate);
            return real is not null && IsInside(realRoot, real);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string Normalize(string path) =>
        path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static bool IsInside(string root, string candidate)
    {
        root = Normalize(root);
        candidate = Normalize(candidate);
        var comparison = PathComparison;
        if (string.Equals(root, candidate, comparison)) return true;
        return candidate.StartsWith(root + Path.DirectorySeparatorChar, comparison) ||
               candidate.StartsWith(root + Path.AltDirectorySeparatorChar, comparison);
    }

    /// <summary>逐段解析路径上的符号链接（目录链接也会展开），返回最终真实路径；解析失败返回 null（fail-closed）。</summary>
    private static string? ResolveReal(string path)
    {
        // 远端路径的链接解析在远端主机上完成，桌面侧只做词法校验（位置一致）。
        if (HostIo.IsRemote) return Path.GetFullPath(path);
        try
        {
            var full = Path.GetFullPath(path);
            var root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root)) return full;
            var current = root;
            foreach (var segment in full[root.Length..].Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            {
                if (segment.Length == 0) continue;
                var resolved = ResolveLink(Path.Combine(current, segment));
                if (resolved is null) return null;
                current = resolved;
            }
            return current;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>解析单个路径自身是否是链接；父目录的链接由 <see cref="ResolveReal"/> 逐段处理。异常返回 null。</summary>
    private static string? ResolveLink(string path)
    {
        try
        {
            FileSystemInfo? info = Directory.Exists(path) ? new DirectoryInfo(path)
                : File.Exists(path) ? new FileInfo(path)
                : null;
            if (info is null) return path;
            return info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? info.FullName;
        }
        catch (Exception)
        {
            // 无权限 / 链接环：无法证明目标在根内，拒绝解析。
            return null;
        }
    }
}
