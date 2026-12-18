using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// B1-3 / S-10：OSC 52（默认禁止写系统剪贴板、选择子白名单、大小上限、读请求不回应）与
/// OSC 8（只允许长度受限的 http/https 链接、链接表容量上限、Reset 清空）策略，
/// 覆盖旧 VtScreen 路径与默认 XTerm 控件选项。
/// </summary>
public sealed class B1bTerminalOscTests : IDisposable
{
    private readonly string _root;
    private readonly string _outside;

    public B1bTerminalOscTests()
    {
        var id = Guid.NewGuid().ToString("N");
        _root = Path.Combine(Path.GetTempPath(), "coax-osc-ws-" + id);
        _outside = Path.Combine(Path.GetTempPath(), "coax-osc-out-" + id);
        Directory.CreateDirectory(Path.Combine(_root, "sub"));
        Directory.CreateDirectory(_outside);
        File.WriteAllText(Path.Combine(_root, "sub", "a.cs"), "class A {}");
        File.WriteAllText(Path.Combine(_outside, "secret.cs"), "secret");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (Exception) { /* 测试清理 */ }
        try { Directory.Delete(_outside, true); } catch (Exception) { /* 测试清理 */ }
    }

    [Fact]
    public void ClipboardWrite_Is_Disabled_And_Rejects_Every_Request()
    {
        Assert.False(TerminalOscPolicy.ClipboardWriteEnabled);
        var payload = new string('A', 64);

        // 关闭状态下：正常写入、读请求、非法选择子、畸形 base64、超长 base64 一律拒绝。
        Assert.False(TerminalOscPolicy.TryDecodeClipboardWrite("c", payload, out _));
        Assert.False(TerminalOscPolicy.TryDecodeClipboardWrite("c", "", out _));
        Assert.False(TerminalOscPolicy.TryDecodeClipboardWrite("x", payload, out _));
        Assert.False(TerminalOscPolicy.TryDecodeClipboardWrite("c!!!!", payload, out _));
        Assert.False(TerminalOscPolicy.TryDecodeClipboardWrite("c", "!!!not-base64!!!", out _));
        var huge = new string('A', TerminalOscPolicy.MaxClipboardWriteBytes * 2);
        Assert.False(TerminalOscPolicy.TryDecodeClipboardWrite("c", huge, out _));
    }

    [Theory]
    [InlineData("c", true)]
    [InlineData("s", true)]
    [InlineData("p", true)]
    [InlineData("cs", true)]
    [InlineData("", false)]
    [InlineData("x", false)]
    [InlineData("q", false)]
    [InlineData("csps", false)]
    public void ClipboardSelection_Allows_Only_C_S_P(string selection, bool expected)
    {
        Assert.Equal(expected, TerminalOscPolicy.IsAllowedClipboardSelection(selection));
    }

    [Fact]
    public void LinkPolicy_Allows_Only_Bounded_Http_Https()
    {
        Assert.True(TerminalOscPolicy.IsHttpLink("https://example.com/a"));
        Assert.True(TerminalOscPolicy.IsHttpLink("http://127.0.0.1:8080/x"));
        Assert.False(TerminalOscPolicy.IsHttpLink("file:///C:/Windows/System32/cmd.exe"));
        Assert.False(TerminalOscPolicy.IsHttpLink("javascript:alert(1)"));
        Assert.False(TerminalOscPolicy.IsHttpLink("mailto:a@b"));
        Assert.False(TerminalOscPolicy.IsAllowedLinkUri("https://example.com/" + new string('a', TerminalOscPolicy.MaxLinkUriLength)));
    }

    [Fact]
    public void FileReference_Only_Resolves_Inside_Workspace()
    {
        Assert.True(TerminalOscPolicy.TryResolveFileReference("sub/a.cs:12:3", _root, out var full));
        Assert.Equal(Path.Combine(Path.GetFullPath(_root), "sub", "a.cs"), full);

        Assert.False(TerminalOscPolicy.TryResolveFileReference(Path.Combine(_outside, "secret.cs"), _root, out _));
        Assert.False(TerminalOscPolicy.TryResolveFileReference("../secret.cs", _root, out _));
        Assert.False(TerminalOscPolicy.TryResolveFileReference("https://example.com/a", _root, out _));
        Assert.False(TerminalOscPolicy.TryResolveFileReference("sub/a.cs", null, out _));
    }

    [Fact]
    public void FileReference_Rejects_Junction_Escaping_Workspace()
    {
        if (!OperatingSystem.IsWindows()) return;
        var link = Path.Combine(_root, "link-out");
        var (ok, reason) = TryCreateJunction(link, _outside);
        Assert.True(ok, reason);
        Assert.False(TerminalOscPolicy.TryResolveFileReference(Path.Combine("link-out", "secret.cs"), _root, out _));
    }

    [Fact]
    public void VtScreen_Osc52_Is_Dropped_When_ClipboardWrite_Disabled()
    {
        var screen = new VtScreen(80, 24);
        var writes = new List<string>();
        var responses = new List<string>();
        screen.ClipboardWrite += text => writes.Add(text);
        screen.OscResponse += text => responses.Add(text);

        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("pwned"));
        screen.Feed("\u001b]52;c;" + b64 + "\u0007");
        screen.Feed("\u001b]52;c;" + new string('A', TerminalOscPolicy.MaxClipboardWriteBytes * 2) + "\u0007");
        screen.Feed("\u001b]52;x;" + b64 + "\u0007");
        screen.Feed("\u001b]52;c;\u0007"); // 读取请求：不回应
        screen.Feed("\u001b]52;c;!!!not-base64!!!\u0007");

        Assert.Empty(writes);
        Assert.Empty(responses);
    }

    [Fact]
    public void VtScreen_Osc8_Filters_Scheme_Length_Caps_Table_And_Clears_On_Reset()
    {
        var screen = new VtScreen(80, 24);
        screen.Feed("\u001b]8;;file:///C:/Windows/cmd.exe\u0007X\u001b]8;;\u0007");
        Assert.Equal("", screen.LinkOf(1));

        var longUri = "https://example.com/" + new string('a', TerminalOscPolicy.MaxLinkUriLength);
        screen.Feed("\u001b]8;;" + longUri + "\u0007X\u001b]8;;\u0007");
        Assert.Equal("", screen.LinkOf(1));

        screen.Feed("\u001b]8;;https://example.com/a\u0007" + "X" + "\u001b]8;;\u0007");
        Assert.Equal("https://example.com/a", screen.LinkOf(1));

        // 链接表容量上限：超限的 URI 不入表。
        for (var i = 0; i < TerminalOscPolicy.MaxLinks + 5; i++)
        {
            screen.Feed("\u001b]8;;https://example.com/p" + i + "\u0007X\u001b]8;;\u0007");
        }
        Assert.Equal("", screen.LinkOf(TerminalOscPolicy.MaxLinks));
        Assert.Equal("", screen.LinkOf(TerminalOscPolicy.MaxLinks + 1));
        Assert.NotEqual("", screen.LinkOf(TerminalOscPolicy.MaxLinks - 1));

        screen.Reset();
        Assert.Equal("", screen.LinkOf(1));
        screen.Feed("\u001b]8;;https://example.com/new\u0007X\u001b]8;;\u0007");
        Assert.Equal("https://example.com/new", screen.LinkOf(1));
    }

    [Fact]
    public void XTerm_Terminal_Does_Not_Raise_ClipboardWrite_When_Policy_Disables_It()
    {
        var options = new XTerm.Options.TerminalOptions
        {
            Cols = 80,
            Rows = 24,
            ClipboardReadEnabled = false,
            ClipboardWriteEnabled = TerminalOscPolicy.ClipboardWriteEnabled,
            MaxClipboardBytes = TerminalOscPolicy.MaxClipboardWriteBytes,
        };
        var terminal = new XTerm.Terminal(options);
        var writes = new List<string>();
        terminal.ClipboardWriteRequested += (_, e) => writes.Add(e.Text);
        terminal.Write("\u001b]52;c;" + Convert.ToBase64String(Encoding.UTF8.GetBytes("pwned")) + "\u0007");
        Assert.False(options.ClipboardWriteEnabled);
        Assert.False(options.ClipboardReadEnabled);
        Assert.Empty(writes);
    }

    [Fact]
    public void XTerm_Terminal_Raises_ClipboardWrite_When_Enabled()
    {
        var options = new XTerm.Options.TerminalOptions
        {
            Cols = 80,
            Rows = 24,
            ClipboardReadEnabled = false,
            ClipboardWriteEnabled = true,
            MaxClipboardBytes = TerminalOscPolicy.MaxClipboardWriteBytes,
        };
        var terminal = new XTerm.Terminal(options);
        var writes = new List<string>();
        terminal.ClipboardWriteRequested += (_, e) => writes.Add(e.Text);
        terminal.Write("\u001b]52;c;" + Convert.ToBase64String(Encoding.UTF8.GetBytes("pwned")) + "\u0007");
        Assert.Contains("pwned", writes);
    }

    [Fact]
    public void XTerm_Osc52_Raises_Regardless_Of_MaxClipboardBytes_So_HostPolicy_Gates()
    {
        // XTerm.NET 3.0.3 的 OSC 52 分支（InputHandler.cs ServeOsc52 末尾）不检查 MaxClipboardBytes
        // （只有 kitty 剪贴板路径检查）；控件关闭 ClipboardWriteEnabled 时生产路径只走宿主策略。
        var options = new XTerm.Options.TerminalOptions
        {
            Cols = 80,
            Rows = 24,
            ClipboardReadEnabled = false,
            ClipboardWriteEnabled = true,
            MaxClipboardBytes = 8,
        };
        var terminal = new XTerm.Terminal(options);
        var writes = new List<string>();
        terminal.ClipboardWriteRequested += (_, e) => writes.Add(e.Text);
        terminal.Write("\u001b]52;c;" + Convert.ToBase64String(Encoding.UTF8.GetBytes("123456789")) + "\u0007");
        Assert.Contains("123456789", writes);
        // 宿主策略单测捕获文本上限：旧 VtScreen 路径与 TerminalViewModel 按 MaxClipboardWriteBytes 截断。
        Assert.True(TerminalOscPolicy.MaxClipboardWriteBytes > 0);
    }

    private static (bool Ok, string Reason) TryCreateJunction(string link, string target)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{link}\" \"{target}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var process = System.Diagnostics.Process.Start(psi);
            if (process is null) return (false, "mklink 启动失败：Process.Start 返回 null");
            var stderr = process.StandardError.ReadToEnd();
            if (!process.WaitForExit(5000)) return (false, "mklink 超时");
            return (process.ExitCode == 0 && Directory.Exists(link),
                $"mklink 失败 exit={process.ExitCode} stderr={stderr.Trim()}");
        }
        catch (Exception ex)
        {
            return (false, "mklink 异常：" + ex.Message);
        }
    }
}
