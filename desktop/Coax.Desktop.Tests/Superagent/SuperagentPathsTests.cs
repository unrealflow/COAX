using System;
using System.IO;
using Coax.Desktop.Services.Superagent;
using Xunit;

namespace Coax.Desktop.Tests.Superagent;

/// <summary>
/// <see cref="SuperagentPaths.TryResolveReadable"/>：相对路径按工作区根解析，绝对路径与 <c>..</c> 不受限；
/// <see cref="SuperagentPaths.DisplayPath"/>：工作区内相对、工作区外绝对。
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
        Assert.True(SuperagentPaths.TryResolveReadable(_root, null, out var dot, out var error), error);
        Assert.Equal(Path.GetFullPath(_root).TrimEnd(Path.DirectorySeparatorChar), dot);

        Assert.True(SuperagentPaths.TryResolveReadable(_root, "sub/a.txt", out var file, out error), error);
        Assert.Equal(Path.Combine(Path.GetFullPath(_root), "sub", "a.txt"), file);

        Assert.True(SuperagentPaths.TryResolveReadable(_root, "sub", out var dir, out error), error);
        Assert.Equal(Path.Combine(Path.GetFullPath(_root), "sub"), dir);
    }

    [Fact]
    public void Reads_Absolute_Paths_Outside_Root()
    {
        var absolute = Path.Combine(_outside, "secret.txt");
        Assert.True(SuperagentPaths.TryResolveReadable(_root, absolute, out var full, out var error), error);
        Assert.Equal(Path.GetFullPath(absolute), full);
    }

    [Fact]
    public void Reads_Parent_Traversal()
    {
        foreach (var relative in new[] { "../" + Path.GetFileName(_outside) + "/secret.txt", "..\\" +
                     Path.GetFileName(_outside) + "\\secret.txt" })
        {
            Assert.True(SuperagentPaths.TryResolveReadable(_root, relative, out var full, out var error), error);
            Assert.Equal(Path.GetFullPath(Path.Combine(_outside, "secret.txt")), full);
        }
    }

    [Fact]
    public void DisplayPath_Uses_Relative_Inside_And_Absolute_Outside()
    {
        Assert.Equal("sub/a.txt",
            SuperagentPaths.DisplayPath(_root, Path.Combine(_root, "sub", "a.txt")));
        Assert.Equal(Path.GetFullPath(Path.Combine(_outside, "secret.txt")),
            SuperagentPaths.DisplayPath(_root, Path.Combine(_outside, "secret.txt")));
    }
}
