namespace Coax.Desktop.Services;

/// <summary>
/// 终端启动选项（R0）：shell 路径、参数、环境、工作目录与网格一次收口。
/// 取代 <c>TerminalHost.Start(cwd, shellOverride, initScript, shellArgs)</c> 的位置参数扩展；
/// 旧签名保留，内部转成这里的实例。
/// </summary>
public sealed record TerminalStartOptions
{
    /// <summary>工作目录；profile 自带 cwd 时由调用方预先填入。</summary>
    public string Cwd { get; init; } = "";

    /// <summary>显式 shell 路径；空 = 按本机探测（pwsh → powershell → cmd）。</summary>
    public string? ShellPath { get; init; }

    /// <summary>显式 shell 参数；空 = 按 shell 类型给默认值。</summary>
    public string? ShellArgs { get; init; }

    /// <summary>启动时执行一次的脚本（PowerShell 用 <c>-EncodedCommand</c>）。</summary>
    public string? InitScript { get; init; }

    /// <summary>追加到继承环境之上的变量（profile 的 env）。</summary>
    public IReadOnlyDictionary<string, string>? Env { get; init; }

    /// <summary>0 = 用宿主当前列数。</summary>
    public int Columns { get; init; }

    /// <summary>0 = 用宿主当前行数。</summary>
    public int Rows { get; init; }

    /// <summary>来源 profile id（诊断用）。</summary>
    public string? ProfileId { get; init; }

    /// <summary>true = 保留用户 shell profile，不传 <c>-NoProfile</c>（R5）。</summary>
    public bool PreserveShellProfile { get; init; }

    /// <summary>旧位置参数签名的适配（诊断用的 shellOverride 仍走默认参数）。</summary>
    public static TerminalStartOptions FromLegacy(string cwd, string? shellOverride, string? initScript,
        string? shellArgs) => new()
    {
        Cwd = cwd,
        ShellPath = shellOverride,
        InitScript = initScript,
        ShellArgs = shellArgs,
    };

    /// <summary>从 profile 构造：路径 / 参数 / env / cwd / 是否保留用户配置。</summary>
    public static TerminalStartOptions FromProfile(string cwd, TerminalProfileConfig? profile,
        string? initScript = null, int columns = 0, int rows = 0, string? shellOverride = null)
    {
        if (shellOverride is not null)
        {
            return new TerminalStartOptions
            {
                Cwd = cwd, ShellPath = shellOverride, InitScript = initScript, Columns = columns, Rows = rows,
            };
        }
        return new TerminalStartOptions
        {
            Cwd = profile?.Cwd is { Length: > 0 } dir ? dir : cwd,
            ShellPath = profile?.Path,
            ShellArgs = string.IsNullOrEmpty(profile?.Args) ? null : profile.Args,
            InitScript = initScript,
            Env = profile?.Environment,
            Columns = columns,
            Rows = rows,
            ProfileId = profile?.Id,
            PreserveShellProfile = profile?.PreserveProfile == true,
        };
    }
}
