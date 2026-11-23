using ChatACP.WorkerServer.Core.Text;
using Xunit;

namespace ChatACP.WorkerServer.Tests.Text;

// 纯文本显示路径（文件查看器 / 会话气泡 / 思考 / 日志）的 ANSI 清洗。
public class AnsiTextTests
{
    [Fact]
    public void Strip_RemovesSgrColorCodes()
    {
        Assert.Equal("red", AnsiText.Strip("\u001b[31mred\u001b[0m"));
        Assert.Equal("测试 ok", AnsiText.Strip("\u001b[1;32m测试\u001b[0m \u001b[2mok"));
    }

    [Fact]
    public void Strip_RemovesCursorAndPrivateSequences()
    {
        Assert.Equal("busy", AnsiText.Strip("\u001b[?25lbusy"));
        Assert.Equal("line", AnsiText.Strip("\u001b[2K\u001b[1Gline"));
    }

    [Fact]
    public void Strip_RemovesOscTitleSequence()
    {
        Assert.Equal("ok", AnsiText.Strip("\u001b]0;window title\u0007ok"));
        Assert.Equal("ok", AnsiText.Strip("\u001b]8;;https://example.test\u001b\\ok"));
    }

    [Fact]
    public void Strip_RemovesCharsetSelection()
    {
        Assert.Equal("plain", AnsiText.Strip("\u001b(Bplain"));
        Assert.Equal("plain", AnsiText.Strip("\u001b)0plain"));
    }

    [Fact]
    public void Strip_LeavesPlainTextUntouched()
    {
        const string plain = "RUN v4.1.10 D:/SDK/ChatACP\n × failed test";
        Assert.Equal(plain, AnsiText.Strip(plain));
        Assert.Equal("", AnsiText.Strip(null));
    }

    [Fact]
    public void StripNonSgr_KeepsColorButDropsRedrawSequences()
    {
        Assert.Equal("\u001b[31mX\u001b[0m", AnsiText.StripNonSgr("\u001b[31mX\u001b[0m\u001b[2K"));
        Assert.Equal("plain", AnsiText.StripNonSgr("plain"));
    }
}
