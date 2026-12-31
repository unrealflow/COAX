using System.Net.Sockets;
using System.Text;
using ChatACP.WorkerServer.Core.Acp;

namespace Coax.Acp.Remote;

/// <summary>
/// SSH 远端 agent 的 ACP 双工连接：远端主机守护进程拉起 agent 进程并把 stdio 转发到
/// 经 SSH 端口转发建立的 TCP 流上；本类把回答应行之后的流包装成按行 JSON 的 <see cref="IAcpDuplex"/>。
/// </summary>
public sealed class SshAgentDuplex : IAcpDuplex, IAsyncDisposable
{
    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private readonly StreamReader _reader;
    private readonly StreamWriter _writer;
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    private SshAgentDuplex(TcpClient client)
    {
        _client = client;
        _stream = client.GetStream();
        _reader = new StreamReader(_stream, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false,
            bufferSize: 64 * 1024, leaveOpen: true);
        _writer = new StreamWriter(_stream, new UTF8Encoding(false), bufferSize: 64 * 1024, leaveOpen: true)
        {
            AutoFlush = true,
            NewLine = "\n",
        };
    }

    public static SshAgentDuplex Open(SshRemote remote, string exe, IReadOnlyList<string> args, string cwd,
        IReadOnlyDictionary<string, string>? env)
    {
        var client = remote.OpenAgentProcess(exe, args, cwd, env);
        return new SshAgentDuplex(client);
    }

    public async Task SendLineAsync(string line, CancellationToken ct = default)
    {
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _writer.WriteLineAsync(line.AsMemory(), ct).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task RunReadLoopAsync(Action<string> onLine, CancellationToken ct)
    {
        while (true)
        {
            string? line;
            try
            {
                line = await _reader.ReadLineAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception)
            {
                return;
            }
            if (line is null) return;
            if (line.Length == 0) continue;
            onLine(line);
        }
    }

    public async Task CloseAsync()
    {
        try { await _writer.DisposeAsync().ConfigureAwait(false); } catch (Exception) { /* 已断开 */ }
        try { await _stream.DisposeAsync().ConfigureAwait(false); } catch (Exception) { /* 已断开 */ }
        try { _client.Close(); } catch (Exception) { /* 已断开 */ }
    }

    public async ValueTask DisposeAsync()
    {
        _reader.Dispose();
        await _writer.DisposeAsync().ConfigureAwait(false);
        await _stream.DisposeAsync().ConfigureAwait(false);
        try { _client.Dispose(); } catch (Exception) { /* 已释放 */ }
        _writeGate.Dispose();
    }
}
