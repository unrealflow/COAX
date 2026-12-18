using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// B1-5 / S-12：lark-cli 不再经 cmd.exe / COMSPEC 启动；解析 exe 或 npm shim 的真实入口，
/// 参数经 ArgumentList 原样传递（含 &amp; / 引号 / %PATH% / 空格 / 尾反斜杠），解析失败给出明确错误。
/// </summary>
public sealed class B1bFeishuCardTests : IDisposable
{
    private readonly string _root;

    public B1bFeishuCardTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "coax-lark-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        FeishuCard.RunnerForTest = null;
        FeishuCard.ShimRegexTimeout = TimeSpan.FromSeconds(2);
        try { Directory.Delete(_root, true); } catch (Exception) { /* 测试清理 */ }
    }

    private static readonly string[] TrickyArgs =
    [
        "im", "+messages-send", "--chat-id", "oc_1&2\"3 %PATH%",
        "--content", "@file with space.json", "tail\\",
    ];

    [Fact]
    public void Shim_Resolves_Node_Entry_And_Preserves_Arguments_Verbatim()
    {
        if (!OperatingSystem.IsWindows()) return; // npm .cmd shim 只在 Windows 出现
        var dir = Path.Combine(_root, "npm");
        var bin = Path.Combine(dir, "node_modules", "@larksuiteoapi", "lark-cli", "bin");
        Directory.CreateDirectory(bin);
        var entry = Path.Combine(bin, "lark-cli.js");
        File.WriteAllText(entry, "// entry");
        var shim = Path.Combine(dir, "lark-cli.cmd");
        File.WriteAllText(shim,
            "@ECHO off\r\nSET dp0=%~dp0\r\n\"%dp0%\\node_modules\\@larksuiteoapi\\lark-cli\\bin\\lark-cli.js\" %*\r\n");

        var psi = FeishuCard.BuildLarkStartInfo(TrickyArgs, dir);
        Assert.Equal("node", psi.FileName);
        Assert.False(string.Equals("cmd.exe", Path.GetFileName(psi.FileName), StringComparison.OrdinalIgnoreCase));
        Assert.Equal(entry, psi.ArgumentList[0]);
        Assert.Equal(TrickyArgs, psi.ArgumentList.Skip(1).ToArray());
        Assert.Equal("", psi.Arguments);
    }

    [Fact]
    public void Shim_With_Direct_Percent_Tilde_Dp0_Also_Resolves()
    {
        if (!OperatingSystem.IsWindows()) return;
        var dir = Path.Combine(_root, "npm2");
        var bin = Path.Combine(dir, "node_modules", "lark-cli", "bin");
        Directory.CreateDirectory(bin);
        var entry = Path.Combine(bin, "cli.js");
        File.WriteAllText(entry, "// entry");
        File.WriteAllText(Path.Combine(dir, "lark-cli.cmd"),
            "@ECHO off\r\n\"%~dp0\\node_modules\\lark-cli\\bin\\cli.js\" %*\r\n");

        var psi = FeishuCard.BuildLarkStartInfo(["a"], dir);
        Assert.Equal("node", psi.FileName);
        Assert.Equal(entry, psi.ArgumentList[0]);
        Assert.Equal("a", psi.ArgumentList[1]);
    }

    [Fact]
    public void Exe_Launcher_Is_Used_Directly_With_ArgumentList()
    {
        if (!OperatingSystem.IsWindows()) return;
        var dir = Path.Combine(_root, "exe");
        Directory.CreateDirectory(dir);
        var exe = Path.Combine(dir, "lark-cli.exe");
        File.WriteAllBytes(exe, []);
        var psi = FeishuCard.BuildLarkStartInfo(TrickyArgs, dir);
        Assert.Equal(exe, psi.FileName);
        Assert.Equal(TrickyArgs, psi.ArgumentList.ToArray());
        Assert.Equal("", psi.Arguments);
    }

    [Fact]
    public void Broken_Shim_Returns_Explicit_Error_And_Never_Falls_Back_To_Cmd()
    {
        if (!OperatingSystem.IsWindows()) return;
        var dir = Path.Combine(_root, "broken");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "lark-cli.cmd"), "@ECHO off\r\nREM no node_modules here\r\n");

        var ex = Assert.Throws<InvalidOperationException>(() => FeishuCard.BuildLarkStartInfo(["im"], dir));
        Assert.Contains("shim", ex.Message);
        Assert.DoesNotContain("cmd.exe", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Pathological_Shim_Times_Out_And_Reports_Explicit_Error()
    {
        if (!OperatingSystem.IsWindows()) return;
        var dir = Path.Combine(_root, "patho");
        Directory.CreateDirectory(dir);
        // 大量 node_modules 且无 .js 后缀：病态回溯输入，配合极短超时验证超时按解析失败处理。
        var text = "@ECHO off\r\n" + string.Concat(Enumerable.Repeat("node_modules ", 20_000));
        File.WriteAllText(Path.Combine(dir, "lark-cli.cmd"), text);
        var previous = FeishuCard.ShimRegexTimeout;
        FeishuCard.ShimRegexTimeout = TimeSpan.FromMilliseconds(1);
        try
        {
            var ex = Assert.Throws<InvalidOperationException>(() => FeishuCard.BuildLarkStartInfo(["im"], dir));
            Assert.Contains("shim", ex.Message);
            Assert.DoesNotContain("cmd.exe", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            FeishuCard.ShimRegexTimeout = previous;
        }
    }

    [Fact]
    public async Task Missing_Launcher_Returns_Error_Even_When_Comspec_Is_Set()
    {
        var oldPath = Environment.GetEnvironmentVariable("PATH");
        var oldComspec = Environment.GetEnvironmentVariable("COMSPEC");
        try
        {
            var empty = Path.Combine(_root, "empty");
            Directory.CreateDirectory(empty);
            Environment.SetEnvironmentVariable("PATH", empty);
            Environment.SetEnvironmentVariable("COMSPEC", "cmd.exe");
            var (ok, stdout, stderr) = await FeishuCard.RunLarkCliAsync(["im"], CancellationToken.None);
            Assert.False(ok);
            Assert.Equal("", stdout);
            Assert.Contains("lark-cli", stderr);
            Assert.DoesNotContain("cmd.exe", stderr, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", oldPath);
            Environment.SetEnvironmentVariable("COMSPEC", oldComspec);
        }
    }

    [Fact]
    public async Task RunnerForTest_Receives_Resolved_ProcessStartInfo()
    {
        if (!OperatingSystem.IsWindows()) return;
        var dir = Path.Combine(_root, "runner");
        Directory.CreateDirectory(dir);
        var exe = Path.Combine(dir, "lark-cli.exe");
        File.WriteAllBytes(exe, []);
        var oldPath = Environment.GetEnvironmentVariable("PATH");
        ProcessStartInfo? seen = null;
        try
        {
            Environment.SetEnvironmentVariable("PATH", dir);
            FeishuCard.RunnerForTest = psi =>
            {
                seen = psi;
                return (true, "{\"ok\":true}", "");
            };
            var (ok, stdout, stderr) = await FeishuCard.RunLarkCliAsync(["im", "--chat-id", "x&y"], CancellationToken.None);
            Assert.True(ok);
            Assert.Equal("{\"ok\":true}", stdout);
            Assert.Equal("", stderr);
            Assert.NotNull(seen);
            Assert.Equal(exe, seen!.FileName);
            Assert.Contains("x&y", seen.ArgumentList);
        }
        finally
        {
            FeishuCard.RunnerForTest = null;
            Environment.SetEnvironmentVariable("PATH", oldPath);
        }
    }
}
