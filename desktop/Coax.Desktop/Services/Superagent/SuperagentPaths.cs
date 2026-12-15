using System;
using System.IO;

namespace Coax.Desktop.Services.Superagent;

/// <summary>
/// Super agent 只读文件工具的路径边界（设计文档 §4.2）：相对路径按工作区根解析，
/// 绝对路径、含 <c>..</c> 段的路径、以及解析后跳出工作区根（含符号链接逃逸）一律拒绝。
/// </summary>
public static class SuperagentPaths
{
    /// <summary>把 <paramref name="relative"/> 解析到 <paramref name="workspaceRoot"/> 之内。</summary>
    public static bool TryResolve(string workspaceRoot, string? relative, out string fullPath, out string? error)
    {
        fullPath = "";
        error = null;
        if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
        {
            error = "工作区目录不存在";
            return false;
        }

        relative = string.IsNullOrWhiteSpace(relative) ? "." : relative.Trim();
        if (Path.IsPathRooted(relative))
        {
            error = "只接受工作区内的相对路径";
            return false;
        }
        foreach (var segment in relative.Split('/', '\\'))
        {
            if (segment == "..")
            {
                error = "路径不得包含 ..";
                return false;
            }
        }

        string root;
        try { root = Normalize(Path.GetFullPath(workspaceRoot)); }
        catch (Exception ex)
        {
            error = "工作区路径无效：" + ex.Message;
            return false;
        }

        string candidate;
        try { candidate = Path.GetFullPath(Path.Combine(root, relative)); }
        catch (Exception ex)
        {
            error = "路径无效：" + ex.Message;
            return false;
        }

        if (!IsInside(root, candidate))
        {
            error = "路径越出工作区";
            return false;
        }

        // 符号链接：逐段解析工作区根与目标的真实路径，再判一次包含关系；解析失败按拒绝处理。
        var realRoot = ResolveReal(root);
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

        fullPath = candidate;
        return true;
    }

    private static string Normalize(string path) => path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    /// <summary>解析工作区根的真实路径（目录遍历时缓存一次，避免逐项重复解析根）；失败返回 null。</summary>
    public static string? RealRoot(string workspaceRoot)
    {
        try
        {
            if (!Directory.Exists(workspaceRoot)) return null;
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

    private static bool IsInside(string root, string candidate)
    {
        root = Normalize(root);
        candidate = Normalize(candidate);
        if (string.Equals(root, candidate, StringComparison.OrdinalIgnoreCase)) return true;
        return candidate.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
               candidate.StartsWith(root + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>逐段解析路径上的符号链接（目录链接也会展开），返回最终真实路径；解析失败返回 null（fail-closed）。</summary>
    private static string? ResolveReal(string path)
    {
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
