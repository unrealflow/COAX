using System.IO;
using System.Text;

namespace Coax.Desktop.Services;

/// <summary>一条记忆目录的字面命中（行号与列号均从 1 开始）。</summary>
public sealed record MemoryMatch(string File, int Line, int Column, string Text);

/// <summary>
/// 字面子串检索结果（对齐 ChatACP <c>memorySearch.ts</c> 的返回形状）。
/// <c>Status</c>：<c>ok</c> / <c>empty</c> / <c>no_memory_dir</c> / <c>no_query</c>。
/// </summary>
public sealed record MemorySearchResult(
    string Status,
    string Query,
    IReadOnlyList<MemoryMatch> Matches,
    int FilesScanned,
    int FilesMatched,
    bool Truncated,
    string? Fallback);

/// <summary>
/// 工作区记忆目录（<c>.vscode/.wci/memory</c>）的字面检索：无索引、无 LLM、无排序打分，
/// 每次出现都给 <c>{file,line,column,text}</c>。替代旧 <c>store.json</c> 的关键词打分摘要。
/// </summary>
public static class MemorySearch
{
    public const string MemoryDirRel = ".vscode/.wci/memory";

    private const int MaxDepth = 8;
    private const int MaxFileBytes = 512 * 1024;
    private const int DefaultMaxMatches = 200;
    private const int ImplementMaxMatches = 2000;
    private const int MaxLineChars = 2000;

    /// <summary>检索整个记忆目录；同一行出现 N 次返回 N 条，按 路径 → 行 → 列 排序。</summary>
    public static MemorySearchResult Search(string? workspaceRoot, string? query,
        bool caseSensitive = false, int limit = DefaultMaxMatches)
    {
        var q = query ?? "";
        MemorySearchResult Base(string status, string? fallback = null) =>
            new(status, q, [], 0, 0, false, fallback);

        if (q.Trim().Length == 0) return Base("no_query", "pass a non-empty query string");
        var root = (workspaceRoot ?? "").Trim();
        if (root.Length == 0) return Base("no_memory_dir", "open a folder workspace first");
        var dir = Path.Combine(root, MemoryDirRel.Replace('/', Path.DirectorySeparatorChar));
        if (!Directory.Exists(dir))
            return Base("no_memory_dir", "no .vscode/.wci/memory directory yet — nothing has been compacted here");

        var maxMatches = Math.Clamp(limit, 1, ImplementMaxMatches);
        var needle = caseSensitive ? q : q.ToLowerInvariant();

        var files = new List<string>();
        ListFiles(dir, files, 0);
        files.Sort((a, b) => string.CompareOrdinal(NormalizeRel(a), NormalizeRel(b)));

        var matches = new List<MemoryMatch>();
        var filesScanned = 0;
        var filesMatched = 0;
        var truncated = false;

        foreach (var abs in files)
        {
            string text;
            try
            {
                var info = new FileInfo(abs);
                if (!info.Exists || info.Length > MaxFileBytes) continue;
                text = File.ReadAllText(abs);
            }
            catch (Exception)
            {
                continue;
            }

            filesScanned++;
            var rel = NormalizeRel(Path.GetRelativePath(root, abs));
            var lines = text.Replace("\r\n", "\n").Split('\n');
            var fileHit = false;
            for (var i = 0; i < lines.Length; i++)
            {
                var rawLine = lines[i];
                if (rawLine.Length == 0) continue;
                var hay = caseSensitive ? rawLine : rawLine.ToLowerInvariant();
                var from = 0;
                while (true)
                {
                    var idx = hay.IndexOf(needle, from, StringComparison.Ordinal);
                    if (idx < 0) break;
                    fileHit = true;
                    if (matches.Count >= maxMatches)
                    {
                        truncated = true;
                        break;
                    }
                    matches.Add(new MemoryMatch(
                        rel, i + 1, idx + 1,
                        rawLine.Length > MaxLineChars ? rawLine[..MaxLineChars] : rawLine));
                    from = idx + Math.Max(1, needle.Length);
                }
                if (truncated) break;
            }
            if (fileHit) filesMatched++;
            if (truncated) break;
        }

        if (matches.Count == 0)
        {
            return new MemorySearchResult("empty", q, [], filesScanned, 0, false,
                "no literal match in .vscode/.wci/memory — try shorter terms or grep the repo");
        }
        return new MemorySearchResult("ok", q, matches, filesScanned, filesMatched, truncated,
            truncated ? "match cap reached — narrow the query or raise limit" : null);
    }

    private static void ListFiles(string dir, List<string> results, int depth)
    {
        if (depth > MaxDepth) return;
        IEnumerable<string> entries;
        try { entries = Directory.EnumerateFileSystemEntries(dir); }
        catch (Exception) { return; }
        foreach (var abs in entries)
        {
            try
            {
                if (Directory.Exists(abs)) ListFiles(abs, results, depth + 1);
                else if (File.Exists(abs)) results.Add(abs);
            }
            catch (Exception)
            {
                // 目录项在枚举期间消失：跳过。
            }
        }
    }

    private static string NormalizeRel(string path) => path.Replace('\\', '/');

    /// <summary>规划器摘录用的查询词：拉丁词（≥2）与中文二元组（对齐 <c>storeExcerpt.ts</c>）。</summary>
    public static IReadOnlyList<string> QueryTokens(string? query)
    {
        var tokens = new HashSet<string>();
        var text = query ?? "";
        foreach (System.Text.RegularExpressions.Match m in
                 System.Text.RegularExpressions.Regex.Matches(text, "[A-Za-z0-9_.-]{2,}"))
        {
            tokens.Add(m.Value.ToLowerInvariant());
        }
        var cjk = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (c is >= '\u3400' and <= '\u9fff') cjk.Append(c);
            else cjk.Append(' ');
        }
        foreach (var chunk in cjk.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (chunk.Length < 2) continue;
            for (var i = 0; i + 1 < chunk.Length; i++) tokens.Add(chunk.Substring(i, 2));
        }
        return tokens.ToList();
    }

    /// <summary>
    /// 规划器注入的记忆摘录：逐 token 检索（每 token 最多 80 条），按 <c>file:line:column</c> 去重后
    /// 按预算逐行拼成 <c>- file:line:column text</c>；无命中返回空串。
    /// </summary>
    public static string ReadExcerpt(string? workspaceRoot, string? query, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot)) return "";
        var tokens = QueryTokens(query);
        if (tokens.Count == 0) return "";

        var merged = new Dictionary<string, MemoryMatch>(StringComparer.Ordinal);
        foreach (var token in tokens)
        {
            var result = Search(workspaceRoot, token, caseSensitive: false, limit: 80);
            foreach (var match in result.Matches)
            {
                merged[match.File + ":" + match.Line + ":" + match.Column] = match;
            }
        }
        if (merged.Count == 0) return "";

        var matches = merged.Values
            .OrderBy(m => m.File, StringComparer.Ordinal)
            .ThenBy(m => m.Line)
            .ThenBy(m => m.Column)
            .ToList();
        var budget = Math.Max(1000, maxChars);
        var lines = new List<string>();
        var used = 0;
        foreach (var m in matches)
        {
            var row = "- " + m.File + ":" + m.Line + ":" + m.Column + " " + m.Text;
            if (used + row.Length + 1 > budget) break;
            lines.Add(row);
            used += row.Length + 1;
        }
        if (lines.Count == 0) return "";
        return "## memory 匹配（.vscode/.wci/memory）\n\n" + string.Join("\n", lines);
    }
}
