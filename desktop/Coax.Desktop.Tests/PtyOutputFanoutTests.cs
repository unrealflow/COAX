using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>A1：终端输出分发（日志 / 实时流 / 分离后继续记日志 / 安全裁剪）。</summary>
public sealed class PtyOutputFanoutTests
{
    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    private static async Task<string> ReadTextAsync(Stream stream, int bytes)
    {
        var buffer = new byte[bytes];
        var read = await stream.ReadAsync(buffer);
        return Encoding.UTF8.GetString(buffer, 0, read);
    }

    [Fact]
    public async Task Attach_ReturnsJournalThenLiveBytes()
    {
        var fanout = new PtyOutputFanout();
        fanout.Push(Utf8("abc"), 3);

        var (reader, journal) = fanout.Attach();
        Assert.Equal("abc", journal);
        // 日志作为读端首块入队（暖附着回放），随后才是实时字节。
        Assert.Equal("abc", await ReadTextAsync(reader, 64));

        fanout.Push(Utf8("def"), 3);
        Assert.Equal("def", await ReadTextAsync(reader, 64));
        Assert.Equal("abcdef", fanout.Journal);
    }

    [Fact]
    public async Task Detach_KeepsJournalAndStopsForwarding()
    {
        var fanout = new PtyOutputFanout();
        var (reader, _) = fanout.Attach();
        fanout.Push(Utf8("one"), 3);
        fanout.Detach();

        // 已入队的数据可以读完；之后读端收到 EOF，日志仍继续累积。
        Assert.Equal("one", await ReadTextAsync(reader, 64));
        Assert.Equal("", await ReadTextAsync(reader, 64));
        fanout.Push(Utf8("two"), 3);
        Assert.Equal("onetwo", fanout.Journal);
        Assert.False(fanout.Attached);

        var (again, replay) = fanout.Attach();
        Assert.Equal("onetwo", replay);
        Assert.Equal("onetwo", await ReadTextAsync(again, 64));
        fanout.Push(Utf8("three"), 5);
        Assert.Equal("three", await ReadTextAsync(again, 64));
    }

    [Fact]
    public void Journal_TrimsAtVtSafeBoundary()
    {
        var fanout = new PtyOutputFanout();
        var chunk = Utf8("\u001b[32mline\u001b[0m\n");
        var pushes = PtyOutputFanout.MaxJournalChars / chunk.Length + 4096;
        for (var i = 0; i < pushes; i++) fanout.Push(chunk, chunk.Length);

        var journal = fanout.Journal;
        Assert.InRange(journal.Length, 1, PtyOutputFanout.MaxJournalChars + 64);
        // 裁剪点落在「序列已结束」或「换行之后」：开头不会是半截 CSI / OSC。
        Assert.True(journal[0] is 'l' or 'i' or '\n' or '\u001b');
        if (journal[0] == '\u001b')
            Assert.True(journal.IndexOf('m', 0, 8) > 0, "裁剪点落在未完成的 CSI 里");
        Assert.Contains("line", journal);
    }

    [Fact]
    public void ResetJournal_StartsFreshForRestart()
    {
        var fanout = new PtyOutputFanout();
        fanout.Push(Utf8("old"), 3);
        fanout.ResetJournal();
        Assert.Equal("", fanout.Journal);
        fanout.Push(Utf8("new"), 3);
        Assert.Equal("new", fanout.Journal);
    }
}
