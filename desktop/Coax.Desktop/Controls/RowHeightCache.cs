using System;
using System.Collections.Generic;

namespace Coax.Desktop.Controls;

/// <summary>
/// 虚拟化面板的逐行高度缓存基元（plan PF2）：已测量行存真实高度，未测量行按估值函数计算。
/// 会话流、diff、轨迹等长列表共用同一份模型——extent、视口锚点与目标行定位都从已知位置
/// 累加，不再用「已实现行均值」外推：超高行（展开的工具输出 / 整页 diff）会让均值把
/// extent 放大几十倍，滚动条拖动落进幻影区。
/// </summary>
public sealed class RowHeightCache
{
    private readonly Dictionary<object, double> _heights = new(ReferenceEqualityComparer.Instance);
    private readonly Func<object?, double> _estimate;

    /// <param name="estimate">未测量行的高度估值函数（行对象 → 像素）。</param>
    public RowHeightCache(Func<object?, double> estimate) => _estimate = estimate;

    /// <summary>已测量行的条数（诊断读数）。</summary>
    public int Count => _heights.Count;

    public bool Contains(object item) => _heights.ContainsKey(item);

    public bool TryGet(object item, out double height) => _heights.TryGetValue(item, out height);

    /// <summary>行在主轴上的高度：已测量过就用真实值，否则用估值。</summary>
    public double HeightOf(object? item)
    {
        if (item is not null && _heights.TryGetValue(item, out var height) && height > 0)
            return height;
        return _estimate(item);
    }

    /// <summary>测量后回写真实高度：跨实现窗口保留，滚动来回不再漂移。</summary>
    public void Record(object item, double height) => _heights[item] = height;

    public void Remove(object item) => _heights.Remove(item);

    public void Clear() => _heights.Clear();

    /// <summary><c>[from, toExclusive)</c> 区间的高度合计（未测量的行按估值）。</summary>
    public double Sum(IReadOnlyList<object?> items, int from, int toExclusive)
    {
        var total = 0.0;
        var start = Math.Max(0, from);
        var end = Math.Min(toExclusive, items.Count);
        for (var i = start; i < end; ++i)
            total += HeightOf(items[i]);
        return total;
    }

    /// <summary>
    /// 整表重建后剪掉已不在列表里的陈旧条目。默认阈值内不动：会话流整体重建时行对象多数复用，
    /// 清空会让 extent 先塌到默认估值再涨回来，正是要消掉的跳变。
    /// </summary>
    public void Prune(IReadOnlyList<object?> liveItems, int threshold = 4096)
    {
        if (_heights.Count <= threshold) return;

        var live = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var item in liveItems)
            if (item is not null) live.Add(item);

        List<object>? stale = null;
        foreach (var key in _heights.Keys)
            if (!live.Contains(key)) (stale ??= []).Add(key);
        if (stale is null) return;
        foreach (var key in stale) _heights.Remove(key);
    }
}
