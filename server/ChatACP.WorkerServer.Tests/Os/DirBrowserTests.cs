using ChatACP.WorkerServer.Core;
using Xunit;

namespace ChatACP.WorkerServer.Tests.Os;

public class DirBrowserTests
{
    [Fact]
    public void List_TempDirectory_ReturnsSubdirsSorted()
    {
        var root = Path.Combine(Path.GetTempPath(), "coax-dirbrowser-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "beta"));
        Directory.CreateDirectory(Path.Combine(root, "Alpha"));
        File.WriteAllText(Path.Combine(root, "skip.txt"), "x");
        try
        {
            var listing = DirBrowser.List(root);
            Assert.False(listing.IsRoots);
            Assert.Equal(Path.GetFullPath(root), listing.Path);
            Assert.Equal(2, listing.Entries.Count);
            Assert.Equal("Alpha", listing.Entries[0].Name);
            Assert.Equal("beta", listing.Entries[1].Name);
            Assert.True(listing.Entries.All(e => e.IsDir));
            Assert.Equal(Directory.GetParent(root)?.FullName, listing.Parent);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public void List_MissingDirectory_ThrowsNotFound()
    {
        var missing = Path.Combine(Path.GetTempPath(), "coax-missing-" + Guid.NewGuid().ToString("N"));
        var ex = Assert.Throws<WorkerServerException>(() => DirBrowser.List(missing));
        Assert.Equal(ErrorCodes.NotFound, ex.Code);
    }

    [Fact]
    public void List_EmptyPath_ReturnsRoots()
    {
        var listing = DirBrowser.List(null);
        Assert.NotEmpty(listing.Entries);
        Assert.True(listing.Entries.All(e => e.IsDir));
        if (OperatingSystem.IsWindows())
        {
            Assert.True(listing.IsRoots);
            Assert.Equal("", listing.Path);
            Assert.Null(listing.Parent);
            Assert.Contains(listing.Entries, e => e.Path.StartsWith("C:", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void ShouldHide_SystemFolders()
    {
        Assert.True(DirBrowser.ShouldHide("$Recycle.Bin"));
        Assert.True(DirBrowser.ShouldHide("$RECYCLE.BIN"));
        Assert.True(DirBrowser.ShouldHide("System Volume Information"));
        Assert.False(DirBrowser.ShouldHide(".git"));
        Assert.False(DirBrowser.ShouldHide("src"));
    }

    [Fact]
    public void Normalize_DriveLetterGetsSlash()
    {
        if (!OperatingSystem.IsWindows()) return;
        var n = DirBrowser.Normalize("C:");
        Assert.StartsWith(@"C:\", n, StringComparison.OrdinalIgnoreCase);
    }
}
