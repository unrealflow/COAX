using System.Text;

namespace Coax.Desktop.Services;

/// <summary>
/// 终端输出的流式解码：首段字节判定 UTF-8 / GB18030（cmd 的 chcp 936 输出是 GBK），
/// 之后用带状态的 Decoder 续接，跨块拆开的半截多字节序列不会被吞掉。
///
/// 判定规则与文本文件一致：纯 ASCII 直接放行；出现非 ASCII 时，先去掉末尾不完整的
/// UTF-8 序列再做严格校验，通过按 UTF-8，否则按 GB18030。判定前最多缓冲 4 KiB，
/// 超过就强制按已有字节判定，避免长时间不出字。
/// </summary>
public sealed class TerminalTextDecoder
{
    private static readonly UTF8Encoding Utf8Strict = new(false, throwOnInvalidBytes: true);
    private static readonly UTF8Encoding Utf8 = new(false);
    private static readonly Encoding Gb18030 =
        Encoding.GetEncoding(54936, EncoderFallback.ReplacementFallback, DecoderFallback.ReplacementFallback);

    private readonly List<byte> _pending = [];
    private Encoding? _encoding;
    private Decoder? _decoder;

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

        if (_pending.Count < 4 || (!HasLineBreak(_pending) && _pending.Count < 4096)) return "";
        ChooseEncoding(_pending.ToArray());
        var text = Decode(_pending.ToArray());
        _pending.Clear();
        return text;
    }

    private void ChooseEncoding(byte[] bytes)
    {
        var probe = TrimIncompleteUtf8(bytes);
        try
        {
            _ = Utf8Strict.GetString(probe);
            _encoding = Utf8;
        }
        catch (DecoderFallbackException)
        {
            _encoding = Gb18030;
        }
        _decoder = _encoding.GetDecoder();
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

    /// <summary>去掉末尾最多 3 个仍可能属于同一 UTF-8 字符的字节，避免把拆包误判成 GB18030。</summary>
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
            if (need > 1 && back + 1 < need) end--;                  // 序列还没收齐
            break;
        }
        return bytes.AsSpan(0, end);
    }
}
