using System;
using System.Collections.Generic;
using System.Text.Json;

namespace Coax.Desktop.Controls;

/// <summary>
/// JSON 卡、工具详情与 Files 查看器共用的正文判定。完整文档直接接受（允许 JSONC 注释与尾逗号）；
/// 被内联截断（尾部带 CapToolBody 的尾注）时退到最后一个括号配平、能解析的前缀，让大输出也能按 YAML 形状展示预算内的行。
/// </summary>
internal static class JsonText
{
    internal static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    /// <summary>尾注以「…（」开头；只认已知截断尾注，避免把「JSON + 散文」误判成文档。</summary>
    private static readonly string[] TruncationMarkers = ["\u2026\uFF08", "\u2026("];

    /// <summary>前缀最多回退这么多层括号，避免病态输入把解析拖成二次复杂度。</summary>
    private const int MaxPrefixAttempts = 8;

    public static bool TryParse(string text, out string json, out bool truncated)
    {
        json = "";
        truncated = false;
        var trimmed = text.Trim();
        if (trimmed.Length < 2 || (trimmed[0] != '{' && trimmed[0] != '[')) return false;
        if (Parses(trimmed))
        {
            json = trimmed;
            return true;
        }

        var marker = -1;
        foreach (var candidate in TruncationMarkers)
        {
            var at = trimmed.IndexOf(candidate, StringComparison.Ordinal);
            if (at >= 0 && (marker < 0 || at < marker)) marker = at;
        }
        if (marker < 0) return false;
        var prefix = trimmed[..marker].TrimEnd();
        var bounds = BalancedEnds(prefix);
        for (var i = bounds.Count - 1; i >= 0 && bounds.Count - i <= MaxPrefixAttempts; i--)
        {
            var candidate = prefix[..bounds[i]];
            if (!Parses(candidate)) continue;
            json = candidate;
            truncated = true;
            return true;
        }

        // The cut usually lands in the middle of a token, so no balanced prefix exists at all.
        // Close the brackets that were still open at the last comma and parse that repair.
        foreach (var (cut, closers) in RepairCandidates(prefix))
        {
            var candidate = prefix[..cut] + closers;
            if (!Parses(candidate)) continue;
            json = candidate;
            truncated = true;
            return true;
        }

        return false;
    }

    /// <summary>卡头元信息：形状与规模（ChatACP describeValue 的等价物）。</summary>
    public static string Describe(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, DocumentOptions);
            return doc.RootElement.ValueKind switch
            {
                JsonValueKind.Object => $"object / {doc.RootElement.EnumerateObject().Count()} keys",
                JsonValueKind.Array => $"array / {doc.RootElement.GetArrayLength()} items",
                JsonValueKind.String => "string",
                JsonValueKind.Number => "number",
                JsonValueKind.True or JsonValueKind.False => "boolean",
                JsonValueKind.Null => "null",
                _ => "json",
            };
        }
        catch (JsonException)
        {
            return "json";
        }
    }

    private static bool Parses(string text)
    {
        if (text.Length < 2 || (text[0] != '{' && text[0] != '[')) return false;
        try
        {
            using var _ = JsonDocument.Parse(text, DocumentOptions);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// 截断点落在 token 中间时的修复候选：取最后一个逗号的切点，补上与当时未闭合括号对应的闭括号。
    /// 从后往前最多给 <see cref="MaxPrefixAttempts"/> 个候选。
    /// </summary>
    private static List<(int Cut, string Closers)> RepairCandidates(string text)
    {
        var candidates = new List<(int, string)>();
        var stack = new List<char>();
        var inString = false;
        var escaped = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (inString)
            {
                if (escaped) escaped = false;
                else if (c == '\\') escaped = true;
                else if (c == '"') inString = false;
                continue;
            }

            switch (c)
            {
                case '"':
                    inString = true;
                    break;
                case '{' or '[':
                    stack.Add(c);
                    break;
                case '}' or ']':
                    if (stack.Count > 0) stack.RemoveAt(stack.Count - 1);
                    break;
                case ',' when stack.Count is > 0 and <= 200:
                    var closers = new char[stack.Count];
                    for (var depth = 0; depth < stack.Count; depth++)
                        closers[depth] = stack[stack.Count - 1 - depth] == '{' ? '}' : ']';
                    candidates.Add((i, new string(closers)));
                    break;
            }
        }

        var start = Math.Max(0, candidates.Count - MaxPrefixAttempts);
        return candidates.GetRange(start, candidates.Count - start);
    }

    /// <summary>括号回到 0 的位置（开区间右端，升序）。字符串与转义内的括号不计。</summary>
    private static List<int> BalancedEnds(string text)
    {
        var ends = new List<int>();
        var depth = 0;
        var inString = false;
        var escaped = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (inString)
            {
                if (escaped) escaped = false;
                else if (c == '\\') escaped = true;
                else if (c == '"') inString = false;
                continue;
            }

            switch (c)
            {
                case '"':
                    inString = true;
                    break;
                case '{' or '[':
                    depth++;
                    break;
                case '}' or ']':
                    if (depth > 0) depth--;
                    if (depth == 0) ends.Add(i + 1);
                    break;
            }
        }

        return ends;
    }
}
