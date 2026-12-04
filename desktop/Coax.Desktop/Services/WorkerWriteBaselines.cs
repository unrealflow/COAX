using ChatACP.WorkerServer.Core.Workers;

namespace Coax.Desktop.Services;

/// <summary>
/// worker 写入前的宿主基线（对齐 ChatACP <c>workerService</c> 的 <c>slot.writeBaselines</c>）：
/// 同一路径只记第一次写入前的副本，diff 覆盖用户整个审阅窗口；条数与正文都有上限，
/// 超限丢弃最早的条目（不影响当前回合的写入）。
/// </summary>
public sealed class WorkerWriteBaselines
{
    /// <summary>每个 worker 记住的基线条数上限（ChatACP <c>MAX_WRITE_BASELINES</c>）。</summary>
    public const int MaxEntries = 16;

    /// <summary>超过这个字符数的基线不保留（ChatACP <c>MAX_WRITE_BASELINE_CHARS</c>）。</summary>
    public const int MaxChars = 4 * 1024 * 1024;

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly List<string> _order = [];

    /// <summary>一条写前副本：<see cref="Before"/> 为空串且 <see cref="ExistedBefore"/>=false 表示新文件。</summary>
    public sealed record Entry(string Before, bool ExistedBefore, string Path);

    /// <summary>记下这次写入前的磁盘内容；同一路径只保留第一次（第一次写入优先）。</summary>
    public void Remember(string absolutePath, string? before)
    {
        if (before is { Length: > MaxChars }) return;
        var key = FsSnapshotStore.NormalizePathKey(absolutePath);
        if (_entries.ContainsKey(key)) return;
        if (_order.Count >= MaxEntries)
        {
            _entries.Remove(_order[0]);
            _order.RemoveAt(0);
        }
        _entries[key] = new Entry(before ?? "", before is not null, absolutePath);
        _order.Add(key);
    }

    /// <summary>按绝对路径取写前副本（Windows 路径大小写与分隔符不敏感）。</summary>
    public Entry? Get(string path) =>
        _entries.TryGetValue(FsSnapshotStore.NormalizePathKey(path), out var hit) ? hit : null;

    public int Count => _entries.Count;

    public void Clear()
    {
        _entries.Clear();
        _order.Clear();
    }
}
