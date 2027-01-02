using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Net;
using System.Net.Sockets;
using System.Text;
using ChatACP.WorkerServer.Core.Workers;

namespace Coax.Acp.Remote;

/// <summary>远程模式连接失败（SSH 认证 / 远端主机编译启动 / 隧道建立）。</summary>
public sealed class SshRemoteException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>SSH 远端连接参数：直接给 <c>[user@]host</c> 或 ssh config 里的 Host 别名。</summary>
public sealed class SshConnectionOptions
{
    public required string Target { get; init; }
    public int? Port { get; init; }
    public string? IdentityFile { get; init; }
    public int ConnectTimeoutSeconds { get; init; } = 10;
}

/// <summary>远端主机探测结果（hello 应答）。</summary>
public sealed record SshHostProfile(
    string Home,
    string LocalAppData,
    string GrokExecutable,
    string ShellExe);

public sealed record SshStatInfo(bool Exists, bool IsDir, long Length, long LastWriteUtcTicks,
    bool IsReparsePoint = false);

public sealed record SshDirEntry(string Name, bool IsDir, bool Hidden, long Length, long LastWriteUtcTicks);

public sealed record SshProcessResult(int ExitCode, byte[] Stdout, byte[] Stderr);

/// <summary>
/// 一条 <c>ssh -R</c> 反向端口转发：远端 127.0.0.1:&lt;RemotePort&gt; 经 SSH 隧道落到本机
/// <c>127.0.0.1:&lt;localPort&gt;</c>。用于 SSH 模式下把本机 loopback 服务（宿主工具桥 / MCP）
/// 暴露给远端 agent 会话；Dispose 杀掉独立 ssh 进程即撤销。
/// </summary>
public sealed class SshReverseForward : IDisposable
{
    private readonly Process _process;

    internal SshReverseForward(Process process, int remotePort)
    {
        _process = process;
        RemotePort = remotePort;
    }

    public int RemotePort { get; }

    public string Url => "http://127.0.0.1:" + RemotePort.ToString(CultureInfo.InvariantCulture);

    /// <summary>转发进程是否仍在运行；退出的隧道不能继续复用。</summary>
    public bool IsAlive
    {
        get
        {
            try { return !_process.HasExited; }
            catch (Exception) { return false; }
        }
    }

    public void Dispose()
    {
        try
        {
            if (!_process.HasExited) _process.Kill(entireProcessTree: true);
        }
        catch (Exception)
        {
            // 已退出 / 已释放
        }
        try { _process.Dispose(); } catch (Exception) { /* 已释放 */ }
    }
}

public sealed record SshTermReadResult(bool Exited, int? ExitCode, int Offset, bool Truncated, string Chunk);

/// <summary>
/// SSH 远端模式（对标 VS Code Remote-SSH 的最小可用形态）：
/// 远端主机守护进程 <c>coax-remote-*.exe</c> 只监听 127.0.0.1，本机通过 <c>ssh -N -L</c> 隧道访问，
/// 所有文件 / 进程 / 终端 / leader / 会话操作都转发到远端执行。远端主机经 WMI 脱离 SSH 会话常驻，
/// 因此多条连接与多个 COAX 实例可共享同一远端主机。
/// </summary>
public sealed class SshRemote
{
    private const int GrokInstallTimeoutMs = 15 * 60 * 1000;
    private static readonly object Gate = new();
    private static readonly object LeaderGate = new();
    private static readonly SemaphoreSlim GrokInstallGate = new(1, 1);

    private readonly SshConnectionOptions _options;
    private readonly Action<string>? _log;
    private readonly HashSet<string> _ownedLeaderPipes = new(StringComparer.OrdinalIgnoreCase);

    private string _stateToken = "";
    private int _remotePort;
    private int _remotePid;
    private int _localPort;
    private Process? _tunnel;
    private string _tunnelLog = "";
    private bool _disposed;
    private readonly object _rpcGate = new();
    private readonly object _rpcWriteGate = new();
    private readonly object _rpcPendingGate = new();
    private readonly object _tunnelGate = new();
    private readonly Dictionary<int, TaskCompletionSource<string>> _rpcPending = new();
    private TcpClient? _rpcClient;
    private NetworkStream? _rpcStream;
    private Thread? _rpcReader;
    private int _nextRpcId;

    private SshRemote(SshConnectionOptions options, Action<string>? log)
    {
        _options = options;
        _log = log;
    }

    /// <summary>当前生效的 SSH 远端连接；null = 本机模式。</summary>
    public static SshRemote? Current { get; private set; }

    public static bool IsActive => Current is { IsConnected: true };

    public bool IsConnected { get; private set; }

    public SshConnectionOptions Options => _options;

    public SshHostProfile Profile { get; private set; } = new("", "", "", "cmd.exe");

    public string SshExecutable { get; } = ResolveSshExecutable();

    /// <summary>建立远端连接：上传并编译守护进程 → 经 WMI 启动 → 建 ssh 端口转发隧道 → hello + 安装 HostIo。</summary>
    public static SshRemote Connect(SshConnectionOptions options, Action<string>? log = null)
    {
        var remote = new SshRemote(options, log);
        remote.StartCore();
        lock (Gate) Current = remote;
        remote.InstallHostIo();
        log?.Invoke($"[ssh] connected target={options.Target} remotePid={remote._remotePid} port={remote._remotePort} local={remote._localPort}");
        return remote;
    }

    public static void Shutdown()
    {
        SshRemote? remote;
        lock (Gate)
        {
            remote = Current;
            Current = null;
        }
        remote?.Dispose();
    }

    private void StartCore()
    {
        var source = RemoteHostSource.Source;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source)))[..12].ToLowerInvariant();

        // 0) 远端 Windows 的默认终端（OpenSSH DefaultShell）必须是 pwsh；能自动改就改，失败则提示用户并中止。
        EnsureDefaultShellIsPwsh();

        // 1) 远端已编译（按源码哈希命名）则跳过传输与编译。
        var check = RunSshCaptured(BuildCompileCheckScript(hash), 30_000);
        var checkOut = Encoding.UTF8.GetString(check.Stdout);
        if (!checkOut.Contains("PRESENT", StringComparison.Ordinal))
        {
            UploadSource(hash, GzipBase64(source));
            var compile = RunSshCaptured(BuildCompileScript(hash), 90_000);
            var compileOut = Encoding.UTF8.GetString(compile.Stdout);
            var compileErr = Encoding.UTF8.GetString(compile.Stderr).Trim();
            if (!compileOut.Contains("COMPILE-OK", StringComparison.Ordinal))
                throw new SshRemoteException($"远端主机编译失败（exit={compile.ExitCode}）：{compileOut.Trim()} {compileErr}");
        }

        // 2) 确保远端主机在跑（WMI 脱离 ssh 会话常驻），输出状态行。
        var ensure = RunSshCaptured(BuildEnsureScript(), 40_000);
        string? stateLine = null;
        var outText = Encoding.UTF8.GetString(ensure.Stdout);
        foreach (var raw in outText.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("COAXSTATE|", StringComparison.Ordinal)) stateLine = line;
            if (line.StartsWith("BOOTERR|", StringComparison.Ordinal))
                throw new SshRemoteException("远端主机引导失败：" + line["BOOTERR|".Length..]);
        }
        if (stateLine is null)
        {
            var errText = Encoding.UTF8.GetString(ensure.Stderr).Trim();
            var tail = errText.Length > 600 ? errText[^600..] : errText;
            throw new SshRemoteException($"SSH 连接失败（exit={ensure.ExitCode}）：{tail}");
        }
        var parts = stateLine.Split('|');
        if (parts.Length < 5 || !int.TryParse(parts[1], out var pid) || !int.TryParse(parts[2], out var port))
            throw new SshRemoteException("远端主机状态行格式非法：" + stateLine);
        _remotePid = pid;
        _remotePort = port;
        _stateToken = parts[3];

        StartTunnel();
        Profile = Hello();
        IsConnected = true;
    }

    private void EnsureDefaultShellIsPwsh()
    {
        var result = RunSshCaptured(BuildEnsureDefaultShellScript(), 30_000);
        var stdout = Encoding.UTF8.GetString(result.Stdout);
        string[]? fields = null;
        foreach (var raw in stdout.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("SHELL|", StringComparison.Ordinal)) fields = line.Split('|');
        }
        if (fields is null || fields.Length < 3)
        {
            var err = Encoding.UTF8.GetString(result.Stderr).Trim();
            var tail = TailOf(stdout, err);
            if (result.ExitCode == 255 || tail.Length == 0)
                throw new SshRemoteException(
                    $"SSH 连接失败（exit={result.ExitCode}）：请检查目标、端口、身份文件与主机密钥" +
                    (tail.Length > 0 ? "；" + tail : ""));
            throw new SshRemoteException($"检测远端默认终端失败（exit={result.ExitCode}）：{tail}");
        }
        var status = fields[1];
        if (status is "OK" or "FIXED")
        {
            _log?.Invoke($"[ssh] remote default shell {status} {fields[2]}");
            return;
        }
        var pwshPath = fields.Length > 2 && fields[2].Length > 0 ? fields[2] : "pwsh.exe";
        var reason = fields.Length > 3 && fields[3].Length > 0 ? fields[3] : "未知原因";
        throw new SshRemoteException(
            "远端 Windows 默认终端不是 pwsh，且自动修改失败（" + reason + "）。" +
            "请以管理员身份在远端执行：" +
            $"Set-ItemProperty -Path 'HKLM:\\SOFTWARE\\OpenSSH' -Name DefaultShell -Value '{pwshPath}' -Force" +
            "（未安装 PowerShell 7 时先安装 pwsh），修改完成后重新启动 COAX SSH 模式。");
    }

    private static string TailOf(string stdout, string stderr)
    {
        var text = (stdout.Trim() + " " + stderr.Trim()).Trim();
        return text.Length > 400 ? text[^400..] : text;
    }

    private static string BuildEnsureDefaultShellScript() => """
$ProgressPreference = 'SilentlyContinue'
[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
$key = 'HKLM:\SOFTWARE\OpenSSH'
$pwsh = Join-Path $env:ProgramFiles 'PowerShell\7\pwsh.exe'
if (-not (Test-Path -LiteralPath $pwsh)) {
  $cmd = Get-Command pwsh.exe -ErrorAction SilentlyContinue
  if ($cmd) { $pwsh = $cmd.Source }
}
if (-not (Test-Path -LiteralPath $pwsh)) { Write-Output 'SHELL|NEEDS_USER|pwsh.exe|未找到 PowerShell 7 (pwsh.exe)'; exit 0 }
$cur = ''
try { $cur = [string](Get-ItemProperty -Path $key -Name DefaultShell -ErrorAction Stop).DefaultShell } catch { }
if ($cur -and ([IO.Path]::GetFileName($cur) -ieq 'pwsh.exe')) { Write-Output ('SHELL|OK|' + $cur); exit 0 }
$err = ''
try {
  if (-not (Test-Path -LiteralPath $key)) { New-Item -Path $key -Force -ErrorAction Stop | Out-Null }
  Set-ItemProperty -Path $key -Name DefaultShell -Value $pwsh -ErrorAction Stop
} catch { $err = $_.Exception.Message }
$after = ''
try { $after = [string](Get-ItemProperty -Path $key -Name DefaultShell -ErrorAction Stop).DefaultShell } catch { }
if ($after -and ([IO.Path]::GetFileName($after) -ieq 'pwsh.exe')) { Write-Output ('SHELL|FIXED|' + $after); exit 0 }
if (-not $err) { $err = '注册表写入后回读不是 pwsh' }
Write-Output ('SHELL|NEEDS_USER|' + $pwsh + '|' + $err)
""";

    private static string GzipBase64(string text)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            gz.Write(bytes, 0, bytes.Length);
        }
        return Convert.ToBase64String(ms.ToArray());
    }

    private void UploadSource(string hash, string gzB64)
    {
        const int chunkSize = 1800;
        for (var offset = 0; offset < gzB64.Length; offset += chunkSize)
        {
            var chunk = gzB64.Substring(offset, Math.Min(chunkSize, gzB64.Length - offset));
            var call = offset == 0
                ? $"[IO.File]::WriteAllText($p, '{chunk}', (New-Object Text.UTF8Encoding($false)))"
                : $"[IO.File]::AppendAllText($p, '{chunk}', (New-Object Text.UTF8Encoding($false)))";
            var script =
                "$ProgressPreference = 'SilentlyContinue'\n" +
                "$d = Join-Path $env:LOCALAPPDATA 'Coax\\bin'\n" +
                "New-Item -ItemType Directory -Force -Path $d | Out-Null\n" +
                $"$p = Join-Path $d 'coax-remote-{hash}.b64'\n" +
                call + "\n";
            var r = RunSshCaptured(script, 20_000);
            if (r.ExitCode != 0)
                throw new SshRemoteException($"上传远端主机源码失败（exit={r.ExitCode}）：{Encoding.UTF8.GetString(r.Stderr).Trim()}");
        }
    }

    private static string BuildCompileCheckScript(string hash) => $$"""
$ProgressPreference = 'SilentlyContinue'
$exe = Join-Path $env:LOCALAPPDATA ('Coax\bin\coax-remote-{{hash}}.exe')
if (Test-Path -LiteralPath $exe) { Write-Output 'PRESENT' } else { Write-Output 'MISSING' }
""";

    private static string BuildCompileScript(string hash) => $$"""
$ProgressPreference = 'SilentlyContinue'
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
$dir = Join-Path $env:LOCALAPPDATA 'Coax\bin'
$exe = Join-Path $dir 'coax-remote-{{hash}}.exe'
$b64 = Join-Path $dir 'coax-remote-{{hash}}.b64'
try {
  $bytes = [Convert]::FromBase64String([IO.File]::ReadAllText($b64))
  $ms = New-Object IO.MemoryStream(,$bytes)
  $gz = New-Object IO.Compression.GZipStream($ms, [IO.Compression.CompressionMode]::Decompress)
  $sr = New-Object IO.StreamReader($gz, [Text.Encoding]::UTF8)
  $src = $sr.ReadToEnd(); $sr.Close()
  $tmp = $exe + '.' + $PID + '.tmp.exe'
  Add-Type -TypeDefinition $src -OutputAssembly $tmp -OutputType ConsoleApplication -ErrorAction Stop
  Move-Item -LiteralPath $tmp -Destination $exe -Force
} catch {
  Write-Output ('BOOTERR|compile: ' + $_.Exception.Message)
  exit 4
}
Remove-Item -LiteralPath $b64 -ErrorAction SilentlyContinue
Write-Output 'COMPILE-OK'
""";

    private static string BuildEnsureScript() => """
$ProgressPreference = 'SilentlyContinue'
[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
$local = $env:LOCALAPPDATA
$bin = Join-Path $local 'Coax\bin'
$exeFile = Get-ChildItem -LiteralPath $bin -Filter 'coax-remote-*.exe' | Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
if (-not $exeFile) { Write-Output 'BOOTERR|no remote host exe'; exit 4 }
$exe = $exeFile.FullName
$statePath = Join-Path $local 'Coax\remote-host-v1.txt'
$alive = $false
$oldPid = 0; $port = 0; $token = ''
if (Test-Path -LiteralPath $statePath) {
  try {
    $lines = @(Get-Content -LiteralPath $statePath)
    if ($lines.Count -ge 3) {
      $oldPid = [int]$lines[0]; $port = [int]$lines[1]; $token = [string]$lines[2]
      $stateExe = ''; if ($lines.Count -ge 4) { $stateExe = [string]$lines[3] }
      if ($stateExe -eq $exe -and (Get-Process -Id $oldPid -ErrorAction SilentlyContinue)) {
        $c = New-Object System.Net.Sockets.TcpClient
        try {
          $ar = $c.BeginConnect('127.0.0.1', $port, $null, $null)
          if ($ar.AsyncWaitHandle.WaitOne(1200)) { $c.EndConnect($ar); $alive = $true }
        } catch { } finally { $c.Close() }
      }
    }
  } catch { }
}
if (-not $alive) {
  if ($oldPid -gt 0) { try { & taskkill.exe /PID $oldPid /T /F *> $null } catch { } }
  Remove-Item -LiteralPath $statePath -Force -ErrorAction SilentlyContinue
  $startup = ([wmiclass]'Win32_ProcessStartup').CreateInstance()
  $startup.ShowWindow = 0
  $r = ([wmiclass]'Win32_Process').Create('"' + $exe + '"', $env:USERPROFILE, $startup)
  if ($r.ReturnValue -ne 0) { Write-Output ('BOOTERR|wmi rc=' + $r.ReturnValue); exit 5 }
  $waited = 0
  while ($waited -lt 12000 -and -not (Test-Path -LiteralPath $statePath)) { Start-Sleep -Milliseconds 100; $waited += 100 }
  if (-not (Test-Path -LiteralPath $statePath)) { Write-Output 'BOOTERR|state file not written'; exit 6 }
  Start-Sleep -Milliseconds 120
  $lines = @(Get-Content -LiteralPath $statePath)
  $oldPid = [int]$lines[0]; $port = [int]$lines[1]; $token = [string]$lines[2]
}
Write-Output ('COAXSTATE|' + $oldPid + '|' + $port + '|' + $token + '|' + $exe)
""";

    private static string ResolveSshExecutable()
    {
        var overridePath = Environment.GetEnvironmentVariable("COAX_SSH");
        if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath)) return overridePath;
        var systemSsh = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "OpenSSH", "ssh.exe");
        if (File.Exists(systemSsh)) return systemSsh;
        return "ssh";
    }

    private string BuildSshArgs(bool tty, string extraBeforeTarget, string logLevel = "ERROR")
    {
        var sb = new StringBuilder();
        sb.Append(tty ? "-tt " : "-T ");
        sb.Append("-o BatchMode=yes ");
        sb.Append("-o ConnectTimeout=").Append(_options.ConnectTimeoutSeconds.ToString(CultureInfo.InvariantCulture)).Append(' ');
        sb.Append("-o StrictHostKeyChecking=accept-new ");
        sb.Append("-o ServerAliveInterval=30 ");
        sb.Append("-o ServerAliveCountMax=3 ");
        sb.Append("-o LogLevel=").Append(logLevel).Append(' ');
        if (_options.Port is int port) sb.Append("-p ").Append(port.ToString(CultureInfo.InvariantCulture)).Append(' ');
        if (!string.IsNullOrWhiteSpace(_options.IdentityFile))
            sb.Append("-i \"").Append(_options.IdentityFile!.Replace("\"", "\\\"")).Append("\" ");
        if (extraBeforeTarget.Length > 0) sb.Append(extraBeforeTarget).Append(' ');
        sb.Append('"').Append(_options.Target.Replace("\"", "\\\"")).Append('"');
        return sb.ToString();
    }

    private string TempDir
    {
        get
        {
            var dir = Path.Combine(Path.GetTempPath(), "coax-ssh");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    private static string QuoteBatch(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";

    /// <summary>
    /// 一次性 SSH 命令：Windows OpenSSH 不能可靠地以管道作为 stdin/stdout 与 GUI 互通，
    /// 这里经 cmd 批处理把 stdin 设为 NUL、stdout/stderr 落到本地临时文件再读回。
    /// 远端 PowerShell 脚本经 -EncodedCommand 传入，调用方保持脚本足够短（cmd 行上限 8191）。
    /// </summary>
    private (int ExitCode, byte[] Stdout, byte[] Stderr) RunSshCaptured(string powerShellScript, int timeoutMs)
    {
        var stamp = Guid.NewGuid().ToString("N")[..8];
        var bat = Path.Combine(TempDir, "run-" + stamp + ".cmd");
        var outFile = Path.Combine(TempDir, "out-" + stamp + ".txt");
        var errFile = Path.Combine(TempDir, "err-" + stamp + ".txt");
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(powerShellScript));
        var remoteCommand = "powershell -NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + encoded;
        var args = BuildSshArgs(tty: false, "");
        var content =
            "@echo off\r\n" +
            QuoteBatch(SshExecutable) + " " + args + " " + remoteCommand + " < NUL" +
            " > " + QuoteBatch(outFile) + " 2> " + QuoteBatch(errFile) + "\r\n";
        File.WriteAllText(bat, content, new UTF8Encoding(false));
        try
        {
            var psi = new ProcessStartInfo(Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe")
            {
                Arguments = "/d /s /c \"\"" + bat + "\" > NUL 2>&1\"",
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var proc = Process.Start(psi) ?? throw new SshRemoteException("无法启动 cmd 执行 ssh");
            var finished = proc.WaitForExit(timeoutMs);
            if (!finished)
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* 退出竞态 */ }
                throw new SshRemoteException($"SSH 命令超时（{timeoutMs} ms）");
            }
            var outBytes = File.Exists(outFile) ? File.ReadAllBytes(outFile) : [];
            var errBytes = File.Exists(errFile) ? File.ReadAllBytes(errFile) : [];
            return (proc.ExitCode, outBytes, errBytes);
        }
        finally
        {
            try { File.Delete(bat); } catch { /* 临时文件 */ }
            try { File.Delete(outFile); } catch { /* 临时文件 */ }
            try { File.Delete(errFile); } catch { /* 临时文件 */ }
        }
    }

    /// <summary>
    /// 开一条反向端口转发：远端自动分配 loopback 端口并映射到本机 <paramref name="localPort"/>。
    /// 需要 sshd 允许远程转发（OpenSSH 默认允许）；失败返回 null，调用方退化到「远端不下发」。
    /// </summary>
    public SshReverseForward? OpenReverseForward(int localPort, Action<string>? log = null)
    {
        if (!IsConnected || localPort <= 0) return null;
        Process? process = null;
        try
        {
            var args = BuildSshArgs(tty: false,
                "-N -o ExitOnForwardFailure=yes -R 127.0.0.1:0:127.0.0.1:" +
                localPort.ToString(CultureInfo.InvariantCulture), logLevel: "INFO");
            var psi = new ProcessStartInfo(SshExecutable)
            {
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            process = Process.Start(psi);
            if (process is null) return null;
            _ = process.StandardOutput.ReadToEndAsync();
            var remotePort = 0;
            var deadline = Environment.TickCount64 + 10_000;
            while (Environment.TickCount64 < deadline)
            {
                var remaining = Math.Max(50, (int)(deadline - Environment.TickCount64));
                string? line;
                try
                {
                    line = process.StandardError.ReadLineAsync()
                        .WaitAsync(TimeSpan.FromMilliseconds(remaining)).GetAwaiter().GetResult();
                }
                catch (TimeoutException) { break; }
                if (line is null) break;
                log?.Invoke("[ssh] reverse: " + line);
                const string marker = "Allocated port ";
                var at = line.IndexOf(marker, StringComparison.Ordinal);
                if (at >= 0)
                {
                    var rest = line[(at + marker.Length)..];
                    var end = rest.IndexOf(' ');
                    var token = end < 0 ? rest : rest[..end];
                    if (int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) &&
                        parsed > 0)
                    {
                        remotePort = parsed;
                        break;
                    }
                }
            }
            if (remotePort <= 0)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (Exception) { /* 退出竞态 */ }
                try { process.Dispose(); } catch (Exception) { /* 释放竞态 */ }
                log?.Invoke($"[ssh] reverse forward failed localPort={localPort}（远端未分配端口）");
                return null;
            }
            // 继续排空 stderr，避免管道缓冲区写满卡住 ssh 进程。
            _ = Task.Run(async () =>
            {
                try
                {
                    while (await process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } tail)
                        log?.Invoke("[ssh] reverse: " + tail);
                }
                catch (Exception)
                {
                    // 进程退出 / 关闭
                }
            });
            log?.Invoke($"[ssh] reverse forward ready remote=127.0.0.1:{remotePort} -> local=127.0.0.1:{localPort}");
            return new SshReverseForward(process, remotePort);
        }
        catch (Exception ex)
        {
            try { if (process is { HasExited: false }) process.Kill(entireProcessTree: true); } catch (Exception) { /* 退出竞态 */ }
            try { process?.Dispose(); } catch (Exception) { /* 释放竞态 */ }
            log?.Invoke("[ssh] reverse forward failed: " + ex.Message);
            return null;
        }
    }

    private void StartTunnel()
    {
        lock (_tunnelGate)
        {
            StartTunnelCore();
        }
    }

    private void StartTunnelCore()
    {
        StopTunnelCore();
        _localPort = PickFreeLoopbackPort();
        var stamp = Guid.NewGuid().ToString("N")[..8];
        var bat = Path.Combine(TempDir, "tunnel-" + stamp + ".cmd");
        _tunnelLog = Path.Combine(TempDir, "tunnel-" + stamp + ".log");
        var tunnelArg = "-L 127.0.0.1:" + _localPort.ToString(CultureInfo.InvariantCulture) +
                        ":127.0.0.1:" + _remotePort.ToString(CultureInfo.InvariantCulture);
        // 不用 -N：实测 Windows OpenSSH 9.5 在 -N 下单个端口转发请求往返约 31ms；
        // 保留一个长驻远程会话（ping）让转发路径即时唤醒（约 0.5-1ms）。
        var args = BuildSshArgs(tty: false, "-T -o ExitOnForwardFailure=yes " + tunnelArg)
                   + " cmd /d /c ping -n 86400 127.0.0.1";
        var content =
            "@echo off\r\n" +
            QuoteBatch(SshExecutable) + " " + args + " > NUL 2> " + QuoteBatch(_tunnelLog) + "\r\n";
        File.WriteAllText(bat, content, new UTF8Encoding(false));
        var psi = new ProcessStartInfo(Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe")
        {
            Arguments = "/d /s /c \"\"" + bat + "\" > NUL 2>&1\"",
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        _tunnel = Process.Start(psi) ?? throw new SshRemoteException("无法启动 ssh 隧道");
        var deadline = Environment.TickCount64 + 15_000;
        Exception? last = null;
        while (Environment.TickCount64 < deadline)
        {
            if (_tunnel.HasExited)
            {
                var log = File.Exists(_tunnelLog) ? File.ReadAllText(_tunnelLog).Trim() : "";
                throw new SshRemoteException($"SSH 端口转发隧道退出（exit={_tunnel.ExitCode}）：{log}");
            }
            try
            {
                var reply = CallRpc(new[] { "ping", B64(_stateToken) }, 1500);
                if (reply.StartsWith("pong\t", StringComparison.Ordinal))
                {
                    _log?.Invoke("[ssh] rpc channel established (persistent)");
                    return;
                }
                last = new SshRemoteException("ping 应答异常：" + reply);
            }
            catch (Exception ex)
            {
                last = ex;
                ResetRpc();
                Thread.Sleep(60);
            }
        }
        var errLog = File.Exists(_tunnelLog) ? File.ReadAllText(_tunnelLog).Trim() : "";
        throw new SshRemoteException("SSH 隧道未能在 15 s 内连通：" + errLog, last);
    }

    private void StopTunnel()
    {
        lock (_tunnelGate)
        {
            StopTunnelCore();
        }
    }

    private void StopTunnelCore()
    {
        ResetRpc();
        if (_tunnel is null) return;
        try { if (!_tunnel.HasExited) _tunnel.Kill(entireProcessTree: true); } catch { /* 已退出 */ }
        try { _tunnel.Dispose(); } catch { /* 已释放 */ }
        _tunnel = null;
    }

    private static int PickFreeLoopbackPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static string B64(string? text) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(text ?? ""));

    private static string UnB64(string? text) =>
        string.IsNullOrEmpty(text) ? "" : Encoding.UTF8.GetString(Convert.FromBase64String(text));

    private static string ReadLine(NetworkStream stream)
    {
        var ms = new MemoryStream();
        while (true)
        {
            var b = stream.ReadByte();
            if (b < 0) return ms.Length == 0 ? "" : Encoding.UTF8.GetString(ms.ToArray());
            if (b == '\n') break;
            if (b != '\r') ms.WriteByte((byte)b);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private void EnsureRpcConnected()
    {
        lock (_rpcGate)
        {
            if (_rpcClient is { Connected: true } && _rpcStream is not null) return;
            DisposeRpcLocked();
            var client = new TcpClient();
            var connect = client.BeginConnect(IPAddress.Loopback, _localPort, null, null);
            if (!connect.AsyncWaitHandle.WaitOne(5000))
            {
                client.Dispose();
                throw new IOException("local tunnel connect timeout");
            }
            try { client.EndConnect(connect); }
            catch { client.Dispose(); throw; }
            client.NoDelay = true;
            client.ReceiveTimeout = 10_000;
            client.SendTimeout = 10_000;
            NetworkStream stream;
            try
            {
                stream = client.GetStream();
                var hello = Encoding.UTF8.GetBytes("rpc\t" + B64(_stateToken) + "\n");
                stream.Write(hello, 0, hello.Length);
                stream.Flush();
                var reply = ReadLine(stream);
                if (!reply.StartsWith("ok", StringComparison.Ordinal))
                    throw new IOException("rpc handshake failed: " + reply);
                client.ReceiveTimeout = 0;
                client.SendTimeout = 0;
            }
            catch
            {
                try { client.Close(); } catch { /* best effort */ }
                throw;
            }
            _rpcClient = client;
            _rpcStream = stream;
            _rpcReader = new Thread(() => RpcReadLoop(stream))
            {
                IsBackground = true,
                Name = "coax-ssh-rpc",
            };
            _rpcReader.Start();
        }
    }

    private void DisposeRpcLocked()
    {
        var client = _rpcClient;
        var stream = _rpcStream;
        _rpcClient = null;
        _rpcStream = null;
        _rpcReader = null;
        try { stream?.Dispose(); } catch { /* best effort */ }
        try { client?.Close(); } catch { /* best effort */ }
    }

    private void ResetRpc()
    {
        lock (_rpcGate) DisposeRpcLocked();
        TaskCompletionSource<string>[] pending;
        lock (_rpcPendingGate)
        {
            pending = [.. _rpcPending.Values];
            _rpcPending.Clear();
        }
        foreach (var tcs in pending)
            tcs.TrySetException(new IOException("ssh rpc connection closed"));
    }

    private void FailRpcConnection(NetworkStream stream, Exception error)
    {
        TcpClient? client;
        lock (_rpcGate)
        {
            if (!ReferenceEquals(_rpcStream, stream)) return;
            client = _rpcClient;
            _rpcClient = null;
            _rpcStream = null;
            _rpcReader = null;
        }
        try { stream.Dispose(); } catch { /* best effort */ }
        try { client?.Close(); } catch { /* best effort */ }
        TaskCompletionSource<string>[] pending;
        lock (_rpcPendingGate)
        {
            pending = [.. _rpcPending.Values];
            _rpcPending.Clear();
        }
        foreach (var tcs in pending) tcs.TrySetException(error);
    }

    private void RpcReadLoop(NetworkStream stream)
    {
        var buffer = new byte[64 * 1024];
        var line = new MemoryStream();
        try
        {
            while (true)
            {
                var n = stream.Read(buffer, 0, buffer.Length);
                if (n <= 0) break;
                var start = 0;
                for (var i = 0; i < n; i++)
                {
                    if (buffer[i] != (byte)'\n') continue;
                    line.Write(buffer, start, i - start);
                    if (line.Length > 0 && line.GetBuffer()[line.Length - 1] == (byte)'\r')
                        line.SetLength(line.Length - 1);
                    var text = Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length);
                    line.SetLength(0);
                    DispatchRpcLine(text);
                    start = i + 1;
                }
                if (start < n) line.Write(buffer, start, n - start);
            }
            FailRpcConnection(stream, new IOException("ssh rpc closed by remote host"));
        }
        catch (Exception ex)
        {
            FailRpcConnection(stream, ex);
        }
    }

    private void DispatchRpcLine(string text)
    {
        var tab = text.IndexOf('\t');
        if (tab <= 0) return;
        if (!int.TryParse(text[..tab], out var id)) return;
        var payload = text[(tab + 1)..];
        TaskCompletionSource<string>? tcs;
        lock (_rpcPendingGate)
        {
            if (!_rpcPending.Remove(id, out tcs)) return;
        }
        tcs.TrySetResult(payload);
    }

    private string CallRpc(string[] fields, int timeoutMs)
    {
        EnsureRpcConnected();
        var id = Interlocked.Increment(ref _nextRpcId);
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_rpcPendingGate) _rpcPending[id] = tcs;
        var bytes = Encoding.UTF8.GetBytes(id + "\t" + string.Join('\t', fields) + "\n");
        try
        {
            lock (_rpcWriteGate)
            {
                var stream = _rpcStream ?? throw new IOException("ssh rpc not connected");
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush();
            }
            if (!tcs.Task.Wait(timeoutMs))
            {
                lock (_rpcPendingGate) _rpcPending.Remove(id);
                throw new TimeoutException("remote rpc timeout");
            }
            if (tcs.Task.IsFaulted)
                throw tcs.Task.Exception?.InnerException ?? new IOException("ssh rpc failed");
            var reply = tcs.Task.Result;
            if (reply.StartsWith("err\t", StringComparison.Ordinal))
                throw new SshRemoteException(UnB64(reply["err\t".Length..]));
            return reply;
        }
        catch
        {
            lock (_rpcPendingGate) _rpcPending.Remove(id);
            throw;
        }
    }

    private string Call(params string[] fields) => CallWithTimeout(120_000, fields);

    private string CallWithTimeout(int timeoutMs, params string[] fields)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return CallRpc(fields, timeoutMs);
            }
            catch (SshRemoteException)
            {
                throw;
            }
            catch (Exception ex) when (!_disposed && attempt < 2)
            {
                _log?.Invoke($"[ssh] RPC 请求失败（attempt {attempt + 1}），重试：{ex.Message}");
                if (attempt == 1) StartTunnel();
                else
                {
                    ResetRpc();
                    Thread.Sleep(40);
                }
            }
        }
    }

    private TcpClient OpenStream(params string[] fields)
    {
        var line = string.Join('\t', fields);
        var client = new TcpClient();
        var connect = client.BeginConnect(IPAddress.Loopback, _localPort, null, null);
        if (!connect.AsyncWaitHandle.WaitOne(5000)) { client.Dispose(); throw new SshRemoteException("SSH 隧道连接超时"); }
        client.EndConnect(connect);
        var stream = client.GetStream();
        var data = Encoding.UTF8.GetBytes(line + "\n");
        stream.Write(data, 0, data.Length);
        stream.Flush();
        var reply = ReadLine(stream);
        if (!reply.StartsWith("ok", StringComparison.Ordinal))
        {
            client.Dispose();
            throw new SshRemoteException(reply.StartsWith("err\t", StringComparison.Ordinal)
                ? UnB64(reply["err\t".Length..])
                : "远端主机拒绝连接：" + reply);
        }
        return client;
    }

    // ───────────────────────────── 协议封装 ─────────────────────────────

    private SshHostProfile Hello()
    {
        var reply = Call("hello", B64(_stateToken));
        var f = reply.Split('\t');
        if (f.Length < 5) throw new SshRemoteException("hello 应答字段不足：" + reply);
        return new SshHostProfile(UnB64(f[1]), UnB64(f[2]), UnB64(f[3]), UnB64(f[4]));
    }

    /// <summary>
    /// 确保远端主机有可用的 grok：缺失时在远端运行官方安装脚本并更新 <see cref="Profile"/>。
    /// 同步阻塞（长超时），async 调用方应放进 <see cref="Task.Run(Action)"/> 在后台线程执行。
    /// </summary>
    public string EnsureGrokExecutable(Action<string>? log)
    {
        if (!string.IsNullOrWhiteSpace(Profile.GrokExecutable)) return Profile.GrokExecutable;

        GrokInstallGate.Wait();
        try
        {
            if (!string.IsNullOrWhiteSpace(Profile.GrokExecutable)) return Profile.GrokExecutable;
            log?.Invoke("[remote] grok not found; installing on host...");
            var reply = CallWithTimeout(GrokInstallTimeoutMs + 60_000, "grok.install", B64(_stateToken));
            var tab = reply.IndexOf('\t');
            if (tab < 0) throw new SshRemoteException("远端 grok.install 应答格式非法：" + reply);
            var path = UnB64(reply[(tab + 1)..]);
            if (string.IsNullOrWhiteSpace(path))
                throw new SshRemoteException("远端 grok.install 未返回可执行文件路径");
            Profile = new SshHostProfile(Profile.Home, Profile.LocalAppData, path, Profile.ShellExe);
            log?.Invoke("[remote] grok installed at " + path);
            return path;
        }
        finally
        {
            GrokInstallGate.Release();
        }
    }

    public SshStatInfo Stat(string path)
    {
        var reply = Call("fs.stat", B64(_stateToken), B64(path));
        var f = reply.Split('\t');
        return new SshStatInfo(f[1] == "1", f[2] == "1",
            long.TryParse(f[3], out var len) ? len : 0,
            long.TryParse(f[4], out var ticks) ? ticks : 0,
            f.Length > 5 && f[5] == "1");
    }

    public bool Exists(string path)
    {
        var reply = Call("fs.exists", B64(_stateToken), B64(path));
        return reply.EndsWith("\t1", StringComparison.Ordinal);
    }

    public SshDirEntry[] ListDirectory(string path)
    {
        var reply = Call("fs.list", B64(_stateToken), B64(path));
        var f = reply.Split('\t');
        var count = int.Parse(f[1], CultureInfo.InvariantCulture);
        var list = new List<SshDirEntry>(count);
        var idx = 2;
        for (var i = 0; i < count; i++, idx += 5)
        {
            list.Add(new SshDirEntry(
                UnB64(f[idx]), f[idx + 1] == "1", f[idx + 2] == "1",
                long.TryParse(f[idx + 3], out var len) ? len : 0,
                long.TryParse(f[idx + 4], out var ticks) ? ticks : 0));
        }
        return list.ToArray();
    }

    public byte[]? ReadBytes(string path, int maxBytes = 64 * 1024 * 1024)
    {
        try
        {
            var reply = Call("fs.read", B64(_stateToken), B64(path), maxBytes.ToString(CultureInfo.InvariantCulture));
            var tab = reply.IndexOf('\t');
            return tab < 0 ? [] : Convert.FromBase64String(reply[(tab + 1)..]);
        }
        catch (SshRemoteException ex) when (ex.Message.Contains("file not found", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
    }

    public byte[]? ReadHeadBytes(string path, int maxBytes)
    {
        try
        {
            var reply = Call("fs.head", B64(_stateToken), B64(path), maxBytes.ToString(CultureInfo.InvariantCulture));
            var tab = reply.IndexOf('\t');
            return tab < 0 ? [] : Convert.FromBase64String(reply[(tab + 1)..]);
        }
        catch (SshRemoteException)
        {
            return null;
        }
    }

    public void WriteBytes(string path, byte[] bytes)
    {
        Call("fs.write", B64(_stateToken), B64(path), Convert.ToBase64String(bytes));
    }

    public void AppendBytes(string path, byte[] bytes)
    {
        Call("fs.append", B64(_stateToken), B64(path), Convert.ToBase64String(bytes));
    }

    /// <summary>远端目录树最新文件 mtime（UTC ticks）与是否因上限截断；无文件返回 0。</summary>
    public (bool Truncated, long LatestTicks) LatestWriteTicks(string root, string skipCsv, int maxEntries)
    {
        var reply = Call("fs.latest", B64(_stateToken), B64(root), B64(skipCsv),
            maxEntries.ToString(CultureInfo.InvariantCulture));
        var f = reply.Split('\t');
        return (f.Length > 1 && f[1] == "1", f.Length > 2 && long.TryParse(f[2], out var ticks) ? ticks : 0);
    }

    public void CreateDirectory(string path) => Call("fs.mkdir", B64(_stateToken), B64(path));

    public void Move(string src, string dst) => Call("fs.move", B64(_stateToken), B64(src), B64(dst));

    public void Delete(string path) => Call("fs.delete", B64(_stateToken), B64(path));

    public string[] WalkFiles(string root, int limit)
    {
        var reply = Call("fs.walk", B64(_stateToken), B64(root), limit.ToString(CultureInfo.InvariantCulture));
        var f = reply.Split('\t');
        var count = int.Parse(f[1], CultureInfo.InvariantCulture);
        var list = new string[count];
        for (var i = 0; i < count; i++) list[i] = UnB64(f[i + 2]);
        return list;
    }

    public SshProcessResult RunProcess(string exe, IReadOnlyList<string> args, string cwd,
        IReadOnlyDictionary<string, string>? env, int timeoutMs)
    {
        var fields = new List<string>
        {
            "run", B64(_stateToken), B64(exe), B64(cwd),
            timeoutMs.ToString(CultureInfo.InvariantCulture),
        };
        AppendEnv(fields, env);
        fields.Add(args.Count.ToString(CultureInfo.InvariantCulture));
        foreach (var a in args) fields.Add(B64(a));
        var reply = CallWithTimeout(timeoutMs + 30_000, fields.ToArray());
        var f = reply.Split('\t');
        return new SshProcessResult(
            int.TryParse(f[1], out var code) ? code : -1,
            string.IsNullOrEmpty(f[2]) ? [] : Convert.FromBase64String(f[2]),
            string.IsNullOrEmpty(f[3]) ? [] : Convert.FromBase64String(f[3]));
    }

    private static void AppendEnv(List<string> fields, IReadOnlyDictionary<string, string>? env)
    {
        if (env is null)
        {
            fields.Add("0");
            return;
        }
        fields.Add(env.Count.ToString(CultureInfo.InvariantCulture));
        foreach (var kv in env)
        {
            fields.Add(B64(kv.Key));
            fields.Add(B64(kv.Value));
        }
    }

    /// <summary>打开一条远端 agent 连接（应答行 ok 之后的流为 ACP NDJSON）。</summary>
    public TcpClient OpenAgentProcess(string exe, IReadOnlyList<string> args, string cwd,
        IReadOnlyDictionary<string, string>? env)
    {
        var fields = new List<string> { "agent", B64(_stateToken), B64(exe), B64(cwd) };
        AppendEnv(fields, env);
        fields.Add(args.Count.ToString(CultureInfo.InvariantCulture));
        foreach (var a in args) fields.Add(B64(a));
        return OpenStream(fields.ToArray());
    }

    public TcpClient OpenRelay(string pipeName) =>
        OpenStream("relay", B64(_stateToken), B64(pipeName));

    public int EnsureLeader(string grokExe, string socketPath, string pipeName, string cwd,
        IReadOnlyDictionary<string, string>? env)
    {
        var fields = new List<string> { "leader.ensure", B64(_stateToken), B64(grokExe), B64(socketPath), B64(pipeName), B64(cwd) };
        AppendEnv(fields, env);
        var reply = Call(fields.ToArray());
        var f = reply.Split('\t');
        var pid = int.TryParse(f[1], out var p) ? p : 0;
        lock (LeaderGate) _ownedLeaderPipes.Add(pipeName);
        return pid;
    }

    public string TermStart(string exe, IReadOnlyList<string> args, string cwd,
        IReadOnlyDictionary<string, string>? env)
    {
        var fields = new List<string> { "term.start", B64(_stateToken), B64(exe), B64(cwd) };
        AppendEnv(fields, env);
        fields.Add(args.Count.ToString(CultureInfo.InvariantCulture));
        foreach (var a in args) fields.Add(B64(a));
        var reply = Call(fields.ToArray());
        var f = reply.Split('\t');
        return f[1];
    }

    public SshTermReadResult TermRead(string id, int offset)
    {
        var reply = Call("term.read", B64(_stateToken), B64(id), offset.ToString(CultureInfo.InvariantCulture));
        var f = reply.Split('\t');
        int? exitCode = int.TryParse(f[2], out var code) ? code : null;
        return new SshTermReadResult(
            f[1] == "1",
            exitCode,
            int.TryParse(f[3], out var newOffset) ? newOffset : offset,
            f[4] == "1",
            UnB64(f[5]));
    }

    public void TermKill(string id) => Call("term.kill", B64(_stateToken), B64(id));

    public void TermFree(string id)
    {
        try { Call("term.free", B64(_stateToken), B64(id)); }
        catch (SshRemoteException) { /* 远端终端已结束 */ }
    }

    /// <summary>安装反向文件桥的远端适配（HostIo）。</summary>
    private void InstallHostIo()
    {
        HostIo.FileExistsHook = path =>
        {
            try { var st = Stat(path); return st.Exists && !st.IsDir; }
            catch { return false; }
        };
        HostIo.DirectoryExistsHook = path =>
        {
            try { var st = Stat(path); return st.Exists && st.IsDir; }
            catch { return false; }
        };
        HostIo.ExistsHook = path =>
        {
            try { return Exists(path); }
            catch { return false; }
        };
        HostIo.ReadBytesHook = path => ReadBytes(path);
        HostIo.WriteBytesHook = (path, bytes) => WriteBytes(path, bytes);
        HostIo.AppendBytesHook = (path, bytes) => AppendBytes(path, bytes);
        HostIo.CreateDirectoryHook = path => CreateDirectory(path);
        HostIo.ListFilesHook = path =>
        {
            try
            {
                return ListDirectory(path)
                    .Where(entry => !entry.IsDir)
                    .Select(entry => new HostFileEntry(
                        Path.Combine(path, entry.Name), entry.Length,
                        new DateTimeOffset(entry.LastWriteUtcTicks, TimeSpan.Zero).ToUnixTimeMilliseconds()))
                    .ToArray();
            }
            catch (Exception)
            {
                return [];
            }
        };
        HostIo.DeleteFileHook = path => Delete(path);
        HostIo.MoveHook = (from, to) => Move(from, to);
    }

    private static void ClearHostIo()
    {
        HostIo.FileExistsHook = null;
        HostIo.DirectoryExistsHook = null;
        HostIo.ExistsHook = null;
        HostIo.ReadBytesHook = null;
        HostIo.WriteBytesHook = null;
        HostIo.AppendBytesHook = null;
        HostIo.CreateDirectoryHook = null;
        HostIo.ListFilesHook = null;
        HostIo.DeleteFileHook = null;
        HostIo.MoveHook = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        IsConnected = false;
        string[] pipes;
        lock (LeaderGate)
        {
            pipes = [.. _ownedLeaderPipes];
            _ownedLeaderPipes.Clear();
        }
        // 先停远端 leader（每个调用经隧道），再停隧道；顺序反了就只能留给远端主机超时。
        foreach (var pipe in pipes)
        {
            try { Call("leader.stop", B64(_stateToken), B64(pipe)); }
            catch { /* 退出竞态 */ }
        }
        StopTunnel();
        ClearHostIo();
    }
}
