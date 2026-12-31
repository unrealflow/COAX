using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Coax.Desktop.Services.Agent;

/// <summary>
/// <c>apply_patch</c> 的桌面实现：解析 Codex/OpenAI 补丁格式（Add / Delete / Update + Move to + @@ hunks），
/// 经工作区执行后端落盘。先在内存里校验并应用全部操作，全部成功才写；任一段失败则不改任何文件。
/// </summary>
internal static class AgentPatch
{
    public sealed record PatchResult(bool Ok, string? Error, IReadOnlyList<string> Changed, int Applied);

    private abstract record Op;
    private sealed record AddOp(string Path, List<string> Lines) : Op;
    private sealed record DeleteOp(string Path) : Op;
    private sealed record UpdateOp(string Path, string? MoveTo, List<Hunk> Hunks) : Op;
    private sealed record Hunk(string? Anchor, List<PatchLine> Lines);
    private sealed record PatchLine(char Kind, string Text);

    private const long MaxFileBytes = 16 * 1024 * 1024;

    public static PatchResult Apply(IWorkspaceBackend backend, string root, string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return Fail("PATCH_EMPTY", "patch 文本为空");
        var ops = Parse(input);
        if (ops.Count == 0) return Fail("PATCH_INVALID", "未找到 *** Begin Patch / *** Update File 等有效段");

        // 第 1 步：把每个操作折算成待落盘的最终状态（内存），任何路径越界或 hunk 不匹配都中止。
        var writes = new List<(string Full, byte[]? Bytes, string? Remove, (string From, string To)? Move)>();
        var changed = new List<string>();
        foreach (var op in ops)
        {
            switch (op)
            {
                case AddOp add:
                {
                    if (!Resolve(root, add.Path, out var full, out var error)) return Fail("PATH_REJECTED", error!);
                    if (backend.TryStat(full, out _, out _, out _))
                        return Fail("PATCH_FAILED", "Add File 目标已存在：" + add.Path);
                    var text = string.Join("\n", add.Lines);
                    if (text.Length > 0) text += "\n";
                    writes.Add((full, Utf8(text), null, null));
                    changed.Add(Relative(root, full));
                    break;
                }
                case DeleteOp delete:
                {
                    if (!Resolve(root, delete.Path, out var full, out var error)) return Fail("PATH_REJECTED", error!);
                    if (!backend.TryStat(full, out _, out _, out _))
                        return Fail("PATCH_FAILED", "Delete File 目标不存在：" + delete.Path);
                    writes.Add((full, null, full, null));
                    changed.Add(Relative(root, full));
                    break;
                }
                case UpdateOp update:
                {
                    if (!Resolve(root, update.Path, out var full, out var error)) return Fail("PATH_REJECTED", error!);
                    if (!backend.TryStat(full, out var updateIsDir, out var updateSize, out _) || updateIsDir)
                        return Fail("PATCH_FAILED", "Update File 目标不存在：" + update.Path);
                    if (updateSize > MaxFileBytes)
                        return Fail("PATCH_FAILED", $"文件超过补丁上限（{updateSize} bytes > {MaxFileBytes}）：" + update.Path);
                    var (text, hadBom) = ReadText(backend, full);
                    if (text is null) return Fail("PATCH_FAILED", "Update File 目标不存在：" + update.Path);
                    var lines = SplitLines(text);
                    var applied = ApplyHunks(lines, update.Hunks, out var failure);
                    if (!applied) return Fail("PATCH_FAILED", failure ?? ("hunk 未匹配：" + update.Path));
                    var newline = text.Contains("\r\n") ? "\r\n" : "\n";
                    var body = string.Join(newline, lines);
                    if (text.EndsWith('\n')) body += newline;
                    var bytes = Utf8(body, hadBom);
                    if (update.MoveTo is { Length: > 0 } move)
                    {
                        if (!Resolve(root, move, out var target, out var moveError))
                            return Fail("PATH_REJECTED", moveError!);
                        if (string.Equals(target, full, StringComparison.OrdinalIgnoreCase))
                            return Fail("PATCH_FAILED", "Move to 与源路径相同：" + move);
                        if (backend.TryStat(target, out _, out _, out _))
                            return Fail("PATCH_FAILED", "Move to 目标已存在：" + move);
                        writes.Add((full, bytes, null, (full, target)));
                        changed.Add(Relative(root, target));
                    }
                    else
                    {
                        writes.Add((full, bytes, null, null));
                        changed.Add(Relative(root, full));
                    }
                    break;
                }
            }
        }

        // 第 2 步：全部校验通过，落盘。
        try
        {
            foreach (var write in writes)
            {
                if (write.Remove is { } remove)
                {
                    backend.Delete(remove);
                    continue;
                }
                if (write.Bytes is { } bytes) backend.WriteBytes(write.Full, bytes);
                if (write.Move is { } move) backend.Move(move.From, move.To);
            }
        }
        catch (Exception ex)
        {
            return Fail("PATCH_FAILED", "写入失败：" + ex.Message);
        }
        return new PatchResult(true, null, changed, writes.Count);
    }

    private static List<Op> Parse(string input)
    {
        var lines = input.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var ops = new List<Op>();
        var inPatch = false;
        var i = 0;
        while (i < lines.Length)
        {
            var line = lines[i];
            if (line.Trim() == "*** Begin Patch")
            {
                inPatch = true;
                i++;
                continue;
            }
            if (line.Trim() == "*** End Patch")
            {
                break;
            }
            if (!inPatch)
            {
                i++;
                continue;
            }
            if (line.StartsWith("*** Add File:", StringComparison.Ordinal))
            {
                var path = line["*** Add File:".Length..].Trim();
                i++;
                var content = new List<string>();
                while (i < lines.Length && !lines[i].StartsWith("*** ", StringComparison.Ordinal))
                {
                    var l = lines[i];
                    content.Add(l.Length > 0 && l[0] == '+' ? l[1..] : l);
                    i++;
                }
                if (path.Length > 0) ops.Add(new AddOp(path, content));
                continue;
            }
            if (line.StartsWith("*** Delete File:", StringComparison.Ordinal))
            {
                var path = line["*** Delete File:".Length..].Trim();
                if (path.Length > 0) ops.Add(new DeleteOp(path));
                i++;
                continue;
            }
            if (line.StartsWith("*** Update File:", StringComparison.Ordinal))
            {
                var path = line["*** Update File:".Length..].Trim();
                i++;
                string? moveTo = null;
                if (i < lines.Length && lines[i].StartsWith("*** Move to:", StringComparison.Ordinal))
                {
                    moveTo = lines[i]["*** Move to:".Length..].Trim();
                    i++;
                }
                var hunks = new List<Hunk>();
                Hunk? current = null;
                while (i < lines.Length && !lines[i].StartsWith("*** ", StringComparison.Ordinal))
                {
                    var l = lines[i];
                    if (l.StartsWith("@@", StringComparison.Ordinal))
                    {
                        current = new Hunk(l.Length > 2 ? l[2..].Trim() : null, []);
                        hunks.Add(current);
                        i++;
                        continue;
                    }
                    if (current is null)
                    {
                        i++;
                        continue;
                    }
                    if (l.Length == 0)
                    {
                        current.Lines.Add(new PatchLine(' ', ""));
                        i++;
                        continue;
                    }
                    if (l[0] is ' ' or '-' or '+')
                    {
                        current.Lines.Add(new PatchLine(l[0], l[1..]));
                        i++;
                        continue;
                    }
                    i++;
                }
                if (path.Length > 0) ops.Add(new UpdateOp(path, moveTo, hunks));
                continue;
            }
            i++;
        }
        return ops;
    }

    /// <summary>按 hunk 顺序把补丁应用到行集合；任何 hunk 找不到上下文就失败（不改已有修改）。</summary>
    private static bool ApplyHunks(List<string> lines, List<Hunk> hunks, out string? failure)
    {
        failure = null;
        var searchFrom = 0;
        foreach (var hunk in hunks)
        {
            if (!string.IsNullOrEmpty(hunk.Anchor))
            {
                for (var i = searchFrom; i < lines.Count; i++)
                {
                    if (string.Equals(lines[i].Trim(), hunk.Anchor, StringComparison.Ordinal))
                    {
                        searchFrom = i + 1;
                        break;
                    }
                }
            }
            var pattern = hunk.Lines.Where(static line => line.Kind != '+').Select(static line => line.Text).ToList();
            var replacement = hunk.Lines.Where(static line => line.Kind != '-').Select(static line => line.Text).ToList();
            if (pattern.Count == 0)
            {
                lines.InsertRange(Math.Min(searchFrom, lines.Count), replacement);
                searchFrom = Math.Min(searchFrom + replacement.Count, lines.Count);
                continue;
            }
            var index = IndexOfSequence(lines, pattern, searchFrom);
            if (index < 0) index = IndexOfSequence(lines, pattern, 0);
            if (index < 0)
            {
                failure = "hunk 未匹配（文件内容已变化或上下文不一致）";
                return false;
            }
            lines.RemoveRange(index, pattern.Count);
            lines.InsertRange(index, replacement);
            searchFrom = index + replacement.Count;
        }
        return true;
    }

    private static int IndexOfSequence(List<string> lines, List<string> pattern, int start)
    {
        for (var i = Math.Max(0, start); i <= lines.Count - pattern.Count; i++)
        {
            var match = true;
            for (var j = 0; j < pattern.Count; j++)
            {
                if (!string.Equals(lines[i + j], pattern[j], StringComparison.Ordinal))
                {
                    match = false;
                    break;
                }
            }
            if (match) return i;
        }
        return -1;
    }

    private static List<string> SplitLines(string text)
    {
        var normalized = text.Replace("\r\n", "\n");
        var lines = normalized.Split('\n').ToList();
        if (normalized.EndsWith('\n') && lines.Count > 0 && lines[^1].Length == 0)
            lines.RemoveAt(lines.Count - 1);
        return lines;
    }

    private static (string? Text, bool Bom) ReadText(IWorkspaceBackend backend, string full)
    {
        var bytes = backend.ReadBytes(full, MaxFileBytes);
        if (bytes is null) return (null, false);
        var bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        return (Encoding.UTF8.GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0)), bom);
    }

    private static bool Resolve(string root, string path, out string full, out string? error)
    {
        if (!AgentPaths.TryResolveReadable(root, path, out full, out error)) return false;
        if (!AgentPaths.IsInside(root, full))
        {
            error = "路径越出工作区：" + path;
            return false;
        }
        return true;
    }

    private static string Relative(string root, string full) =>
        AgentPaths.DisplayPath(root, full);

    private static byte[] Utf8(string text, bool bom = false)
    {
        var body = Encoding.UTF8.GetBytes(text);
        if (!bom) return body;
        var withBom = new byte[body.Length + 3];
        withBom[0] = 0xEF;
        withBom[1] = 0xBB;
        withBom[2] = 0xBF;
        Buffer.BlockCopy(body, 0, withBom, 3, body.Length);
        return withBom;
    }

    private static PatchResult Fail(string code, string message) =>
        new(false, code + ": " + message, [], 0);
}
