using System.Text;

namespace Coax.Desktop.Services;

/// <summary>
/// A1 回放清洗：重新附着时分离期间的输出会整段重放进 VT 解析器。
/// <para>
/// 日志里的「终端查询」序列（DA1/DA2、DSR、窗口报告、OSC 颜色 / 剪贴板查询、DECRQSS 等）
/// 会让新解析器再发一次应答并写回 PTY 输入；shell 没在等这份应答，会把原始控制序列当键入
/// （实测 PowerShell 报 <c>ParserError: Missing type name after '['</c>）。
/// 回放前把这些查询剔掉：它们不产生可见字形，只影响应答方向。
/// </para>
/// </summary>
public static class TerminalReplaySanitizer
{
    /// <summary>取证：累计剔除的查询序列条数。</summary>
    public static long TotalStripped;

    /// <summary>去掉回放文本里的终端查询序列（其余字节原样保留）。</summary>
    public static string Clean(string text)
    {
        if (text.Length == 0 || text.IndexOf('\u001b') < 0) return text;
        var sb = new StringBuilder(text.Length);
        var stripped = 0;
        var i = 0;
        while (i < text.Length)
        {
            if (text[i] != '\u001b' || i + 1 >= text.Length)
            {
                sb.Append(text[i++]);
                continue;
            }
            var next = text[i + 1];
            if (next == '[')
            {
                var end = ScanCsi(text, i + 2);
                if (end < 0)
                {
                    sb.Append(text, i, text.Length - i);
                    break;
                }
                if (IsCsiQuery(text, i + 2, end))
                {
                    stripped++;
                    i = end + 1;
                    continue;
                }
                sb.Append(text, i, end - i + 1);
                i = end + 1;
                continue;
            }
            if (next == ']')
            {
                var end = ScanString(text, i + 2, out var payloadEnd, out var terminatorLength);
                if (end < 0)
                {
                    sb.Append(text, i, text.Length - i);
                    break;
                }
                if (IsOscQuery(text, i + 2, payloadEnd))
                {
                    stripped++;
                    i = end + terminatorLength;
                    continue;
                }
                sb.Append(text, i, end + terminatorLength - i);
                i = end + terminatorLength;
                continue;
            }
            if (next is 'P' or 'X' or '^' or '_')
            {
                var end = ScanString(text, i + 2, out var payloadEnd, out var terminatorLength);
                if (end < 0)
                {
                    sb.Append(text, i, text.Length - i);
                    break;
                }
                if (IsDcsQuery(text, i + 2, payloadEnd))
                {
                    stripped++;
                    i = end + terminatorLength;
                    continue;
                }
                sb.Append(text, i, end + terminatorLength - i);
                i = end + terminatorLength;
                continue;
            }
            // ESC Z（DECID）：解析器按 DA1 应答，同属查询。
            if (next == 'Z')
            {
                stripped++;
                i += 2;
                continue;
            }
            sb.Append(text[i++]);
        }
        TotalStripped += stripped;
        return sb.ToString();
    }

    /// <summary>CSI 体：参数字节 0x30–0x3F、中间字节 0x20–0x2F，最后是 0x40–0x7E。返回终止字节下标。</summary>
    private static int ScanCsi(string text, int start)
    {
        var j = start;
        while (j < text.Length && text[j] is >= '\u0020' and <= '\u003f') j++;
        return j < text.Length && text[j] is >= '\u0040' and <= '\u007e' ? j : -1;
    }

    /// <summary>
    /// 这些 CSI 只取信息、判定为查询后剔除；同终结字节里的设置 / 命令类序列必须保留
    /// （DECSCUSR、kitty 键盘设置、SU、CBT、窗口改尺寸 / 标题栈）。
    /// </summary>
    private static bool IsCsiQuery(string text, int paramsStart, int end)
    {
        var final = text[end];
        switch (final)
        {
            case 'c':      // DA1 / DA2
            case 'n':      // DSR
                return true;
            case 't':      // 窗口报告（XTerm.NET 应答 11/13/14/15/16/18/19/20/21）；8;r;c 与 22/23 是命令
                return IsWindowReport(text, paramsStart, end);
            case 'q':      // XTVERSION（> q）/ DECRQM（? q）；DECSCUSR（CSI Ps SP q）与 DECLL（CSI Ps q）保留
                return Contains(text, paramsStart, end, '>') || Contains(text, paramsStart, end, '?');
            case 'y':      // DECRQM（CSI ? Pd $ y / CSI Pd $ y）
                return Contains(text, paramsStart, end, '$') || Contains(text, paramsStart, end, '?');
            case 'u':      // kitty 键盘查询（CSI ? u）；CSI > flags u / CSI = ... u 是设置
                return Contains(text, paramsStart, end, '?');
            case 'S':      // XTSMGRAPHICS 查询（CSI ? ... S）；SU（CSI Ps S）保留
                return Contains(text, paramsStart, end, '?');
            case 'p':      // DECRQM（$ p）/ 指针报告（> p）/ kitty 查询（? p）
                return Contains(text, paramsStart, end, '$') || Contains(text, paramsStart, end, '?') ||
                       Contains(text, paramsStart, end, '>');
            default:
                return false;
        }
    }

    /// <summary>
    /// 窗口操作 CSI ... t：XTerm.NET 对 11/13/14/15/16/18/19/20/21 会写回应答（回放时无法撤销）；
    /// 带 ? 的按查询处理。8;rows;cols（改尺寸）与 22;0 / 23;0（标题栈）是命令，必须保留。
    /// </summary>
    private static bool IsWindowReport(string text, int paramsStart, int end)
    {
        if (Contains(text, paramsStart, end, '?')) return true;
        var value = 0;
        var digits = 0;
        var firstParamDone = false;
        for (var i = paramsStart; i < end; i++)
        {
            var c = text[i];
            if (c is >= '0' and <= '9')
            {
                if (!firstParamDone)
                {
                    if (digits < 6) value = value * 10 + (c - '0');
                    digits++;
                }
                continue;
            }
            if (c is ';' or ':')
            {
                firstParamDone = true;
                continue;
            }
            return false;
        }
        if (digits == 0) return false;
        return value is 11 or 13 or 14 or 15 or 16 or 18 or 19 or 20 or 21;
    }

    private static bool Contains(string text, int start, int end, char needle)
    {
        for (var i = start; i < end; i++)
            if (text[i] == needle) return true;
        return false;
    }

    /// <summary>
    /// 字符串型控制序列（OSC / DCS / APC / PM / SOS）：读到 BEL 或 ST（ESC \）。
    /// 返回内容末尾下标；<paramref name="terminatorLength"/> 为终止符长度（1 = BEL，2 = ST）。
    /// </summary>
    private static int ScanString(string text, int start, out int payloadEnd, out int terminatorLength)
    {
        for (var i = start; i < text.Length; i++)
        {
            if (text[i] == '\u0007')
            {
                payloadEnd = i;
                terminatorLength = 1;
                return i;
            }
            if (text[i] == '\u001b' && i + 1 < text.Length && text[i + 1] == '\\')
            {
                payloadEnd = i;
                terminatorLength = 2;
                return i;
            }
        }
        payloadEnd = text.Length;
        terminatorLength = 0;
        return -1;
    }

    /// <summary>OSC 查询：颜色 / 剪贴板 / 字体拼成 <c>编号;?</c>，另有若干具名查询。</summary>
    private static bool IsOscQuery(string text, int start, int end)
    {
        var payload = text.AsSpan(start, end - start);
        if (payload.Length == 0) return false;
        // 10;? / 11;? / 12;? / 4;N;? / 52;c;?
        foreach (var part in payload.ToString().Split(';'))
            if (part == "?") return true;
        // OSC 99;... 的 p=? 查询能力
        if (payload.Contains("p=?", StringComparison.Ordinal)) return true;
        // 私有的具名查询（Windows Terminal / Orca）
        if (payload.StartsWith("1337;Capabilities", StringComparison.Ordinal) ||
            payload.StartsWith("1337;ReportCellSize", StringComparison.Ordinal))
            return true;
        return false;
    }

    /// <summary>DCS 查询：DECRQSS（$q）与 XTGETTCAP（+q）。</summary>
    private static bool IsDcsQuery(string text, int start, int end)
    {
        if (end - start < 2) return false;
        return text[start] == '$' && text[start + 1] == 'q' ||
               text[start] == '+' && text[start + 1] == 'q';
    }
}
