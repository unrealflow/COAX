using System.Text;

namespace Coax.Desktop.Services;

/// <summary>
/// 终端条目命名输入：标题（OSC 0 / OSC 2）、当前前台命令行（OSC 133 E/D）、cwd、序号。
/// 全部字段可选，<see cref="Format(in TerminalTitleInput)"/> 按固定优先级取第一个可用来源。
/// </summary>
/// <param name="Title">shell / 程序用 <c>ESC ] 0 ; …</c> 或 <c>ESC ] 2 ; …</c> 设置的窗口标题。</param>
/// <param name="Command">当前（或最近一条）前台命令行，来自 OSC 133 的 E / D 标记。</param>
/// <param name="Cwd">终端进程的工作目录；也可由 <c>OSC 7</c> / ConEmu <c>OSC 9;9</c> 上报。</param>
/// <param name="Root">工作区根目录：用来把 cwd 折成相对后缀（对标 ChatACP 的 <c>shellNameFor</c>）。</param>
/// <param name="Index">序号兜底用（从 1 开始；0 表示还没有序号）。</param>
/// <param name="Prefix">产品名前缀，默认「终端」。</param>
/// <param name="MaxLength">展示名长度上限（含省略号）。</param>
public readonly record struct TerminalTitleInput(
    string? Title = null,
    string? Command = null,
    string? Cwd = null,
    string? Root = null,
    int Index = 0,
    string? Prefix = null,
    int MaxLength = TerminalTitleFormatter.DefaultMaxLength);

/// <summary>
/// 终端条目的展示名（纯函数，无 UI 依赖，可直接单测）。并行任务按
/// <see cref="Format(in TerminalTitleInput)"/> 绑定即可，不要另写一份规则。
///
/// 取值优先级（第一条非空者胜出）：
/// <list type="number">
/// <item>OSC 0 / OSC 2 标题 —— 由正在跑的程序自己写的「这个名字最能说明在干什么」。通用默认值
/// （<c>pwsh</c> / <c>Windows PowerShell</c> / <c>cmd</c> / <c>Terminal</c> 等，见
/// <see cref="GenericTitles"/>）视为没有标题，否则每个终端都叫同一个名字。</item>
/// <item>当前前台命令行 —— 来自 OSC 133 的 E（提交）/ D（结束）标记，如 <c>npm test</c>。</item>
/// <item>cwd 使用描述 —— 对标 ChatACP：根目录直接用产品名，子目录补相对后缀，
/// 根目录外补末级目录名（<c>ChatACP · src</c> / <c>ChatACP · tmp</c>）。见
/// <c>D:\SDK\ChatACP\src\acp-module\bridge\terminal.ts</c>（49ea2a0）<c>POOL_NAME</c> :160、
/// <c>shellNameFor</c> :675-688、<c>createTerminal({name})</c> :1095-1097。</item>
/// <item>序号兜底 —— <c>终端 3</c>；连序号都没有时只剩前缀。</item>
/// </list>
///
/// 截断：ChatACP 自己不截断（VS Code 页签由 UI 层加省略号），Coax 的气泡没有 UI 层省略，
/// 因此在格式化时截到 <see cref="DefaultMaxLength"/> 个字符并以 U+2026 收尾；不会切在
/// 代理对中间。清洗：去掉 ANSI 转义与控制字符，连续空白折成一个空格。
/// </summary>
public static class TerminalTitleFormatter
{
    /// <summary>展示名长度上限（字符数，含末尾省略号）。</summary>
    public const int DefaultMaxLength = 32;

    /// <summary>没有标题 / 命令 / cwd 时使用的前缀，也是 cwd 描述的基底。</summary>
    public const string DefaultPrefix = "终端";

    /// <summary>
    /// 各 shell 未定制标题时写出的通用名字。命中即当作「没有标题」，让位给命令行 / cwd。
    /// 比较前会先做 <see cref="Sanitize"/> 并转小写，逐项精确匹配（不做前缀匹配，避免误伤
    /// 用户自己起的 <c>pwsh - 构建</c>）。
    /// </summary>
    private static readonly string[] GenericTitles =
    [
        "terminal", "console", "conhost", "windows terminal",
        "pwsh", "powershell", "windows powershell", "cmd", "cmd.exe",
        "bash", "zsh", "sh", "fish", "wsl",
    ];

    /// <summary>按优先级算展示名；任何字段为 null/空白都会自然落到下一档。</summary>
    public static string Format(in TerminalTitleInput input)
    {
        var prefix = Sanitize(input.Prefix) is { Length: > 0 } p ? p : DefaultPrefix;
        var max = input.MaxLength > 0 ? input.MaxLength : DefaultMaxLength;

        var title = Sanitize(input.Title);
        if (title.Length > 0 && !IsGenericTitle(title)) return Truncate(title, max);

        var command = Sanitize(input.Command);
        if (command.Length > 0) return Truncate(command, max);

        var usage = UsageFromCwd(prefix, input.Cwd, input.Root);
        if (usage.Length > 0) return Truncate(usage, max);

        return input.Index > 0 ? $"{prefix} {input.Index}" : prefix;
    }

    /// <summary>是否属于 shell 的通用默认标题（这类标题不参与命名）。</summary>
    public static bool IsGenericTitle(string? title)
    {
        var text = Sanitize(title).ToLowerInvariant();
        if (text.Length == 0) return false;
        foreach (var candidate in GenericTitles)
            if (string.Equals(text, candidate, StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>
    /// cwd → 使用描述（对标 ChatACP <c>shellNameFor</c>）：根目录 = 前缀；根目录下 = 前缀 + 相对
    /// 后缀；根目录外 = 前缀 + 末级目录名；cwd 为空返回空串（交给序号兜底）。
    /// </summary>
    public static string UsageFromCwd(string prefix, string? cwd, string? root)
    {
        var dir = TrimSeparators((cwd ?? "").Trim());
        if (dir.Length == 0) return "";

        var rootDir = TrimSeparators((root ?? "").Trim());
        if (rootDir.Length > 0)
        {
            if (SamePath(dir, rootDir)) return prefix;
            if (IsUnder(dir, rootDir))
                return prefix + " · " + dir[(rootDir.Length + 1)..].Replace('/', '\\');
        }

        var baseName = LastSegment(dir);
        return baseName.Length > 0 ? prefix + " · " + baseName : prefix;
    }

    /// <summary>去掉 ANSI 转义、控制字符，把连续空白折成一个空格。</summary>
    public static string Sanitize(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        var sb = new StringBuilder(raw.Length);
        var pendingSpace = false;
        for (var i = 0; i < raw.Length; i++)
        {
            var c = raw[i];
            if (c == '\u001b')
            {
                i = SkipEscape(raw, i);
                pendingSpace = sb.Length > 0;
                continue;
            }
            if (char.IsControl(c) || char.IsWhiteSpace(c))
            {
                if (sb.Length > 0) pendingSpace = true;
                continue;
            }
            if (pendingSpace) { sb.Append(' '); pendingSpace = false; }
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>截到 <paramref name="max"/> 个字符（含省略号），不切断代理对。</summary>
    public static string Truncate(string text, int max)
    {
        if (max <= 0 || text.Length <= max) return text;
        var cut = max - 1;
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1])) cut--;
        return string.Concat(text.AsSpan(0, cut), "…");
    }

    private static int SkipEscape(string s, int esc)
    {
        var i = esc + 1;
        if (i >= s.Length) return s.Length - 1;
        switch (s[i])
        {
            case '[':
                i++;
                while (i < s.Length && !(s[i] >= '@' && s[i] <= '~')) i++;
                return Math.Min(i, s.Length - 1);
            case ']':
                i++;
                while (i < s.Length)
                {
                    if (s[i] == '\a') return i;
                    if (s[i] == '\u001b' && i + 1 < s.Length && s[i + 1] == '\\') return i + 1;
                    i++;
                }
                return s.Length - 1;
            default:
                return Math.Min(i, s.Length - 1);
        }
    }

    private static string TrimSeparators(string path)
    {
        if (path.Length == 0) return path;
        var end = path.Length;
        while (end > 0 && (path[end - 1] == '\\' || path[end - 1] == '/'))
        {
            // 盘符根 "C:\" 保留盘符本身，别把 "C:" 也削掉。
            if (end >= 2 && path[end - 2] == ':') break;
            end--;
        }
        return end == path.Length ? path : path[..end];
    }

    private static string LastSegment(string path)
    {
        var cut = path.LastIndexOfAny(['\\', '/']);
        return cut >= 0 ? path[(cut + 1)..] : path;
    }

    private static bool SamePath(string a, string b) => string.Equals(
        a.Replace('/', '\\'), b.Replace('/', '\\'), StringComparison.OrdinalIgnoreCase);

    private static bool IsUnder(string dir, string root)
    {
        if (dir.Length <= root.Length) return false;
        if (dir[root.Length] != '\\' && dir[root.Length] != '/') return false;
        return SamePath(dir[..root.Length], root);
    }
}
