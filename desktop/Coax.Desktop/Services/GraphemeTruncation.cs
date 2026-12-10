using System.Globalization;
using System.Text;

namespace Coax.Desktop.Services;

/// <summary>
/// D5：按字素簇与显示宽度截断文本。
/// <para>
/// <see cref="string.Length"/> 是 UTF-16 码元数，会把代理对、ZWJ 序列、组合字符与 CJK 双宽混为一谈；
/// 直接 <c>text[..n]</c> 会劈开 emoji 或把「中」算成 1 列。这里按 <see cref="StringInfo"/>
/// 的字素簇切分，宽度按 East Asian Wide / Fullwidth 与 emoji 记 2，组合符 / 变体选择符 / ZWJ 记 0。
/// </para>
/// </summary>
public static class GraphemeTruncation
{
    /// <summary>按显示宽度截断；超宽时追加省略号，且省略号自身占预算。</summary>
    public static string Truncate(string? text, int maxDisplayWidth, string ellipsis = "…")
    {
        if (string.IsNullOrEmpty(text) || maxDisplayWidth <= 0) return string.Empty;
        var flat = text.ReplaceLineEndings(" ");
        if (DisplayWidth(flat) <= maxDisplayWidth) return flat;

        var ellipsisWidth = DisplayWidth(ellipsis);
        if (ellipsisWidth > maxDisplayWidth) return string.Empty;
        var budget = maxDisplayWidth - ellipsisWidth;

        var builder = new StringBuilder(flat.Length);
        var used = 0;
        var enumerator = StringInfo.GetTextElementEnumerator(flat);
        while (enumerator.MoveNext())
        {
            var element = (string)enumerator.Current;
            var width = ElementWidth(element);
            if (used + width > budget) break;
            builder.Append(element);
            used += width;
        }
        return builder.Append(ellipsis).ToString();
    }

    /// <summary>取前 <paramref name="count"/> 个字素簇（头像首字母 / 缩写），不劈开代理对或 ZWJ 序列。</summary>
    public static string Take(string? text, int count)
    {
        if (string.IsNullOrEmpty(text) || count <= 0) return string.Empty;
        var builder = new StringBuilder(Math.Min(text.Length, count * 2));
        var enumerator = StringInfo.GetTextElementEnumerator(text);
        for (var i = 0; i < count && enumerator.MoveNext(); i++)
            builder.Append((string)enumerator.Current);
        return builder.ToString();
    }

    /// <summary>整段文本的显示宽度：CJK / 全角 / emoji 占 2 列，组合符与连接控制符占 0 列。</summary>
    public static int DisplayWidth(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var width = 0;
        var enumerator = StringInfo.GetTextElementEnumerator(text);
        while (enumerator.MoveNext()) width += ElementWidth((string)enumerator.Current);
        return width;
    }

    private static int ElementWidth(string element)
    {
        var width = 0;
        for (var i = 0; i < element.Length; i++)
        {
            var cp = char.IsHighSurrogate(element[i]) && i + 1 < element.Length
                ? char.ConvertToUtf32(element[i], element[++i])
                : element[i];
            if (IsZeroWidth(cp)) continue;
            width = Math.Max(width, IsWide(cp) ? 2 : 1);
        }
        return width;
    }

    private static bool IsZeroWidth(int cp)
    {
        if (cp is 0x200B or 0x200C or 0x200D or 0xFEFF) return true;
        if (cp is >= 0xFE00 and <= 0xFE0F) return true;      // variation selectors
        if (cp is >= 0xE0100 and <= 0xE01EF) return true;    // variation selectors supplement
        if (cp is >= 0x1F3FB and <= 0x1F3FF) return true;    // emoji skin-tone modifiers
        var category = CharUnicodeInfo.GetUnicodeCategory(cp);
        return category is UnicodeCategory.NonSpacingMark
            or UnicodeCategory.EnclosingMark
            or UnicodeCategory.Format;
    }

    private static bool IsWide(int cp) =>
        cp is >= 0x1100 and <= 0x115F ||    // Hangul Jamo init.
        cp is >= 0x2E80 and <= 0x303E ||    // CJK radicals / punctuation
        cp is >= 0x3041 and <= 0x33FF ||    // Hiragana / Katakana / CJK compat
        cp is >= 0x3400 and <= 0x4DBF ||    // CJK Ext A
        cp is >= 0x4E00 and <= 0x9FFF ||    // CJK Unified
        cp is >= 0xA000 and <= 0xA4CF ||    // Yi
        cp is >= 0xAC00 and <= 0xD7A3 ||    // Hangul syllables
        cp is >= 0xF900 and <= 0xFAFF ||    // CJK compat ideographs
        cp is >= 0xFE10 and <= 0xFE19 ||    // vertical forms
        cp is >= 0xFE30 and <= 0xFE6F ||    // CJK compat forms
        cp is >= 0xFF00 and <= 0xFF60 ||    // fullwidth forms
        cp is >= 0xFFE0 and <= 0xFFE6 ||    // fullwidth signs
        cp is >= 0x1F300 and <= 0x1FAFF ||  // emoji / symbols
        cp is >= 0x20000 and <= 0x3FFFD;    // CJK Ext B+
}
