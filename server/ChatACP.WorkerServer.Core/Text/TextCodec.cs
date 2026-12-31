using System.Text;

using ChatACP.WorkerServer.Core.Workers;

namespace ChatACP.WorkerServer.Core.Text;

/// <summary>
/// 文本编码判定 / 解码 / 原样写回（桌面查看器、终端与 worker 读写共用）。
///
/// 顺序：BOM（UTF-8 / UTF-16LE / UTF-16BE）→ 严格 UTF-8 校验 → GB18030。
/// 以往各读通道直接按 UTF-8 解码，GBK/GB18030 文件会整段变成 U+FFFD；
/// 写回则统一写成 UTF-8，把原编码文件悄悄改掉。
/// </summary>
public static class TextCodec
{
    static TextCodec()
    {
        // GB18030 不在 .NET Core 的默认编码表里，必须先注册代码页提供程序。
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly UTF8Encoding Utf8Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly UnicodeEncoding Utf16Le = new(bigEndian: false, byteOrderMark: false);
    private static readonly UnicodeEncoding Utf16Be = new(bigEndian: true, byteOrderMark: false);
    private static readonly byte[] Utf16LeBom = [0xFF, 0xFE];
    private static readonly byte[] Utf16BeBom = [0xFE, 0xFF];
    private static Encoding? _gb18030Strict;

    /// <summary>GB18030 严格模式：不可映射字符抛异常，由调用方退回 UTF-8（避免静默写成 '?'）。</summary>
    private static Encoding Gb18030Strict => _gb18030Strict ??=
        Encoding.GetEncoding(54936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);

    /// <summary>判定结果：文本、编码名（utf-8 / utf-8-bom / utf-16le / utf-16be / gb18030）、是否二进制。</summary>
    public sealed record Decoded(string Text, string EncodingName, bool HasBom, bool IsBinary);

    /// <summary>二进制嗅探：前 8 KiB 出现 NUL 且不是 UTF-16 BOM 开头的文本。</summary>
    public static bool LooksBinary(ReadOnlySpan<byte> bytes)
    {
        if (HasBom(bytes, out _, out var isUtf16) && isUtf16) return false;
        var limit = Math.Min(bytes.Length, 8192);
        for (var i = 0; i < limit; i++) if (bytes[i] == 0) return true;
        return false;
    }

    /// <summary>解码整块字节。坏字节按替换字符保留（查看器会提示），不抛异常。</summary>
    public static Decoded Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0) return new Decoded("", "utf-8", false, false);
        if (LooksBinary(bytes)) return new Decoded("", "binary", false, true);

        if (HasBom(bytes, out var name, out var utf16))
        {
            var text = utf16 switch
            {
                true when name == "utf-16le" => Utf16Le.GetString(bytes),
                true => Utf16Be.GetString(bytes),
                _ => Utf8NoBom.GetString(bytes),
            };
            return new Decoded(text, name, true, false);
        }

        try
        {
            return new Decoded(Utf8Strict.GetString(bytes), "utf-8", false, false);
        }
        catch (DecoderFallbackException)
        {
            try
            {
                return new Decoded(Gb18030Strict.GetString(bytes), "gb18030", false, false);
            }
            catch (DecoderFallbackException)
            {
                return new Decoded(Utf8NoBom.GetString(bytes), "utf-8", false, false);
            }
        }
    }

    /// <summary>读文件为文本；文件不存在返回 null。二进制文件按 UTF-8 替换解码，由调用方判定展示方式。</summary>
    public static string? ReadOrNull(string absPath)
    {
        try
        {
            if (!HostIo.FileExists(absPath)) return null;
            var bytes = HostIo.ReadBytes(absPath);
            return bytes is null ? null : Decode(bytes).Text;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>读文件并回填编码名；文件不存在返回 null。</summary>
    public static string? ReadOrNull(string absPath, out string encodingName, out bool isBinary)
    {
        encodingName = "utf-8";
        isBinary = false;
        try
        {
            if (!HostIo.FileExists(absPath)) return null;
            var bytes = HostIo.ReadBytes(absPath);
            if (bytes is null) return null;
            var decoded = Decode(bytes);
            encodingName = decoded.EncodingName;
            isBinary = decoded.IsBinary;
            return decoded.Text;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 按磁盘原编码写回：原文件是 GB18030 就写 GB18030，UTF-16 就写 UTF-16，新文件仍写 UTF-8 无 BOM。
    /// 原编码无法表示新字符时退回 UTF-8（宁可换编码，也不静默丢字）。
    /// </summary>
    public static byte[] EncodeLike(string text, ReadOnlySpan<byte> original, out string encodingName) =>
        EncodeLikeCore(text, original, ReadOnlySpan<byte>.Empty, truncated: false, wholeFileIsValidUtf8: null,
            out encodingName);

    /// <summary>大文件编码判定采样窗口（头 / 尾各 64 KiB，B1-4 / P-03）。</summary>
    public const int EncodeSampleBytes = 64 * 1024;

    /// <summary>文件字节采样：不超过两倍窗口时整份读入（Truncated=false），否则取头尾两段。</summary>
    /// <param name="WholeFileIsValidUtf8">
    /// 大文件整份流式严格 UTF-8 校验结果（P2-3）：非 null 时 <see cref="EncodeLike(string, FileSample, out string)"/>
    /// 以整份结果判定 UTF-8 / GB18030，避免中段非 UTF-8 被头尾 ASCII 掩盖。
    /// </param>
    public readonly record struct FileSample(byte[] Head, byte[] Tail, bool Truncated, bool? WholeFileIsValidUtf8 = null);

    public static FileSample ReadSample(string absPath)
    {
        if (HostIo.ReadBytesHook is not null) return ReadRemoteSample(absPath);
        try
        {
            using var stream = new FileStream(absPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var length = stream.Length;
            if (length <= EncodeSampleBytes * 2L)
            {
                var all = new byte[length];
                stream.ReadExactly(all);
                return new FileSample(all, [], false);
            }
            var head = new byte[EncodeSampleBytes];
            stream.ReadExactly(head);
            var tail = new byte[EncodeSampleBytes];
            stream.Position = length - EncodeSampleBytes;
            stream.ReadExactly(tail);
            var validUtf8 = ValidateUtf8Stream(stream);
            return new FileSample(head, tail, true, validUtf8);
        }
        catch
        {
            return new FileSample([], [], false);
        }
    }

    private static FileSample ReadRemoteSample(string absPath)
    {
        try
        {
            var all = HostIo.ReadBytes(absPath);
            if (all is null) return new FileSample([], [], false);
            if (all.Length <= EncodeSampleBytes * 2) return new FileSample(all, [], false);
            var head = all.AsSpan(0, EncodeSampleBytes).ToArray();
            var tail = all.AsSpan(all.Length - EncodeSampleBytes, EncodeSampleBytes).ToArray();
            bool valid;
            try
            {
                Utf8Strict.GetCharCount(all, 0, all.Length);
                valid = true;
            }
            catch (DecoderFallbackException)
            {
                valid = false;
            }
            return new FileSample(head, tail, true, valid);
        }
        catch
        {
            return new FileSample([], [], false);
        }
    }

    // 大文件编码判定（P2-3）：分块严格校验整份 UTF-8，内存固定 64 KiB，不整份读入。
    private static bool ValidateUtf8Stream(FileStream stream)
    {
        stream.Position = 0;
        var decoder = Utf8Strict.GetDecoder();
        var bytes = new byte[EncodeSampleBytes];
        var chars = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
        try
        {
            while (true)
            {
                var n = stream.Read(bytes, 0, bytes.Length);
                if (n <= 0) break;
                decoder.Convert(bytes, 0, n, chars, 0, chars.Length, flush: false,
                    out _, out _, out _);
            }
            decoder.Convert(Array.Empty<byte>(), 0, 0, chars, 0, chars.Length, flush: true,
                out _, out _, out _);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    /// <summary>按采样结果判定原编码并编码（BOM / 严格 UTF-8 / GB18030 规则同 <see cref="EncodeLike(string, ReadOnlySpan{byte}, out string)"/>）。</summary>
    public static byte[] EncodeLike(string text, FileSample sample, out string encodingName) =>
        EncodeLikeCore(text, sample.Head, sample.Tail, sample.Truncated, sample.WholeFileIsValidUtf8, out encodingName);

    private static byte[] EncodeLikeCore(string text, ReadOnlySpan<byte> head, ReadOnlySpan<byte> tail,
        bool truncated, bool? wholeFileIsValidUtf8, out string encodingName)
    {
        if (head.Length == 0 || LooksBinary(head))
        {
            encodingName = "utf-8";
            return Utf8NoBom.GetBytes(text);
        }

        if (HasBom(head, out var name, out var utf16))
        {
            try
            {
                encodingName = name;
                if (!utf16) return Utf8NoBom.GetBytes(text);
                // UTF-16 的 BOM 不参与解码文本，写回时必须显式补上；
                // 若正文自身带 U+FEFF（读回后原样提交），先去重再补，避免双 BOM。
                var body = text.Length > 0 && text[0] == '\uFEFF' ? text[1..] : text;
                var payload = (name == "utf-16le" ? Utf16Le : Utf16Be).GetBytes(body);
                var bom = name == "utf-16le" ? Utf16LeBom : Utf16BeBom;
                var result = new byte[bom.Length + payload.Length];
                bom.CopyTo(result, 0);
                payload.CopyTo(result, bom.Length);
                return result;
            }
            catch (EncoderFallbackException)
            {
                encodingName = "utf-8";
                return Utf8NoBom.GetBytes(text);
            }
        }

        var utf8Valid = wholeFileIsValidUtf8 ?? SampleLooksUtf8(head, tail, truncated);
        if (utf8Valid)
        {
            encodingName = "utf-8";
            return Utf8NoBom.GetBytes(text);
        }
        try
        {
            encodingName = "gb18030";
            return Gb18030Strict.GetBytes(text);
        }
        catch (EncoderFallbackException)
        {
            encodingName = "utf-8";
            return Utf8NoBom.GetBytes(text);
        }
    }

    // 采样边界可能切断多字节序列：校验前去掉头部末尾不完整序列与尾部开头的续字节，避免误判为非 UTF-8。
    // 大文件由 ReadSample 提供整份校验结果（WholeFileIsValidUtf8），这里仅作无该结果时的兜底。
    private static bool SampleLooksUtf8(ReadOnlySpan<byte> head, ReadOnlySpan<byte> tail, bool truncated)
    {
        try
        {
            var headSpan = truncated ? TrimTrailingPartialUtf8(head) : head;
            var tailSpan = truncated ? TrimLeadingContinuations(tail) : tail;
            _ = Utf8Strict.GetString(headSpan);
            if (tailSpan.Length > 0) _ = Utf8Strict.GetString(tailSpan);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }
    private static ReadOnlySpan<byte> TrimTrailingPartialUtf8(ReadOnlySpan<byte> bytes)
    {
        var i = bytes.Length - 1;
        while (i >= 0 && bytes.Length - i <= 4 && (bytes[i] & 0xC0) == 0x80) i--;
        if (i < 0) return bytes;
        var lead = bytes[i];
        var expected = lead < 0x80 ? 1
            : (lead & 0xE0) == 0xC0 ? 2
            : (lead & 0xF0) == 0xE0 ? 3
            : (lead & 0xF8) == 0xF0 ? 4
            : 0;
        if (expected > 1 && i + expected > bytes.Length) return bytes[..i];
        return bytes;
    }

    private static ReadOnlySpan<byte> TrimLeadingContinuations(ReadOnlySpan<byte> bytes)
    {
        var start = 0;
        while (start < bytes.Length && (bytes[start] & 0xC0) == 0x80) start++;
        return bytes[start..];
    }

    /// <summary>BOM 识别（不消费文本里的 U+FEFF：解码保留它，写回时自然还原）。</summary>
    private static bool HasBom(ReadOnlySpan<byte> bytes, out string name, out bool utf16)
    {
        utf16 = false;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            name = "utf-8-bom";
            return true;
        }
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            name = "utf-16le";
            utf16 = true;
            return true;
        }
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            name = "utf-16be";
            utf16 = true;
            return true;
        }
        name = "utf-8";
        return false;
    }
}
