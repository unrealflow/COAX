using ChatACP.WorkerServer.Core.Acp;

namespace Coax.Acp.Leader;

/// <summary>
/// 把 <see cref="GrokLeaderClient"/> 的 ACP 帧通道包成 <see cref="IAcpDuplex"/>：
/// 写侧发 <c>{type:"acp",payload}</c> 帧，读侧把 <c>AcpLine</c> 事件喂回 AcpClient。
/// leader 进程不归本连接所有，<see cref="CloseAsync"/> 只关管道。
/// </summary>
public sealed class LeaderDuplex(GrokLeaderClient client) : IAcpDuplex
{
    private readonly GrokLeaderClient _client = client;

    public string Address => _client.Address;

    public Task SendLineAsync(string line, CancellationToken ct = default) =>
        _client.SendAcpLineAsync(line, ct);

    public async Task RunReadLoopAsync(Action<string> onLine, CancellationToken ct)
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnLine(string line) => onLine(line);
        void OnClosed(string reason) => closed.TrySetResult();
        void OnFatal(string reason) => closed.TrySetResult();

        _client.AcpLine += OnLine;
        _client.Closed += OnClosed;
        _client.ProtocolError += OnFatal;
        using var reg = ct.Register(() => closed.TrySetCanceled(ct));
        try
        {
            await closed.Task.ConfigureAwait(false);
        }
        finally
        {
            _client.AcpLine -= OnLine;
            _client.Closed -= OnClosed;
            _client.ProtocolError -= OnFatal;
        }
    }

    public async Task CloseAsync()
    {
        await _client.DisposeAsync().ConfigureAwait(false);
    }
}
