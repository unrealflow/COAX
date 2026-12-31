using System.Security.Cryptography;
using System.Text;
using Coax.Acp.Leader;

namespace Coax.Acp.Remote;

/// <summary>
/// 远端 Windows <c>grok agent leader</c> 的接入：按 SSH 目标固定 socket 路径（同名命名管道经
/// <see cref="GrokLeaderEndpoint.LeaderPipeName"/> 推导），由远端主机守护进程拉起并持有；
/// 会话经 SSH 端口转发 + 远端中继（<c>relay</c>）连接命名管道。
/// </summary>
public static class SshRemoteLeader
{
    public static string SocketPath(SshRemote remote)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            remote.Options.Target.ToLowerInvariant())))[..8];
        return Path.Combine(remote.Profile.LocalAppData, "Coax", "leader", $"coax-remote-{key}.sock");
    }

    public static string PipeName(SshRemote remote) =>
        GrokLeaderEndpoint.LeaderPipeName(SocketPath(remote), windows: true);

    public static int EnsureStarted(SshRemote remote, string grokExecutable,
        IReadOnlyDictionary<string, string>? env, string cwd, Action<string>? log)
    {
        if (string.IsNullOrWhiteSpace(grokExecutable))
            throw new SshRemoteException("远端未找到 grok 可执行文件（~/.grok/bin/grok.exe 与 PATH 均不存在）");
        var socket = SocketPath(remote);
        var pipe = GrokLeaderEndpoint.LeaderPipeName(socket, windows: true);
        log?.Invoke($"[remote-leader] ensure socket={socket} pipe={pipe} exe={grokExecutable}");
        return remote.EnsureLeader(grokExecutable, socket, pipe, cwd, env);
    }

    public static async Task<GrokLeaderClient> ConnectAsync(SshRemote remote, LeaderCapabilities capabilities,
        string clientType, Action<string>? log, CancellationToken ct)
    {
        var pipe = PipeName(remote);
        var client = remote.OpenRelay(pipe);
        var stream = client.GetStream();
        try
        {
            var leader = await GrokLeaderClient.ConnectStreamAsync(stream, "ssh:" + pipe, capabilities,
                clientType, log: log, ct: ct).ConfigureAwait(false);
            return leader;
        }
        catch
        {
            try { await stream.DisposeAsync().ConfigureAwait(false); } catch { /* best effort */ }
            try { client.Dispose(); } catch { /* best effort */ }
            throw;
        }
    }
}
