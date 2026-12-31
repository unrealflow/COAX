using System;
using System.IO;
using ChatACP.WorkerServer.Core.Workers;

namespace Coax.Desktop.Services.Agent;

/// <summary>
/// Agent 只读文件工具的路径解析：相对路径按工作区根解析，绝对路径与 <c>..</c> 段按原意解析。
/// 读取不受工作区边界限制；工作区内的目录遍历仍用 <see cref="IsEntryInside"/> 校验链接逃逸。
/// </summary>
public static class AgentPaths
{
    /// <summary>解析读取路径：相对路径基于 <paramref name="workspaceRoot"/>，绝对路径原样使用。</summary>
    public static bool TryResolveReadable(string workspaceRoot, string? path, out string fullPath, out string? error)
    {
        fullPath = "";
        error = null;
        var raw = string.IsNullOrWhiteSpace(path) ? "." : path.Trim();
        try
        {
            fullPath = Path.IsPathRooted(raw)
                ? Path.GetFullPath(raw)
                : Path.GetFullPath(Path.Combine(Path.GetFullPath(workspaceRoot), raw));
            return true;
        }
        catch (Exception ex)
        {
            error = "路径无效：" + ex.Message;
            return false;
        }
    }

    /// <summary>工具结果里展示的路径：工作区内给相对路径，工作区外给绝对路径。</summary>
    public static string DisplayPath(string workspaceRoot, string fullPath)
    {
        try
        {
            var relative = Path.GetRelativePath(Path.GetFullPath(workspaceRoot), fullPath);
            if (relative != ".." &&
                !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
                !Path.IsPathRooted(relative))
                return relative.Replace('\\', '/');
        }
        catch (Exception)
        {
            // 相对路径算不出来时回退绝对路径。
        }
        return fullPath;
    }

    /// <summary>解析工作区根的真实路径（目录遍历时缓存一次，避免逐项重复解析根）；失败返回 null。</summary>
    public static string? RealRoot(string workspaceRoot) => WorkspacePolicy.RealRoot(workspaceRoot);

    /// <summary>完整路径是否位于工作区根内（含根本身）；按规范化后的路径前缀比较。</summary>
    public static bool IsInside(string workspaceRoot, string fullPath)
    {
        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
            var full = Path.GetFullPath(fullPath);
            if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase)) return true;
            var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
            return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// 遍历用逐项校验：条目词法上在根内、且真实路径也在已解析的根内（符号链接逃逸拒绝）。
    /// 根的真实路径由调用方用 <see cref="RealRoot"/> 解析一次后传入。
    /// </summary>
    public static bool IsEntryInside(string workspaceRoot, string realRoot, string entry) =>
        WorkspacePolicy.IsEntryInside(workspaceRoot, realRoot, entry);
}
