using System.ComponentModel;
using System.Diagnostics;

namespace Coax.Desktop.Services;

/// <summary>面板一行的 Claim 摘要：<see cref="Text"/> 给界面显示，<see cref="Claimed"/> 区分「有活属主」与无主。</summary>
public sealed record LeaderSessionClaimInfo(string Text, bool Claimed)
{
    public static readonly LeaderSessionClaimInfo None = new("No claim", false);
}

/// <summary>
/// 把 <c>~/.chatacp/grok-leader/sessions/&lt;sha1(normalizedCwd + "\0" + sessionId)&gt;.json</c>
/// 的归属声明翻译成面板可读的「哪个程序 · PID」。只读，不写 claim。
/// </summary>
public static class LeaderSessionClaimDisplay
{
    /// <summary>读一条 (sessionId, cwd) 的 claim 并翻译；无 claim / 已释放 / 属主进程已退出都算「无 Claim」。</summary>
    public static LeaderSessionClaimInfo Describe(string sessionId, string? cwd, string? rootDir = null)
    {
        if (string.IsNullOrEmpty(sessionId) || string.IsNullOrWhiteSpace(cwd)) return LeaderSessionClaimInfo.None;
        return Describe(Read(sessionId, cwd, rootDir));
    }

    /// <summary>按唯一键读 claim 文件；缺失 / 损坏 / 不可读返回 null。</summary>
    public static LeaderSessionClaim? Read(string sessionId, string cwd, string? rootDir = null)
    {
        var dir = rootDir ?? LeaderSessionClaimStore.RootDirForHome();
        var path = Path.Combine(dir, LeaderSessionClaimStore.ClaimKey(sessionId, cwd) + ".json");
        try
        {
            return File.Exists(path) ? LeaderSessionClaim.Parse(File.ReadAllText(path)) : null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static LeaderSessionClaimInfo Describe(LeaderSessionClaim? claim)
    {
        if (claim?.Owner is not { } owner) return LeaderSessionClaimInfo.None;
        var ownerAlive = LeaderSessionClaimStore.IsPidAlive(owner.Pid);
        if (claim.ReleasedAt is not null || !ownerAlive)
        {
            var why = claim.ReleasedAt is not null
                ? $"PID {owner.Pid} released"
                : $"Owner process PID {owner.Pid} exited";
            if (claim.Takeover is { } pending && pending.ByWindowId != owner.WindowId &&
                LeaderSessionClaimStore.IsPidAlive(pending.ByPid))
            {
                return new LeaderSessionClaimInfo(
                    $"Taking over: {ProgramName(pending.ByPid)} · PID {pending.ByPid} ({why})", true);
            }
            return new LeaderSessionClaimInfo($"No claim ({why})", false);
        }

        var text = $"Claim: {ProgramName(owner.Pid)} · PID {owner.Pid}";
        if (claim.Takeover is { } takeover && takeover.ByWindowId != owner.WindowId &&
            LeaderSessionClaimStore.IsPidAlive(takeover.ByPid))
        {
            text += $" · Takeover requested: {ProgramName(takeover.ByPid)} · PID {takeover.ByPid}";
        }
        return new LeaderSessionClaimInfo(text, true);
    }

    /// <summary>pid → 进程名（如 Coax.Desktop / Code）；查不到或已退出时退回 PID 文本。</summary>
    public static string ProgramName(int pid)
    {
        if (pid <= 0) return "Unknown program";
        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.HasExited) return $"PID {pid}";
            var name = process.ProcessName;
            return string.IsNullOrWhiteSpace(name) ? $"PID {pid}" : name!;
        }
        catch (ArgumentException)
        {
            return $"PID {pid}";
        }
        catch (InvalidOperationException)
        {
            return $"PID {pid}";
        }
        catch (Win32Exception)
        {
            return $"PID {pid}";
        }
    }
}
