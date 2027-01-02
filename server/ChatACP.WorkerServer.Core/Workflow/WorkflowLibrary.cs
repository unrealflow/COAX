// WorkflowLibrary.cs — Disk-backed workflow script library.
// Port of src/acp-module/workers/workflowLibrary.ts.
//
// Two roots: global (~/.chatacp/workflows) and workspace
// (<workspace>/<workflowWorkspacePath>, default .vscode/.wci/workflows).
// Each .rhai file = one workflow. Security: all read/write ops check the
// resolved path stays inside a known root.

using System.Text;
using System.Text.RegularExpressions;
using ChatACP.WorkerServer.Core.Text;
using ChatACP.WorkerServer.Core.Workers;

namespace ChatACP.WorkerServer.Core.Workflow;

public static class WorkflowStorageId
{
    public const string Workspace = "workspace";
    public const string Global = "global";
    public const string Builtin = "builtin";
}

public sealed class LibraryFile
{
    public required string Stem { get; init; }
    public required string Storage { get; init; }
    public required string FilePath { get; init; }
    public required string Script { get; init; }
    public required long MtimeMs { get; init; }
}

public sealed class LibraryRoots
{
    public required string GlobalDir { get; init; }
    public string? WorkspaceDir { get; init; }
}

public static partial class WorkflowLibrary
{
    public const int MaxFilesPerRoot = 200;
    public const int MaxScriptBytes = 256 * 1024;

    /// <summary>resolveRoots 移植：workspacePath 仅接受相对且不含 .. 的路径。</summary>
    public static LibraryRoots ResolveRoots(string homeDir, string? workspaceRoot, string? workspacePath)
    {
        var globalDir = Path.Combine(homeDir, ".chatacp", "workflows");
        string? workspaceDir = null;
        if (!string.IsNullOrEmpty(workspaceRoot))
        {
            var rel = !string.IsNullOrEmpty(workspacePath) && !Path.IsPathRooted(workspacePath) && !workspacePath.Contains("..")
                ? workspacePath
                : Path.Combine(".vscode", ".wci", "workflows");
            workspaceDir = Path.GetFullPath(Path.Combine(workspaceRoot, rel));
        }
        return new LibraryRoots { GlobalDir = Path.GetFullPath(globalDir), WorkspaceDir = workspaceDir };
    }

    [GeneratedRegex("[\\\\/:*?\"<>|\\r\\n\\t]+")]
    private static partial Regex SlugInvalidCharsRegex();

    public static string SlugifyWorkflowName(string? name)
    {
        var s = name ?? "";
        s = s.Normalize(System.Text.NormalizationForm.FormKC);
        s = SlugInvalidCharsRegex().Replace(s, "-");
        s = Regex.Replace(s, "\\s+", "-");
        s = Regex.Replace(s, "-+", "-");
        s = Regex.Replace(s, "^[.]+", "");
        s = Regex.Replace(s, "[.]+$", "");
        if (s.Length > 60) s = s[..60];
        s = Regex.Replace(s, "[. ]+$", "");
        s = Regex.Replace(s, "^-+", "");
        s = Regex.Replace(s, "-+$", "");
        return s.Length == 0 ? "untitled" : s;
    }

    /// <summary>
    /// parseScriptRef 移植：stem / name.rhai / workspace:stem / global:stem。
    /// 拒绝绝对路径、路径分隔符与 ..（防越权）。非法时抛 ArgumentException。
    /// </summary>
    public static (string? Storage, string Stem) ParseScriptRef(string? reference)
    {
        var raw = (reference ?? "").Trim();
        if (raw.Length == 0) throw new ArgumentException("scriptFile is empty");
        if (Path.IsPathRooted(raw) || raw.Contains("..") || raw.Contains('/') || raw.Contains('\\'))
        {
            throw new ArgumentException(
                $"scriptFile path is not allowed: {raw} (use stem, name.rhai, workspace:stem, or global:stem)");
        }
        int colonIdx = raw.IndexOf(':');
        if (colonIdx > 0)
        {
            var prefix = raw[..colonIdx].ToLowerInvariant();
            var stem = StripRhai(raw[(colonIdx + 1)..]);
            if (prefix == "workspace") return (WorkflowStorageId.Workspace, stem);
            if (prefix == "global") return (WorkflowStorageId.Global, stem);
            throw new ArgumentException($"scriptFile unknown prefix '{prefix}:' (use workspace: or global:)");
        }
        return (null, StripRhai(raw));
    }

    /// <summary>大小写不敏感剥 .rhai 后缀（'X.RHAI' → 'X'）。</summary>
    public static string StripRhai(string s) =>
        s.EndsWith(".rhai", StringComparison.OrdinalIgnoreCase) ? s[..^5] : s;

    public static string RefOf(string storage, string stem) => $"{storage}:{stem}";

    public static bool Exists(string dir, string stem) =>
        HostIo.DirectoryExists(dir) && HostIo.FileExists(Path.Combine(dir, $"{stem}.rhai"));

    /// <summary>uniqueStem 移植：base 冲突时追加 -2、-3 …（目录不存在时原样返回）。</summary>
    public static string UniqueStem(string dir, string baseStem)
    {
        if (!HostIo.DirectoryExists(dir)) return baseStem;
        if (!HostIo.FileExists(Path.Combine(dir, $"{baseStem}.rhai"))) return baseStem;
        int i = 2;
        while (HostIo.FileExists(Path.Combine(dir, $"{baseStem}-{i}.rhai"))) i++;
        return $"{baseStem}-{i}";
    }

    public static List<LibraryFile> ScanLibrary(LibraryRoots roots)
    {
        var files = new List<LibraryFile>();
        foreach (var (storage, dir) in new[]
                 {
                     (WorkflowStorageId.Workspace, roots.WorkspaceDir),
                     (WorkflowStorageId.Global, roots.GlobalDir),
                 })
        {
            if (dir is null) continue;
            HostFileEntry[] entries;
            try
            {
                entries = HostIo.DirectoryExists(dir)
                    ? HostIo.ListFiles(dir)
                        .Where(f => f.Path.EndsWith(".rhai", StringComparison.OrdinalIgnoreCase))
                        .OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
                        .ToArray()
                    : [];
            }
            catch
            {
                continue;
            }
            if (entries.Length > MaxFilesPerRoot)
            {
                entries = entries[..MaxFilesPerRoot];
            }
            foreach (var entry in entries)
            {
                try
                {
                    var bytes = HostIo.ReadBytes(entry.Path);
                    if (bytes is null) continue;
                    var script = TextCodec.Decode(bytes).Text;
                    var stem = Path.GetFileNameWithoutExtension(entry.Path);
                    files.Add(new LibraryFile
                    {
                        Stem = stem,
                        Storage = storage,
                        FilePath = entry.Path,
                        Script = script,
                        MtimeMs = entry.LastWriteUtcTicksMs,
                    });
                }
                catch
                {
                    continue;
                }
            }
        }
        return files;
    }

    private static void AssertInRoots(string abs, LibraryRoots roots)
    {
        var resolved = Path.GetFullPath(abs).ToLowerInvariant();
        var sep = Path.DirectorySeparatorChar.ToString();
        foreach (var root in new[] { roots.GlobalDir, roots.WorkspaceDir })
        {
            if (root is null) continue;
            var rootResolved = Path.GetFullPath(root).ToLowerInvariant();
            if (resolved == rootResolved || resolved.StartsWith(rootResolved + sep, StringComparison.Ordinal))
            {
                return;
            }
        }
        throw new UnauthorizedAccessException($"path outside library roots: {abs}");
    }

    public static string ReadLibraryFile(string abs, LibraryRoots roots)
    {
        AssertInRoots(abs, roots);
        var bytes = HostIo.ReadBytes(abs) ?? throw new FileNotFoundException("workflow script not found", abs);
        return TextCodec.Decode(bytes).Text;
    }

    public static void WriteLibraryFile(string abs, string script, LibraryRoots roots)
    {
        AssertInRoots(abs, roots);
        HostIo.CreateDirectory(Path.GetDirectoryName(abs)!);
        HostIo.WriteBytes(abs, new UTF8Encoding(false).GetBytes(script));
    }

    public static void RemoveLibraryFile(string abs, LibraryRoots roots)
    {
        AssertInRoots(abs, roots);
        try
        {
            HostIo.DeleteFile(abs);
        }
        catch
        {
            // ignore（TS 语义：unlink 失败静默）
        }
    }

    public static void RenameLibraryFile(string from, string to, LibraryRoots roots)
    {
        AssertInRoots(from, roots);
        AssertInRoots(to, roots);
        HostIo.CreateDirectory(Path.GetDirectoryName(to)!);
        try
        {
            HostIo.Move(from, to);
        }
        catch (IOException)
        {
            // EXDEV 兜底（跨盘 / 跨设备）：copy + unlink
            var bytes = HostIo.ReadBytes(from) ?? throw new FileNotFoundException("workflow script not found", from);
            HostIo.WriteBytes(to, bytes);
            try { HostIo.DeleteFile(from); } catch { }
        }
    }
}
