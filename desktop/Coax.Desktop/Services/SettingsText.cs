namespace Coax.Desktop.Services;

/// <summary>
/// X-03：设置页用户可读文案。实现术语（例如 --always-approve / stale-write / allow / elicit /
/// maxConsecutive）不直接出现在状态文本里，只保留在 Tooltip 与诊断节；写盘键值不在这里决定。
/// </summary>
public static class SettingsText
{
    public static string ApprovalMode(bool askMode) => askMode ? "每次询问" : "自动批准";

    public static string WriteGuard(bool enabled) => enabled ? "开启（拒绝过期写入）" : "关闭";

    public static string Motion(bool enabled, bool systemAllows) =>
        systemAllows ? (enabled ? "开（跟随系统）" : "关") : "关（系统已关闭动画）";

    public static string AutoContinue(bool enabled, int? maxConsecutive) =>
        !enabled ? "关" : maxConsecutive is { } max ? $"开（最多连续 {max} 次）" : "开";

    public static string AutoContinueDetail(bool enabled, int? maxConsecutive, string? prompt) =>
        $"auto-continue.json · enabled={(enabled ? "true" : "false")} · " +
        $"maxConsecutive={maxConsecutive?.ToString() ?? "-"} · prompt={prompt ?? "-"}";

    public static string TerminalSnapshot(bool enabled) =>
        enabled ? "开启（agent 可读取当前终端）" : "关闭（agent 无法读取当前终端）";

    public static string ShellIntegration(bool enabled) =>
        enabled ? "开启（记录命令历史，新页签生效）" : "关闭";

    public static string ComputerUseConsent(string? consent) =>
        string.Equals(consent, "elicit", System.StringComparison.OrdinalIgnoreCase) ? "每次询问" : "整场授权";

    public static string ComputerUse(bool enabled, string? consent) =>
        enabled ? $"开启（{ComputerUseConsent(consent)}）" : "关闭";

    public static string PrimaryCreateLock(bool locked) =>
        locked ? "已锁定（主会话不能新建并行会话）" : "未锁定（主会话可新建并行会话）";
}
