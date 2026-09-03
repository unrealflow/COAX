using System.Text;

namespace ChatACP.WorkerServer.Core.Workers;

// ─────────────────────────────────────────────────────────────────────────────
// 宿主侧写入保护（edits/writeGuard.ts 移植）：
//  1. EOL/BOM 保留：agent 常以 LF 全量重写 CRLF 文件，导致整文件伪 diff。
//     写前把 incoming 规整到现有文件的换行/BOM。
//  2. 陈旧写入检测（stale-write guard）：宿主记录最近提供给该 agent 的文件内容
//     （读 + 写都更新）。写入时若磁盘当前内容与快照分叉，说明文件在 agent 视图
//     之外被外部改过，拒绝覆盖（附当前行号开头便于 agent 重读）。
// 设计约束：agent 可能用自带 read（宿主看不到），只在能正向确认分叉时拒绝；
// 拒绝后基线重设为磁盘当前内容，避免重试死循环。
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>内存快照表：path（规范化绝对路径）→ 宿主最近提供给 agent 的全文。</summary>
public sealed class FsSnapshotStore
{
    private readonly object _lock = new();
    private readonly Dictionary<string, string> _store = new(StringComparer.Ordinal);

    public string? Get(string path)
    {
        lock (_lock)
        {
            return _store.TryGetValue(NormalizePathKey(path), out var v) ? v : null;
        }
    }

    public void Set(string path, string? content)
    {
        lock (_lock)
        {
            var key = NormalizePathKey(path);
            if (content is null) _store.Remove(key);
            else _store[key] = content;
        }
    }

    public void Clear()
    {
        lock (_lock) _store.Clear();
    }

    /// <summary>Windows 下路径 key 大小写与分隔符不敏感（避免读写路径写法不同时 miss 基线）。</summary>
    public static string NormalizePathKey(string path) =>
        OperatingSystem.IsWindows() ? path.Replace('\\', '/').ToLowerInvariant() : path;
}

public sealed record WriteGuardDecision(string Status, string Content, string? Message = null)
{
    public bool Rejected => Status == "rejected";
}

public static class WriteGuard
{
    public const string EolCrLf = "\r\n";
    public const string EolLf = "\n";

    /// <summary>检测文本主导换行（按出现次数；无换行返回 null）。</summary>
    public static string? DetectEol(string text)
    {
        var crlf = CountOccurrences(text, "\r\n");
        var lf = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '\n') continue;
            if (i > 0 && text[i - 1] == '\r') continue;
            lf++;
        }
        if (crlf == 0 && lf == 0) return null;
        return crlf >= lf ? EolCrLf : EolLf;
    }

    private static int CountOccurrences(string text, string needle)
    {
        var n = 0;
        var idx = 0;
        while ((idx = text.IndexOf(needle, idx, StringComparison.Ordinal)) >= 0)
        {
            n++;
            idx += needle.Length;
        }
        return n;
    }

    /// <summary>把文本规整为指定换行（先统一成 \n 再转目标）。</summary>
    public static string NormalizeEol(string text, string eol)
    {
        var unified = text.Replace("\r\n", "\n").Replace("\r", "\n");
        return eol == EolCrLf ? unified.Replace("\n", "\r\n") : unified;
    }

    /// <summary>是否以 UTF-8 BOM 开头。</summary>
    public static bool HasBom(string text) => text.Length > 0 && text[0] == '\uFEFF';

    /// <summary>把 agent 传入的整文件内容规整到现有文件的 EOL/BOM。current 为 null（新文件）时原样返回。</summary>
    public static string ConformIncomingContent(string incoming, string? current)
    {
        if (current is null) return incoming;
        var eol = DetectEol(current);
        var withEol = eol is not null ? NormalizeEol(incoming, eol) : incoming;
        if (HasBom(current) && !HasBom(withEol)) return '\uFEFF' + withEol;
        if (!HasBom(current) && HasBom(withEol)) return withEol[1..];
        return withEol;
    }

    /// <summary>
    /// 判定一次全量写入是否安全。
    /// - preserveEol 时先规整 EOL/BOM；
    /// - guardEnabled 且宿主有快照、文件存在、快照与磁盘分叉 → 拒绝（除非写入是 no-op）；
    /// - 新文件 / 无快照 / 关闭守卫 → 放行。
    /// </summary>
    public static WriteGuardDecision Guard(WriteGuardArgs args)
    {
        var content = args.PreserveEol ? ConformIncomingContent(args.Incoming, args.Current) : args.Incoming;
        if (!args.GuardEnabled) return new WriteGuardDecision("ok", content);
        if (args.Current is null || args.LastProvided is null) return new WriteGuardDecision("ok", content);
        if (args.LastProvided == args.Current) return new WriteGuardDecision("ok", content);
        // 写入内容与磁盘一致时是 no-op（例如 EOL-only 重写），放行并重新播种。
        if (content == args.Current) return new WriteGuardDecision("ok", content);
        return new WriteGuardDecision("rejected", content, BuildStaleWriteMessage(args.Path, args.Current));
    }

    /// <summary>拒绝信息：机器可读前缀 + 当前行号开头，让 agent 重读后再编辑。</summary>
    public static string BuildStaleWriteMessage(string path, string current)
    {
        var parts = current.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');
        var head = new List<string>();
        for (var i = 0; i < Math.Min(8, parts.Length); i++) head.Add($"{i + 1}: {parts[i]}");
        var numbered = string.Join("\n", head);
        return
            $"[stale-write] 文件 {path} 在 agent 上次读取后已被外部修改，拒绝覆盖以避免丢改动。" +
            $"请重新读取文件后再编辑。当前内容开头：\n{numbered}";
    }

    /// <summary>调用方统一的快照更新语义：ok 写新内容，拒绝则重设为磁盘当前（防重试死循环）。</summary>
    public static void RecordOutcome(FsSnapshotStore store, string path, WriteGuardDecision decision, string? current)
    {
        if (decision.Status == "ok") store.Set(path, decision.Content);
        else store.Set(path, current);
    }
}

public sealed class WriteGuardArgs
{
    public required string Path { get; init; }
    public required string Incoming { get; init; }
    public required string? Current { get; init; }
    public required string? LastProvided { get; init; }
    public required bool GuardEnabled { get; init; }
    public required bool PreserveEol { get; init; }
}

/// <summary>磁盘文本读取（保 BOM：与 TS Buffer.toString('utf8') 一致，不剥离 \uFEFF）。</summary>
public static class DiskText
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static string? ReadOrNull(string absPath)
    {
        try
        {
            if (!File.Exists(absPath)) return null;
            // File.ReadAllText 会按 BOM 剥离 — 这里要与写路径字节级对称，手工解码。
            return Utf8NoBom.GetString(File.ReadAllBytes(absPath));
        }
        catch
        {
            return null;
        }
    }
}
