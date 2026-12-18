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

    [Fact]
    public void Slow_Reader_10MB_Output_Bounded_And_Marked()
    {
        var droppedBefore = PtyOutputFanout.TotalConsumerDroppedBytes;
        var markersBefore = PtyOutputFanout.TotalTruncationMarkers;
        var fanout = new PtyOutputFanout();
        var (reader, _) = fanout.Attach(includeJournal: false);
        var stream = Assert.IsType<PtyOutputFanout.FanoutStream>(reader);
        var chunk = Utf8(new string('a', 64 * 1024));
        Assert.Equal(160, 10 * 1024 * 1024 / chunk.Length);
        for (var i = 0; i < 160; i++) fanout.Push(chunk, chunk.Length);

        Assert.True(stream.QueuedBytes <= PtyOutputFanout.MaxQueuedBytes,
            $"queued={stream.QueuedBytes} cap={PtyOutputFanout.MaxQueuedBytes}");
        Assert.True(stream.QueuedChunks <= PtyOutputFanout.MaxQueuedChunks);
        Assert.True(stream.DroppedBytes > 0);
        Assert.True(PtyOutputFanout.TotalConsumerDroppedBytes > droppedBefore);
        Assert.True(stream.HasPendingTruncation);

        fanout.Detach();
        var buffer = new byte[64 * 1024];
        var text = new StringBuilder();
        while (true)
        {
            var read = reader.Read(buffer, 0, buffer.Length);
            if (read <= 0) break;
            text.Append(Encoding.UTF8.GetString(buffer, 0, read));
        }
        var output = text.ToString();
        Assert.Contains("[coax: 输出已截断 ", output);
        Assert.Contains(" 字节]", output);
        Assert.True(PtyOutputFanout.TotalTruncationMarkers > markersBefore);
    }

    [Fact]
    public async Task Attach_Disposes_Previous_Reader()
    {
        var fanout = new PtyOutputFanout();
        var (first, _) = fanout.Attach(includeJournal: false);
        var firstStream = Assert.IsType<PtyOutputFanout.FanoutStream>(first);
        fanout.Push(Utf8("old-data"), 8);
        Assert.True(firstStream.QueuedChunks > 0);

        var (second, _) = fanout.Attach(includeJournal: false);
        var buffer = new byte[64];
        Assert.Equal(0, await first.ReadAsync(buffer));
        Assert.Equal(0, firstStream.QueuedChunks);

        fanout.Push(Utf8("new"), 3);
        Assert.Equal("new", await ReadTextAsync(second, 64));
        fanout.Detach();
    }

    [Fact]
    public void Detach_Releases_Queued_Chunks()
    {
        var fanout = new PtyOutputFanout();
        var (reader, _) = fanout.Attach(includeJournal: false);
        var stream = Assert.IsType<PtyOutputFanout.FanoutStream>(reader);
        fanout.Push(Utf8("queued"), 6);
        Assert.True(stream.QueuedChunks > 0);
        fanout.Detach();
        Assert.False(fanout.Attached);
        // 既有契约（Detach_KeepsJournalAndStopsForwarding）：摘下后已入队数据仍可读完，再读才是 EOF。
        var buffer = new byte[64];
        Assert.Equal(6, reader.Read(buffer, 0, buffer.Length));
        Assert.Equal(0, reader.Read(buffer, 0, buffer.Length));
        Assert.Equal(0, stream.QueuedChunks);

        // 未读完的残留块由 Dispose 释放（二次 Attach 替换旧读端也走同一条路径）。
        var (fresh, _) = fanout.Attach(includeJournal: false);
        var freshStream = Assert.IsType<PtyOutputFanout.FanoutStream>(fresh);
        fanout.Push(Utf8("tail"), 4);
        fanout.Detach();
        Assert.True(freshStream.QueuedChunks > 0);
        fresh.Dispose();
        Assert.Equal(0, freshStream.QueuedChunks);
        Assert.Equal(0, fresh.Read(buffer, 0, buffer.Length));
    }
}
