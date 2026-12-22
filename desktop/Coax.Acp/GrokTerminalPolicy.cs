using ChatACP.WorkerServer.Core.Workers;

namespace Coax.Acp;

/// <summary>
/// 反向终端桥的边界策略：<c>cwd</c> 必须落在工作区根内（逐段解析 junction / 符号链接），
/// <c>useShell</c> 仅显式策略放行（默认按 argv 直接执行），<c>env</c> 只允许白名单内的
/// 显示 / 本地化键（见 <see cref="AllowedEnvKeys"/>）与会话显式提供的扩展键。纯函数，便于单测。
/// </summary>
public static class GrokTerminalPolicy
{
    /// <summary>
    /// 允许 agent 覆盖的终端环境变量（白名单，OrdinalIgnoreCase）：仅显示 / 本地化相关键，
    /// 不含 PATH / PATHEXT / COMSPEC 等可执行解析键，也不含 PAGER / GIT_* / EDITOR / VISUAL /
    /// LESS / SSH_* 等会被工具解释成命令或改变外部行为的键。
    /// </summary>
    private static readonly HashSet<string> AllowedEnvKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "LANG",
        "LC_ALL",
        "LC_CTYPE",
        "LC_MESSAGES",
        "TZ",
        "TERM",
        "COLUMNS",
        "LINES",
        "NO_COLOR",
        "FORCE_COLOR",
        "CLICOLOR",
        "CLICOLOR_FORCE",
    };

    /// <summary>
    /// <c>useShell</c> 裁决：省略 <c>shell</c> 时沿用 Grok CLI 的既有契约（<c>command</c> 是整条
    /// shell 命令行，经系统 shell 执行）；显式 <c>shell=true</c> 仅在 <paramref name="allowShell"/>
    /// 放行时接受；<c>shell=false</c> 按 argv 直接执行。
    /// </summary>
    public static bool TryResolveUseShell(bool? requestedShell, bool allowShell, out bool useShell,
        out string? error)
    {
        error = null;
        if (requestedShell is null)
        {
            useShell = true;
            return true;
        }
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
        if (string.IsNullOrWhiteSpace(workspaceRoot))
        {
            resolvedCwd = "";
            error = "工作区根为空";
            return false;
        }
        if (WorkspacePolicy.TryResolveInWorkspace(workspaceRoot, requestedCwd, allowAbsolute: true,
                requireExists: true, out resolvedCwd, out error))
            return true;
        // 保持 agent 侧既有错误文案前缀（B1-A 复审 P2-1）：cwd 越出工作区 / cwd 目录不存在 …
        error = string.IsNullOrEmpty(error) ? "cwd 路径无效" : "cwd " + error;
        return false;
    }

    /// <summary>env 键是否允许覆盖：仅白名单内的键放行（fail-closed）。</summary>
    public static bool IsAllowedEnvKey(string key) => IsAllowedEnvKey(key, null);

    /// <summary>
    /// env 键是否允许覆盖：白名单 ∪ 会话显式策略（<paramref name="extraAllowed"/>，大小写不敏感）。
    /// </summary>
    public static bool IsAllowedEnvKey(string key, IReadOnlySet<string>? extraAllowed)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        var trimmed = key.Trim();
        if (AllowedEnvKeys.Contains(trimmed)) return true;
        if (extraAllowed is null || extraAllowed.Count == 0) return false;
        foreach (var allowed in extraAllowed)
        {
            if (allowed is not null && string.Equals(allowed.Trim(), trimmed, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
