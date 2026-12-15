using System;
using System.Diagnostics;
using System.IO;
using Coax.Desktop.Services.Superagent;
using Xunit;

namespace Coax.Desktop.Tests.Superagent;

/// <summary>
/// <see cref="SuperagentPaths.TryResolve"/>：目录解析、绝对路径 / <c>..</c> 拒绝与符号链接逃逸。
/// </summary>
public sealed class SuperagentPathsTests : IDisposable
{
    private readonly string _root;
    private readonly string _outside;

    public SuperagentPathsTests()
    {
        var id = Guid.NewGuid().ToString("N");
        _root = Path.Combine(Path.GetTempPath(), "coax-superagent-paths-" + id);
        _outside = Path.Combine(Path.GetTempPath(), "coax-superagent-outside-" + id);
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_outside);
        File.WriteAllText(Path.Combine(_outside, "secret.txt"), "secret");
        Directory.CreateDirectory(Path.Combine(_root, "sub"));
        File.WriteAllText(Path.Combine(_root, "sub", "a.txt"), "A");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (Exception) { }
        try { Directory.Delete(_outside, true); } catch (Exception) { }
    }

    [Fact]
    public void Resolves_Relative_Paths_Inside_Root()
    {
        Assert.True(SuperagentPaths.TryResolve(_root, null, out var dot, out var error), error);
        Assert.Equal(Path.GetFullPath(_root).TrimEnd(Path.DirectorySeparatorChar), dot);

        Assert.True(SuperagentPaths.TryResolve(_root, "sub/a.txt", out var file, out error), error);
        Assert.Equal(Path.Combine(Path.GetFullPath(_root), "sub", "a.txt"), file);

        Assert.True(SuperagentPaths.TryResolve(_root, "sub", out var dir, out error), error);
        Assert.Equal(Path.Combine(Path.GetFullPath(_root), "sub"), dir);
    }

    [Theory]
    [InlineData("../secret.txt")]
    [InlineData("sub/../../secret.txt")]
    [InlineData("..\\secret.txt")]
    public void Rejects_Parent_Traversal(string relative)
    {
        Assert.False(SuperagentPaths.TryResolve(_root, relative, out _, out var error));
        Assert.Contains("..", error);
    }

    [Fact]
    public void Rejects_Absolute_Paths()
    {
        var absolute = Path.Combine(_outside, "secret.txt");
        Assert.False(SuperagentPaths.TryResolve(_root, absolute, out _, out var error));
        Assert.Contains("相对路径", error);
    }

    [Fact]
    public void Rejects_NonExistent_Root()
    {
        var missing = Path.Combine(_root, "missing-root");
        Assert.False(SuperagentPaths.TryResolve(missing, "a.txt", out _, out var error));
        Assert.Contains("不存在", error);
    }

    [Fact]
    public void Symlink_Escape_Is_Rejected_When_Links_Are_Available()
    {
        var link = Path.Combine(_root, "escape");
        if (!TryCreateDirectoryLink(link, _outside))
        {
            // 当前账户 / 卷不允许建链接：跳过链接断言，词法边界已由其余用例覆盖。
            return;
        }

        Assert.False(SuperagentPaths.TryResolve(_root, "escape/secret.txt", out _, out var escapeError));
        Assert.Contains("符号链接", escapeError);

        // 指向工作区内部的链接仍然放行。
        var inside = Path.Combine(_root, "inside-link");
        if (TryCreateDirectoryLink(inside, Path.Combine(_root, "sub")))
            Assert.True(SuperagentPaths.TryResolve(_root, "inside-link/a.txt", out _, out var insideError),
                insideError);
    }

    private static bool TryCreateDirectoryLink(string link, string target)
    {
        try
        {
            Directory.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception)
        {
            // Windows 未开开发者模式时退回到 junction（无需管理员）。
        }

        try
        {
            var start = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var process = Process.Start(start);
            if (process is null) return false;
            process.WaitForExit(5000);
            return Directory.Exists(link);
        }
        catch (Exception)
        {
            return false;
        }
    }
}
