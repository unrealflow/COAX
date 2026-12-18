using System;
using System.Collections.Generic;
using System.IO;

namespace Coax.Acp;

/// <summary>
/// 反向终端桥的边界策略：<c>cwd</c> 必须落在工作区根内（逐段解析 junction / 符号链接），
/// <c>useShell</c> 仅显式策略放行（默认按 argv 直接执行），<c>env</c> 不允许覆盖会改变
/// 可执行解析 / 模块加载的键。纯函数，便于单测。
/// </summary>
public static class GrokTerminalPolicy
{
    private static readonly HashSet<string> BlockedEnvKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "PATH",
        "PATHEXT",
        "COMSPEC",
        "SYSTEMROOT",
        "WINDIR",
        "SYSTEMDRIVE",
        "PSMODULEPATH",
        "LD_PRELOAD",
        "LD_LIBRARY_PATH",
        "DYLD_INSERT_LIBRARIES",
        "DYLD_LIBRARY_PATH",
        "GIT_SSH",
        "GIT_SSH_COMMAND",
        "NODE_OPTIONS",
        "PYTHONSTARTUP",
        "PYTHONPATH",
        "PYTHONHOME",
        "PERL5OPT",
        "RUBYOPT",
        "JAVA_TOOL_OPTIONS",
        "__COMPAT_LAYER",
        "HTTP_PROXY",
        "HTTPS_PROXY",
        "ALL_PROXY",
        "NO_PROXY",
        "BASH_ENV",
        "ENV",
        "SHELLOPTS",
        "PROMPT_COMMAND",
        "IFS",
    };

    /// <summary>
    /// <c>useShell</c> 裁决：缺省按 argv 直接执行；仅显式策略（<paramref name="allowShell"/>）放行
    /// <c>shell=true</c>，未放行时返回 false 并给出拒绝原因。
    /// </summary>
    public static bool TryResolveUseShell(bool? requestedShell, bool allowShell, out bool useShell,
        out string? error)
    {
        error = null;
        if (requestedShell == true && !allowShell)
        {
            useShell = false;
            error = "不允许 shell=true（未启用 shell 策略，按 argv 直接执行命令）";
            return false;
        }
        useShell = requestedShell == true && allowShell;
        return true;
    }

    /// <summary>解析并校验终端 <c>cwd</c>：缺省取工作区根；越界 / 不存在 / 无法解析均拒绝。</summary>
    public static bool TryResolveCwd(string workspaceRoot, string? requestedCwd, out string resolvedCwd,
        out string? error)
    {
        resolvedCwd = "";
        error = null;
        if (string.IsNullOrWhiteSpace(workspaceRoot))
        {
            error = "工作区根为空";
            return false;
        }

        string root;
        try
        {
            if (!Directory.Exists(workspaceRoot))
            {
                error = "工作区目录不存在";
                return false;
            }
            root = Normalize(Path.GetFullPath(workspaceRoot));
        }
        catch (Exception ex)
        {
            error = "工作区路径无效：" + ex.Message;
            return false;
        }

        var raw = string.IsNullOrWhiteSpace(requestedCwd) ? "." : requestedCwd.Trim();
        string candidate;
        try
        {
            candidate = Path.IsPathRooted(raw)
                ? Normalize(Path.GetFullPath(raw))
                : Normalize(Path.GetFullPath(Path.Combine(root, raw)));
        }
        catch (Exception ex)
        {
            error = "cwd 路径无效：" + ex.Message;
            return false;
        }

        if (!IsInside(root, candidate))
        {
            error = "cwd 越出工作区";
            return false;
        }
        if (!Directory.Exists(candidate))
        {
            error = "cwd 目录不存在";
            return false;
        }

        // junction / 符号链接：逐段解析工作区根与目标的真实路径后再判一次包含关系；失败按拒绝处理。
        var realRoot = ResolveReal(root);
        var realCandidate = ResolveReal(candidate);
        if (realRoot is null || realCandidate is null)
        {
            error = "cwd 路径无法解析（符号链接或权限），按越界拒绝";
            return false;
        }
        if (!IsInside(realRoot, realCandidate))
        {
            error = "cwd 经符号链接越出工作区";
            return false;
        }

        resolvedCwd = candidate;
        return true;
    }

    /// <summary>env 键是否允许覆盖（禁止会改变可执行解析的键）。</summary>
    public static bool IsAllowedEnvKey(string key) =>
        !string.IsNullOrWhiteSpace(key) && !BlockedEnvKeys.Contains(key.Trim());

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
            return null;
        }
    }
}
