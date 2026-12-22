using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Runtime.CompilerServices;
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

    [Fact]
    public void Prune_Default_Threshold_Is_Lowered_To_1024()
    {
        var cache = new RowHeightCache(_ => 1);
        var live = new object?[] { new object() };
        for (var i = 0; i < 1024; i++) cache.Record(new object(), 2);
        cache.Record(live[0]!, 3);
        Assert.Equal(1025, cache.Count);

        cache.Prune(live);

        Assert.Equal(1, cache.Count);
        Assert.True(cache.Contains(live[0]!));
    }

    [Fact]
    public void Prune_Removes_Departed_Rows_And_Keeps_Reused_Extent()
    {
        var cache = new RowHeightCache(_ => 20);
        var keptA = new object();
        var keptB = new object();
        var stale = new object();
        cache.Record(keptA, 50);
        cache.Record(stale, 80);
        cache.Record(keptB, 30);
        var live = new List<object?> { keptA, keptB };

        cache.Prune(live, threshold: 0);

        Assert.False(cache.Contains(stale));
        Assert.True(cache.Contains(keptA));
        Assert.True(cache.Contains(keptB));
        // 复用行保留实测高度：extent = 50 + 30，不塌回估值 20 + 20。
        Assert.Equal(80, cache.Sum(live, 0, 2));
    }

    [Fact]
    public void Prune_Releases_Strong_Reference_To_Trimmed_Row()
    {
        var cache = new RowHeightCache(_ => 20);
        var live = new List<object?> { new object() };
        var weak = RecordTransientRow(cache);
        Assert.True(weak.IsAlive);

        cache.Prune(live, threshold: 0);
        for (var pass = 0; pass < 5 && weak.IsAlive; pass++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        Assert.False(weak.IsAlive);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference RecordTransientRow(RowHeightCache cache)
    {
        var row = new object();
        cache.Record(row, 42);
        return new WeakReference(row);
    }

    [Fact]
    public void NoteCollectionChanged_NonTail_ClearsIndexAndReleasesRowReference()
    {
        var cache = new RowHeightCache(_ => 20);
        var weak = BuildIndexedTransientRow(cache);
        Assert.True(weak.IsAlive);

        cache.NoteCollectionChanged(appendAtEnd: false);

        for (var pass = 0; pass < 5 && weak.IsAlive; pass++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        Assert.False(weak.IsAlive);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference BuildIndexedTransientRow(RowHeightCache cache)
    {
        var row = new object();
        var items = new MutableSingleItemList(row);
        cache.Sum(items, 0, 1);
        items.ClearSlot();
        return new WeakReference(row);
    }

    private sealed class MutableSingleItemList(object? item) : IReadOnlyList<object?>
    {
        private object? _item = item;

        public void ClearSlot() => _item = null;

        public object? this[int index] => index == 0 ? _item : throw new ArgumentOutOfRangeException(nameof(index));

        public int Count => 1;

        public IEnumerator<object?> GetEnumerator()
        {
            yield return _item;
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Fact]
    public void Panel_PruneHeightCache_UsesOldItems_ForMoveReplace_AndFallsBackOnResetOrBareRemove()
    {
        var panel = new TranscriptVirtualizingPanel();
        var a = new object();
        var b = new object();
        var c = new object();
        var stale = new object();
        panel.RecordHeightForTest(a, 10);
        panel.RecordHeightForTest(b, 20);
        panel.RecordHeightForTest(c, 30);
        panel.RecordHeightForTest(stale, 40);
        Assert.Equal(4, panel.HeightCacheCountForTest);

        // Move 不动高度缓存；Replace 按 OldItems 删键，不做整表 Prune。
        panel.PruneHeightCacheForTest([a, b, c, stale], NotifyCollectionChangedAction.Move, new object?[] { b });
        Assert.Equal(4, panel.HeightCacheCountForTest);
        panel.PruneHeightCacheForTest([a, c, stale, new object()], NotifyCollectionChangedAction.Replace, new object?[] { b });
        Assert.Equal(3, panel.HeightCacheCountForTest);
        Assert.False(panel.HasHeightForTest(b));
        Assert.True(panel.HasHeightForTest(stale));

        // Reset 回退整表 Prune：只保留当前 live 键。
        panel.PruneHeightCacheForTest([a, c], NotifyCollectionChangedAction.Reset, null);
        Assert.Equal(2, panel.HeightCacheCountForTest);
        Assert.True(panel.HasHeightForTest(a));
        Assert.True(panel.HasHeightForTest(c));

        // Remove 缺 OldItems 时同样回退整表 Prune。
        panel.RecordHeightForTest(stale, 40);
        Assert.Equal(3, panel.HeightCacheCountForTest);
        panel.PruneHeightCacheForTest([a, c], NotifyCollectionChangedAction.Remove, null);
        Assert.Equal(2, panel.HeightCacheCountForTest);
        Assert.False(panel.HasHeightForTest(stale));
    }
}
