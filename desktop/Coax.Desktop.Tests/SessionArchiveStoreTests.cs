using System;
using System.IO;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>SessionArchiveStore：按工作区分桶的归档清单（读 / 写 / 容错）。</summary>
public sealed class SessionArchiveStoreTests
{
    private static string TempHome()
    {
        var home = Path.Combine(Path.GetTempPath(), "coax-archive-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(home);
        return home;
    }

    private static void Cleanup(string home)
    {
        try { Directory.Delete(home, recursive: true); } catch (Exception) { /* 临时目录，失败无所谓 */ }
    }

    [Fact]
    public void Add_ThenLoad_RoundTrips()
    {
        var home = TempHome();
        try
        {
            Assert.Equal(2, SessionArchiveStore.Add(home, @"C:\ws-a", new[] { "s1", "s2" }));
            var loaded = SessionArchiveStore.Load(home, @"C:\ws-a");
            Assert.Equal(new[] { "s1", "s2" }, loaded.OrderBy(id => id).ToArray());
        }
        finally { Cleanup(home); }
    }

    [Fact]
    public void Buckets_AreIsolatedPerWorkspace()
    {
        var home = TempHome();
        try
        {
            SessionArchiveStore.Add(home, @"C:\ws-a", ["a1"]);
            SessionArchiveStore.Add(home, @"C:\ws-b", ["b1"]);

            Assert.Equal(new[] { "a1" }, SessionArchiveStore.Load(home, @"C:\ws-a").ToArray());
            Assert.Equal(new[] { "b1" }, SessionArchiveStore.Load(home, @"C:\ws-b").ToArray());
        }
        finally { Cleanup(home); }
    }

    [Fact]
    public void Add_IsIdempotent()
    {
        var home = TempHome();
        try
        {
            Assert.Equal(1, SessionArchiveStore.Add(home, "ws", ["s1"]));
            Assert.Equal(0, SessionArchiveStore.Add(home, "ws", ["s1"]));
            Assert.Equal(0, SessionArchiveStore.Add(home, "ws", new[] { "", " " }));
        }
        finally { Cleanup(home); }
    }

    [Fact]
    public void Remove_TakesSessionOutOfArchive()
    {
        var home = TempHome();
        try
        {
            SessionArchiveStore.Add(home, "ws", ["s1", "s2"]);
            Assert.True(SessionArchiveStore.Remove(home, "ws", "s1"));
            Assert.False(SessionArchiveStore.Remove(home, "ws", "s1"));
            Assert.Equal(new[] { "s2" }, SessionArchiveStore.Load(home, "ws").ToArray());
        }
        finally { Cleanup(home); }
    }

    [Fact]
    public void Save_ReplacesBucketWholesale()
    {
        var home = TempHome();
        try
        {
            SessionArchiveStore.Add(home, "ws", ["s1", "s2"]);
            SessionArchiveStore.Save(home, "ws", ["s3"]);
            Assert.Equal(new[] { "s3" }, SessionArchiveStore.Load(home, "ws").ToArray());
        }
        finally { Cleanup(home); }
    }

    [Fact]
    public void CorruptFileIsTreatedAsEmpty()
    {
        var home = TempHome();
        try
        {
            File.WriteAllText(Path.Combine(home, SessionArchiveStore.FileName), "{ not json");
            Assert.Empty(SessionArchiveStore.Load(home, "ws"));
            // 坏文件不影响后续写入：写回后仍是合法 JSON。
            Assert.Equal(1, SessionArchiveStore.Add(home, "ws", ["s1"]));
            Assert.Equal(new[] { "s1" }, SessionArchiveStore.Load(home, "ws").ToArray());
        }
        finally { Cleanup(home); }
    }
}
