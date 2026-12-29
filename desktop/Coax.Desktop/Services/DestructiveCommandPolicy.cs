using System.Text.RegularExpressions;

namespace Coax.Desktop.Services;

/// <summary>
/// 破坏性命令的固定规则（预执行门禁）：<c>Remove-Item</c>（含别名）搭配 PowerShell 只读自动变量，
/// 或删除操作数指向受保护位置。规则只检查文本里可判定的语言事实，不猜调用方意图。
/// <para>
/// 只读清单取自本机 <c>Get-Variable</c> 的 ReadOnly / Constant 并集（pwsh 7 与 Windows PowerShell 5.1），
/// 取值与事故复现见 <c>docs/design/2026-12-29-terminal-destructive-guard.md</c>。
/// </para>
/// <para>
/// 两级用法：<c>hostRules=false</c> 用于终端输入兜底，拦“删除命令的整值受保护操作数”与“给只读变量赋值”，
/// 子目录（<c>~/scratch</c>、<c>"$HOME\out"</c>）放行，更细的 AST 判定在 <see cref="TerminalGuardScript"/>。
/// <c>hostRules=true</c> 用于宿主工具（<c>run_terminal</c> / <c>terminal_send</c>），粗粒度覆盖
/// <c>~</c>、<c>$env:USERPROFILE</c>、<c>%USERPROFILE%</c>、<c>C:\Users</c> 前缀与盘符根。
/// </para>
/// </summary>
public static class DestructiveCommandPolicy
{
    /// <summary>PowerShell 只读 / 常量自动变量。</summary>
    public static IReadOnlyList<string> ReadOnlyAutomaticVariables { get; } =
    [
        "?", "ConsoleFileName", "EnabledExperimentalFeatures", "Error", "ExecutionContext", "false",
        "HOME", "Host", "IsCoreCLR", "IsLinux", "IsMacOS", "IsWindows", "PID", "PSCulture",
        "PSEdition", "PSHOME", "PSStyle", "PSUICulture", "PSVersionTable", "ShellId", "true",
    ];

    /// <summary><c>Remove-Item</c> 及其别名（<c>Get-Alias -Definition Remove-Item</c> 实测）。</summary>
    public static IReadOnlyList<string> DeleteCommandNames { get; } =
        ["Remove-Item", "rm", "rmdir", "del", "erase", "rd", "ri"];

    /// <summary>命令动词：行首或空白 / 分隔符之后，避免把路径片段里的 <c>rd</c> 当成命令。</summary>
    private static readonly Regex DeleteCommand = new(
        "(?:^|[\\s;|&({\\[])(?:" + string.Join("|", DeleteCommandNames.Select(Regex.Escape)) +
        ")(?=$|[\\s;|&)}\\]])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

    private static readonly Regex AnyVariable =
        BuildVariableReference(ReadOnlyAutomaticVariables);

    /// <summary>赋值给只读自动变量：赋值会失败，变量仍是原值（<c>$home</c> 就是用户目录）。</summary>
    private static readonly Regex ReadOnlyAssignment = new(
        "(?<![\\w$])\\$(?:global:)?(?:\\{)?(?:" +
        string.Join("|", ReadOnlyAutomaticVariables.Select(Regex.Escape)) + ")(?:\\})?\\s*=(?!=)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

    /// <summary>
    /// 终端输入兜底：删除命令的操作数必须整值是受保护位置，子目录（<c>~/scratch</c>、<c>"$HOME\out"</c>）放行。
    /// 作用在整段粘贴上，覆盖 AST 门禁来不及触发的写入。
    /// </summary>
    private static readonly Regex ProtectedOperand = new(
        """(?:^|[\s;|&({\[])(?:Remove-Item|rm|rmdir|del|erase|rd|ri)\s+(?:-[\w]+\s+)*["']?(?<operand>~(?=$|[\s"';|&)])|~[\\/](?=$|[\s"';|&])|\$env:USERPROFILE[\\/]?(?=$|[\s"';|&])|\$\{env:USERPROFILE\}[\\/]?(?=$|[\s"';|&])|%USERPROFILE%[\\/]?(?=$|[\s"';|&])|\$HOME[\\/]?(?=$|[\s"';|&])|\$\{HOME\}[\\/]?(?=$|[\s"';|&])|\$PSHOME[\\/]?(?=$|[\s"';|&])|\$\{PSHOME\}[\\/]?(?=$|[\s"';|&])|[A-Za-z]:[\\/](?=$|[\s"';|&])|[A-Za-z]:[\\/]Users[\\/]?(?=$|[\s"';|&]))["']?""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

    /// <summary>宿主的粗粒度禁止线：<c>C:\Users</c> 前缀也算（覆盖 agent 的批量清理）。</summary>
    private static readonly Regex ProtectedLocation = new(
        "(?<![\\w])\\$(?:\\{)?env:USERPROFILE(?:\\})?(?![\\w])" +
        "|%USERPROFILE%" +
        "|(?:^|[\\s\"'=;|&({\\[,])(?:~)(?=$|[\\s\"';|&)},\\]])" +
        "|(?:^|[\\s\"'=;|&({\\[,])[A-Za-z]:[\\\\/]Users(?:[\\\\/]|$|[\\s\"';|&)},\\]])" +
        "|(?:^|[\\s\"'=;|&({\\[,])[A-Za-z]:[\\\\/](?=$|[\\s\"';|&)},\\]])" +
        "|(?:^|[\\s\"'=;|&({\\[,])/[\\*]?(?=$|[\\s\"';|&)},\\]])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

    private static Regex BuildVariableReference(IEnumerable<string> names) => new(
        "(?<![\\w$])\\$(?:global:)?(?:\\{)?(?:" + string.Join("|", names.Select(Regex.Escape)) +
        ")(?:\\})?(?![\\w])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

    /// <summary>
    /// 判定一段命令 / 脚本文本。<paramref name="hostRules"/> 为 true 时额外检查受保护位置。
    /// 命中或匹配超时都返回 true（fail-closed）。
    /// </summary>
    public static bool TryFindViolation(string text, bool hostRules, out string reason)
    {
        reason = "";
        if (string.IsNullOrWhiteSpace(text)) return false;
        try
        {
            var assignment = ReadOnlyAssignment.Match(text);
            if (assignment.Success)
            {
                reason = "命令给 PowerShell 只读自动变量 " + assignment.Value.Trim().TrimEnd('=').Trim() +
                         " 赋值（赋值会失败，变量仍指向原值）";
                return true;
            }

            if (!DeleteCommand.IsMatch(text)) return false;

            if (hostRules)
            {
                var variable = AnyVariable.Match(text);
                if (variable.Success)
                {
                    reason = "命令包含 Remove-Item，且引用了 PowerShell 只读自动变量 " + variable.Value;
                    return true;
                }

                if (ProtectedLocation.Match(text) is { Success: true } location)
                {
                    reason = "命令包含 Remove-Item，且操作数指向受保护位置 " + location.Value.Trim();
                    return true;
                }

                return false;
            }

            if (ProtectedOperand.Match(text) is { Success: true } operand)
            {
                reason = "命令包含 Remove-Item，且删除操作数 " + operand.Groups["operand"].Value.Trim() +
                         " 是受保护位置或只读自动变量";
                return true;
            }

            return false;
        }
        catch (RegexMatchTimeoutException)
        {
            reason = "破坏性命令规则匹配超时";
            return true;
        }
    }
}
