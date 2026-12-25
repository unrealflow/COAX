namespace Coax.Desktop.Services;

/// <summary>自动化目标 sentinel 判定与路径规范化（U-06 自 AutomationService 拆出的纯函数，行为等价）。</summary>
internal static class CronTargets
{
    internal const string SuperTarget = "@super";
    internal const string AllWorkspacesTarget = "@all";
    internal const string ControlTarget = "@control";

    /// <summary>目标是否是 Super agent（大小写不敏感，忽略尾部分隔符）。</summary>
    internal static bool IsSuperTarget(string? workspace) =>
        !string.IsNullOrWhiteSpace(workspace) &&
        string.Equals(workspace.Trim().TrimEnd('\\', '/'), SuperTarget, StringComparison.OrdinalIgnoreCase);

    /// <summary>目标是否是「所有工作区」（仅主 turn 有效）。</summary>
    internal static bool IsAllWorkspacesTarget(string? workspace) =>
        !string.IsNullOrWhiteSpace(workspace) &&
        string.Equals(workspace.Trim().TrimEnd('\\', '/'), AllWorkspacesTarget, StringComparison.OrdinalIgnoreCase);

    /// <summary>目标是否是全局控制作业（启停其它作业）。</summary>
    internal static bool IsControlTarget(string? workspace) =>
        !string.IsNullOrWhiteSpace(workspace) &&
        string.Equals(workspace.Trim().TrimEnd('\\', '/'), ControlTarget, StringComparison.OrdinalIgnoreCase);

    /// <summary>跨工作区目标：只含 @all（主 turn）。</summary>
    internal static bool IsCrossWorkspaceTarget(string? workspace) => IsAllWorkspacesTarget(workspace);

    /// <summary>
    /// 跨工作区作业的脚本路径校验：相对路径会随触发工作区变化，只允许绝对路径。
    /// 返回 null 表示通过；否则返回可直接展示的错误文案。
    /// </summary>
    internal static string? ValidateCrossWorkspaceScript(string? workspace, string? script)
    {
        if (string.IsNullOrWhiteSpace(script) || !IsCrossWorkspaceTarget(workspace)) return null;
        var path = script.Trim();
        return Path.IsPathFullyQualified(path)
            ? null
            : "Cross-workspace jobs require an absolute script path (for example  D:\\repo\\scripts\\primary-output.ps1）";
    }

    /// <summary>到点是否交给 Super 回合派发（只剩 @super）。</summary>
    internal static bool IsGlobalTarget(string? workspace) => IsSuperTarget(workspace);
    internal static string Normalize(string path)
    {
        // Super / 所有工作区 / 控制作业目标是 sentinel，不是路径：原样返回。
        if (IsSuperTarget(path)) return SuperTarget;
        if (IsAllWorkspacesTarget(path)) return AllWorkspacesTarget;
        if (IsControlTarget(path)) return ControlTarget;
        try { return Path.GetFullPath(path).TrimEnd('\\', '/'); }
        catch (Exception) { return path.TrimEnd('\\', '/'); }
    }

}
