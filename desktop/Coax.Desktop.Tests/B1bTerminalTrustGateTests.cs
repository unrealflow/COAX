using System;
using System.Diagnostics;
using System.IO;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// B1-5 / S-14：TerminalTrustGate fail-closed（根 / 候选无法解析均判不可信）、
/// CreateProcessW 规则参数拆分、env 值整体作为候选路径，以及 WorkspacePolicy 链接校验。
/// </summary>
public sealed class B1bTerminalTrustGateTests : IDisposable
{
    private readonly string _root;
    private readonly string _outside;

    public B1bTerminalTrustGateTests()
    {
        var id = Guid.NewGuid().ToString("N");
        _root = Path.Combine(Path.GetTempPath(), "coax-trust-ws-" + id);
        _outside = Path.Combine(Path.GetTempPath(), "coax-trust-out-" + id);
        Directory.CreateDirectory(Path.Combine(_root, "dir with space"));
        Directory.CreateDirectory(_outside);
        File.WriteAllText(Path.Combine(_root, "dir with space", "run.ps1"), "echo hi");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (Exception) { /* 测试清理 */ }
        try { Directory.Delete(_outside, true); } catch (Exception) { /* 测试清理 */ }
    }

    private static TerminalProfileConfig Profile(string path, string args = "", string? env = null) =>
        new("test", "Test", path, args, "config", Env: env);

    [Fact]
    public void ParseCommandLineArgs_Follows_CreateProcessW_Quoting_And_Backslash_Rules()
    {
        var parsed = TerminalTrustGate.ParseCommandLineArgs(
            "-NoLogo -File \"C:\\Program Files\\My App\\run.ps1\" \"a \\\"b\\\" c\" tail\\\\");
        Assert.Equal(["-NoLogo", "-File", @"C:\Program Files\My App\run.ps1", "a \"b\" c", @"tail\\"], parsed);

        Assert.Empty(TerminalTrustGate.ParseCommandLineArgs("   "));
        Assert.Equal(["a b", "c"], TerminalTrustGate.ParseCommandLineArgs("\"a b\" c"));
        Assert.Equal(["a\"b"], TerminalTrustGate.ParseCommandLineArgs("a\\\"b"));
    }

    [Fact]
    public void Quoted_Argument_With_Space_Inside_Workspace_Is_WorkspaceSourced()
    {
        var script = Path.Combine(_root, "dir with space", "run.ps1");
        var args = $"-NoLogo -File \"{script}\"";
        Assert.Contains(script, TerminalTrustGate.ParseCommandLineArgs(args));

        Assert.True(TerminalTrustGate.IsWorkspaceSourced(Profile("pwsh.exe", args), _root));
        Assert.True(TerminalTrustGate.IsWorkspaceSourced(Profile(script), _root));
    }

    [Fact]
    public void Outside_Paths_Are_Not_WorkspaceSourced()
    {
        var outsideArg = OperatingSystem.IsWindows()
            ? "-File \"D:\\Other Place\\sub\\x.ps1\""
            : "-File \"/opt/Other Place/sub/x.ps1\"";
        Assert.False(TerminalTrustGate.IsWorkspaceSourced(Profile("pwsh.exe", outsideArg), _root));
        Assert.False(TerminalTrustGate.IsWorkspaceSourced(Profile(Path.Combine(_outside, "tool.exe")), _root));
        Assert.False(TerminalTrustGate.IsWorkspaceSourced(
            Profile("pwsh.exe", env: "MY_SCRIPT=" + Path.Combine(_outside, "x.ps1")), _root));
    }

    [Fact]
    public void Env_Value_Is_Treated_As_Whole_Candidate_Path()
    {
        var inside = Path.Combine(_root, "dir with space", "run.ps1");
        Assert.True(TerminalTrustGate.IsWorkspaceSourced(
            Profile("pwsh.exe", env: "MY_SCRIPT=" + inside), _root));
        Assert.True(TerminalTrustGate.IsWorkspaceSourced(
            Profile("pwsh.exe", env: "A=1;MY_SCRIPT=\"" + inside + "\""), _root));
    }

    [Fact]
    public void Unparseable_Root_Or_Candidate_Fails_Closed()
    {
        var profile = Profile("pwsh.exe", "-File run.ps1");
        var badRoot = "bad\0root";

        Assert.True(TerminalTrustGate.IsWorkspaceSourced(profile, badRoot));
        var (filtered, notice) = TerminalTrustGate.Apply(profile, badRoot);
        Assert.Null(filtered);
        Assert.NotNull(notice);
        Assert.Contains("无法解析", notice);

        Assert.True(TerminalTrustGate.IsWorkspaceSourced(Profile(@"bad\0dir\evil.exe"), _root));
    }

    [Fact]
    public void Missing_Workspace_Root_Fails_Closed()
    {
        var missing = Path.Combine(Path.GetTempPath(), "coax-trust-missing-" + Guid.NewGuid().ToString("N"));
        var profile = Profile("pwsh.exe");
        Assert.True(TerminalTrustGate.IsWorkspaceSourced(profile, missing));
        var (filtered, notice) = TerminalTrustGate.Apply(profile, missing);
        Assert.Null(filtered);
        Assert.NotNull(notice);
    }

    [Fact]
    public void Junction_To_Outside_Is_WorkspaceSourced_And_Blocked_When_Untrusted()
    {
        if (!OperatingSystem.IsWindows()) return;
        var link = Path.Combine(_root, "escape-link");
        var (ok, reason) = TryCreateJunction(link, _outside);
        Assert.True(ok, reason);
        Assert.False(TerminalSettings.IsWorkspaceTrusted(_root));

        var profile = Profile(Path.Combine("escape-link", "tool.exe"));
        Assert.True(TerminalTrustGate.IsWorkspaceSourced(profile, _root));
        var (filtered, notice) = TerminalTrustGate.Apply(profile, _root);
        Assert.Null(filtered);
        Assert.NotNull(notice);
        Assert.Contains("受限模式", notice);
    }

    [Fact]
    public void Outside_Profile_Is_Kept_When_Workspace_Untrusted()
    {
        var profile = Profile(Path.Combine(_outside, "tool.exe"), "--flag");
        var (filtered, notice) = TerminalTrustGate.Apply(profile, _root);
        Assert.Same(profile, filtered);
        Assert.Null(notice);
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
