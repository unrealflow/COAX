using System.Threading;

namespace Coax.Desktop.Services;

/// <summary>
/// UI 线程的分项分配计数（每小时内存日志用）：Markdown 重建、虚拟化面板实现行、
/// 控件自身测量与绘制。只在量测点调用 <see cref="System.GC.GetAllocatedBytesForCurrentThread"/>，
/// 不改变任何渲染行为。
/// </summary>
internal static class UiAllocStats
{
    private static long _markdownCount;
    private static long _markdownBytes;
    private static long _realizeCount;
    private static long _realizeBytes;
    private static long _measureBytes;
    private static long _renderBytes;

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

    /// <summary>MarkdownView 的测量分配（包含块排版 / TextLayout 构建）。</summary>
    public static void NoteMeasure(long bytes)
    {
        if (bytes > 0) Interlocked.Add(ref _measureBytes, bytes);
    }

    /// <summary>MarkdownView 的绘制分配（布局缓存补建、选区几何）。</summary>
    public static void NoteRender(long bytes)
    {
        if (bytes > 0) Interlocked.Add(ref _renderBytes, bytes);
    }

    public readonly record struct Snapshot(
        long MarkdownCount, long MarkdownBytes, long RealizeCount, long RealizeBytes,
        long MeasureBytes, long RenderBytes);

    public static Snapshot Read() => new(
        Interlocked.Read(ref _markdownCount),
        Interlocked.Read(ref _markdownBytes),
        Interlocked.Read(ref _realizeCount),
        Interlocked.Read(ref _realizeBytes),
        Interlocked.Read(ref _measureBytes),
        Interlocked.Read(ref _renderBytes));
}
