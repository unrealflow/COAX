using System.Text;
using ChatACP.WorkerServer.Core.Workers;

namespace Coax.Desktop.Services;

/// <summary>
/// workspace trust 门禁（R5）：受限模式（未信任工作区）下不执行 profile 指向的工作区内容。
/// <para>
/// 判定看 profile 的 <see cref="TerminalProfileConfig.Path"/>、<see cref="TerminalProfileConfig.Args"/>
/// 与 <see cref="TerminalProfileConfig.Env"/> 里出现的路径：只认「根路径或带分隔符」的片段，
/// 相对路径按工作区根解析；落在未信任工作区内即视为工作区来源。命中时退回探测到的默认 shell，
/// 并把原因写进终端输出与状态栏，不静默放行。cwd 只是工作目录，不参与判定。
/// </para>
/// <para>
/// 失败一律 fail-closed：工作区根或候选路径无法解析时按「不可信」处理；参数按 CreateProcessW
/// 命令行规则拆分（引号成对、反斜杠转义、空白分隔）；路径经 <see cref="WorkspacePolicy"/> 逐段校验。
/// </para>
/// </summary>
public static class TerminalTrustGate
{
    /// <summary>
    /// 过滤一个 profile：工作区已信任 / 非工作区来源时原样返回；否则返回 (null, 说明)。
    /// 工作区根无法解析时按不可信处理，退回默认 shell（fail-closed）。
    /// </summary>
    public static (TerminalProfileConfig? Profile, string? Notice) Apply(
        TerminalProfileConfig? profile, string? workspaceRoot)
    {
        if (profile is null || string.IsNullOrWhiteSpace(workspaceRoot)) return (profile, null);
        string root;
        try
        {
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        }
        catch (Exception ex)
        {
            return (null, "受限模式：工作区路径无法解析（" + ex.GetType().Name +
                          "），已退回默认 shell");
        }
        if (TerminalSettings.IsWorkspaceTrusted(root)) return (profile, null);
        if (!IsWorkspaceSourced(profile, root)) return (profile, null);
        return (null, "受限模式：profile '" + profile.DisplayName +
                      "' 引用了未信任工作区内的脚本/程序，已退回默认 shell（信任此工作区后恢复）");
    }

    /// <summary>profile 的 path / args / env 是否引用了工作区内的路径（相对路径按工作区根解析）。</summary>
    public static bool IsWorkspaceSourced(TerminalProfileConfig profile, string workspaceRoot)
    {
        string root;
        try
        {
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        }
        catch (Exception)
        {
            // 根无法解析时无法证明 profile 与工作区无关：按不可信处理（fail-closed）。
            return true;
        }
        if (!Directory.Exists(root)) return true;

        if (Inside(root, profile.Path)) return true;
        foreach (var token in ParseCommandLineArgs(profile.Args))
            if (Inside(root, token)) return true;
        if (!string.IsNullOrWhiteSpace(profile.Env))
        {
            foreach (var pair in profile.Env.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=');
                if (eq <= 0) continue;
                // env 值整体作为候选路径（允许值本身含空格与引号）。
                if (Inside(root, pair[(eq + 1)..])) return true;
            }
        }
        return false;
    }

    /// <summary>
    /// 候选片段是否指向工作区内：先做词法包含，再用 <see cref="WorkspacePolicy"/> 逐段解析链接
    /// 校验真实路径；无法解析或工作区根状态异常时按「工作区内来源」处理（fail-closed）。
    /// </summary>
    internal static bool Inside(string root, string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return false;
        var text = candidate.Trim().Trim('"', '\'');
        if (text.Length == 0) return false;
        var sep = Path.DirectorySeparatorChar;
        // 只有根路径或带分隔符的片段才当路径看：`coax`、`-NoProfile` 这类环境值 / 参数不参与。
        var pathLike = Path.IsPathRooted(text) || text.Contains(sep) || text.Contains('/');
        if (!pathLike) return false;

        string full;
        try
        {
            full = Path.GetFullPath(Path.IsPathRooted(text) ? text : Path.Combine(root, text));
        }
        catch (Exception)
        {
            return true;
        }

        var normalizedRoot = Path.TrimEndingDirectorySeparator(root);
        var normalizedFull = Path.TrimEndingDirectorySeparator(full);
        if (IsUnder(normalizedRoot, normalizedFull)) return true;

        // 词法外路径按 WorkspacePolicy 再判一次（无法通过词法检查时一律 false）；
        // 任何解析失败都在上方按 fail-closed 处理。
        return WorkspacePolicy.TryResolveInWorkspace(normalizedRoot, text, allowAbsolute: true,
            requireExists: false, out _, out _);
    }

    private static bool IsUnder(string root, string candidate)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(root, candidate, comparison)) return true;
        return candidate.StartsWith(root + Path.DirectorySeparatorChar, comparison) ||
               candidate.StartsWith(root + Path.AltDirectorySeparatorChar, comparison);
    }

    /// <summary>按 Windows CreateProcessW / CommandLineToArgvW 规则拆分命令行参数。</summary>
    internal static IReadOnlyList<string> ParseCommandLineArgs(string? commandLine)
    {
        var list = new List<string>();
        if (string.IsNullOrEmpty(commandLine)) return list;
        var current = new StringBuilder();
        var inQuotes = false;
        var hasToken = false;
        var i = 0;
        while (i < commandLine.Length)
        {
            var c = commandLine[i];
            if (c == '\\')
            {
                var slashes = 0;
                while (i < commandLine.Length && commandLine[i] == '\\')
                {
                    slashes++;
                    i++;
                }
                if (i < commandLine.Length && commandLine[i] == '"')
                {
                    current.Append('\\', slashes / 2);
                    if (slashes % 2 == 0) inQuotes = !inQuotes;
                    else current.Append('"');
                    i++;
                }
                else
                {
                    current.Append('\\', slashes);
                }
                hasToken = true;
                continue;
            }
            if (c == '"')
            {
                if (inQuotes && i + 1 < commandLine.Length && commandLine[i + 1] == '"')
                {
                    current.Append('"');
                    i += 2;
                    hasToken = true;
                    continue;
                }
                inQuotes = !inQuotes;
                hasToken = true;
                i++;
                continue;
            }
            if (char.IsWhiteSpace(c) && !inQuotes)
            {
                if (hasToken)
                {
                    list.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }
                i++;
                continue;
            }
            current.Append(c);
            hasToken = true;
            i++;
        }
        if (hasToken) list.Add(current.ToString());
        return list;
    }
}
