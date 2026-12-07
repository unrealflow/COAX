using System.Text.RegularExpressions;

namespace Coax.Acp;

/// <summary>
/// 一次文件引用：<see cref="Path"/> 去掉行号后缀；<see cref="Raw"/> 保留原文（含行号）。
/// 行号以 1 起算；<see cref="EndLine"/> 为空表示单行。
/// </summary>
public readonly record struct FileRef(string Path, int? StartLine, int? EndLine, int? Column, string Raw)
{
    public bool HasLine => StartLine is not null && StartLine > 0;
}

/// <summary>正文里命中的一段文件引用在源文本中的位置（供 Markdown 逐字符 linkify）。</summary>
public readonly record struct FileRefSpan(int Start, int Length, FileRef Reference);

/// <summary>
/// 文件引用解析（对齐 ChatACP <c>media/acp-chat/shared/markdown.js</c> 的
/// <c>FILE_EXTS</c> / <c>looksLikeFileRef</c> / <c>stripLineSuffix</c>，
/// 以及 <c>src/acp-module/ui/fileRef.ts</c> 的 <c>parseFileRef</c>）。
///
/// 纯字符串逻辑，不依赖 Avalonia：正文 linkify、工具行路径与终端链接共用同一套扩展名与行号规则。
/// </summary>
public static class FileRefParser
{
    /// <summary>ChatACP 的扩展名基线，补上 COAX 自己的工程文件（axaml / slnx / props / targets）。</summary>
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "ts", "tsx", "js", "jsx", "mjs", "cjs", "json", "jsonc", "md", "mdx", "toml",
        "yml", "yaml", "css", "scss", "sass", "less", "html", "htm", "xml", "svg",
        "py", "rb", "go", "rs", "java", "kt", "kts", "swift", "c", "cc", "cpp", "cxx",
        "h", "hh", "hpp", "cs", "php", "lua", "sh", "bash", "zsh", "fish", "ps1", "psm1",
        "bat", "cmd", "txt", "lock", "env", "ini", "cfg", "conf", "gitignore",
        "dockerignore", "vue", "svelte", "astro", "sql", "prisma", "graphql", "gql",
        "axaml", "xaml", "slnx", "sln", "csproj", "fsproj", "vbproj", "props", "targets",
        "razor", "cshtml", "proto", "gradle", "cmake", "mk",
    };

    /// <summary>ChatACP 的长度上限：超过这个长度的「候选」按正文处理，不当作路径。</summary>
    public const int MaxReferenceLength = 200;

    private static readonly char[] Forbidden =
        ['"', '\'', '`', '<', '>', '|', '&', ';'];

    private static readonly Regex HashLineSuffix = new(
        @"^(?<path>.+?)#[Ll](?<start>\d+)(?:-[Ll]?(?<end>\d+))?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ColonLineSuffix = new(
        @"^(?<path>.+?):(?<start>\d+)(?:-(?<end>\d+))?(?::(?<column>\d+))?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>行内代码 / 链接目标的判定：不要求含路径分隔符（<c>foo.ts</c> 也算）。</summary>
    public static bool LooksLikeFileRef(string? text) => TryParse(text, out _);

    public static bool TryParse(string? text, out FileRef reference) => TryParseCore(text, false, out reference);

    /// <summary>正文裸路径的判定：额外要求含 <c>/</c> 或 <c>\</c>（对齐 linkifyBarePaths）。</summary>
    public static bool TryParseBare(string? text, out FileRef reference) => TryParseCore(text, true, out reference);

    /// <summary>
    /// 在任意文本里找出所有可 linkify 的文件引用（按出现顺序）。命中区间已去掉末尾标点，
    /// 调用方按 <see cref="FileRefSpan.Start"/> / <see cref="FileRefSpan.Length"/> 切片。
    /// </summary>
    public static IReadOnlyList<FileRefSpan> Scan(string? text)
    {
        var result = new List<FileRefSpan>();
        if (string.IsNullOrEmpty(text) || text.Length > 20_000) return result;

        var i = 0;
        while (i < text.Length)
        {
            // 开引号 / 左括号 / 分隔符本身不是路径起点，先跳过，避免把 `(src/a.ts` 整体当成路径。
            if (!IsStartBoundary(text, i) || IsLeadingSeparator(text[i]))
            {
                i++;
                continue;
            }

            var end = i;
            while (end < text.Length && !IsTerminator(text[end])) end++;
            if (end == i)
            {
                i++;
                continue;
            }

            var length = end - i;
            // 先原样尝试，再逐级去掉句末标点（`.` / `,` / `)` / 全角标点等）；
            // 冒号不剥，`:42` / `:10:4` 的行号后缀靠它。
            while (length > 0)
            {
                var candidate = text.Substring(i, length);
                var trimmed = candidate.TrimEnd(
                    '.', ',', ';', ':', '!', '?', ')', ']', '}', '"', '\'',
                    '，', '。', '；', '：', '、', '）', '」', '』', '】');
                if (trimmed.Length == 0) break;
                if (TryParseBare(trimmed, out var reference))
                {
                    result.Add(new FileRefSpan(i, trimmed.Length, reference));
                    i += trimmed.Length;
                    break;
                }
                if (trimmed.Length == length) break;
                length = trimmed.Length;
            }

            if (i < end) i = end;
            else i++;
        }

        return result;
    }

    /// <summary>路径是否有已知的文件扩展名（点文件按扩展名本身处理：<c>.env</c> → <c>env</c>）。</summary>
    public static bool HasKnownExtension(string path)
    {
        var name = path.AsSpan();
        var slash = name.LastIndexOfAny('/', '\\');
        if (slash >= 0) name = name[(slash + 1)..];
        if (name.Length == 0) return false;

        var dot = name.LastIndexOf('.');
        ReadOnlySpan<char> ext;
        if (dot < 0)
        {
            if (name.Length <= 1 || name[0] != '.') return false;
            ext = name[1..];
        }
        else
        {
            if (dot == name.Length - 1) return false;
            ext = name[(dot + 1)..];
        }

        foreach (var known in Extensions)
        {
            if (ext.Equals(known, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static bool TryParseCore(string? text, bool requireSeparator, out FileRef reference)
    {
        reference = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var raw = text.Trim();
        if (raw.Length == 0 || raw.Length > MaxReferenceLength) return false;
        if (raw.IndexOfAny(Forbidden) >= 0) return false;
        // 空白（含换行）一律不是路径的一部分；带空格的路径按正文处理，避免把句子吞成引用。
        foreach (var ch in raw)
        {
            if (char.IsWhiteSpace(ch)) return false;
        }
        if (raw.Contains("://", StringComparison.Ordinal)) return false;

        var (path, start, end, column) = StripLineSuffix(raw);
        if (path.Length == 0 || path.Length > MaxReferenceLength) return false;
        if (requireSeparator && path.IndexOf('/') < 0 && path.IndexOf('\\') < 0) return false;
        if (!HasKnownExtension(path)) return false;

        reference = new FileRef(path, start, end, column, raw);
        return true;
    }

    private static (string Path, int? Start, int? End, int? Column) StripLineSuffix(string raw)
    {
        var hash = HashLineSuffix.Match(raw);
        if (hash.Success && ParseInt(hash.Groups["start"].Value) is { } hashStart)
        {
            var path = hash.Groups["path"].Value;
            if (path.Length > 0)
            {
                return (path, hashStart, ParseInt(hash.Groups["end"].Value), null);
            }
        }

        var colon = ColonLineSuffix.Match(raw);
        if (colon.Success && ParseInt(colon.Groups["start"].Value) is { } lineStart)
        {
            var path = colon.Groups["path"].Value;
            // 盘符特例：`C:12` 的 path 只有一个字母时不当行号。
            if (path.Length > 1 || path.IndexOfAny(['/', '\\', '.']) >= 0)
            {
                return (path, lineStart, ParseInt(colon.Groups["end"].Value),
                    ParseInt(colon.Groups["column"].Value));
            }
        }

        return (raw, null, null, null);
    }

    private static int? ParseInt(string text) =>
        int.TryParse(text, out var value) && value > 0 ? value : null;

    private static bool IsStartBoundary(string text, int index)
    {
        if (index == 0) return true;
        var previous = text[index - 1];
        return char.IsWhiteSpace(previous) || previous is
            '(' or '[' or '{' or '"' or '\'' or '`' or '<' or '=' or ',' or ';' or ':'
            or '，' or '。' or '；' or '：' or '、' or '（' or '【' or '「' or '『' or '>';
    }

    private static bool IsLeadingSeparator(char ch) =>
        ch is '(' or '[' or '{' or '"' or '\'' or '`' or '<' or '=' or ',' or ';' or ':'
            or '，' or '。' or '；' or '：' or '、' or '（' or '【' or '「' or '『' or '>';

    private static bool IsTerminator(char ch) =>
        char.IsWhiteSpace(ch) || ch is
            '"' or '\'' or '`' or '<' or '>' or '|' or '&' or ';' or
            ')' or ']' or '}' or ',' or '*' or '?' or
            '，' or '。' or '；' or '、' or '）' or '】' or '」' or '』';
}
