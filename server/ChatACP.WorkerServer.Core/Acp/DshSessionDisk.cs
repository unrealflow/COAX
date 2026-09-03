using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ZstdSharp;

namespace ChatACP.WorkerServer.Core.Acp;

/// <summary>
/// dsh 会话历史从磁盘读取——dsh 的 ACP session/list RPC 被替换为与 Grok 相同的
/// 磁盘方案（dshSessionDisk.ts 的 C# 移植）：官方 dsh 持久化写
/// `&lt;DSH_HOME&gt;/sessions/&lt;group&gt;/&lt;id&gt;/session.jsonl.zstd`（多帧 zstd 容器），
/// 逐行解压太重。摘要顺序：
///   1. summary.json sidecar 且 mtime ≥ 日志 mtime → 直接读（O(1)）；
///   2. 否则只解压首帧（header cwd/createdAt + 首条 session/title 或首条 user 文本）；
///   3. updatedAt = 日志文件 mtime（ISO），绝不全量扫描；
///   4. 原子写回 sidecar（best-effort）。
/// </summary>
public static class DshSessionDisk
{
    /// <summary>Zstandard 帧魔数（LE UInt32，0xFD2FB528）。</summary>
    private const uint ZstdMagic = 4247762216;
    private const string SidecarName = "summary.json";
    private const int TitleMaxChars = 80;
    /// <summary>慢路径最多解压前两帧（header 帧 + 首个 append 批：title/首条 user 在此）。</summary>
    private const int FirstFramesLimit = 2;
    /// <summary>首帧查找的防御性读取上限（正常 header+首批远小于此）。</summary>
    private const int HeadReadLimit = 1024 * 1024;
    public const int DefaultPage = 100;

    public static string GetDshSessionsRoot(string? home = null)
    {
        var dshHome = Environment.GetEnvironmentVariable("DSH_HOME");
        if (string.IsNullOrEmpty(dshHome))
            dshHome = Path.Combine(home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dsh");
        return Path.Combine(dshHome, "sessions");
    }

    /// <summary>会话日志候选（.zstd 优先）。</summary>
    private static string[] LogCandidates(string dir)
        => [Path.Combine(dir, "session.jsonl.zstd"), Path.Combine(dir, "session.jsonl")];

    private static (string File, long MtimeMs)? ReadLogFileInfo(string dir)
    {
        foreach (var file in LogCandidates(dir))
        {
            try
            {
                var st = new FileInfo(file);
                if (!st.Exists) continue;
                return (file, new DateTimeOffset(st.LastWriteTimeUtc).ToUnixTimeMilliseconds());
            }
            catch
            {
                // 下一候选。
            }
        }
        return null;
    }

    /// <summary>从文件头读取至多 maxBytes 字节（列表摘要绝不全量读入）。</summary>
    private static byte[] ReadHead(string file, int maxBytes)
    {
        try
        {
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var len = (int)Math.Min(fs.Length, maxBytes);
            var buf = new byte[len];
            var off = 0;
            while (off < len)
            {
                var n = fs.Read(buf, off, len - off);
                if (n <= 0) break;
                off += n;
            }
            if (off == len) return buf;
            var trimmed = new byte[off];
            Array.Copy(buf, trimmed, off);
            return trimmed;
        }
        catch
        {
            return [];
        }
    }

    private static bool IsZstd(byte[] buf)
        => buf.Length >= 4 && BinaryPrimitives.ReadUInt32LittleEndian(buf) == ZstdMagic;

    /// <summary>
    /// 定位缓冲区前若干完整 zstd 帧（只读帧结构；与扩展 dsh-log.scanZstdFrames
    /// 语义一致——结构不完整的 torn 尾帧静默跳过）。
    /// </summary>
    private static List<(int Start, int End)> ScanZstdFrames(byte[] buffer, int maxFrames)
    {
        var frames = new List<(int Start, int End)>();
        var offset = 0;
        while (offset < buffer.Length)
        {
            var start = offset;
            if (buffer.Length - offset < 4) return frames;
            if (BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(offset, 4)) != ZstdMagic) return frames;
            offset += 4;
            if (offset == buffer.Length) return frames;
            var descriptor = buffer[offset];
            offset += 1;
            if ((descriptor & 24) != 0) return frames;
            var contentSizeFlag = descriptor >>> 6;
            var singleSegment = (descriptor & 32) != 0;
            var checksum = (descriptor & 4) != 0;
            var dictionaryFlag = descriptor & 3;
            var dictionaryBytes = dictionaryFlag == 3 ? 4 : dictionaryFlag;
            var contentSizeBytes = contentSizeFlag == 0 ? (singleSegment ? 1 : 0) : 1 << contentSizeFlag;
            var remainingHeaderBytes = (singleSegment ? 0 : 1) + dictionaryBytes + contentSizeBytes;
            if (buffer.Length - offset < remainingHeaderBytes) return frames;
            offset += remainingHeaderBytes;
            for (;;)
            {
                if (buffer.Length - offset < 3) return frames;
                var blockHeader = buffer[offset] | (buffer[offset + 1] << 8) | (buffer[offset + 2] << 16);
                offset += 3;
                var lastBlock = (blockHeader & 1) != 0;
                var blockType = (blockHeader >>> 1) & 3;
                var blockSize = blockHeader >>> 3;
                if (blockType == 3) return frames;
                var payloadBytes = blockType == 1 ? 1 : blockSize;
                if (buffer.Length - offset < payloadBytes) return frames;
                offset += payloadBytes;
                if (lastBlock) break;
            }
            if (checksum)
            {
                if (buffer.Length - offset < 4) return frames;
                offset += 4;
            }
            frames.Add((start, offset));
            if (frames.Count == maxFrames) return frames;
        }
        return frames;
    }

    /// <summary>user/message 行 → 纯文本（string 或 text 块数组）。</summary>
    private static string UserMessageTextOf(JsonObject? value)
    {
        if (value is null) return "";
        var content = value["data"]?["content"];
        if (content is JsonValue sv && sv.TryGetValue<string>(out var s)) return s.Trim();
        if (content is JsonArray arr)
        {
            var sb = new StringBuilder();
            foreach (var item in arr)
            {
                if (item is JsonObject block && block["type"]?.GetValue<string>() == "text" && block["text"] is JsonValue tv
                    && tv.TryGetValue<string>(out var txt))
                    sb.Append(txt);
            }
            return sb.ToString().Trim();
        }
        return "";
    }

    /// <summary>只解析首帧/首批文本：header + 第一条 title + 首条 user（拿齐即停）。</summary>
    private static (JsonObject? Header, string? Title, string? FirstUserText) ParseSummaryHead(string text)
    {
        JsonObject? header = null;
        string? title = null;
        string? firstUserText = null;
        foreach (var rawLine in text.Split('\n'))
        {
            var t = rawLine.Trim();
            if (t.Length == 0) continue;
            JsonObject? j;
            try
            {
                j = JsonSerializer.Deserialize<JsonObject>(t);
            }
            catch
            {
                continue;
            }
            if (j is null) continue;
            var type = j["type"]?.GetValue<string>();
            if (type == "session")
            {
                if (header is null && j["id"] is JsonValue idv && idv.TryGetValue<string>(out var id)
                    && j["createdAt"] is JsonValue cav && cav.TryGetValue<long>(out _))
                    header = j;
            }
            else if (type == "session/title" && j["data"]?["title"] is JsonValue tv2 && tv2.TryGetValue<string>(out var t2))
            {
                if (title is null) title = t2;
            }
            else if (type == "user/message")
            {
                if (firstUserText is null) firstUserText = UserMessageTextOf(j);
            }
            if (header is not null && (title is not null || firstUserText is not null)) break;
        }
        return (header, title, firstUserText);
    }

    private static string? ToIso(long? ms)
        => ms is > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(ms.Value).UtcDateTime.ToString("o") : null;

    /// <summary>慢路径：只解压前 ≤2 帧（zstd）或头部（明文）；updatedAt = 日志 mtime。</summary>
    private static DshDiskSession? SummarizeFromHead(string file, long mtimeMs)
    {
        var head = ReadHead(file, HeadReadLimit);
        var text = new StringBuilder();
        if (IsZstd(head))
        {
            var frames = ScanZstdFrames(head, FirstFramesLimit);
            foreach (var (start, end) in frames)
            {
                try
                {
                    var frame = head.AsSpan(start, end - start);
                    using var decompressor = new Decompressor();
                    var unwrapped = decompressor.Unwrap(frame);
                    text.Append(Encoding.UTF8.GetString(unwrapped));
                }
                catch
                {
                    // 损坏帧尽力而为。
                }
            }
        }
        else
        {
            text.Append(Encoding.UTF8.GetString(head));
        }

        var (header, title, firstUserText) = ParseSummaryHead(text.ToString());
        if (header is null && title is null && firstUserText is null) return null;
        var createdAt = ToIso(header?["createdAt"]?.GetValue<long>());
        var finalTitle = title;
        if (string.IsNullOrEmpty(finalTitle) && firstUserText is not null)
            finalTitle = firstUserText.Length > TitleMaxChars ? firstUserText[..TitleMaxChars] : firstUserText;
        var outSession = new DshDiskSession
        {
            SessionId = header?["id"]?.GetValue<string>() ?? Path.GetFileName(Path.GetDirectoryName(file) ?? ""),
            UpdatedAt = DateTimeOffset.FromUnixTimeMilliseconds(mtimeMs).UtcDateTime.ToString("o"),
        };
        if (header?["cwd"] is JsonValue cv && cv.TryGetValue<string>(out var cwd)) outSession.Cwd = cwd;
        if (!string.IsNullOrEmpty(finalTitle)) outSession.Title = finalTitle;
        if (createdAt is not null) outSession.CreatedAt = createdAt;
        return outSession;
    }

    /// <summary>sidecar 命中：mtime ≥ 日志 mtime 才信。</summary>
    private static DshDiskSession? ReadSidecarIfFresh(string dir, long logMtimeMs)
    {
        try
        {
            var p = Path.Combine(dir, SidecarName);
            var st = new FileInfo(p);
            if (!st.Exists) return null;
            if (new DateTimeOffset(st.LastWriteTimeUtc).ToUnixTimeMilliseconds() < logMtimeMs) return null;
            var j = JsonSerializer.Deserialize<JsonObject>(File.ReadAllText(p));
            if (j is null) return null;
            if (j["sessionId"] is not JsonValue sv || !sv.TryGetValue<string>(out var sessionId)) return null;
            var outSession = new DshDiskSession { SessionId = sessionId };
            if (j["cwd"] is JsonValue cv && cv.TryGetValue<string>(out var cwd)) outSession.Cwd = cwd;
            if (j["title"] is JsonValue tv && tv.TryGetValue<string>(out var title) && title.Length > 0) outSession.Title = title;
            if (j["createdAt"] is JsonValue cav && cav.TryGetValue<string>(out var createdAt)) outSession.CreatedAt = createdAt;
            if (j["updatedAt"] is JsonValue uav && uav.TryGetValue<string>(out var updatedAt)) outSession.UpdatedAt = updatedAt;
            return outSession;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>原子写回 sidecar（列表下次 O(1)）；写失败忽略。</summary>
    private static void WriteSidecarBestEffort(string dir, DshDiskSession summary)
    {
        try
        {
            var p = Path.Combine(dir, SidecarName);
            var tmp = p + ".tmp";
            var payload = JsonSerializer.Serialize(new JsonObject
            {
                ["sessionId"] = summary.SessionId,
                ["cwd"] = summary.Cwd,
                ["title"] = summary.Title,
                ["createdAt"] = summary.CreatedAt,
                ["updatedAt"] = summary.UpdatedAt,
            });
            File.WriteAllText(tmp, payload);
            File.Move(tmp, p, true);
        }
        catch
        {
            // 写失败忽略。
        }
    }

    /// <summary>与扩展 dsh-log.summarizeDshSession 行为一致（sidecar / 首帧 / mtime）。</summary>
    private static DshDiskSession? SummarizeDshDiskSession(string dir)
    {
        var info = ReadLogFileInfo(dir);
        if (info is null) return null;
        var sidecar = ReadSidecarIfFresh(dir, info.Value.MtimeMs);
        if (sidecar is not null) return sidecar;
        var summary = SummarizeFromHead(info.Value.File, info.Value.MtimeMs);
        if (summary is not null) WriteSidecarBestEffort(dir, summary);
        return summary;
    }

    /// <summary>
    /// dsh 官方按 `&lt;group&gt;/&lt;id&gt;/` 组织，group 名是 cwd 的 `--` + 分隔符（`\`/`:` 连排
    /// 合并为单个 `-`）转写 + `--`（如 `D:\SDK\ChatACP` → `--D-SDK-ChatACP--`）。
    /// 带 cwd 时先跳到该 group，候选为空再全量扫描（编码边界情况兜底）。
    /// </summary>
    private static string DshGroupNameOf(string cwd)
    {
        var sb = new StringBuilder("--");
        var prevDash = false;
        foreach (var ch in cwd)
        {
            if (ch == '\\' || ch == ':')
            {
                if (!prevDash) sb.Append('-');
                prevDash = true;
            }
            else
            {
                sb.Append(ch);
                prevDash = false;
            }
        }
        sb.Append("--");
        return sb.ToString();
    }

    private static List<string> SessionDirsUnder(string root, string? groupPath = null)
    {
        var outList = new List<string>();
        var groupDirs = new List<string>();
        if (groupPath is not null)
        {
            groupDirs.Add(groupPath);
        }
        else
        {
            string[] groups;
            try
            {
                groups = Directory.GetDirectories(root);
            }
            catch
            {
                return outList;
            }
            groupDirs.AddRange(groups);
        }
        foreach (var gp in groupDirs)
        {
            string[] ids;
            try
            {
                ids = Directory.GetDirectories(gp);
            }
            catch
            {
                continue;
            }
            outList.AddRange(ids);
        }
        return outList;
    }

    /// <summary>
    /// 从磁盘列 dsh 会话。可选工作区 cwd 过滤（sameSessionCwd）+ 数字 offset 游标
    /// 分页（100/页）——与 listGrokDiskSessions 同构。
    /// </summary>
    public static DshSessionListResult ListSessions(string? cwd, string? cursor, string? home = null)
    {
        var root = GetDshSessionsRoot(home);

        List<string> dirs;
        if (!string.IsNullOrEmpty(cwd))
        {
            // 直跳 cwd 派生 group（快路径）；编码猜测未命中（旧/大小写变体）再全量扫描。
            dirs = SessionDirsUnder(root, Path.Combine(root, DshGroupNameOf(cwd)));
            if (dirs.Count == 0) dirs = SessionDirsUnder(root);
        }
        else
        {
            dirs = SessionDirsUnder(root);
        }
        if (dirs.Count == 0) return new DshSessionListResult();

        var sessions = new List<DshDiskSession>(dirs.Count);
        foreach (var dir in dirs)
        {
            var s = SummarizeDshDiskSession(dir);
            if (s is not null) sessions.Add(s);
        }

        if (!string.IsNullOrEmpty(cwd))
            sessions = sessions.Where(s => string.IsNullOrEmpty(s.Cwd) || GrokSessionDisk.SameSessionCwd(s.Cwd, cwd)).ToList();

        sessions.Sort((a, b) =>
        {
            var ta = ParseMs(a.UpdatedAt ?? a.CreatedAt);
            var tb = ParseMs(b.UpdatedAt ?? b.CreatedAt);
            return tb.CompareTo(ta);
        });

        var pageSize = DefaultPage;
        var offset = Math.Max(0, int.TryParse(cursor, out var c) ? c : 0);
        var page = sessions.Skip(offset).Take(pageSize).ToList();
        var nextOffset = offset + page.Count;
        var nextCursor = nextOffset < sessions.Count ? nextOffset.ToString() : null;

        var result = new DshSessionListResult { NextCursor = nextCursor };
        foreach (var s in page)
        {
            result.Sessions.Add(new DshDiskSession
            {
                SessionId = s.SessionId,
                Cwd = s.Cwd,
                Title = s.Title,
                CreatedAt = s.CreatedAt,
                UpdatedAt = s.UpdatedAt,
            });
        }
        return result;
    }

    private static long ParseMs(string? iso)
    {
        if (string.IsNullOrEmpty(iso)) return 0;
        return DateTimeOffset.TryParse(iso, null, System.Globalization.DateTimeStyles.AssumeUniversal, out var dt)
            ? dt.ToUnixTimeMilliseconds()
            : 0;
    }
}

/// <summary>dsh 磁盘会话条目（dshSessionDisk.ts DshDiskSession 同构）。</summary>
public sealed class DshDiskSession
{
    public string SessionId { get; set; } = "";
    public string? Cwd { get; set; }
    public string? Title { get; set; }
    public string? CreatedAt { get; set; }
    public string? UpdatedAt { get; set; }
}

/// <summary>dsh 磁盘会话列表结果（SessionListResult 同构子集）。</summary>
public sealed class DshSessionListResult
{
    public List<DshDiskSession> Sessions { get; } = [];
    public string? NextCursor { get; set; }
}
