using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using Coax.Acp;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// B2-2（C-03）：AcpHostTransport 确定性错误立即抛出并保留原文、瞬时失败按总时间预算重试、
/// ResolveHostPath 按当前 baseDir 的配置与 TFM 推导开发态回退。
/// </summary>
public sealed class B2aAcpHostTransportTests : IDisposable
{
    private readonly string _root;

    public B2aAcpHostTransportTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "coax-b2a-host-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        AcpHostTransport.ConnectBudgetMsForTest = 0;
        AcpHostTransport.ResolveHostPathForTest = null;
        try { Directory.Delete(_root, true); } catch (Exception) { /* 临时目录 */ }
    }

    [Fact]
    public async Task ConnectPipe_HostRejected_IsDeterministic_And_PreservesOriginalError()
    {
        var pipe = "coax-b2a-reject-" + Guid.NewGuid().ToString("N");
        using var server = new PipeServer(pipe, _ => "{\"ok\":false,\"error\":\"spawn failed\"}");
        var started = Environment.TickCount64;
        var ex = await Assert.ThrowsAsync<AcpHostConnectException>(() =>
            AcpHostTransport.ConnectPipeAsync(pipe, "cmd", ["/c", "exit"], _root, new Dictionary<string, string>()));
        Assert.Equal(AcpHostConnectFailureKind.HostRejected, ex.Kind);
        Assert.True(ex.IsDeterministic);
        Assert.Equal("spawn failed", ex.Message);
        Assert.Equal(1, server.Connections);
        Assert.True(Environment.TickCount64 - started < 2_000);
    }

    [Fact]
    public async Task ConnectPipe_Transient_Retries_Until_Host_Accepts()
    {
        var pipe = "coax-b2a-retry-" + Guid.NewGuid().ToString("N");
        using var server = new PipeServer(pipe, attempt =>
            attempt == 1 ? null : "{\"ok\":true,\"pid\":4321}");
        var duplex = await AcpHostTransport.ConnectPipeAsync(pipe, "cmd", ["/c", "exit"], _root,
            new Dictionary<string, string>());
        try
        {
            Assert.Equal(4321, duplex.Pid);
            Assert.Equal(2, server.Connections);
        }
        finally
        {
            await duplex.DisposeAsync();
        }
    }

    [Fact]
    public async Task ConnectPipe_BudgetExhausted_ThrowsTransient_WithLastError()
    {
        AcpHostTransport.ConnectBudgetMsForTest = 350;
        var pipe = "coax-b2a-missing-" + Guid.NewGuid().ToString("N");
        var started = Environment.TickCount64;
        var ex = await Assert.ThrowsAsync<AcpHostConnectException>(() =>
            AcpHostTransport.ConnectPipeAsync(pipe, "cmd", ["/c", "exit"], _root, new Dictionary<string, string>()));
        Assert.Equal(AcpHostConnectFailureKind.Transient, ex.Kind);
        Assert.False(ex.IsDeterministic);
        Assert.Contains("ACP 宿主连接超时", ex.Message);
        Assert.NotNull(ex.InnerException);
        var elapsed = Environment.TickCount64 - started;
        Assert.True(elapsed >= 250, $"elapsed={elapsed}ms");
        Assert.True(elapsed < 3_000, $"elapsed={elapsed}ms");
    }

    [Fact]
    public void ResolveHostPathFrom_Override_BaseDir_And_DerivedDevLayout()
    {
        // COAX_ACP_HOST 覆盖优先于其他候选。
        var overrideFile = Path.Combine(_root, "override-host.exe");
        File.WriteAllText(overrideFile, "");
        var appDir = Path.Combine(_root, "app");
        Directory.CreateDirectory(appDir);
        var localHost = Path.Combine(appDir, "Coax.AcpHost.exe");
        File.WriteAllText(localHost, "");
        Assert.Equal(overrideFile, AcpHostTransport.ResolveHostPathFrom(appDir, overrideFile));

        // 发布 / 同目录布局。
        Assert.Equal(localHost, AcpHostTransport.ResolveHostPathFrom(appDir, null));

        // 开发产物：desktop/<Project>/bin/<cfg>/<tfm> → desktop/Coax.AcpHost/bin/<cfg>/<tfm>，
        // 配置与 TFM 从当前 baseDir 推导（非 Release / Debug / net10.0 写死）。
        var desktop = Path.Combine(_root, "desktop");
        var appBase = Path.Combine(desktop, "Coax.Desktop", "bin", "Debug", "net9.0");
        Directory.CreateDirectory(appBase);
        var hostBase = Path.Combine(desktop, "Coax.AcpHost", "bin", "Debug", "net9.0");
        Directory.CreateDirectory(hostBase);
        var devHost = Path.Combine(hostBase, "Coax.AcpHost.exe");
        File.WriteAllText(devHost, "");
        Assert.Equal(devHost, AcpHostTransport.ResolveHostPathFrom(appBase, null));

        // 不匹配的布局返回 null。
        var bare = Path.Combine(_root, "bare");
        Directory.CreateDirectory(bare);
        Assert.Null(AcpHostTransport.ResolveHostPathFrom(bare, null));
    }

    [Fact]
    public async Task ConnectAsync_HostPathMissing_IsDeterministic()
    {
        AcpHostTransport.ResolveHostPathForTest = () => null;
        var ex = await Assert.ThrowsAsync<AcpHostConnectException>(() =>
            AcpHostTransport.ConnectAsync("cmd", ["/c", "exit"], _root, new Dictionary<string, string>()));
        Assert.Equal(AcpHostConnectFailureKind.HostPathMissing, ex.Kind);
        Assert.True(ex.IsDeterministic);
        Assert.Contains("Coax.AcpHost", ex.Message);
    }

    [Fact]
    public async Task ConnectAsync_HostStartFailed_IsDeterministic_WithInnerException()
    {
        var fake = Path.Combine(_root, "not-an-exe.txt");
        File.WriteAllText(fake, "not executable");
        AcpHostTransport.ResolveHostPathForTest = () => fake;
        var ex = await Assert.ThrowsAsync<AcpHostConnectException>(() =>
            AcpHostTransport.ConnectAsync("cmd", ["/c", "exit"], _root, new Dictionary<string, string>()));
        Assert.Equal(AcpHostConnectFailureKind.HostStartFailed, ex.Kind);
        Assert.True(ex.IsDeterministic);
        Assert.Contains("ACP 宿主启动失败", ex.Message);
        Assert.NotNull(ex.InnerException);
    }

    private sealed class PipeServer : IDisposable
    {
        private readonly string _pipeName;
        private readonly Func<int, string?> _reply;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        private int _connections;

        public PipeServer(string pipeName, Func<int, string?> reply)
        {
            _pipeName = pipeName;
            _reply = reply;
            _loop = Task.Run(LoopAsync);
        }

        public int Connections => Volatile.Read(ref _connections);

        private async Task LoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                await using var server = new NamedPipeServerStream(_pipeName, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                try
                {
                    await server.WaitForConnectionAsync(_cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (IOException) { break; }
                var attempt = Interlocked.Increment(ref _connections);
                try
                {
                    using var reader = new StreamReader(server, Encoding.UTF8, false, 4096, leaveOpen: true);
                    using var writer = new StreamWriter(server, new UTF8Encoding(false), 4096, leaveOpen: true)
                    {
                        AutoFlush = true,
                        NewLine = "\n",
                    };
                    await reader.ReadLineAsync(_cts.Token).ConfigureAwait(false);
                    var reply = _reply(attempt);
                    if (reply is not null)
                        await writer.WriteLineAsync(reply).ConfigureAwait(false);
                }
                catch (Exception) { /* 客户端断开或服务端关闭 */ }
            }
        }

        public void Dispose()
        {
            try { _cts.Cancel(); } catch (Exception) { /* 已释放 */ }
            try { _loop.Wait(TimeSpan.FromSeconds(3)); } catch (Exception) { /* 忽略清理超时 */ }
            _cts.Dispose();
        }
    }
}
