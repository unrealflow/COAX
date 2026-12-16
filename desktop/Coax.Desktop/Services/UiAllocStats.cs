using System.Threading;

namespace Coax.Desktop.Services;

/// <summary>
/// UI 线程的分项分配计数（每小时内存日志用）：Markdown 重建与虚拟化面板实现行。
/// 只在量测点调用 <see cref="System.GC.GetAllocatedBytesForCurrentThread"/>，不改变任何渲染行为。
/// </summary>
internal static class UiAllocStats
{
    private static long _markdownCount;
    private static long _markdownBytes;
    private static long _realizeCount;
    private static long _realizeBytes;

    public static void NoteMarkdown(long bytes)
    {
        Interlocked.Increment(ref _markdownCount);
        if (bytes > 0) Interlocked.Add(ref _markdownBytes, bytes);
    }

    public static void NoteRealize(long bytes)
    {
        Interlocked.Increment(ref _realizeCount);
        if (bytes > 0) Interlocked.Add(ref _realizeBytes, bytes);
    }

    public readonly record struct Snapshot(
        long MarkdownCount, long MarkdownBytes, long RealizeCount, long RealizeBytes);

    public static Snapshot Read() => new(
        Interlocked.Read(ref _markdownCount),
        Interlocked.Read(ref _markdownBytes),
        Interlocked.Read(ref _realizeCount),
        Interlocked.Read(ref _realizeBytes));
}
