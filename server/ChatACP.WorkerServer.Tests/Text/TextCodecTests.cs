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
}
