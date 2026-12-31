using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Coax.Desktop.Services.Agent;

namespace Coax.Desktop.Services.Todo;

/// <summary>
/// 完成判定的宿主侧执行器（设计文档 §9）：真的去读文件、跑命令、扫目录，
/// 不相信 agent 的自然语言结论。人写的 <see cref="TodoCheck"/> 优先于 agent 自报的证据。
/// </summary>
public sealed class TodoEvidenceVerifier
{
    private const int CheckTimeoutMs = 300_000;
    private const int MaxScanFiles = 5_000;
    private const long MaxScanFileBytes = 4 * 1024 * 1024;

    private static readonly string[] ScanSkipDirs = [".git", "bin", "obj", "node_modules", ".vs", "artifacts"];

    private readonly string _cwd;
    private readonly Func<TodoSettings> _settings;
    private readonly Action<string>? _log;
    private readonly Func<string, string, string, CancellationToken, Task<CoaxCommandResult>>? _approveExecution;
    private readonly IWorkspaceBackend? _backend;
    private const long MaxReadTextBytes = 64L * 1024 * 1024;

    public TodoEvidenceVerifier(string cwd, Func<TodoSettings>? settings = null, Action<string>? log = null,
        Func<string, string, string, CancellationToken, Task<CoaxCommandResult>>? approveExecution = null,
        IWorkspaceBackend? backend = null)
    {
        _cwd = cwd;
        _settings = settings ?? TodoPolicy.Read;
        _log = log;
        _approveExecution = approveExecution;
        _backend = backend;
    }

    /// <summary>
    /// 工作区执行后端：默认按当前执行环境每次取（SSH 模式走远端主机，本机模式走本地文件系统与进程），
    /// 这样证据 / 检查项的文件读写与命令执行都落在工作区真正所在的机器上。
    /// </summary>
    private IWorkspaceBackend Backend => _backend ?? WorkspaceBackends.Current;

    /// <summary>
    /// 校验一次自报：
    /// 1. 有条目自带的机器检查项时以它们为准（全部通过才算完成）；
    /// 2. 否则验证 agent 提交的证据，全部强 / 中证据通过或只有弱证据时才允许完成。
    /// 任何要执行命令的检查项在真正运行前先走 R4 执行点授权（卡 / 自动轮动作错误 / 审计）。
    /// </summary>
    public async Task<TodoVerificationResult> VerifyAsync(TodoItem item, IReadOnlyList<TodoEvidence> evidence,
        CancellationToken ct = default)
    {
        var checks = new List<TodoEvidenceCheck>();
        var failures = new List<string>();
        var weak = false;
        var changedSince = item.StartedAt ?? item.CreatedAt;
        string? permission = null;
        string? permissionMessage = null;

        foreach (var check in item.Checks)
        {
            switch (check.Kind)
            {
                case TodoCheckKind.Command:
                {
                    var command = check.Command?.Trim();
                    if (string.IsNullOrEmpty(command))
                    {
                        checks.Add(new TodoEvidenceCheck("check.command", "(empty)", false, true, "The check has no command"));
                        failures.Add("check.command: the check has no command");
                        continue;
                    }
                    var approval = await AuthorizeCommandAsync("todo.check", "Run TODO check command: " + command,
                        command, ct).ConfigureAwait(false);
                    if (approval is { Ok: false })
                    {
                        var code = approval.Permission ?? "PERMISSION_DENIED";
                        var denied = $"check.command permission {code}: " + (approval.Message ?? "not executed");
                        checks.Add(new TodoEvidenceCheck("check.command", command, false, true, denied));
                        failures.Add(denied);
                        permission ??= code;
                        permissionMessage ??= approval.Message;
                        continue;
                    }
                    var result = await RunShellAsync(command, CheckTimeoutMs, ct).ConfigureAwait(false);
                    var expect = check.ExpectExit ?? 0;
                    // 非零期望（如「必须找不到某字符串」）时非零退出正是预期结果：只比对退出码。
                    var ok = result.ExitCode == expect && !result.TimedOut &&
                             !result.Output.Contains("Task Canceled", StringComparison.Ordinal);
                    var detail = $"exit={result.ExitCode?.ToString() ?? "-"} expect={expect} ms={result.Ms}" +
                                 (string.IsNullOrEmpty(result.Error) ? "" : " err=" + result.Error);
                    checks.Add(new TodoEvidenceCheck("check.command", command, ok, true, detail));
                    if (!ok) failures.Add($"check.command failed: {command} ({detail})");
                    break;
                }
                case TodoCheckKind.FileContains:
                {
                    var path = Resolve(check.Path);
                    if (path is null)
                    {
                        checks.Add(new TodoEvidenceCheck("check.fileContains", "(empty path)", false, true, "The check has no path"));
                        failures.Add("check.fileContains: the check has no path");
                        continue;
                    }
                    var (read, text, error) = ReadWorkspaceText(path);
                    if (!read)
                    {
                        checks.Add(new TodoEvidenceCheck("check.fileContains", check.Path!, false, true, error ?? "Read failed"));
                        failures.Add($"check.fileContains read failed: {check.Path}");
                        continue;
                    }
                    var found = Matches(text!, check.Pattern, out var patternError);
                    if (patternError is not null)
                    {
                        checks.Add(new TodoEvidenceCheck("check.fileContains", check.Path!, false, true, patternError));
                        failures.Add($"check.fileContains has an invalid pattern: {check.Path}");
                        continue;
                    }
                    var ok = check.Expect == TodoExpectation.Absent ? !found : found;
                    checks.Add(new TodoEvidenceCheck("check.fileContains", check.Path! +
                        (check.Expect == TodoExpectation.Absent ? "(must not contain)" : "(must contain)"), ok, true,
                        found ? "found" : "not found"));
                    if (!ok) failures.Add($"check.fileContains failed: {check.Path}");
                    break;
                }
            }
        }

        // §9.4：机器可核对的检查项优先。全部通过时，agent 没给证据也算完成。
        if (item.Checks.Count > 0)
        {
            foreach (var entry in evidence)
            {
                var (entryCheck, entryPermission, entryMessage) = await VerifyEvidenceAsync(item, entry, changedSince, ct)
                    .ConfigureAwait(false);
                checks.Add(entryCheck);
                if (entryPermission is not null)
                {
                    permission ??= entryPermission;
                    permissionMessage ??= entryMessage;
                }
            }
            var passed = !checks.Any(c => !c.Ok && c.Kind.StartsWith("check.", StringComparison.Ordinal));
            return new TodoVerificationResult(passed, false, checks, failures, permission, permissionMessage);
        }

        if (evidence.Count == 0)
        {
            failures.Add("No evidence was submitted; file checks need a path, command checks need a command");
            return new TodoVerificationResult(false, false, checks, failures, permission, permissionMessage);
        }

        var strong = 0;
        foreach (var entry in evidence)
        {
            var (check, entryPermission, entryMessage) = await VerifyEvidenceAsync(item, entry, changedSince, ct)
                .ConfigureAwait(false);
            checks.Add(check);
            if (entryPermission is not null)
            {
                permission ??= entryPermission;
                permissionMessage ??= entryMessage;
            }
            if (!check.Ok)
            {
                failures.Add($"{check.Kind} failed: {check.Target} ({check.Detail})");
                continue;
            }
            if (check.Strong) strong++;
            else if (check.Kind != "note") weak = true;
        }

        // 只有 note / 未执行的命令时仍是「无强证据」，允许完成但打待人工抽查标记。
        if (failures.Count == 0 && strong == 0) weak = true;
        return new TodoVerificationResult(failures.Count == 0, weak, checks, failures, permission, permissionMessage);
    }

    /// <summary>R4 执行点授权：命令真正要跑的那一刻才询问；没有审批面也返回可行动错误码。</summary>
    private async Task<CoaxCommandResult> AuthorizeCommandAsync(string action, string description, string command,
        CancellationToken ct)
    {
        if (_approveExecution is null)
            return CoaxCommandResult.PermissionGate("PERMISSION_REQUIRED",
                "Deferred command execution requires approval and no approval surface is available.");
        var summary = command.Length <= 120 ? command : command[..120] + "…";
        return await _approveExecution(action, description, summary, ct).ConfigureAwait(false);
    }

    private async Task<(TodoEvidenceCheck Check, string? Permission, string? Message)> VerifyEvidenceAsync(
        TodoItem item, TodoEvidence evidence, DateTimeOffset changedSince, CancellationToken ct)
    {
        switch (evidence.Kind)
        {
            case TodoEvidenceKind.File:
            {
                var path = Resolve(evidence.Path);
                if (path is null || !Backend.TryStat(path, out var isDir, out var size, out var ticks) || isDir)
                    return (new TodoEvidenceCheck("file", evidence.Path ?? "(empty path)", false, true,
                        "File does not exist"), null, null);
                var minBytes = evidence.MinBytes ?? 1;
                if (size < minBytes)
                    return (new TodoEvidenceCheck("file", evidence.Path!, false, true,
                        $"size {size} < {minBytes}"), null, null);
                if (evidence.ExpectChangedSinceStart)
                {
                    var mtime = new DateTime(ticks, DateTimeKind.Utc);
                    if (mtime < changedSince.UtcDateTime)
                        return (new TodoEvidenceCheck("file", evidence.Path!, false, true,
                            $"mtime {mtime:O} predates the start of this item {changedSince.UtcDateTime:O}"), null, null);
                }
                if (!string.IsNullOrEmpty(evidence.Contains))
                {
                    var (read, text, error) = ReadWorkspaceText(path);
                    if (!read)
                        return (new TodoEvidenceCheck("file", evidence.Path!, false, true, error ?? "Read failed"), null, null);
                    if (!text!.Contains(evidence.Contains, StringComparison.Ordinal))
                        return (new TodoEvidenceCheck("file", evidence.Path!, false, true,
                            "text does not contain " + evidence.Contains), null, null);
                }
                return (new TodoEvidenceCheck("file", evidence.Path!, true, true, $"bytes={size}"), null, null);
            }
            case TodoEvidenceKind.Command:
            {
                var command = evidence.Command?.Trim();
                if (string.IsNullOrEmpty(command))
                    return (new TodoEvidenceCheck("command", "(empty command)", false, true,
                        "Evidence has no command"), null, null);
                if (!_settings().AllowHostRerunCommands)
                    return (new TodoEvidenceCheck("command", command, true, false,
                        "Host re-run is off: not verified, downgraded to weak evidence"), null, null);
                var approval = await AuthorizeCommandAsync("todo.evidence",
                    "Run TODO evidence command: " + command, command, ct).ConfigureAwait(false);
                if (approval is { Ok: false })
                {
                    var code = approval.Permission ?? "PERMISSION_DENIED";
                    return (new TodoEvidenceCheck("command", command, false, true,
                        $"permission {code}: " + (approval.Message ?? "not executed")), code, approval.Message);
                }
                var timeout = Math.Clamp(evidence.TimeoutMs ?? CheckTimeoutMs, 5_000, 600_000);
                var result = await RunShellAsync(command, timeout, ct).ConfigureAwait(false);
                var expect = evidence.ExpectExit ?? 0;
                // 同检查项：非零期望时只认退出码，不等式只看退出码与超时。
                var ok = result.ExitCode == expect && !result.TimedOut;
                var detail = $"exit={result.ExitCode?.ToString() ?? "-"} expect={expect} ms={result.Ms}" +
                             (string.IsNullOrEmpty(result.Error) ? "" : " err=" + result.Error) +
                             "(re-run by the host)";
                return (new TodoEvidenceCheck("command", command, ok, true, detail), null, null);
            }
            case TodoEvidenceKind.Grep:
            {
                IReadOnlyList<string> paths = evidence.Paths.Count > 0
                    ? evidence.Paths
                    : [evidence.Path ?? "."];
                var resolved = paths.Select(Resolve).Where(p => p is not null).Select(p => p!).ToList();
                if (resolved.Count == 0)
                    return (new TodoEvidenceCheck("grep", evidence.Pattern ?? "(empty)", false, true,
                        "No scannable path"), null, null);
                var (found, scanned, hit) = Scan(resolved, evidence.Pattern);
                var ok = evidence.Expect == TodoExpectation.Absent ? !found : found;
                return (new TodoEvidenceCheck("grep", evidence.Pattern ?? "", ok, true,
                    $"scanned={scanned} hit={hit ?? "-"}"), null, null);
            }
            default:
                return (new TodoEvidenceCheck("note", (evidence.Text ?? "").Trim() is { Length: > 60 } note
                    ? note[..60] + "…" : evidence.Text ?? "", true, false, "recorded only"), null, null);
        }
    }

    private string? Resolve(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var trimmed = path.Trim();
        return Path.IsPathRooted(trimmed) ? trimmed : Path.GetFullPath(Path.Combine(_cwd, trimmed));
    }

    private (bool Ok, string? Text, string? Error) ReadWorkspaceText(string path)
    {
        try
        {
            if (!Backend.TryStat(path, out var isDir, out var length, out _))
                return (false, null, "File does not exist");
            if (isDir) return (false, null, "Path is a directory");
            if (length > MaxReadTextBytes)
                return (false, null, $"File too large ({length} bytes > {MaxReadTextBytes})");
            var bytes = Backend.ReadBytes(path, MaxReadTextBytes);
            if (bytes is null) return (false, null, "Read failed");
            return (true, new UTF8Encoding(false).GetString(bytes), null);
        }
        catch (Exception ex)
        {
            return (false, null, ex.GetType().Name + ": " + ex.Message);
        }
    }

    /// <summary>命令在工作区后端（本机或 SSH 远端主机）执行，返回合并输出与耗时。</summary>
    private async Task<(int? ExitCode, string Output, string Error, long Ms, bool TimedOut)> RunShellAsync(
        string command, int timeoutMs, CancellationToken ct)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var result = await Backend.ShellAsync(command, _cwd, timeoutMs, ct).ConfigureAwait(false);
            clock.Stop();
            var output = (result.Stdout ?? "") + (result.Stderr ?? "");
            return (result.TimedOut ? null : result.ExitCode, output, result.Stderr ?? "", clock.ElapsedMilliseconds,
                result.TimedOut);
        }
        catch (OperationCanceledException)
        {
            clock.Stop();
            return (null, "", "canceled", clock.ElapsedMilliseconds, true);
        }
        catch (Exception ex)
        {
            clock.Stop();
            return (null, "", ex.GetType().Name + ": " + ex.Message, clock.ElapsedMilliseconds, false);
        }
    }

    private static bool Matches(string text, string? pattern, out string? error)
    {
        error = null;
        if (string.IsNullOrEmpty(pattern)) return false;
        if (pattern.StartsWith("regex:", StringComparison.OrdinalIgnoreCase))
        {
            try { return Regex.IsMatch(text, pattern[6..]); }
            catch (Exception ex)
            {
                error = "Invalid regular expression: " + ex.Message;
                return false;
            }
        }
        return text.Contains(pattern, StringComparison.Ordinal);
    }

    /// <summary>递归扫描若干路径，命中一处即停；用于 grep 证据。</summary>
    private (bool Found, int Scanned, string? Hit) Scan(IReadOnlyList<string> paths, string? pattern)
    {
        if (string.IsNullOrEmpty(pattern)) return (false, 0, null);
        var scanned = 0;
        var queue = new Queue<string>(paths);
        while (queue.Count > 0 && scanned < MaxScanFiles)
        {
            var path = queue.Dequeue();
            if (!Backend.TryStat(path, out var isDir, out var length, out _)) continue;
            if (isDir)
            {
                IReadOnlyList<WorkspaceDirEntry> entries;
                try { entries = Backend.ListDirectory(path); }
                catch (Exception) { continue; }
                foreach (var entry in entries)
                {
                    var full = Path.Combine(path, entry.Name);
                    if (entry.IsDir)
                    {
                        if (ScanSkipDirs.Contains(entry.Name, StringComparer.OrdinalIgnoreCase)) continue;
                        queue.Enqueue(full);
                    }
                    else
                    {
                        queue.Enqueue(full);
                    }
                }
                continue;
            }
            scanned++;
            try
            {
                if (length > MaxScanFileBytes) continue;
                var bytes = Backend.ReadBytes(path, MaxScanFileBytes);
                if (bytes is null) continue;
                var text = new UTF8Encoding(false).GetString(bytes);
                if (Matches(text, pattern, out _)) return (true, scanned, path);
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[todo] grep 跳过 {path}：{ex.GetType().Name}");
            }
        }
        return (false, scanned, null);
    }
}
