using ChatACP.WorkerServer.Core.Acp;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

public sealed class SessionDiscoveryTests
{
    private static GrokDiskSession Session(string id, string? title, string? updatedAt, string? createdAt = null) =>
        new()
        {
            SessionId = id,
            Title = title,
            UpdatedAt = updatedAt,
            CreatedAt = createdAt ?? updatedAt,
        };

    [Fact]
    public void MergesSameSessionAcrossRootsKeepingNewest()
    {
        var merged = SessionDiscovery.Merge(new[]
        {
            Session("a", "old", "2026-12-01T00:00:00Z"),
            Session("a", "new", "2026-12-09T00:00:00Z"),
            Session("b", "b", "2026-12-05T00:00:00Z"),
        });

        Assert.Equal(2, merged.Count);
        Assert.Equal("new", merged[0].Title);
        Assert.Equal("2026-12-09T00:00:00Z", merged[0].UpdatedAt);
        Assert.Equal("b", merged[1].SessionId);
    }

    [Fact]
    public void KeepsNewestOrderAndDropsEmptyIds()
    {
        var merged = SessionDiscovery.Merge(new[]
        {
            Session("", "empty", "2026-12-10T00:00:00Z"),
            Session("a", "a", "2026-12-01T00:00:00Z"),
            Session("b", "b", "2026-12-03T00:00:00Z"),
        });

        Assert.Equal(new[] { "b", "a" }, merged.Select(s => s.SessionId).ToArray());
    }

    [Fact]
    public void KeepsReadableTitleWhenNewerCopyHasNone()
    {
        var merged = SessionDiscovery.Merge(new[]
        {
            Session("a", "旧标题", "2026-12-01T00:00:00Z"),
            Session("a", null, "2026-12-09T00:00:00Z"),
        });

        Assert.Single(merged);
        Assert.Equal("旧标题", merged[0].Title);
        Assert.Equal("2026-12-09T00:00:00Z", merged[0].UpdatedAt);
    }

    [Fact]
    public void HomeCandidatesAreDistinct()
    {
        var homes = SessionDiscovery.HomeCandidates();
        Assert.Equal(homes.Count, homes.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void HomeCandidatesIncludeIsolatedOverride()
    {
        var home = Path.Combine(Path.GetTempPath(), "coax-discovery-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(home, ".grok", "sessions"));
        var previous = GrokSessionDisk.HomeOverride;
        try
        {
            GrokSessionDisk.HomeOverride = home;
            Assert.Contains(Path.GetFullPath(home), SessionDiscovery.HomeCandidates());
        }
        finally
        {
            GrokSessionDisk.HomeOverride = previous;
            try { Directory.Delete(home, recursive: true); } catch (Exception) { /* 测试清理 */ }
        }
    }
}
