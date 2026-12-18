using System;
using System.Diagnostics;
using System.IO;
using ChatACP.WorkerServer.Core.Workers;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// B1-2（S-05）：WorkspacePolicy 统一路径策略——绝对 / 相对、requireExists / rejectParentSegments、
/// junction / 符号链接逃逸 fail-closed。
/// </summary>
public sealed class WorkspacePolicyTests : IDisposable
{
    private readonly string _root;
    private readonly string _outside;

    public WorkspacePolicyTests()
    {
        var id = Guid.NewGuid().ToString("N");
        _root = Path.Combine(Path.GetTempPath(), "coax-ws-policy-" + id);
        _outside = Path.Combine(Path.GetTempPath(), "coax-ws-policy-out-" + id);
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_outside);
        File.WriteAllText(Path.Combine(_outside, "secret.txt"), "secret");
        Directory.CreateDirectory(Path.Combine(_root, "sub"));
        File.WriteAllText(Path.Combine(_root, "sub", "a.txt"), "A");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (Exception) { /* 测试清理 */ }
        try { Directory.Delete(_outside, true); } catch (Exception) { /* 测试清理 */ }
    }

    [Fact]
    public void Accepts_Relative_And_Absolute_Inside_When_Allowed()
    {
        Assert.True(WorkspacePolicy.TryResolveInWorkspace(_root, null, allowAbsolute: true,
            requireExists: false, out var dot, out var error), error);
        Assert.Equal(Path.GetFullPath(_root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), dot);

        Assert.True(WorkspacePolicy.TryResolveInWorkspace(_root, "sub/a.txt", allowAbsolute: true,
            requireExists: false, out var rel, out error), error);
        Assert.Equal(Path.Combine(Path.GetFullPath(_root), "sub", "a.txt"), rel);

        var absoluteInside = Path.Combine(_root, "sub", "a.txt");
        Assert.True(WorkspacePolicy.TryResolveInWorkspace(_root, absoluteInside, allowAbsolute: true,
            requireExists: false, out var abs, out error), error);
        Assert.Equal(Path.GetFullPath(absoluteInside), abs);
    }

    [Theory]
    [InlineData("../secret.txt")]
    [InlineData("sub/../../secret.txt")]
    [InlineData("..\\secret.txt")]
    public void Rejects_Relative_Traversal(string relative)
    {
        Assert.False(WorkspacePolicy.TryResolveInWorkspace(_root, relative, allowAbsolute: true,
            requireExists: false, out _, out var error));
        Assert.Contains("越出", error);
    }

    [Fact]
    public void Rejects_Absolute_Outside()
    {
        var absolute = Path.Combine(_outside, "secret.txt");
        Assert.False(WorkspacePolicy.TryResolveInWorkspace(_root, absolute, allowAbsolute: true,
            requireExists: false, out _, out var error));
        Assert.Contains("越出", error);
    }

    [Fact]
    public void Rejects_Absolute_And_ParentSegments_When_Disallowed()
    {
        var absoluteInside = Path.Combine(_root, "sub", "a.txt");
        Assert.False(WorkspacePolicy.TryResolveInWorkspace(_root, absoluteInside, allowAbsolute: false,
            requireExists: false, out _, out var absoluteError));
        Assert.Contains("相对路径", absoluteError);

        Assert.False(WorkspacePolicy.TryResolveInWorkspace(_root, "sub/../sub/a.txt", allowAbsolute: false,
            requireExists: false, rejectParentSegments: true, out _, out var parentError));
        Assert.Contains("..", parentError);
    }

    [Fact]
    public void RequireExists_Rejects_Missing_Directory_But_Allows_Create_Target()
    {
        Assert.True(WorkspacePolicy.TryResolveInWorkspace(_root, "created/deep", allowAbsolute: true,
            requireExists: false, out var target, out var error), error);
        Assert.EndsWith(Path.Combine("created", "deep"), target);

        Assert.False(WorkspacePolicy.TryResolveInWorkspace(_root, "created/deep", allowAbsolute: true,
            requireExists: true, out _, out var missingError));
        Assert.Contains("不存在", missingError);
        Assert.True(WorkspacePolicy.TryResolveInWorkspace(_root, "sub", allowAbsolute: true,
            requireExists: true, out _, out _));
    }

    [Fact]
    public void Rejects_NonExistent_Root()
    {
        var missing = Path.Combine(_root, "missing-root");
        Assert.False(WorkspacePolicy.TryResolveInWorkspace(missing, "a.txt", allowAbsolute: true,
            requireExists: false, out _, out var error));
        Assert.Contains("不存在", error);
    }

    [Fact]
    public void Junction_To_Outside_Is_Rejected_And_Inside_Link_Is_Allowed()
    {
        if (!OperatingSystem.IsWindows()) return;
        var escape = Path.Combine(_root, "escape-link");
        var (ok, reason) = TryCreateJunction(escape, _outside);
        Assert.True(ok, reason);

        Assert.False(WorkspacePolicy.TryResolveInWorkspace(_root, "escape-link/secret.txt", allowAbsolute: true,
            requireExists: false, out _, out var escapeError));
        Assert.Contains("符号链接", escapeError);

        // create_directory 目标父级是逃逸 junction 也整体拒绝。
        Assert.False(WorkspacePolicy.TryResolveInWorkspace(_root, "escape-link/newdir", allowAbsolute: true,
            requireExists: false, out _, out var createError));
        Assert.Contains("符号链接", createError);

        var inside = Path.Combine(_root, "inside-link");
        var (insideOk, insideReason) = TryCreateJunction(inside, Path.Combine(_root, "sub"));
        Assert.True(insideOk, insideReason);
        Assert.True(WorkspacePolicy.TryResolveInWorkspace(_root, "inside-link/a.txt", allowAbsolute: true,
            requireExists: false, out _, out var insideError), insideError);
        var realRoot = WorkspacePolicy.RealRoot(_root);
        Assert.NotNull(realRoot);
        Assert.True(WorkspacePolicy.IsEntryInside(_root, realRoot!, Path.Combine(inside, "a.txt")));
        Assert.False(WorkspacePolicy.IsEntryInside(_root, realRoot!, Path.Combine(escape, "secret.txt")));
    }

    private static (bool Ok, string Reason) TryCreateJunction(string link, string target)
    {
        try
        {
            var start = new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{link}\" \"{target}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var process = Process.Start(start);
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
