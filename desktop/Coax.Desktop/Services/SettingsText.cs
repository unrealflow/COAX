namespace Coax.Desktop.Services;

/// <summary>
/// X-03：设置页用户可读文案。实现术语（例如 --always-approve / stale-write / allow / elicit /
/// maxConsecutive）不直接出现在状态文本里，只保留在 Tooltip 与诊断节；写盘键值不在这里决定。
/// </summary>
public static class SettingsText
{
    public static string ApprovalMode(bool askMode) => askMode ? "Ask every time" : "Auto-approve";

    public static string WriteGuard(bool enabled) => enabled ? "On (reject stale writes)" : "Off";

    public static string Motion(bool enabled) => enabled ? "On" : "Off";

    public static string WorkerWaitImmediate(bool enabled) =>
        enabled ? "On (returns immediately)" : "Off (long-poll up to timeout)";

    public static string AutoContinue(bool enabled, int? maxConsecutive) =>
        !enabled ? "Off" : maxConsecutive is { } max ? $"On (max {max} in a row)" : "On";

    public static string AutoContinueDetail(bool enabled, int? maxConsecutive, string? prompt) =>
        $"auto-continue.json · enabled={(enabled ? "true" : "false")} · " +
        $"maxConsecutive={maxConsecutive?.ToString() ?? "-"} · prompt={prompt ?? "-"}";

    public static string TerminalSnapshot(bool enabled) =>
        enabled ? "On (agent can read the current terminal)" : "Off (agent cannot read the current terminal)";

    public static string ShellIntegration(bool enabled) =>
        enabled ? "On (records command history; applies to new tabs)" : "Off";

    public static string ComputerUseConsent(string? consent) =>
        string.Equals(consent, "elicit", System.StringComparison.OrdinalIgnoreCase) ? "Ask every time" : "Authorize for the session";

    public static string ComputerUse(bool enabled, string? consent) =>
        enabled ? $"On ({ComputerUseConsent(consent)})" : "Off";

    public static string PrimaryCreateLock(bool locked) =>
        locked ? "Locked (main session cannot open parallel sessions)" : "Unlocked (main session can open parallel sessions)";
}
