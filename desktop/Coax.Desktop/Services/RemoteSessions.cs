using System.Text;
using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core.Acp;
using Coax.Acp.Remote;

namespace Coax.Desktop.Services;

/// <summary>
/// 会话历史（<c>~/.grok/sessions</c>）的远端访问：SSH 模式下在远端主机上用 PowerShell 扫描 / 重命名 / 删除，
/// 本机模式直接走 <see cref="GrokSessionDisk"/>。只覆盖历史列表、标题与删除三条路径。
/// </summary>
public static class RemoteSessions
{
    private static readonly object ListCacheGate = new();
    private static readonly Dictionary<string, (long At, List<GrokDiskSession> Items)> ListCache =
        new(StringComparer.OrdinalIgnoreCase);
    private const int ListCacheTtlMs = 3000;

    public static List<GrokDiskSession> List(string? cwd)
    {
        var remote = RemoteFs.Remote;
        if (remote is null)
            return SessionDiscovery.Merge(EnumerateLocal(cwd));

        var candidates = RemoteCandidates(cwd);
        var cacheKey = string.Join("\u0001", candidates);
        lock (ListCacheGate)
        {
            if (ListCache.TryGetValue(cacheKey, out var hit) &&
                Environment.TickCount64 - hit.At <= ListCacheTtlMs)
                return hit.Items.Select(Clone).ToList();
        }
        try
        {
            var script = BuildListScript(candidates);
            var stdout = RunScript(remote, script);
            var result = new List<GrokDiskSession>();
            foreach (var raw in stdout.Split('\n'))
            {
                var line = raw.Trim();
                if (!line.StartsWith("S|", StringComparison.Ordinal)) continue;
                var f = line.Split('|');
                if (f.Length < 8) continue;
                var sid = UnB64(f[1]);
                if (sid.Length == 0) continue;
                var session = new GrokDiskSession
                {
                    SessionId = sid,
                    Title = NullIfEmpty(UnB64(f[2]).Trim()),
                    Cwd = NullIfEmpty(UnB64(f[3])),
                    LoadCwd = NullIfEmpty(UnB64(f[3])),
                    CreatedAt = NullIfEmpty(UnB64(f[4])),
                    UpdatedAt = NullIfEmpty(UnB64(f[5])),
                    ModelId = NullIfEmpty(UnB64(f[6])),
                    NumMessages = int.TryParse(f[7], out var nm) ? nm : null,
                };
                if (candidates.Count > 0 && !string.IsNullOrEmpty(session.Cwd) &&
                    !candidates.Any(candidate => GrokSessionDisk.SameSessionCwd(session.Cwd, candidate)))
                    continue;
                result.Add(session);
            }
            var merged = SessionDiscovery.Merge(result);
            lock (ListCacheGate) ListCache[cacheKey] = (Environment.TickCount64, merged);
            return merged.Select(Clone).ToList();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine("[remote-sessions] list failed: " + ex.Message);
            return [];
        }
    }

    private static IEnumerable<GrokDiskSession> EnumerateLocal(string? cwd)
    {
        foreach (var b in SessionDiscovery.ReadBatches(cwd, SessionDiscovery.DefaultBatchFiles, 0, default))
            foreach (var s in b.Items) yield return s;
    }

    public static bool Rename(string sessionId, string title, string? cwd)
    {
        var remote = RemoteFs.Remote;
        if (remote is null) return GrokSessionDisk.RenameSession(sessionId, title, cwd);
        try
        {
            var script = BuildMutationScript("rename", sessionId, title, RemoteCandidates(cwd));
            var ok = RunScript(remote, script).Contains("OK", StringComparison.Ordinal);
            if (ok) ClearListCache();
            return ok;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine("[remote-sessions] rename failed: " + ex.Message);
            return false;
        }
    }

    public static bool Delete(string sessionId, string? cwd)
    {
        var remote = RemoteFs.Remote;
        if (remote is null) return GrokSessionDisk.DeleteSession(sessionId, cwd);
        try
        {
            var script = BuildMutationScript("delete", sessionId, null, RemoteCandidates(cwd));
            var ok = RunScript(remote, script).Contains("OK", StringComparison.Ordinal);
            if (ok) ClearListCache();
            return ok;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine("[remote-sessions] delete failed: " + ex.Message);
            return false;
        }
    }

    private static void ClearListCache()
    {
        lock (ListCacheGate) ListCache.Clear();
    }

    private static GrokDiskSession Clone(GrokDiskSession s) => new()
    {
        SessionId = s.SessionId,
        Cwd = s.Cwd,
        Title = s.Title,
        CreatedAt = s.CreatedAt,
        UpdatedAt = s.UpdatedAt,
        ModelId = s.ModelId,
        NumMessages = s.NumMessages,
        LoadCwd = s.LoadCwd,
    };

    private static string? NullIfEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;

    private static string UnB64(string s) =>
        s.Length == 0 ? "" : Encoding.UTF8.GetString(Convert.FromBase64String(s));

    private static string RunScript(SshRemote remote, string script)
    {
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var args = new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", encoded };
        var result = remote.RunProcess("powershell.exe", args, remote.Profile.Home, null, 30_000);
        if (result.ExitCode != 0)
        {
            var err = Encoding.UTF8.GetString(result.Stderr);
            throw new InvalidOperationException($"remote script exit={result.ExitCode}: {err}");
        }
        return Encoding.UTF8.GetString(result.Stdout);
    }

    /// <summary>远端扫描候选目录：工作区根 + 主从工作区槽位目录（.vscode/.wci/worktrees/dev*）。</summary>
    private static List<string> RemoteCandidates(string? cwd)
    {
        var list = new List<string>();
        if (string.IsNullOrEmpty(cwd)) return list;
        foreach (var candidate in SessionDiscovery.ExpandCwds(cwd))
        {
            if (string.IsNullOrEmpty(candidate)) continue;
            if (!list.Contains(candidate, StringComparer.OrdinalIgnoreCase)) list.Add(candidate);
        }
        return list;
    }

    private static string CandidateListScript(IReadOnlyList<string> cwds)
    {
        var names = new List<string>();
        foreach (var cwd in cwds)
        {
            foreach (var candidate in GrokSessionDisk.EncodeGrokSessionCwdCandidates(cwd))
            {
                if (!names.Contains(candidate, StringComparer.OrdinalIgnoreCase)) names.Add(candidate);
            }
        }
        if (names.Count == 0) return "@()";
        return "@(" + string.Join(",", names.Select(c => "'" + c.Replace("'", "''") + "'")) + ")";
    }

    private static string BuildListScript(IReadOnlyList<string> cwds) => """
$ProgressPreference = 'SilentlyContinue'
[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
$root = Join-Path $env:USERPROFILE '.grok\sessions'
if (-not (Test-Path -LiteralPath $root)) { exit 0 }
$cand = __CANDIDATES__
$dirs = New-Object System.Collections.ArrayList
foreach ($c in $cand) { $p = Join-Path $root $c; if (Test-Path -LiteralPath $p) { [void]$dirs.Add($p) } }
if ($dirs.Count -eq 0) { foreach ($d in (Get-ChildItem -LiteralPath $root -Directory -ErrorAction SilentlyContinue)) { [void]$dirs.Add($d.FullName) } }
function B64([string]$s) { if ($null -eq $s) { $s = '' }; return [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($s)) }
foreach ($d in $dirs) {
  foreach ($sd in (Get-ChildItem -LiteralPath $d -Directory -ErrorAction SilentlyContinue)) {
    $sf = Join-Path $sd.FullName 'summary.json'
    if (-not (Test-Path -LiteralPath $sf)) { continue }
    try {
      $j = Get-Content -LiteralPath $sf -Raw -Encoding UTF8 | ConvertFrom-Json
      $sid = ''
      if ($j.info -and $j.info.id) { $sid = [string]$j.info.id }
      if (-not $sid) { $sid = $sd.Name }
      $title = ''
      if ($j.session_summary) { $title = ([string]$j.session_summary).Trim() }
      $cwd2 = ''
      if ($j.info -and $j.info.cwd) { $cwd2 = [string]$j.info.cwd }
      $nm = ''
      if ($null -ne $j.num_chat_messages) { $nm = [string]$j.num_chat_messages } elseif ($null -ne $j.num_messages) { $nm = [string]$j.num_messages }
      Write-Output ('S|' + (B64 $sid) + '|' + (B64 $title) + '|' + (B64 $cwd2) + '|' + (B64 ([string]$j.created_at)) + '|' + (B64 ([string]$j.updated_at)) + '|' + (B64 ([string]$j.current_model_id)) + '|' + $nm)
    } catch { }
  }
}
""".Replace("__CANDIDATES__", CandidateListScript(cwds));

    private static string BuildMutationScript(string action, string sessionId, string? title,
        IReadOnlyList<string> cwds)
    {
        var sid = sessionId.Replace("'", "''");
        var ttl = (title ?? "").Replace("'", "''");
        var template = """
$ProgressPreference = 'SilentlyContinue'
[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
$root = Join-Path $env:USERPROFILE '.grok\sessions'
$sid = '__SID__'
$cand = __CANDIDATES__
$dirs = New-Object System.Collections.ArrayList
foreach ($c in $cand) { $p = Join-Path $root $c; if (Test-Path -LiteralPath $p) { [void]$dirs.Add($p) } }
if ($dirs.Count -eq 0 -and (Test-Path -LiteralPath $root)) { foreach ($d in (Get-ChildItem -LiteralPath $root -Directory -ErrorAction SilentlyContinue)) { [void]$dirs.Add($d.FullName) } }
$found = $null
foreach ($d in $dirs) {
  foreach ($sd in (Get-ChildItem -LiteralPath $d -Directory -ErrorAction SilentlyContinue)) {
    $sf = Join-Path $sd.FullName 'summary.json'
    if (-not (Test-Path -LiteralPath $sf)) { continue }
    try {
      $j = Get-Content -LiteralPath $sf -Raw -Encoding UTF8 | ConvertFrom-Json
      $id = ''
      if ($j.info -and $j.info.id) { $id = [string]$j.info.id }
      if (-not $id) { $id = $sd.Name }
      if ($id -eq $sid) { $found = $sf; break }
    } catch { }
  }
  if ($found) { break }
}
if (-not $found) { Write-Output 'NO'; exit 0 }
if ('__ACTION__' -eq 'rename') {
  try {
    $j = Get-Content -LiteralPath $found -Raw -Encoding UTF8 | ConvertFrom-Json
    $j.session_summary = '__TITLE__'
    $j.updated_at = [DateTime]::UtcNow.ToString('o')
    $json = $j | ConvertTo-Json -Depth 20
    $tmp = $found + '.tmp'
    [IO.File]::WriteAllText($tmp, $json, (New-Object System.Text.UTF8Encoding($false)))
    Move-Item -LiteralPath $tmp -Destination $found -Force
    Write-Output 'OK'
  } catch { Write-Output 'NO' }
} else {
  try {
    Remove-Item -LiteralPath (Split-Path -Parent $found) -Recurse -Force -ErrorAction Stop
    Write-Output 'OK'
  } catch { Write-Output 'NO' }
}
""";
        return template
            .Replace("__SID__", sid)
            .Replace("__CANDIDATES__", CandidateListScript(cwds))
            .Replace("__ACTION__", action)
            .Replace("__TITLE__", ttl);
    }
}
