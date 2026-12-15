namespace Coax.Desktop.Services;

/// <summary>
/// 列表 / 命令面板的模糊匹配（对标 dsh 0.2.3-alpha.1「搜索列表支持模糊与跨语言匹配，输入 cpt 可找到 /compact」）。
/// 只做逐字符子序列与词首加权：不引入拼音库，也不按语言分支 —— 中英文混排的候选按同一套规则打分。
/// <para>
/// 分数区间约定：
/// <c>1300</c> 完全相等 → <c>1000</c> 前缀 → <c>800</c> 子串 → <c>600</c> 词首子序列 → <c>400</c> 普通子序列 → <c>0</c> 不匹配。
/// 同为子序列时按「跨越跨度」扣分，连续命中比散落命中靠前。
/// </para>
/// </summary>
public static class FuzzyMatcher
{
    /// <summary>匹配下限：低于它视为不命中（用于「宁可少命中也不要噪声」的列表）。</summary>
    public const int MatchThreshold = 400;

    /// <summary>候选与查询的匹配分；<paramref name="query"/> 为空视为全部命中（返回 1）。</summary>
    public static int Score(string? candidate, string? query)
    {
        if (string.IsNullOrEmpty(query)) return 1;
        if (string.IsNullOrEmpty(candidate)) return 0;

        if (string.Equals(candidate, query, System.StringComparison.OrdinalIgnoreCase)) return 1300;

        if (candidate.StartsWith(query, System.StringComparison.OrdinalIgnoreCase))
            return 1000 - System.Math.Min(candidate.Length, 200);

        var at = candidate.IndexOf(query, System.StringComparison.OrdinalIgnoreCase);
        if (at >= 0) return 800 - System.Math.Min(at * 2 + candidate.Length / 4, 199);

        if (SubsequenceSpan(candidate, query, wordStartOnly: true) is int wordSpan)
            return 600 - System.Math.Min(wordSpan, 99);

        // 普通子序列必须仍高于下限（否则「散落命中」会被 MatchThreshold 直接判不命中，
        // 与「模糊匹配」的初衷自相矛盾）。跨度越大分越低，但底分仍在阈值之上。
        if (SubsequenceSpan(candidate, query, wordStartOnly: false) is int span)
            return 500 - System.Math.Min(span, 99);

        return 0;
    }

    /// <summary>
    /// 是否命中：空查询视为全命中（列表在无查询时展示全部），否则分数不低于 <see cref="MatchThreshold"/>。
    /// </summary>
    public static bool Matches(string? candidate, string? query) =>
        string.IsNullOrEmpty(query) || Score(candidate, query) >= MatchThreshold;

    /// <summary>
    /// 子序列命中时返回「首个命中到末个命中」的跨度（越小越紧凑）；不命中返回 null。
    /// <paramref name="wordStartOnly"/> 为 true 时，每个查询字符只能落在候选的词首（开头或分隔符之后），
    /// 用来把 <c>fb</c> → <c>foo-bar</c> 这类缩写命中排在散落命中之前。
    /// </summary>
    private static int? SubsequenceSpan(string candidate, string query, bool wordStartOnly)
    {
        var first = -1;
        var last = -1;
        var ti = 0;
        for (var qi = 0; qi < query.Length; qi++)
        {
            var found = -1;
            for (; ti < candidate.Length; ti++)
            {
                if (char.ToUpperInvariant(candidate[ti]) != char.ToUpperInvariant(query[qi])) continue;
                if (wordStartOnly && !IsWordStart(candidate, ti)) continue;
                found = ti;
                break;
            }
            if (found < 0) return null;
            if (first < 0) first = found;
            last = found;
            ti++;
        }
        return last - first;
    }

    /// <summary>词首：开头，或前一个字符是空白 / 路径分隔符 / 常见连接符。</summary>
    internal static bool IsWordStart(string text, int index)
    {
        if (index <= 0) return true;
        return text[index - 1] is ' ' or '\t' or '/' or '\\' or '.' or '_' or '-' or ':' or '@' or '(' or '[' or '#';
    }
}
