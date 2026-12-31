using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Coax.Acp.Remote;

namespace Coax.Desktop.Services.Agent;

/// <summary>目录项投影：本机与 SSH 远端同形，供 <c>list_dir</c> 输出。</summary>
public sealed record WorkspaceDirEntry(string Name, bool IsDir, bool Hidden, long Length, long LastWriteUtcTicks);

/// <summary><c>shell_command</c> 的执行结果。</summary>
public sealed record WorkspaceShellResult(int ExitCode, string Stdout, string Stderr, bool TimedOut);

/// <summary>
/// Super 工具的工作区执行后端：文件 / 检索 / 命令一律经它落到当前执行环境
/// （本机直接 System.IO 与本地进程；SSH 模式转发到远端主机守护进程）。
/// </summary>
public interface IWorkspaceBackend
{
    bool IsRemote { get; }

    /// <summary>文件或目录是否存在；存在时给出类型 / 字节数与最后写入时间（UTC ticks）。</summary>
    bool TryStat(string path, out bool isDir, out long length, out long lastWriteUtcTicks);

    /// <summary>读取前 <paramref name="maxBytes"/> 字节（文件更大时截断）；文件不存在 / 失败返回 null。</summary>
    byte[]? ReadBytes(string path, long maxBytes);

    void WriteBytes(string path, byte[] bytes);

    void Delete(string path);

    void Move(string src, string dst);

    IReadOnlyList<WorkspaceDirEntry> ListDirectory(string path);

    Task<AgentGrepOutcome> GrepAsync(string root, string pattern, string? glob, int maxResults,
        CancellationToken ct);

    Task<WorkspaceShellResult> ShellAsync(string command, string workdir, int? timeoutMs, CancellationToken ct);
}

/// <summary>按当前执行环境取后端：SSH 已连接走远端，否则本机。</summary>
public static class WorkspaceBackends
{
    public static IWorkspaceBackend Current => SshRemote.Current is { IsConnected: true } remote
        ? new SshWorkspaceBackend(remote)
        : LocalWorkspaceBackend.Instance;
}

/// <summary>本机执行环境：System.IO + 本地进程。</summary>
public sealed class LocalWorkspaceBackend : IWorkspaceBackend
{
    public static LocalWorkspaceBackend Instance { get; } = new();

    private LocalWorkspaceBackend() { }

    public bool IsRemote => false;

    public bool TryStat(string path, out bool isDir, out long length, out long lastWriteUtcTicks)
    {
        isDir = false;
        length = 0;
        lastWriteUtcTicks = 0;
        try
        {
            if (Directory.Exists(path))
            {
                isDir = true;
                lastWriteUtcTicks = Directory.GetLastWriteTimeUtc(path).Ticks;
                return true;
            }
            var info = new FileInfo(path);
            if (!info.Exists) return false;
            length = info.Length;
            lastWriteUtcTicks = info.LastWriteTimeUtc.Ticks;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public byte[]? ReadBytes(string path, long maxBytes)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var stream = File.OpenRead(path);
            var length = (int)Math.Min(stream.Length, Math.Max(0, maxBytes));
            var buffer = new byte[length];
            var read = 0;
            while (read < length)
            {
                var n = stream.Read(buffer, read, length - read);
                if (n <= 0) break;
                read += n;
            }
            if (read == length) return buffer;
            var slice = new byte[read];
            Buffer.BlockCopy(buffer, 0, slice, 0, read);
            return slice;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public void WriteBytes(string path, byte[] bytes)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllBytes(path, bytes);
    }

    public void Delete(string path)
    {
        if (Directory.Exists(path)) Directory.Delete(path, true);
        else if (File.Exists(path)) File.Delete(path);
    }

    public void Move(string src, string dst)
    {
        var dir = Path.GetDirectoryName(dst);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        if (Directory.Exists(src)) Directory.Move(src, dst);
        else File.Move(src, dst);
    }

    public IReadOnlyList<WorkspaceDirEntry> ListDirectory(string path)
    {
        var list = new List<WorkspaceDirEntry>();
        foreach (var entry in Directory.EnumerateFileSystemEntries(path))
        {
            var isDir = Directory.Exists(entry);
            long length = 0;
            long ticks = 0;
            var hidden = false;
            try
            {
                if (isDir)
                {
                    var info = new DirectoryInfo(entry);
                    hidden = (info.Attributes & FileAttributes.Hidden) != 0;
                    ticks = info.LastWriteTimeUtc.Ticks;
                }
                else
                {
                    var info = new FileInfo(entry);
                    hidden = (info.Attributes & FileAttributes.Hidden) != 0;
                    length = info.Length;
                    ticks = info.LastWriteTimeUtc.Ticks;
                }
            }
            catch (Exception)
            {
                // 目录项在枚举与取属性之间被删：按零值投影。
            }
            list.Add(new WorkspaceDirEntry(Path.GetFileName(entry.TrimEnd('\\', '/')), isDir, hidden, length, ticks));
        }
        return list;
    }

    public Task<AgentGrepOutcome> GrepAsync(string root, string pattern, string? glob, int maxResults,
        CancellationToken ct) => AgentGrep.SearchAsync(root, pattern, glob, maxResults, ct);

    public async Task<WorkspaceShellResult> ShellAsync(string command, string workdir, int? timeoutMs,
        CancellationToken ct)
    {
        var (exe, args) = BuildShellInvocation(command);
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = workdir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        psi.Environment["NO_COLOR"] = "1";
        psi.Environment["CLICOLOR"] = "0";

        Process? process;
        try
        {
            process = Process.Start(psi);
        }
        catch (Exception ex)
        {
            return new WorkspaceShellResult(-1, "", "无法启动 shell：" + ex.Message, false);
        }
        if (process is null)
            return new WorkspaceShellResult(-1, "", "无法启动 shell：" + exe, false);

        using (process)
        {
            var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
            using var deadline = timeoutMs is { } ms
                ? CancellationTokenSource.CreateLinkedTokenSource(ct)
                : null;
            if (deadline is not null && timeoutMs is { } budget) deadline.CancelAfter(budget);

            var timedOut = false;
            try
            {
                await process.WaitForExitAsync(deadline?.Token ?? ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                timedOut = timeoutMs is > 0 && !ct.IsCancellationRequested;
                try
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                }
                catch (Exception)
                {
                    // 进程已退出。
                }
                try
                {
                    await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2))
                        .ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // 超时后不再等待。
                }
            }

            string stdout = "";
            string stderr = "";
            try { stdout = await stdoutTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
            catch (Exception) { /* 子进程仍持有管道：按已收集部分返回 */ }
            try { stderr = await stderrTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
            catch (Exception) { /* 同上 */ }

            if (timedOut)
            {
                stderr = (stderr.Length > 0 ? stderr + Environment.NewLine : "") +
                         $"[shell] timed out after {timeoutMs} ms";
                return new WorkspaceShellResult(-1, stdout, stderr, true);
            }
            if (ct.IsCancellationRequested)
                return new WorkspaceShellResult(-1, stdout, stderr, false);

            var exitCode = -1;
            try { exitCode = process.ExitCode; } catch (Exception) { /* 句柄失效 */ }
            return new WorkspaceShellResult(exitCode, stdout, stderr, false);
        }
    }

    /// <summary>与内置 shell_command 同口径：Windows 优先 pwsh，再回退 Windows PowerShell / cmd。</summary>
    private static (string Exe, IReadOnlyList<string> Args) BuildShellInvocation(string command)
    {
        if (!OperatingSystem.IsWindows())
        {
            var shell = Environment.GetEnvironmentVariable("SHELL");
            if (string.IsNullOrWhiteSpace(shell)) shell = "/bin/sh";
            return (shell, ["-c", command]);
        }

        var exe = ResolveWindowsShell();
        if (string.Equals(Path.GetFileName(exe), "cmd.exe", StringComparison.OrdinalIgnoreCase))
            return (exe, ["/c", command]);
        return (exe, ["-NoProfile", "-Command", WrapWindowsShellCommand(command)]);
    }

    private static string ResolveWindowsShell()
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "")
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim('"'), "pwsh.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch (Exception)
            {
                // PATH 里的非法目录项：跳过。
            }
        }
        var programFiles = Environment.GetEnvironmentVariable("ProgramFiles") ?? "";
        if (programFiles.Length > 0)
        {
            var pwsh = Path.Combine(programFiles, "PowerShell", "7", "pwsh.exe");
            if (File.Exists(pwsh)) return pwsh;
        }
        var windowsPowerShell = Path.Combine(
            Environment.GetEnvironmentVariable("SystemRoot") ?? "C:\\Windows",
            "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
        if (File.Exists(windowsPowerShell)) return windowsPowerShell;
        return Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe";
    }

    /// <summary>把命令包进 PowerShell 脚本：先钉 UTF-8 输出，再让外部命令的非零退出码穿透。</summary>
    private static string WrapWindowsShellCommand(string command)
    {
        const string postlude = """
            if (-not $?) {
                if ($LASTEXITCODE -is [int] -and $LASTEXITCODE -ne 0) {
                    exit $LASTEXITCODE
                }
                exit 1
            }

            """;
        var inner = command + (command.EndsWith('\n') ? "" : Environment.NewLine) + postlude;
        const string prelude = "[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false); . ([scriptblock]::Create(";
        if (inner.AsSpan().IndexOfAny("\u2018\u2019\u201A\u201B") >= 0)
        {
            var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(inner));
            return $"{prelude}[System.Text.Encoding]::UTF8.GetString([System.Convert]::FromBase64String('{encoded}')))";
        }
        return $"{prelude}'{inner.Replace("'", "''", StringComparison.Ordinal)}'))";
    }
}

/// <summary>SSH 远端执行环境：经 <see cref="SshRemote"/> 转发到远端主机守护进程。</summary>
public sealed class SshWorkspaceBackend : IWorkspaceBackend
{
    private static readonly string[] ExcludedDirectories = AgentGrep.ExcludedDirectories;
    private const int ScanFileLimit = 400;
    private const int ScanFileBytes = 8 * 1024 * 1024;
    private const int MaxTextChars = 400;

    private readonly SshRemote _remote;

    public SshWorkspaceBackend(SshRemote remote) => _remote = remote;

    public bool IsRemote => true;

    public bool TryStat(string path, out bool isDir, out long length, out long lastWriteUtcTicks)
    {
        isDir = false;
        length = 0;
        lastWriteUtcTicks = 0;
        try
        {
            var stat = _remote.Stat(path);
            if (!stat.Exists) return false;
            isDir = stat.IsDir;
            length = stat.Length;
            lastWriteUtcTicks = stat.LastWriteUtcTicks;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public byte[]? ReadBytes(string path, long maxBytes)
    {
        try
        {
            var stat = _remote.Stat(path);
            if (!stat.Exists || stat.IsDir) return null;
            var cap = (int)Math.Min(stat.Length, Math.Clamp(maxBytes, 0, int.MaxValue));
            if (cap <= 0) return [];
            return _remote.ReadHeadBytes(path, cap);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public void WriteBytes(string path, byte[] bytes) => _remote.WriteBytes(path, bytes);

    public void Delete(string path) => _remote.Delete(path);

    public void Move(string src, string dst) => _remote.Move(src, dst);

    public IReadOnlyList<WorkspaceDirEntry> ListDirectory(string path)
    {
        var entries = _remote.ListDirectory(path);
        var list = new List<WorkspaceDirEntry>(entries.Length);
        foreach (var entry in entries)
            list.Add(new WorkspaceDirEntry(entry.Name, entry.IsDir, entry.Hidden, entry.Length, entry.LastWriteUtcTicks));
        return list;
    }

    public Task<AgentGrepOutcome> GrepAsync(string root, string pattern, string? glob, int maxResults,
        CancellationToken ct) => Task.Run(() => GrepCoreAsync(root, pattern, glob, maxResults, ct), ct);

    private async Task<AgentGrepOutcome> GrepCoreAsync(string root, string pattern, string? glob, int maxResults,
        CancellationToken ct)
    {
        var limit = Math.Clamp(maxResults, 1, AgentGrep.MaxLimit);
        Regex regex;
        try
        {
            regex = new Regex(pattern, RegexOptions.Compiled, TimeSpan.FromMilliseconds(250));
        }
        catch (Exception ex)
        {
            return AgentGrepOutcome.Fail("ssh", "PATTERN_INVALID", "正则无效：" + ex.Message);
        }

        try
        {
            if (FindRipgrep(root) is { Length: > 0 } rg)
            {
                var outcome = await RunRipgrepAsync(rg, root, pattern, glob, limit, ct).ConfigureAwait(false);
                if (outcome is not null) return outcome;
            }
            return await ScanFilesAsync(root, regex, glob, limit, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return AgentGrepOutcome.Fail("ssh", "GREP_CANCELLED", "检索已取消");
        }
        catch (Exception ex)
        {
            return AgentGrepOutcome.Fail("ssh", "GREP_FAILED", "远端检索失败：" + ex.Message);
        }
    }

    /// <summary>探测远端 rg（<c>where.exe rg</c>）；找不到返回 null。</summary>
    private string? FindRipgrep(string root)
    {
        try
        {
            var probe = _remote.RunProcess("where.exe", ["rg"], root, null, 10_000);
            if (probe.ExitCode != 0) return null;
            var text = Encoding.UTF8.GetString(probe.Stdout).Trim().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var first = text.Length > 0 ? text[0].Trim() : "";
            return first.Length > 0 ? first : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task<AgentGrepOutcome?> RunRipgrepAsync(string rg, string root, string pattern, string? glob,
        int limit, CancellationToken ct)
    {
        var args = new List<string>
        {
            "--json", "--no-config", "--hidden", "--max-filesize=8M",
        };
        foreach (var dir in ExcludedDirectories)
        {
            args.Add("--glob");
            args.Add("!" + dir + "/");
        }
        if (!string.IsNullOrWhiteSpace(glob))
        {
            args.Add("--glob");
            args.Add(glob.Trim());
        }
        args.Add("-e");
        args.Add(pattern);
        args.Add(".");

        var result = await Task.Run(
            () => _remote.RunProcess(rg, args, root, null, 60_000), ct).ConfigureAwait(false);
        var stdout = Decode(result.Stdout);
        // rg：0 有命中 / 1 无命中 / 2 出错；-1 表示启动失败或超时（回退逐文件扫描）。
        if (result.ExitCode is not (0 or 1))
        {
            if (result.ExitCode == 2)
            {
                return AgentGrepOutcome.Fail("ssh-rg", "PATTERN_INVALID",
                    "ripgrep 退出码 2：" + TrimError(Decode(result.Stderr)));
            }
            return null;
        }

        var hits = new List<AgentGrepHit>();
        var truncated = false;
        foreach (var line in stdout.Split('\n'))
        {
            if (line.Length == 0) continue;
            if (TryParseRipgrepMatch(line, root, out var hit))
            {
                hits.Add(hit);
                if (hits.Count >= limit)
                {
                    truncated = true;
                    break;
                }
            }
        }
        return new AgentGrepOutcome(hits, truncated, "ssh-rg", null, null, null);
    }

    private static bool TryParseRipgrepMatch(string line, string root, out AgentGrepHit hit)
    {
        hit = null!;
        try
        {
            using var document = JsonDocument.Parse(line);
            var rootEvent = document.RootElement;
            if (!rootEvent.TryGetProperty("type", out var type) || type.GetString() != "match") return false;
            if (!rootEvent.TryGetProperty("data", out var data)) return false;
            if (!data.TryGetProperty("path", out var pathNode) ||
                !pathNode.TryGetProperty("text", out var pathText)) return false;
            var relative = pathText.GetString();
            if (string.IsNullOrEmpty(relative)) return false;
            if (!data.TryGetProperty("line_number", out var lineNode)) return false;
            var lineNumber = lineNode.GetInt32();
            var text = data.TryGetProperty("lines", out var lines) && lines.TryGetProperty("text", out var textNode)
                ? textNode.GetString() ?? string.Empty
                : string.Empty;
            text = text.TrimEnd('\n', '\r');

            var full = Path.GetFullPath(Path.Combine(root, relative));
            if (!AgentPaths.IsInside(root, full)) return false;
            hit = new AgentGrepHit(
                Path.GetRelativePath(root, full).Replace('\\', '/'),
                lineNumber,
                text.Length <= MaxTextChars ? text : text[..MaxTextChars] + "…");
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>无远端 rg 时的回退：远端文件清单 + 逐文件拉前 8 MB 在本机做正则扫描（有文件数上限）。</summary>
    private async Task<AgentGrepOutcome> ScanFilesAsync(string root, Regex regex, string? glob, int limit,
        CancellationToken ct)
    {
        var warning = "远端未找到 ripgrep（rg），回退逐文件扫描（最多 " + ScanFileLimit + " 个文件）";
        string[] files;
        try
        {
            files = _remote.WalkFiles(root, 60_000);
        }
        catch (Exception ex)
        {
            return AgentGrepOutcome.Fail("ssh-scan", "GREP_FAILED", "远端文件清单失败：" + ex.Message, warning);
        }

        var hits = new List<AgentGrepHit>();
        var visited = 0;
        var truncated = false;
        foreach (var relative in files)
        {
            ct.ThrowIfCancellationRequested();
            if (hits.Count >= limit) { truncated = true; break; }
            if (!MatchesGlob(relative, glob)) continue;
            if (visited >= ScanFileLimit) { truncated = true; break; }
            visited++;
            var full = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            var bytes = _remote.ReadHeadBytes(full, ScanFileBytes + 1);
            if (bytes is null || bytes.Length > ScanFileBytes) continue;
            var text = Encoding.UTF8.GetString(bytes);
            var lines = text.Split('\n');
            for (var i = 0; i < lines.Length && hits.Count < limit; i++)
            {
                var line = lines[i].TrimEnd('\r');
                if (!regex.IsMatch(line)) continue;
                hits.Add(new AgentGrepHit(
                    relative.Replace('\\', '/'),
                    i + 1,
                    line.Length <= MaxTextChars ? line : line[..MaxTextChars] + "…"));
            }
        }
        return new AgentGrepOutcome(hits, truncated || hits.Count >= limit, "ssh-scan", warning, null, null);
    }

    private static bool MatchesGlob(string relative, string? glob)
    {
        if (!string.IsNullOrWhiteSpace(glob))
        {
            var name = Path.GetFileName(relative);
            if (!FileSystemName.MatchesSimpleExpression(glob.Trim(), name, ignoreCase: true)) return false;
        }
        foreach (var segment in relative.Split('/', '\\'))
        {
            if (ExcludedDirectories.Contains(segment, StringComparer.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    public async Task<WorkspaceShellResult> ShellAsync(string command, string workdir, int? timeoutMs,
        CancellationToken ct)
    {
        // 远端 RunProcess 必须给超时：未指定时按 10 分钟兜底。
        var budget = timeoutMs is > 0 ? timeoutMs.Value : 600_000;
        var shellExe = string.IsNullOrWhiteSpace(_remote.Profile.ShellExe) ? "powershell.exe" : _remote.Profile.ShellExe;
        IReadOnlyList<string> args = Path.GetFileName(shellExe).Equals("cmd.exe", StringComparison.OrdinalIgnoreCase)
            ? ["/c", command]
            : ["-NoProfile", "-Command", WrapRemoteCommand(command)];
        var result = await Task.Run(
            () => _remote.RunProcess(shellExe, args, workdir, null, budget), ct).ConfigureAwait(false);
        var stdout = Decode(result.Stdout);
        var stderr = Decode(result.Stderr);
        var timedOut = result.ExitCode == -1 &&
                       stderr.Contains("[coax-remote] timed out after", StringComparison.Ordinal);
        return new WorkspaceShellResult(result.ExitCode, stdout, stderr, timedOut);
    }

    /// <summary>与内置 shell_command 同口径的 PowerShell 包装（UTF-8 输出 + 退出码穿透）。</summary>
    private static string WrapRemoteCommand(string command)
    {
        const string postlude = "if (-not $?) { if ($LASTEXITCODE -is [int] -and $LASTEXITCODE -ne 0) { exit $LASTEXITCODE }; exit 1 }";
        var inner = command + (command.EndsWith('\n') ? "" : "\n") + postlude;
        const string prelude = "[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false); . ([scriptblock]::Create(";
        if (inner.AsSpan().IndexOfAny("\u2018\u2019\u201A\u201B") >= 0)
        {
            var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(inner));
            return $"{prelude}[System.Text.Encoding]::UTF8.GetString([System.Convert]::FromBase64String('{encoded}')))";
        }
        return $"{prelude}'{inner.Replace("'", "''", StringComparison.Ordinal)}'))";
    }

    private static string Decode(byte[] bytes) =>
        bytes.Length == 0 ? "" : Encoding.UTF8.GetString(bytes);

    private static string TrimError(string text)
    {
        var trimmed = text.Trim();
        return trimmed.Length <= 512 ? trimmed : trimmed[..512] + "…";
    }
}
