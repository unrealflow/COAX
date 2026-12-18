using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Coax.Acp;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// B1-3 / S-06：BrowserCdp 移除 <c>--remote-allow-origins=*</c>、profile 迁出工作区、
/// 截图路径接入 WorkspacePolicy、接收帧上限与有界 drain。
/// </summary>
public sealed class B1bBrowserCdpTests : IDisposable
{
    private readonly string _root;
    private readonly string _outside;
    private readonly string _localAppData;

    public B1bBrowserCdpTests()
    {
        var id = Guid.NewGuid().ToString("N");
        _root = Path.Combine(Path.GetTempPath(), "coax-cdp-ws-" + id);
        _outside = Path.Combine(Path.GetTempPath(), "coax-cdp-out-" + id);
        _localAppData = Path.Combine(Path.GetTempPath(), "coax-cdp-local-" + id);
        Directory.CreateDirectory(Path.Combine(_root, "shots"));
        Directory.CreateDirectory(_outside);
        Directory.CreateDirectory(_localAppData);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (Exception) { /* 测试清理 */ }
        try { Directory.Delete(_outside, true); } catch (Exception) { /* 测试清理 */ }
        try { Directory.Delete(_localAppData, true); } catch (Exception) { /* 测试清理 */ }
    }

    [Fact]
    public void LaunchArguments_Do_Not_Allow_Wildcard_Remote_Origins()
    {
        var profile = BrowserCdp.ResolveProfileDir(_root, Path.Combine(_root, "localappdata"));
        var args = BrowserCdp.BuildLaunchArguments(profile, 9222);

        Assert.DoesNotContain(args, a => a.Contains("--remote-allow-origins", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(args, a => a == "*");
        Assert.Contains("--remote-debugging-port=9222", args);
        Assert.Contains("--user-data-dir=" + profile, args);
    }

    [Fact]
    public void ProfileDir_Lives_Under_LocalAppData_Not_In_Workspace()
    {
        var profile = BrowserCdp.ResolveProfileDir(_root, _localAppData);

        Assert.StartsWith(Path.GetFullPath(Path.Combine(_localAppData, "Coax", "browser-profile")) + Path.DirectorySeparatorChar,
            Path.GetFullPath(profile), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Path.GetFullPath(_root) + Path.DirectorySeparatorChar,
            Path.GetFullPath(profile) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

        var key = BrowserCdp.WorkspaceKey(_root);
        Assert.Matches("^[0-9a-f]{16}$", key);
        Assert.Equal(key, BrowserCdp.WorkspaceKey(_root + Path.DirectorySeparatorChar));
        Assert.NotEqual(key, BrowserCdp.WorkspaceKey(_outside));
        Assert.Equal(profile, BrowserCdp.ResolveProfileDir(_root, _localAppData));
    }

    [Fact]
    public void ResolveOutPath_Default_Is_Under_Profile_Shots()
    {
        var cdp = new BrowserCdp(_root);
        var path = cdp.ResolveOutPath(null);
        Assert.Equal(Path.GetFullPath(Path.Combine(cdp.ProfileDir, "shots")),
            Path.GetDirectoryName(Path.GetFullPath(path)));
        Assert.StartsWith("shot-", Path.GetFileName(path));
        Assert.EndsWith(".png", path);
    }

    [Fact]
    public void ScreenshotResult_DefaultPath_Carries_Note_And_ExplicitPath_DoesNot()
    {
        var cdp = new BrowserCdp(_root);
        var defaultPath = cdp.ResolveOutPath(null);
        var result = BrowserCdp.BuildScreenshotResult(defaultPath, 123, 10, 20, usedDefaultPath: true);
        Assert.Equal(defaultPath, result["path"]!.GetValue<string>());
        Assert.Equal(BrowserCdp.DefaultScreenshotNote, result["note"]!.GetValue<string>());
        Assert.Contains("view_image", result["note"]!.GetValue<string>());
        Assert.Equal(123, result["bytes"]!.GetValue<int>());

        var explicitResult = BrowserCdp.BuildScreenshotResult(
            cdp.ResolveOutPath("shots/x.png"), 1, 1, 1, usedDefaultPath: false);
        Assert.Null(explicitResult["note"]);
    }

    [Fact]
    public void ResolveOutPath_Accepts_Inside_And_Rejects_Escapes()
    {
        var cdp = new BrowserCdp(_root);
        var relative = cdp.ResolveOutPath("shots/a.png");
        Assert.Equal(Path.Combine(Path.GetFullPath(_root), "shots", "a.png"), relative);

        var absoluteInside = Path.Combine(_root, "shots", "b.png");
        Assert.Equal(Path.GetFullPath(absoluteInside), cdp.ResolveOutPath(absoluteInside));

        var outside = Path.Combine(_outside, "evil.png");
        var ex1 = Assert.Throws<AcpException>(() => cdp.ResolveOutPath(outside));
        Assert.Equal("PATH_OUTSIDE_WORKSPACE", ex1.Code);
        Assert.Contains("path rejected", ex1.Message);

        var ex2 = Assert.Throws<AcpException>(() => cdp.ResolveOutPath(Path.Combine("..", "evil.png")));
        Assert.Equal("PATH_OUTSIDE_WORKSPACE", ex2.Code);
    }

    [Fact]
    public void ResolveOutPath_Rejects_Junction_Escaping_Workspace()
    {
        if (!OperatingSystem.IsWindows()) return; // 非 Windows 无 mklink / junction，平台跳过
        var link = Path.Combine(_root, "escape");
        var (ok, reason) = TryCreateJunction(link, _outside);
        Assert.True(ok, reason);

        var cdp = new BrowserCdp(_root);
        var ex = Assert.Throws<AcpException>(() => cdp.ResolveOutPath(Path.Combine("escape", "shot.png")));
        Assert.Equal("PATH_OUTSIDE_WORKSPACE", ex.Code);
    }

    [Fact]
    public void CanAppendFrame_Rejects_Frame_Growth_Past_Limit()
    {
        Assert.True(BrowserCdp.CanAppendFrame(0, 10, 10));
        Assert.False(BrowserCdp.CanAppendFrame(10, 1, 10));
        Assert.True(BrowserCdp.CanAppendFrame(9, 1, 10));
        Assert.False(BrowserCdp.CanAppendFrame(-1, 1, 10));
        Assert.False(BrowserCdp.CanAppendFrame(0, -1, 10));
    }

    [Fact]
    public async Task DrainAsync_Is_Bounded_And_Reports_Truncation_Once()
    {
        var count = BrowserCdp.MaxDrainChars + 1234;
        var reader = new StringReader(new string('x', count));
        var notices = new List<string>();
        var total = await BrowserCdp.DrainAsync(reader, m => notices.Add(m));

        Assert.Equal(count, total);
        Assert.Single(notices);
        Assert.Contains("丢弃", notices[0]);
    }

    private static (bool Ok, string Reason) TryCreateJunction(string link, string target)
    {
        try
        {
            var psi = new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{link}\" \"{target}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var process = Process.Start(psi);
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
