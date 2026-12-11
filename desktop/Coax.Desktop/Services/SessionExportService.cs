using System.Text;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Services;

/// <summary>导出目标会话的快照：正文在调用方线程取好，服务只负责落盘。</summary>
public sealed record SessionExportSnapshot(
    string AgentName,
    string? SessionId,
    string Title,
    IReadOnlyList<TranscriptRow> Rows,
    string? WorkerId = null,
    string? Duty = null,
    string? Cwd = null);

/// <summary>一次会话导出结果（对齐 ChatACP <c>sessionExport</c> 的返回字段）。</summary>
public sealed record SessionExportResult(
    bool Ok,
    string? Path,
    string? RelativePath,
    string? SessionId,
    string? AgentName,
    int Records,
    long Bytes,
    string? ExportedAt,
    string? Error);

/// <summary>
/// <c>session_export</c>：把调用方自己的会话写成
/// <c>&lt;workspace&gt;/sessions-export/session-export-&lt;yyyy-MM-ddTHH-mm-ss&gt;.md</c>
/// （对齐 ChatACP 的目录与文件名；面板按钮仍写 <c>.vscode/exports/</c>）。
/// </summary>
public sealed class SessionExportService
{
    public const string ExportDirName = "sessions-export";
    public const string NoWorkspace = "NO_WORKSPACE";
    public const string NoSession = "NO_SESSION";
    public const string WriteFailed = "WRITE_FAILED";

    private readonly string _workspace;
    private readonly Action<string>? _log;
    private readonly Func<string, string?, string?, SessionExportSnapshot?> _resolve;

    /// <param name="workspace">导出根目录（当前工作区）。</param>
    /// <param name="resolve">(caller, workerId, cwd) → 会话快照；找不到返回 null。</param>
    public SessionExportService(string workspace,
        Func<string, string?, string?, SessionExportSnapshot?> resolve, Action<string>? log = null)
    {
        _workspace = workspace;
        _resolve = resolve;
        _log = log;
    }

    public async Task<SessionExportResult> ExportAsync(string caller, string? workerId = null,
        string? cwd = null, bool includeThoughts = true, CancellationToken ct = default)
    {
        static SessionExportResult Fail(string error) =>
            new(false, null, null, null, null, 0, 0, null, error);

        if (string.IsNullOrWhiteSpace(_workspace) || !Directory.Exists(_workspace))
            return Fail(NoWorkspace);
        var snapshot = _resolve(caller, workerId, cwd);
        if (snapshot is null) return Fail(NoSession);

        try
        {
            var dir = Path.Combine(_workspace, ExportDirName);
            Directory.CreateDirectory(dir);
            var stamp = DateTime.Now.ToString("yyyy-MM-ddTHH-mm-ss");
            var path = Path.Combine(dir, "session-export-" + stamp + ".md");

            var sb = new StringBuilder();
            sb.Append("# Coax session export\n\n");
            sb.Append("- agent: ").Append(snapshot.AgentName).Append('\n');
            if (!string.IsNullOrWhiteSpace(snapshot.SessionId))
                sb.Append("- session_id: ").Append(snapshot.SessionId).Append('\n');
            if (!string.IsNullOrWhiteSpace(snapshot.Title))
                sb.Append("- title: ").Append(snapshot.Title).Append('\n');
            sb.Append("- exportedAt: ").Append(DateTimeOffset.UtcNow.ToString("O")).Append('\n');
            if (!string.IsNullOrWhiteSpace(snapshot.WorkerId))
            {
                sb.Append("- worker: ").Append(snapshot.WorkerId);
                if (!string.IsNullOrWhiteSpace(snapshot.Duty)) sb.Append(" (").Append(snapshot.Duty).Append(')');
                sb.Append('\n');
            }
            if (!string.IsNullOrWhiteSpace(snapshot.Cwd))
                sb.Append("- cwd: ").Append(snapshot.Cwd).Append('\n');
            sb.Append('\n');

            TranscriptMarkdown.Append(sb, snapshot.Rows, includeThoughts);
            var text = sb.ToString();
            await File.WriteAllTextAsync(path, text,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct).ConfigureAwait(false);

            var bytes = Encoding.UTF8.GetByteCount(text);
            var relative = ExportDirName + "/" + Path.GetFileName(path);
            _log?.Invoke($"[session-export] {caller} → {relative} ({snapshot.Rows.Count} 行, {bytes} B)");
            return new SessionExportResult(true, path, relative, snapshot.SessionId, snapshot.AgentName,
                snapshot.Rows.Count, bytes, DateTimeOffset.UtcNow.ToString("O"), null);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[session-export] 写盘失败：{ex.GetType().Name}");
            return Fail(WriteFailed);
        }
    }
}
