using System.Text;

namespace Coax.Desktop.Services;

/// <summary>
/// 终端输出的流式解码：首段字节判定 UTF-8 / GB18030（cmd 的 chcp 936 输出是 GBK），
/// 之后用带状态的 Decoder 续接，跨块拆开的半截多字节序列不会被吞掉。
///
/// 判定规则：纯 ASCII 直接放行；出现非 ASCII 时，只要能严格按 UTF-8 解就先定 UTF-8
/// （ConPTY / 现代 shell 基本都是 UTF-8，TUI 帧整段没有换行也要立刻出字），
/// 只有疑似 GBK 才继续攒字节（有换行或攒够 4 KiB 再判）。
/// </summary>
public sealed class TerminalTextDecoder
{
    private static readonly UTF8Encoding Utf8Strict = new(false, throwOnInvalidBytes: true);
    private static readonly UTF8Encoding Utf8 = new(false);

    /// <summary>
    /// 判定 GBK 需要的最小样本：太短的 UTF-8 合法片段可能只是碰巧合法
    /// （GBK 的双字节在 C0–CF 段恰好能解成合法的两字节 UTF-8）。
    /// </summary>
    private const int Utf8ProbeMinBytes = 32;

    /// <summary>
    /// GB18030 来自 System.Text.Encoding.CodePages，必须先注册 provider 才取得到。
    /// 这里刻意不放在静态字段初始化里：取不到时抛异常会让整个类型初始化失败，
    /// 泵线程随之停摆（终端出现第一个非 ASCII 字符后永久无输出）。
    /// </summary>
    private static Encoding? _gb18030;

    private static Encoding Gb18030 => _gb18030 ??= CreateGb18030();

    private static Encoding CreateGb18030()
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(54936, EncoderFallback.ReplacementFallback,
                DecoderFallback.ReplacementFallback);
        }
        catch
        {
            // 取不到就退回 UTF-8（GBK 输出会显示替换字符），至少不中断终端。
            return Utf8;
        }
    }

    private readonly List<byte> _pending = [];
    private Encoding? _encoding;
    private Decoder? _decoder;

    /// <summary>
    /// 清掉未完成的判定样本、已选编码与带状态解码器（T-04：ResetJournal 后新进程首段不能继承
    /// 上一代残留的半截多字节序列）。
    /// </summary>
    public void Reset()
    {
        _pending.Clear();
        _encoding = null;
        _decoder = null;
    }

    /// <summary>输入一块字节，返回本次可显示的文本（可能为空串）。</summary>
    public string Push(ReadOnlySpan<byte> data)
    {
        if (data.Length == 0) return "";
        if (_decoder is not null) return Decode(data);

        _pending.AddRange(data);
        if (IsAscii(_pending))
        {
            // 提示符 / 英文日志先出字：ASCII 在 UTF-8 与 GBK 下字节相同。
            var ascii = Encoding.ASCII.GetString(_pending.ToArray());
            _pending.Clear();
            return ascii;
        }

        var bytes = _pending.ToArray();
        var probe = TrimIncompleteUtf8(bytes);
        if (IsStrictUtf8(probe) && (probe.Length >= Utf8ProbeMinBytes || HasLongUtf8Char(probe)))
        {
            _encoding = Utf8;
            _decoder = _encoding.GetDecoder();
            var utf8 = Decode(bytes);
            _pending.Clear();
            return utf8;
        }

        if (_pending.Count < 4 || (!HasLineBreak(_pending) && _pending.Count < 4096)) return "";
        ChooseEncoding(bytes);
        var text = Decode(bytes);
        _pending.Clear();
        return text;
    }

    /// <summary>
    /// 样本里是否含三 / 四字节 UTF-8 字符（框线、破折号、emoji）。这类序列几乎不会由 GBK 双字节
    /// 碰巧拼出，可以直接定 UTF-8；只有纯两字节样本才需要多攒一些字节再判。调用前必须已通过严格校验。
    /// </summary>
    private static bool HasLongUtf8Char(ReadOnlySpan<byte> bytes)
    {
        for (var i = 0; i < bytes.Length; i++)
        {
            var b = bytes[i];
            if (b < 0x80) continue;
            if (b >= 0xE0) return true;
            i++;   // 两字节序列：跳过续接字节
        }
        return false;
    }

    private void ChooseEncoding(byte[] bytes)
    {
        var probe = TrimIncompleteUtf8(bytes);
        _encoding = IsStrictUtf8(probe) ? Utf8 : Gb18030;
        _decoder = _encoding.GetDecoder();
    }

    private static bool IsStrictUtf8(ReadOnlySpan<byte> bytes)
    {
        try
        {
            _ = Utf8Strict.GetString(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private string Decode(ReadOnlySpan<byte> data)
    {
        var chars = new char[_encoding!.GetMaxCharCount(data.Length) + 2];
        var n = _decoder!.GetChars(data, chars, flush: false);
        return n == 0 ? "" : new string(chars, 0, n);
    }

    private static bool IsAscii(List<byte> bytes)
    {
        foreach (var b in bytes) if (b >= 0x80) return false;
        return true;
    }

    private static bool HasLineBreak(List<byte> bytes)
    {
        foreach (var b in bytes) if (b == (byte)'\n' || b == (byte)'\r') return true;
        return false;
    }

    /// <summary>
    /// 剔除末尾的多字节字符（完整字符与拆包残片都剔除，最多 4 个字节），只留确定完整的 UTF-8 前缀：
    /// 样本以完整汉字结尾时若保留首字节，严格校验会失败，判定会误落到 GB18030。
    /// </summary>
    private static ReadOnlySpan<byte> TrimIncompleteUtf8(byte[] bytes)
    {
        var end = bytes.Length;
        var back = 0;
        while (end > 0 && back < 4)
        {
            var b = bytes[end - 1];
            if ((b & 0xC0) == 0x80) { end--; back++; continue; }   // 续接字节
            var need = b switch
            {
                >= 0xF0 => 4,
                >= 0xE0 => 3,
                >= 0xC0 => 2,
                _ => 1,
            };
            // 多字节字符的首字节也要剔除：完整的尾字符留在样本里会让合法 UTF-8 前缀被判成非法，
            // 判定随即落到 GB18030，整段中文变乱码（读块正好停在汉字末尾时偶现）。
            if (need > 1) end--;
            break;
        }
        return bytes.AsSpan(0, end);
    }
}
