using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>B3-2（T-04）：回放净化精确区分查询与命令、单点净化、StringEscape 前态与解码器重置。</summary>
public sealed class TerminalReplaySanitizerTests
{
    [Theory]
    [InlineData("\u001b[2 q", false)]          // DECSCUSR：光标形状设置保留
    [InlineData("\u001b[0q", false)]           // DECLL：设置保留
    [InlineData("\u001b[?u", true)]            // kitty 键盘查询
    [InlineData("\u001b[>1u", false)]          // kitty 键盘设置
    [InlineData("\u001b[=1;1u", false)]        // kitty 键盘设置
    [InlineData("\u001b[5S", false)]           // SU（滚动）
    [InlineData("\u001b[?1;1;2S", true)]       // XTSMGRAPHICS 查询
    [InlineData("\u001b[3Z", false)]           // CBT（光标后退制表）
    [InlineData("\u001bZ", true)]              // DECID
    [InlineData("\u001b]10;?\u0007", true)]    // OSC 颜色查询
    [InlineData("\u001bP$q q\u001b\\", true)]  // DCS DECRQSS
    [InlineData("\u001b[6n", true)]            // DSR
    [InlineData("\u001b[>q", true)]            // XTVERSION
    [InlineData("\u001b[?25h", false)]         // 光标显示
    [InlineData("\u001b[?2026$y", true)]       // DECRQM
    [InlineData("\u001b[4$y", true)]           // DECRQM（ANSI）
    [InlineData("\u001b[18t", true)]           // 窗口字符尺寸报告
    [InlineData("\u001b[14;2t", true)]         // 窗口像素尺寸报告
    [InlineData("\u001b[?14t", true)]          // 带 ? 的窗口查询
    [InlineData("\u001b[8;24;80t", false)]     // 窗口改尺寸（命令）
    [InlineData("\u001b[22;0t", false)]        // 标题栈保存
    [InlineData("\u001b[23;0t", false)]        // 标题栈恢复
    public void Clean_Keeps_Commands_And_Strips_Only_Queries(string input, bool stripped)
    {
        var output = TerminalReplaySanitizer.Clean("x" + input + "y");
        Assert.Equal(stripped ? "xy" : "x" + input + "y", output);
    }

    [Fact]
    public void Clean_Strips_Osc_Query_And_Dcs_Decrqss()
    {
        var text = "a\u001b]10;?\u0007b\u001bP$q q\u001b\\c";
        Assert.Equal("abc", TerminalReplaySanitizer.Clean(text));
    }

    [Fact]
    public void Fanout_Attach_Returns_Cleaned_Replay_And_Exposes_Raw_Out()
    {
        var fanout = new PtyOutputFanout();
        var raw = "a\u001b[6nb\u001b[2 qc";
        fanout.Push(Encoding.UTF8.GetBytes(raw), Encoding.UTF8.GetByteCount(raw));

        var (_, replay) = fanout.Attach(includeJournal: false);
        Assert.Equal("ab\u001b[2 qc", replay);

        var (reader, replay2) = fanout.Attach(true, out var rawJournal);
        Assert.Equal(raw, rawJournal);
        Assert.Equal(replay, replay2);
        fanout.Push(Encoding.UTF8.GetBytes("!"), 1);
        var buffer = new byte[256];
        var n = reader.Read(buffer, 0, buffer.Length);
        Assert.Equal(replay, Encoding.UTF8.GetString(buffer, 0, n));
        var m = reader.Read(buffer, 0, buffer.Length);
        Assert.Equal("!", Encoding.UTF8.GetString(buffer, 0, m));
        fanout.Detach();
    }

    [Fact]
    public void Fanout_Attach_Cleans_Journal_Only_Once_Per_Attach()
    {
        var fanout = new PtyOutputFanout();
        fanout.Push(Encoding.UTF8.GetBytes("\u001b[6n\u001b[?u"), 8);
        var before = TerminalReplaySanitizer.TotalStripped;
        fanout.Attach(includeJournal: false);
        Assert.Equal(before + 2, TerminalReplaySanitizer.TotalStripped);
        fanout.Attach(true);
        Assert.Equal(before + 4, TerminalReplaySanitizer.TotalStripped);
        fanout.Detach();
    }

    [Fact]
    public void Sanitizer_Is_Called_Only_From_Fanout()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "desktop", "Coax.Desktop")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var hits = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(dir!.FullName, "desktop", "Coax.Desktop"),
                     "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") ||
                file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")) continue;
            var text = File.ReadAllText(file);
            if (text.Contains("TerminalReplaySanitizer.Clean(", StringComparison.Ordinal))
                hits.Add(Path.GetFileName(file));
        }
        Assert.Equal(new[] { "PtyOutputFanout.cs" }, hits);
    }

    [Fact]
    public void StringEscape_Returns_To_Previous_State_For_Dcs_And_Osc()
    {
        var fanout = new PtyOutputFanout();
        var dcsPrefix = "\u001bP1$r";
        fanout.Push(Encoding.UTF8.GetBytes(dcsPrefix), Encoding.UTF8.GetByteCount(dcsPrefix));
        Assert.Equal("Dcs", fanout.ScanStateForTest);
        // DCS 内 ESC 后接非 `\`：回到 Dcs，而不是固定回到 Osc。
        fanout.Push(new byte[] { 0x1b, (byte)'X' }, 2);
        Assert.Equal("Dcs", fanout.ScanStateForTest);
        fanout.Push(new byte[] { 0x1b, (byte)'\\' }, 2);
        Assert.Equal("Normal", fanout.ScanStateForTest);

        var oscPrefix = "\u001b]0;title";
        fanout.Push(Encoding.UTF8.GetBytes(oscPrefix), Encoding.UTF8.GetByteCount(oscPrefix));
        Assert.Equal("Osc", fanout.ScanStateForTest);
        fanout.Push(new byte[] { 0x1b, (byte)'X' }, 2);
        Assert.Equal("Osc", fanout.ScanStateForTest);
        fanout.Push(new byte[] { 0x07 }, 1);
        Assert.Equal("Normal", fanout.ScanStateForTest);
    }

    [Fact]
    public void ResetJournal_Resets_Decoder_So_Half_Utf8_From_Previous_Run_Does_Not_Leak()
    {
        var fanout = new PtyOutputFanout();
        // 上一代进程只留下「中」的前两个字节。
        fanout.Push(new byte[] { 0xE4, 0xB8 }, 2);
        fanout.ResetJournal();
        var full = Encoding.UTF8.GetBytes("中文");
        fanout.Push(full, full.Length);
        Assert.Equal("中文", fanout.Journal);
        Assert.DoesNotContain('\uFFFD', fanout.Journal);
    }
}
