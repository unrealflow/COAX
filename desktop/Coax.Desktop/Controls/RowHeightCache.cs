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
    private const int BlockSize = 64;

    private readonly Dictionary<object, double> _heights = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<object, int> _index = new(ReferenceEqualityComparer.Instance);
    private readonly Func<object?, double> _estimate;

    private IReadOnlyList<object?>? _items;
    private double[] _values = [];
    private double[] _blockSums = [];
    private double[] _blockPrefix = [0];
    private int _count;
    private object? _first;
    private object? _last;
    private bool _valid;
    private int _version;

    /// <param name="estimate">未测量行的高度估值函数（行对象 → 像素）。</param>
    public RowHeightCache(Func<object?, double> estimate) => _estimate = estimate;

    /// <summary>已测量行的条数（诊断读数）。</summary>
    public int Count => _heights.Count;

    /// <summary>缓存结构版本：高度、条目或列表形态变更时递增。</summary>
    public int Version => _version;

    /// <summary>最近一次 <see cref="Sum"/> / <see cref="FindAnchor"/> 扫描的条目数（分块边界内）。</summary>
    internal int LastScannedForTest { get; private set; }

    /// <summary>完整前缀表重建次数（诊断 / 单测计数缝）。</summary>
    internal int PrefixBuildsForTest { get; private set; }

    /// <summary><see cref="HeightOf"/> 调用次数（单测计数缝）。</summary>
    internal int HeightOfCallsForTest { get; private set; }

    public bool Contains(object item) => _heights.ContainsKey(item);

    public bool TryGet(object item, out double height) => _heights.TryGetValue(item, out height);

    /// <summary>行在主轴上的高度：已测量过就用真实值，否则用估值。</summary>
    public double HeightOf(object? item)
    {
        HeightOfCallsForTest++;
        if (item is not null && _heights.TryGetValue(item, out var height) && height > 0)
            return height;
        return _estimate(item);
    }

    /// <summary>测量后回写真实高度：跨实现窗口保留，滚动来回不再漂移。</summary>
    public void Record(object item, double height)
    {
        _version++;
        _heights[item] = height;
        if (!_valid || !_index.TryGetValue(item, out var index) || index < 0 || index >= _count) return;
        if (_items is null || !ReferenceEquals(_items[index], item)) return;
        var effective = height > 0 ? height : _estimate(item);
        var delta = effective - _values[index];
        if (Math.Abs(delta) <= double.Epsilon) return;
        _values[index] = effective;
        var block = index / BlockSize;
        _blockSums[block] += delta;
        // 当前块的累计值变了，_blockPrefix[block + 1] 自身也要重算，连同其后各块一起更新。
        RebuildBlockPrefixFrom(block);
    }

    public void Remove(object item)
    {
        if (_heights.Remove(item))
        {
            _version++;
            _valid = false;
        }
    }

    public void Clear()
    {
        _heights.Clear();
        _index.Clear();
        _items = null;
        _values = [];
        _blockSums = [];
        _blockPrefix = [0];
        _count = 0;
        _first = null;
        _last = null;
        _valid = false;
        _version++;
    }

    /// <summary>
    /// 列表发生非尾部追加的变更（或换数据源）后让前缀缓存失效。
    /// 尾部 AddRange 也算 appendAtEnd：EnsurePrefix 的 Extend 会按新下标补齐整段新增行。
    /// </summary>
    public void NoteCollectionChanged(bool appendAtEnd)
    {
        _version++;
        if (!appendAtEnd)
        {
            _valid = false;
            // 索引 / 列表 / 首尾同样强引用行对象：非追加变更后旧下标已失效，一并释放旧行引用。
            _index.Clear();
            _items = null;
            _first = null;
            _last = null;
        }
    }

    /// <summary><c>[from, toExclusive)</c> 区间的高度合计（未测量的行按估值）。</summary>
    public double Sum(IReadOnlyList<object?> items, int from, int toExclusive)
    {
        var start = Math.Max(0, from);
        var end = Math.Min(toExclusive, items.Count);
        if (start >= end) return 0;
        EnsurePrefix(items);
        var total = 0.0;
        var scanned = 0;
        var firstBlock = start / BlockSize;
        var lastBlock = (end - 1) / BlockSize;
        if (firstBlock == lastBlock)
        {
            for (var i = start; i < end; ++i)
            {
                total += _values[i];
                scanned++;
            }
        }
        else
        {
            var firstEnd = Math.Min(end, (firstBlock + 1) * BlockSize);
            for (var i = start; i < firstEnd; ++i)
            {
                total += _values[i];
                scanned++;
            }
            if (lastBlock > firstBlock + 1)
                total += _blockPrefix[lastBlock] - _blockPrefix[firstBlock + 1];
            var lastStart = lastBlock * BlockSize;
            for (var i = lastStart; i < end; ++i)
            {
                total += _values[i];
                scanned++;
            }
        }
        LastScannedForTest = scanned;
        return total;
    }

    /// <summary>
    /// 视口起点所在行：返回满足「该行之前累计高度 &gt; offset」的首个下标（上限为末行）与累计高度。
    /// 与逐行累加语义一致，块间前缀二分 + 块内线性扫描。
    /// </summary>
    public (int Index, double Position) FindAnchor(IReadOnlyList<object?> items, double offset)
    {
        var count = items.Count;
        if (count <= 0) return (0, 0);
        var limit = count - 1;
        if (limit <= 0)
        {
            LastScannedForTest = 0;
            return (0, 0);
        }
        EnsurePrefix(items);
        var fullBlocks = limit / BlockSize;
        var lo = 0;
        var hi = fullBlocks;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) >> 1;
            if (_blockPrefix[mid] <= offset) lo = mid;
            else hi = mid - 1;
        }
        var index = lo * BlockSize;
        var position = _blockPrefix[lo];
        var scanned = 0;
        while (index < limit)
        {
            scanned++;
            var next = position + _values[index];
            if (next > offset) break;
            position = next;
            index++;
        }
        LastScannedForTest = scanned;
        return (index, position);
    }

    /// <summary>
    /// 整表变更后剪掉已不在列表里的陈旧条目。只删离场键、保留复用行的实测高度，
    /// extent 不会先塌到默认估值；阈值只限制整表扫描的频率。
    /// </summary>
    public void Prune(IReadOnlyList<object?> liveItems, int threshold = 1024)
    {
        _version++;
        if (_heights.Count <= threshold) return;

        var live = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var item in liveItems)
            if (item is not null) live.Add(item);

        List<object>? stale = null;
        foreach (var key in _heights.Keys)
            if (!live.Contains(key)) (stale ??= []).Add(key);
        if (stale is null) return;
        foreach (var key in stale) _heights.Remove(key);
        _index.Clear();
        _valid = false;
    }

    private void EnsurePrefix(IReadOnlyList<object?> items)
    {
        var count = items.Count;
        if (_valid && _count == count && EndsMatch(items)) return;
        if (_valid && count > _count && EndsMatch(items, _count))
        {
            Extend(items);
            return;
        }
        Rebuild(items);
    }

    private bool EndsMatch(IReadOnlyList<object?> items, int? countOverride = null)
    {
        var count = countOverride ?? items.Count;
        if (count != items.Count && countOverride is null) return false;
        if (count == 0) return true;
        if (!ReferenceEquals(items[0], _first)) return false;
        return count == 1 || ReferenceEquals(items[count - 1], _last);
    }

    private void Rebuild(IReadOnlyList<object?> items)
    {
        PrefixBuildsForTest++;
        var count = items.Count;
        _items = items;
        _count = count;
        _first = count > 0 ? items[0] : null;
        _last = count > 0 ? items[count - 1] : null;
        _index.Clear();
        _values = new double[count];
        for (var i = 0; i < count; ++i)
        {
            var item = items[i];
            _values[i] = HeightOf(item);
            if (item is not null) _index[item] = i;
        }
        RebuildBlocks(count);
        _valid = true;
    }

    private void Extend(IReadOnlyList<object?> items)
    {
        var oldCount = _count;
        var count = items.Count;
        var newBlocks = (count + BlockSize - 1) / BlockSize;
        if (_values.Length < count) Array.Resize(ref _values, count);
        if (_blockSums.Length != newBlocks)
        {
            var oldSums = _blockSums;
            _blockSums = new double[newBlocks];
            Array.Copy(oldSums, _blockSums, Math.Min(oldSums.Length, newBlocks));
        }
        if (_blockPrefix.Length != newBlocks + 1)
        {
            var oldPrefix = _blockPrefix;
            _blockPrefix = new double[newBlocks + 1];
            Array.Copy(oldPrefix, _blockPrefix, Math.Min(oldPrefix.Length, newBlocks + 1));
        }
        for (var i = oldCount; i < count; ++i)
        {
            var item = items[i];
            var value = HeightOf(item);
            _values[i] = value;
            if (item is not null) _index[item] = i;
            _blockSums[i / BlockSize] += value;
        }
        _items = items;
        _count = count;
        if (oldCount == 0) _first = count > 0 ? items[0] : null;
        _last = count > 0 ? items[count - 1] : null;
        // 只重算尾块与其后的块前缀：尾部追加时已确认的前缀继续复用。
        var firstChanged = oldCount / BlockSize;
        for (var b = firstChanged; b < newBlocks; b++)
            _blockPrefix[b + 1] = _blockPrefix[b] + _blockSums[b];
        _valid = true;
    }

    private void RebuildBlocks(int count)
    {
        var blocks = (count + BlockSize - 1) / BlockSize;
        if (_blockSums.Length != blocks) _blockSums = new double[blocks];
        Array.Clear(_blockSums);
        for (var i = 0; i < count; ++i)
            _blockSums[i / BlockSize] += _values[i];
        _blockPrefix = new double[blocks + 1];
        for (var b = 0; b < blocks; ++b)
            _blockPrefix[b + 1] = _blockPrefix[b] + _blockSums[b];
    }

    private void RebuildBlockPrefixFrom(int blockIndex)
    {
        for (var b = blockIndex; b < _blockSums.Length; ++b)
            _blockPrefix[b + 1] = _blockPrefix[b] + _blockSums[b];
    }
}
