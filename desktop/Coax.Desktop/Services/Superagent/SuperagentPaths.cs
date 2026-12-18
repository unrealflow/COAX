using ChatACP.WorkerServer.Core.Workers;

namespace Coax.Desktop.Services.Superagent;

/// <summary>
/// Super agent 只读文件工具的路径边界（设计文档 §4.2）：相对路径按工作区根解析，
/// 绝对路径、含 <c>..</c> 段的路径、以及解析后跳出工作区根（含符号链接逃逸）一律拒绝。
/// 具体解析 / 链接逐段展开统一委托 <see cref="WorkspacePolicy"/>（B1-2）。
/// </summary>
public static class SuperagentPaths
{
    /// <summary>把 <paramref name="relative"/> 解析到 <paramref name="workspaceRoot"/> 之内。</summary>
    public static bool TryResolve(string workspaceRoot, string? relative, out string fullPath, out string? error) =>
        WorkspacePolicy.TryResolveInWorkspace(workspaceRoot, relative, allowAbsolute: false,
            requireExists: false, rejectParentSegments: true, out fullPath, out error);

    /// <summary>解析工作区根的真实路径（目录遍历时缓存一次，避免逐项重复解析根）；失败返回 null。</summary>
    public static string? RealRoot(string workspaceRoot) => WorkspacePolicy.RealRoot(workspaceRoot);

    /// <summary>
    /// 遍历用逐项校验：条目词法上在根内、且真实路径也在已解析的根内（符号链接逃逸拒绝）。
    /// 根的真实路径由调用方用 <see cref="RealRoot"/> 解析一次后传入。
    /// </summary>
    public static bool IsEntryInside(string workspaceRoot, string realRoot, string entry) =>
        WorkspacePolicy.IsEntryInside(workspaceRoot, realRoot, entry);
}
