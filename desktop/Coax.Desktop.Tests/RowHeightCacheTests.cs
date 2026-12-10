using System.Collections.Generic;
using Coax.Desktop.Controls;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>虚拟化逐行高度缓存（plan PF2）：未测量估值、实测回写、区间求和与陈旧条目修剪。</summary>
public sealed class RowHeightCacheTests
{
    [Fact]
    public void HeightOf_UsesEstimateUntilMeasured()
    {
        var cache = new RowHeightCache(item => item is "tall" ? 500 : 16);

        Assert.Equal(500, cache.HeightOf("tall"));
        Assert.Equal(16, cache.HeightOf("flat"));
        Assert.Equal(16, cache.HeightOf(null));

        cache.Record("tall", 27);
        Assert.Equal(27, cache.HeightOf("tall"));
        Assert.True(cache.TryGet("tall", out var measured));
        Assert.Equal(27, measured);
        Assert.True(cache.Contains("tall"));
        Assert.Equal(1, cache.Count);
    }

    [Fact]
    public void Sum_OnlyCountsRequestedRange()
    {
        var cache = new RowHeightCache(_ => 10);
        var items = new List<object?> { "a", "b", "c", "d" };
        cache.Record("b", 100);

        Assert.Equal(120, cache.Sum(items, 0, 3)); // 10 + 100 + 10
        Assert.Equal(100, cache.Sum(items, 1, 2));
        Assert.Equal(0, cache.Sum(items, 3, 3));
        // 越界区间按列表边界收口。
        Assert.Equal(130, cache.Sum(items, -5, 99));
    }

    [Fact]
    public void Remove_And_Clear_DropEntries()
    {
        var cache = new RowHeightCache(_ => 1);
        cache.Record("a", 5);
        cache.Record("b", 6);

        cache.Remove("a");
        Assert.False(cache.Contains("a"));
        Assert.True(cache.Contains("b"));

        cache.Clear();
        Assert.Equal(0, cache.Count);
    }

    [Fact]
    public void Prune_RemovesStaleEntriesOnlyAboveThreshold()
    {
        var cache = new RowHeightCache(_ => 1);
        foreach (var key in new[] { "a", "b", "c", "d" }) cache.Record(key, 2);

        // 默认阈值内不动：整表重建瞬间保留缓存，避免 extent 先塌再涨。
        cache.Prune(["a"]);
        Assert.Equal(4, cache.Count);

        cache.Prune(["a", "b"], threshold: 2);
        Assert.Equal(2, cache.Count);
        Assert.True(cache.Contains("a"));
        Assert.True(cache.Contains("b"));
        Assert.False(cache.Contains("c"));
    }
}
