using System.Text;
using System.Text.Json.Nodes;
using Coax.Acp;

namespace Coax.Desktop.Services;

/// <summary>
/// Grok 侧的权威会话历史：<c>~/.grok/sessions/&lt;urlencoded-cwd&gt;/&lt;sessionId&gt;/updates.jsonl</c>。
/// 每行一个 <c>session/update</c> 信封，字段与 stdio 收到的一致；COAX 不再保留自己的历史正文，
/// 载入与「显示更早」都从这里按字节窗口倒序读（窗口按行对齐，只解压当前页）。
/// </summary>
public sealed class GrokTranscriptLog
{
    /// <summary>单页读取的字节上限：够 400 行首屏，也不会把 200 MB 会话整段读进内存。</summary>
    public const int WindowBytes = 24 * 1024 * 1024;

    /// <summary>单页最多行数：极小分片的会话按行数再收一次口。</summary>
    public const int WindowLines = 4000;

    private GrokTranscriptLog(string sessionId, string path)
    {
        SessionId = sessionId;
        Path = path;
    }

    public string SessionId { get; }

    public string Path { get; }

    /// <summary>按会话 id 找 Grok 的 updates.jsonl；会话没有该文件时返回 null。</summary>
    public static GrokTranscriptLog? Open(string sessionId, string? cwd)
    {
        if (string.IsNullOrEmpty(sessionId)) return null;
        var dir = ChatACP.WorkerServer.Core.Acp.GrokSessionDisk.FindSessionDirectory(sessionId, cwd);
        if (dir is null) return null;
        var file = System.IO.Path.Combine(dir, "updates.jsonl");
        return System.IO.File.Exists(file) ? new GrokTranscriptLog(sessionId, file) : null;
    }

    /// <summary>文件尾部的窗口（首屏载入）。</summary>
    public TranscriptSlice ReadTail()
    {
        var end = new System.IO.FileInfo(Path).Length;
        return ReadSlice(Math.Max(0, end - WindowBytes), end);
    }

    /// <summary>严格早于 <paramref name="beforeOffset"/> 的一页（「显示更早」）。</summary>
    public TranscriptSlice ReadBefore(long beforeOffset) =>
        ReadSlice(Math.Max(0, beforeOffset - WindowBytes), beforeOffset);

    private TranscriptSlice ReadSlice(long start, long end)
    {
        var buffer = ReadBytes(start, end);
        var spans = SplitLines(buffer, start);
        if (spans.Count > WindowLines)
            spans.RemoveRange(0, spans.Count - WindowLines);
        var sliceStart = spans.Count == 0 ? start + buffer.Length : start + spans[0].Offset;
        return new TranscriptSlice(sliceStart, buffer, spans);
    }

    private byte[] ReadBytes(long start, long end)
    {
        using var stream = new System.IO.FileStream(Path, System.IO.FileMode.Open, System.IO.FileAccess.Read,
            System.IO.FileShare.ReadWrite);
        var length = (int)Math.Max(0, end - start);
        var buffer = new byte[length];
        stream.Seek(start, System.IO.SeekOrigin.Begin);
        var read = 0;
        while (read < length)
        {
            var n = stream.Read(buffer, read, length - read);
            if (n <= 0) break;
            read += n;
        }
        if (read < length) Array.Resize(ref buffer, read);
        return buffer;
    }

    /// <summary>按 UTF-8 字节切行：起点不在行首时丢掉残行，返回每行的字节区间。</summary>
    private static List<(int Offset, int Length)> SplitLines(byte[] buffer, long start)
    {
        var spans = new List<(int Offset, int Length)>();
        var cursor = 0;
        if (start > 0)
        {
            var nl = Array.IndexOf(buffer, (byte)'\n');
            if (nl < 0) return spans;
            cursor = nl + 1;
        }
        while (cursor < buffer.Length)
        {
            var nl = Array.IndexOf(buffer, (byte)'\n', cursor);
            var stop = nl < 0 ? buffer.Length : nl;
            if (stop > cursor) spans.Add((cursor, stop - cursor));
            if (nl < 0) break;
            cursor = nl + 1;
        }
        return spans;
    }
}

/// <summary>一段按行对齐的 <c>updates.jsonl</c> 字节窗口；行在解析时才解码。</summary>
public sealed class TranscriptSlice
{
    private readonly byte[] _buffer;
    private readonly List<(int Offset, int Length)> _spans;

    internal TranscriptSlice(long startOffset, byte[] buffer, List<(int Offset, int Length)> spans)
    {
        StartOffset = startOffset;
        _buffer = buffer;
        _spans = spans;
    }

    /// <summary>窗口第一行的绝对字节偏移（下一次「显示更早」的游标）。</summary>
    public long StartOffset { get; }

    public int Count => _spans.Count;

    /// <summary>第 <paramref name="index"/> 行的绝对字节偏移。</summary>
    public long OffsetOf(int index) => StartOffset + _spans[index].Offset;

    /// <summary>解析第 <paramref name="index"/> 行为 <see cref="GrokUpdate"/>；非会话更新或坏行返回 null。</summary>
    public GrokUpdate? ParseAt(int index)
    {
        var (offset, length) = _spans[index];
        try
        {
            var text = Encoding.UTF8.GetString(_buffer, offset, length);
            if (JsonNode.Parse(text) is not JsonObject root) return null;
            if (Json.StrOf(root, "method") != "session/update") return null;
            if (Json.Obj(root["params"]) is not JsonObject parameters) return null;
            var update = GrokUpdate.Parse(parameters);
            return update.Kind is GrokUpdateKind.Unknown or GrokUpdateKind.UsageUpdate ? null : update;
        }
        catch
        {
            return null;
        }
    }
}
