namespace Coax.Desktop.Services;

/// <summary>
/// workspace trust 门禁（R5）：受限模式（未信任工作区）下不执行 profile 指向的工作区内容。
/// <para>
/// 判定看 profile 的 <see cref="TerminalProfileConfig.Path"/>、<see cref="TerminalProfileConfig.Args"/>
/// 与 <see cref="TerminalProfileConfig.Env"/> 里出现的路径：只认「根路径或带分隔符」的片段，
/// 相对路径按工作区根解析；落在未信任工作区内即视为工作区来源。命中时退回探测到的默认 shell，
/// 并把原因写进终端输出与状态栏，不静默放行。cwd 只是工作目录，不参与判定。
/// </para>
/// </summary>
public static class TerminalTrustGate
{
    /// <summary>
    /// 过滤一个 profile：工作区已信任 / 非工作区来源时原样返回；否则返回 (null, 说明)。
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
        catch (Exception)
        {
            return (profile, null);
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
            return false;
        }
        var sep = Path.DirectorySeparatorChar;

        bool Inside(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate)) return false;
            var text = candidate.Trim().Trim('"', '\'');
            if (text.Length == 0) return false;
            // 只有根路径或带分隔符的片段才当路径看：`coax`、`-NoProfile` 这类环境值 / 参数不参与。
            var pathLike = Path.IsPathRooted(text) || text.Contains(sep) || text.Contains('/');
            if (!pathLike) return false;
            try
            {
                var full = Path.GetFullPath(Path.IsPathRooted(text) ? text : Path.Combine(root, text));
                return string.Equals(full, root, StringComparison.OrdinalIgnoreCase) ||
                       full.StartsWith(root + sep, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception)
            {
                return false;
            }
        }

        if (Inside(profile.Path)) return true;
        if (!string.IsNullOrWhiteSpace(profile.Args))
        {
            foreach (var token in profile.Args.Split([' ', '\t', '"'], StringSplitOptions.RemoveEmptyEntries))
                if (Inside(token)) return true;
        }
        if (!string.IsNullOrWhiteSpace(profile.Env))
        {
            foreach (var pair in profile.Env.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=');
                if (eq <= 0) continue;
                if (Inside(pair[(eq + 1)..])) return true;
            }
        }
        return false;
    }
}
