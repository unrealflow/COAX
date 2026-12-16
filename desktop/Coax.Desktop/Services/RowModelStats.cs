namespace Coax.Desktop.Services;

/// <summary>
/// 行模型观测（M8）：UI 线程按分钟把各工作区的会话 / 行 / 字符 / 台账计数写进缓存，
/// 后台的 <see cref="MemoryLog"/> 只读这份缓存，不跨线程枚举 ObservableCollection。
/// 只做计数，不改任何容量策略。
/// </summary>
public static class RowModelStats
{
    /// <summary>一次采样的汇总；<c>Chars</c> / <c>ToolChars</c> 是字符数，<c>LedgerBytes</c> 是估算字节。</summary>
    public readonly record struct Snapshot(
        int Sessions, int Rows, long Chars, long ToolChars, long LedgerBytes, int Realized,
        int ToolRows = 0, int ThoughtRows = 0, int BatchRows = 0, int OtherRows = 0,
        int BackgroundSessions = 0, int BackgroundRows = 0,
        int Terms = 0, int TermLines = 0,
        long PendingRows = 0, long PendingBytes = 0, long SpillBytes = 0, int Spilling = 0,
        long Stalls = 0, long PendingAgeMs = 0, long DiffChars = 0, long TermChars = 0,
        long Applied = 0, long Enqueued = 0,
        long AppliedBytes = 0, long TextUpdates = 0, long ToolUpdates = 0,
        long MetaUpdates = 0, long CompactUpdates = 0,
        long UiAllocBytes = 0,
        long MdRebuilds = 0, long MdAllocBytes = 0, long RowRealizes = 0, long RowRealizeBytes = 0);

    private static readonly object Gate = new();
    private static Snapshot _current;

    public static void Update(Snapshot snapshot)
    {
        lock (Gate) _current = snapshot;
    }

    public static Snapshot Read()
    {
        lock (Gate) return _current;
    }
}
