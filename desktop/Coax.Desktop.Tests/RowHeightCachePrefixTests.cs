using System;
using System.Collections.Generic;
using System.Linq;
using Coax.Desktop.Controls;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>U-14：RowHeightCache 分块前缀和、版本缓存与 10,000 行查询复杂度。</summary>
public sealed class RowHeightCachePrefixTests
{
    private sealed class RowItem(string id, int height)
    {
        public string Id { get; } = id;

        public int Height { get; } = height;
    }

    private static List<object?> MakeItems(int count, int seed = 0)
    {
        var items = new List<object?>(count);
        for (var i = 0; i < count; i++)
            items.Add(new RowItem($"r{i}", 10 + ((i * 37 + seed) % 97)));
        return items;
    }

    private static List<double> EffectiveHeights(
        IReadOnlyList<object?> items, RowHeightCache cache)
    {
        var result = new List<double>(items.Count);
        foreach (var item in items) result.Add(cache.HeightOf(item));
        return result;
    }

    private static double LinearSum(IReadOnlyList<double> heights, int from, int toExclusive)
    {
        var total = 0.0;
        for (var i = from; i < toExclusive; i++) total += heights[i];
        return total;
    }

    private static (int Index, double Position) LinearAnchor(IReadOnlyList<double> heights, double offset)
    {
        var position = 0.0;
        var index = 0;
        var limit = heights.Count - 1;
        while (index < limit)
        {
            var next = position + heights[index];
            if (next > offset) break;
            position = next;
            index++;
        }
        return (index, position);
    }

    [Fact]
    public void SumAndFindAnchor_10kRows_UseBlockPrefix_AfterWarmup()
    {
        var items = MakeItems(10_000);
        var cache = new RowHeightCache(item => ((RowItem)item!).Height);
        // 抽样回写实测高度，验证前缀和包含实测值。
        for (var i = 0; i < items.Count; i += 17)
            cache.Record(items[i]!, ((RowItem)items[i]!).Height + 1000);

        var total = cache.Sum(items, 0, items.Count);
        var heights = EffectiveHeights(items, cache);
        Assert.Equal(LinearSum(heights, 0, heights.Count), total, precision: 6);
        Assert.Equal(1, cache.PrefixBuildsForTest);

        var callsBefore = cache.HeightOfCallsForTest;
        var buildsBefore = cache.PrefixBuildsForTest;
        var totalAgain = cache.Sum(items, 0, items.Count);
        Assert.Equal(total, totalAgain, precision: 6);
        Assert.Equal(callsBefore, cache.HeightOfCallsForTest);
        Assert.Equal(buildsBefore, cache.PrefixBuildsForTest);
        Assert.InRange(cache.LastScannedForTest, 1, 128);

        var offsets = new List<double>
        {
            -10, 0, 1, heights[0], heights[0] + 1,
            LinearSum(heights, 0, 64), LinearSum(heights, 0, 128),
            LinearSum(heights, 0, 9990), LinearSum(heights, 0, 9999),
            LinearSum(heights, 0, 10_000), LinearSum(heights, 0, 10_000) + 500,
        };
        var callsBeforeAnchor = cache.HeightOfCallsForTest;
        foreach (var offset in offsets)
        {
            var actual = cache.FindAnchor(items, offset);
            var expected = LinearAnchor(heights, offset);
            Assert.Equal(expected.Index, actual.Index);
            Assert.Equal(expected.Position, actual.Position, precision: 6);
            Assert.Equal(callsBeforeAnchor, cache.HeightOfCallsForTest);
            Assert.InRange(cache.LastScannedForTest, 0, 64);
            Assert.Equal(buildsBefore, cache.PrefixBuildsForTest);
        }
    }

    [Fact]
    public void TailAppend_ExtendsPrefixWithoutFullRebuild_AndOtherChangesRebuild()
    {
        var items = MakeItems(1000);
        var cache = new RowHeightCache(item => ((RowItem)item!).Height);
        var before = cache.Sum(items, 0, items.Count);
        var builds = cache.PrefixBuildsForTest;
        Assert.Equal(1, builds);

        var extended = new List<object?>(items);
        for (var i = 0; i < 150; i++)
            extended.Add(new RowItem($"extra{i}", 20 + i % 40));
        cache.NoteCollectionChanged(appendAtEnd: true);

        var callsBefore = cache.HeightOfCallsForTest;
        var extendedSum = cache.Sum(extended, 0, extended.Count);
        Assert.Equal(builds, cache.PrefixBuildsForTest);
        Assert.Equal(callsBefore + 150, cache.HeightOfCallsForTest);
        var heights = EffectiveHeights(extended, cache);
        Assert.Equal(LinearSum(heights, 0, heights.Count), extendedSum, precision: 6);
        Assert.Equal(LinearSum(heights, 0, 1000), before, precision: 6);

        var anchorOffset = LinearSum(heights, 0, 1100) + 7;
        var actualAnchor = cache.FindAnchor(extended, anchorOffset);
        var expectedAnchor = LinearAnchor(heights, anchorOffset);
        Assert.Equal(expectedAnchor.Index, actualAnchor.Index);
        Assert.Equal(expectedAnchor.Position, actualAnchor.Position, precision: 6);

        cache.NoteCollectionChanged(appendAtEnd: false);
        var callsBeforeRebuild = cache.HeightOfCallsForTest;
        cache.Sum(extended, 0, extended.Count);
        Assert.Equal(builds + 1, cache.PrefixBuildsForTest);
        Assert.Equal(callsBeforeRebuild + extended.Count, cache.HeightOfCallsForTest);
    }

    [Fact]
    public void Record_Remove_Prune_Clear_UpdatePrefixAndVersion()
    {
        var items = new List<object?> { "a", "b", "c", "d" };
        var cache = new RowHeightCache(_ => 10);
        Assert.Equal(40, cache.Sum(items, 0, 4));
        Assert.Equal(1, cache.PrefixBuildsForTest);

        var version = cache.Version;
        cache.Record("b", 130);
        Assert.True(cache.Version > version);
        Assert.Equal(1, cache.PrefixBuildsForTest);
        Assert.Equal(160, cache.Sum(items, 0, 4));
        var heights = EffectiveHeights(items, cache);
        Assert.Equal(LinearAnchor(heights, 15), cache.FindAnchor(items, 15));

        // 非正值按估值兜底，与原 HeightOf 语义一致。
        cache.Record("b", 0);
        Assert.Equal(40, cache.Sum(items, 0, 4));

        version = cache.Version;
        cache.Prune(items, threshold: 0);
        Assert.True(cache.Version > version);

        cache.Record("b", 130);
        Assert.Equal(160, cache.Sum(items, 0, 4));
        version = cache.Version;
        cache.Remove("b");
        Assert.True(cache.Version > version);
        Assert.False(cache.Contains("b"));
        Assert.Equal(40, cache.Sum(items, 0, 4));

        cache.Record("c", 50);
        version = cache.Version;
        cache.Clear();
        Assert.True(cache.Version > version);
        Assert.Equal(0, cache.Count);
        Assert.Equal(10, cache.Sum(items, 0, 1));
    }

    [Fact]
    public void Record_InEarlierBlock_RepointsAnchorAndSpanningSums()
    {
        var items = MakeItems(200);
        var cache = new RowHeightCache(item => ((RowItem)item!).Height);
        Assert.Equal(LinearSum(EffectiveHeights(items, cache), 0, 200), cache.Sum(items, 0, 200), precision: 6);

        // 块 0 内的行改高：块前缀（_blockPrefix[1] 起）必须跟着重算，
        // 否则 FindAnchor 会把指针落在错误块 / 错误起点（fold scroll.up 见证行被摆到视口外）。
        cache.Record(items[5]!, 1500);
        var heights = EffectiveHeights(items, cache);
        Assert.Equal(LinearSum(heights, 0, heights.Count), cache.Sum(items, 0, items.Count), precision: 6);
        Assert.Equal(LinearSum(heights, 0, 192), cache.Sum(items, 0, 192), precision: 6);
        Assert.Equal(LinearSum(heights, 64, 150), cache.Sum(items, 64, 150), precision: 6);

        foreach (var offset in new[]
                 {
                     0, 1, 900, 1499, 1500, 1501,
                     LinearSum(heights, 0, 64), LinearSum(heights, 0, 128),
                     LinearSum(heights, 0, 199), LinearSum(heights, 0, 200) + 10,
                 })
        {
            var expected = LinearAnchor(heights, offset);
            var actual = cache.FindAnchor(items, offset);
            Assert.Equal(expected.Index, actual.Index);
            Assert.Equal(expected.Position, actual.Position, precision: 6);
        }
    }

    [Fact]
    public void Record_InMiddleBlock_UpdatesCrossBlockAnchorAfterTailAppend()
    {
        var items = MakeItems(300);
        var cache = new RowHeightCache(item => ((RowItem)item!).Height);
        cache.Sum(items, 0, items.Count);
        Assert.Equal(1, cache.PrefixBuildsForTest);

        // 中段块（块 1）改高后 Sum 的跨块捷径与 FindAnchor 的块内起点都要一致。
        cache.Record(items[70]!, 2400);
        var heights = EffectiveHeights(items, cache);
        Assert.Equal(LinearSum(heights, 0, 300), cache.Sum(items, 0, 300), precision: 6);
        Assert.Equal(LinearSum(heights, 30, 260), cache.Sum(items, 30, 260), precision: 6);
        var middleOffset = LinearSum(heights, 0, 120) + 3;
        var expected = LinearAnchor(heights, middleOffset);
        var actual = cache.FindAnchor(items, middleOffset);
        Assert.Equal(expected.Index, actual.Index);
        Assert.Equal(expected.Position, actual.Position, precision: 6);
    }

    [Fact]
    public void EmptyAndSingleItem_LimitsMatchLinearSemantics()
    {
        var cache = new RowHeightCache(_ => 25);
        Assert.Equal((0, 0.0), cache.FindAnchor(Array.Empty<object?>(), 100));
        var single = new List<object?> { "only" };
        Assert.Equal((0, 0.0), cache.FindAnchor(single, 0));
        Assert.Equal((0, 0.0), cache.FindAnchor(single, 1000));
        Assert.Equal(0.0, cache.Sum(single, 0, 0));
        Assert.Equal(25.0, cache.Sum(single, 0, 1));
    }
}
