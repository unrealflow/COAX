using System.Text;
using ChatACP.WorkerServer.Core.Text;
using Xunit;

namespace ChatACP.WorkerServer.Tests.Text;

// 多编码：BOM / UTF-16 / GB18030 判定，以及写回时保持磁盘原编码。
public class TextCodecTests
{
    // 静态构造先注册代码页提供程序；属性在首次访问时才取编码，避开字段初始化顺序。
    private static Encoding Gb18030 => Encoding.GetEncoding(54936,
        EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);

    static TextCodecTests() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    [Fact]
    public void Decode_PlainUtf8()
    {
        var bytes = Encoding.UTF8.GetBytes("终端输出：COAX-MOCK-TERMINAL-OK");
        var decoded = TextCodec.Decode(bytes);
        Assert.Equal("utf-8", decoded.EncodingName);
        Assert.False(decoded.HasBom);
        Assert.False(decoded.IsBinary);
        Assert.Equal("终端输出：COAX-MOCK-TERMINAL-OK", decoded.Text);
    }

    [Fact]
    public void Decode_Utf8BomKeepsMarkerForWriteBack()
    {
        var bytes = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes("hello")).ToArray();
        var decoded = TextCodec.Decode(bytes);
        Assert.Equal("utf-8-bom", decoded.EncodingName);
        Assert.True(decoded.HasBom);
        Assert.Equal("\uFEFFhello", decoded.Text);
    }

    [Fact]
    public void Decode_Utf16LeWithBom()
    {
        var text = "会话记录：中文";
        var bytes = new byte[] { 0xFF, 0xFE }.Concat(Encoding.Unicode.GetBytes(text)).ToArray();
        var decoded = TextCodec.Decode(bytes);
        Assert.Equal("utf-16le", decoded.EncodingName);
        Assert.True(decoded.HasBom);
        Assert.Contains("会话记录：中文", decoded.Text);
    }

    [Fact]
    public void Decode_Utf16BeWithBom()
    {
        var text = "会话记录：中文";
        var bytes = new byte[] { 0xFE, 0xFF }.Concat(Encoding.BigEndianUnicode.GetBytes(text)).ToArray();
        var decoded = TextCodec.Decode(bytes);
        Assert.Equal("utf-16be", decoded.EncodingName);
        Assert.Contains("会话记录：中文", decoded.Text);
    }

    [Fact]
    public void Decode_Gb18030Fallback()
    {
        var bytes = Gb18030.GetBytes("中文路径 D:\\项目\\说明.txt");
        var decoded = TextCodec.Decode(bytes);
        Assert.Equal("gb18030", decoded.EncodingName);
        Assert.Equal("中文路径 D:\\项目\\说明.txt", decoded.Text);
        Assert.DoesNotContain('\uFFFD', decoded.Text);
    }

    [Fact]
    public void Decode_BinaryIsFlaggedWithoutText()
    {
        var bytes = new byte[] { 0x50, 0x4B, 0x03, 0x04, 0x00, 0x00, 0x08 };
        var decoded = TextCodec.Decode(bytes);
        Assert.True(decoded.IsBinary);
        Assert.Equal("binary", decoded.EncodingName);
        Assert.Equal("", decoded.Text);
    }

    [Fact]
    public void EncodeLike_Gb18030KeepsDiskEncoding()
    {
        var original = Gb18030.GetBytes("旧内容");
        var bytes = TextCodec.EncodeLike("新内容：中文", original, out var used);
        Assert.Equal("gb18030", used);
        Assert.Equal("新内容：中文", Gb18030.GetString(bytes));
        // 不能写成 UTF-8：字节里没有 UTF-8 的 E4-B8-AD 序列。
        Assert.NotEqual(Encoding.UTF8.GetBytes("新内容：中文"), bytes);
    }

    [Fact]
    public void EncodeLike_Gb18030CoversSupplementaryPlane()
    {
        var original = Gb18030.GetBytes("旧内容");
        var bytes = TextCodec.EncodeLike("新内容 🚀", original, out var used);
        Assert.Equal("gb18030", used);
        Assert.Equal("新内容 🚀", Gb18030.GetString(bytes));
    }

    [Fact]
    public void EncodeLike_Utf16PreservesBomAndWidth()
    {
        var original = new byte[] { 0xFF, 0xFE }.Concat(Encoding.Unicode.GetBytes("旧")).ToArray();
        var bytes = TextCodec.EncodeLike("新", original, out var used);
        Assert.Equal("utf-16le", used);
        Assert.Equal(0xFF, bytes[0]);
        Assert.Equal(0xFE, bytes[1]);
        Assert.Equal("新", Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2));
    }

    [Fact]
    public void EncodeLike_NewFileIsUtf8WithoutBom()
    {
        var bytes = TextCodec.EncodeLike("新建文件", ReadOnlySpan<byte>.Empty, out var used);
        Assert.Equal("utf-8", used);
        Assert.NotEqual(0xEF, bytes[0]);
        Assert.Equal("新建文件", Encoding.UTF8.GetString(bytes));
    }

    [Fact]
    public void Sample_Detects_Gb18030_And_Utf16_Bom_From_HeadAndTail()
    {
        var gb = Gb18030.GetBytes("中文内容重复重复重复。");
        var path = Path.Combine(Path.GetTempPath(), "coax-codec-gb-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            using (var fs = File.Create(path))
            {
                var chunk = gb;
                var total = TextCodec.EncodeSampleBytes * 2 + 333;
                while (fs.Length < total) fs.Write(chunk, 0, chunk.Length);
            }
            var sample = TextCodec.ReadSample(path);
            Assert.True(sample.Truncated);
            Assert.Equal(TextCodec.EncodeSampleBytes, sample.Head.Length);
            Assert.Equal(TextCodec.EncodeSampleBytes, sample.Tail.Length);
            var bytes = TextCodec.EncodeLike("新内容", sample, out var used);
            Assert.Equal("gb18030", used);
            Assert.Equal("新内容", Gb18030.GetString(bytes));

            var utf16 = new byte[] { 0xFF, 0xFE }.Concat(Encoding.Unicode.GetBytes("会话记录")).ToArray();
            var utf16Path = Path.Combine(Path.GetTempPath(), "coax-codec-16-" + Guid.NewGuid().ToString("N") + ".txt");
            try
            {
                File.WriteAllBytes(utf16Path, utf16);
                var s16 = TextCodec.ReadSample(utf16Path);
                Assert.False(s16.Truncated);
                var out16 = TextCodec.EncodeLike("新", s16, out var used16);
                Assert.Equal("utf-16le", used16);
                Assert.Equal(0xFF, out16[0]);
                Assert.Equal(0xFE, out16[1]);
                Assert.Equal("新", Encoding.Unicode.GetString(out16, 2, out16.Length - 2));
            }
            finally
            {
                try { File.Delete(utf16Path); } catch (Exception) { /* 测试清理 */ }
            }
        }
        finally
        {
            try { File.Delete(path); } catch (Exception) { /* 测试清理 */ }
        }
    }

    [Fact]
    public void Sample_Does_Not_Misdetect_Utf8_When_Boundaries_Split_A_Character()
    {
        // "中" 3 字节：总长 150000 时 head[65536] 末尾截断字符、tail 起始落在续字节上。
        var text = string.Concat(Enumerable.Repeat("中", 50_000));
        var utf8 = Encoding.UTF8.GetBytes(text);
        Assert.Equal(150_000, utf8.Length);
        var path = Path.Combine(Path.GetTempPath(), "coax-codec-utf8-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            File.WriteAllBytes(path, utf8);
            var sample = TextCodec.ReadSample(path);
            Assert.True(sample.Truncated);
            var encoded = TextCodec.EncodeLike("替换文本", sample, out var used);
            Assert.Equal("utf-8", used);
            Assert.Equal("替换文本", Encoding.UTF8.GetString(encoded));
        }
        finally
        {
            try { File.Delete(path); } catch (Exception) { /* 测试清理 */ }
        }
    }

    [Fact]
    public void Sample_Detects_Gb18030_In_Middle_When_HeadAndTailAreAscii()
    {
        // P2-3：>128 KiB、头尾各 64 KiB 均为 ASCII、中段为 GB18030 的文件不能被判成 UTF-8。
        var width = TextCodec.EncodeSampleBytes + 1024;
        var head = new byte[width];
        var tail = new byte[width];
        Array.Fill(head, (byte)'a');
        Array.Fill(tail, (byte)'a');
        var gb = Gb18030.GetBytes("中间是GB18030编码的中文内容。");
        var path = Path.Combine(Path.GetTempPath(), "coax-codec-gbmid-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            using (var fs = File.Create(path))
            {
                fs.Write(head, 0, head.Length);
                fs.Write(gb, 0, gb.Length);
                fs.Write(tail, 0, tail.Length);
            }
            var sample = TextCodec.ReadSample(path);
            Assert.True(sample.Truncated);
            Assert.False(sample.WholeFileIsValidUtf8);
            var encoded = TextCodec.EncodeLike("新内容", sample, out var used);
            Assert.Equal("gb18030", used);
            Assert.Equal("新内容", Gb18030.GetString(encoded));
        }
        finally
        {
            try { File.Delete(path); } catch (Exception) { /* 测试清理 */ }
        }
    }
}
