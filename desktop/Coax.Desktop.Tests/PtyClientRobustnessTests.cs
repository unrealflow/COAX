using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>B3-2（T-05）：PTY 客户端读路径超时 / 单行与帧上限、KillAsync 真实等待、退出事件反射兜底。</summary>
public sealed class PtyClientRobustnessTests
{
    [Fact]
    public void ReadLineBounded_Times_Out_On_Stalled_Stream()
    {
        var before = PtyHostClient.HostFaultsForTest;
        var watch = Stopwatch.StartNew();
        var line = PtyHostClient.ReadLineBounded(new StalledStream(), 64, 100);
        watch.Stop();
        Assert.Null(line);
        Assert.True(watch.ElapsedMilliseconds < 2000, $"elapsed={watch.ElapsedMilliseconds}ms");
        Assert.Equal(before + 1, PtyHostClient.HostFaultsForTest);
    }

    [Fact]
    public void ReadControlReply_Returns_Null_On_Timeout()
    {
        var before = PtyHostClient.HostFaultsForTest;
        var watch = Stopwatch.StartNew();
        var reply = PtyHostClient.ReadControlReply(new StalledStream(), 100);
        watch.Stop();
        Assert.Null(reply);
        Assert.True(watch.ElapsedMilliseconds < 2000, $"elapsed={watch.ElapsedMilliseconds}ms");
        Assert.Equal(before + 1, PtyHostClient.HostFaultsForTest);
    }

    [Fact]
    public void ReadControlReply_Stops_At_Terminator_Line()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("OK\n.\nleftover\n"));
        Assert.Equal("OK\n", PtyHostClient.ReadControlReply(stream, 1000));
    }

    /// <summary>
    /// 宿主只写一行内容就关流（旧构建：PING / KILL / KILLALL / TAIL 不带 "." 终止行）时，应答按完整处理；
    /// 曾把所有控制命令读成 null，`EnsureStarted()` 于是每次超时并回退进程内宿主。
    /// </summary>
    [Fact]
    public void ReadControlReply_Accepts_Reply_Ended_By_Stream_Close()
    {
        var before = PtyHostClient.HostFaultsForTest;
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("OK\n"));
        Assert.Equal("OK\n", PtyHostClient.ReadControlReply(stream, 1000));
        Assert.Equal(before, PtyHostClient.HostFaultsForTest);
    }

    [Fact]
    public void ReadControlReply_Returns_Null_On_Empty_Stream()
    {
        using var stream = new MemoryStream();
        Assert.Null(PtyHostClient.ReadControlReply(stream, 1000));
    }

    [Fact]
    public void ReadLineBounded_Rejects_Overlong_Line()
    {
        var before = PtyHostClient.HostFaultsForTest;
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(new string('a', 100)));
        var line = PtyHostClient.ReadLineBounded(stream, 16, 1000);
        Assert.Null(line);
        Assert.Equal(before + 1, PtyHostClient.HostFaultsForTest);
    }

    [Fact]
    public void ReadExact_Times_Out_And_Rejects_Oversized_Frame()
    {
        var before = PtyHostClient.HostFaultsForTest;
        var oversized = PtyHostClient.ReadExact(new StalledStream(), PtyHostClient.MaxFrameBytes + 1, 100);
        Assert.Null(oversized);
        Assert.Equal(before + 1, PtyHostClient.HostFaultsForTest);

        var watch = Stopwatch.StartNew();
        var timedOut = PtyHostClient.ReadExact(new StalledStream(), 16, 100);
        watch.Stop();
        Assert.Null(timedOut);
        Assert.True(watch.ElapsedMilliseconds < 2000, $"elapsed={watch.ElapsedMilliseconds}ms");
        Assert.Equal(before + 2, PtyHostClient.HostFaultsForTest);
    }

    [Fact]
    public async Task KillAsync_Waits_For_Exit_Then_Reports_HasExited()
    {
        var session = new FakeSession();
        using var connection = new TerminalHostPtyConnection(session, Stream.Null);
        _ = Task.Run(async () =>
        {
            await Task.Delay(80);
            session.Finish(0);
        });
        var watch = Stopwatch.StartNew();
        await connection.KillAsync(true, TimeSpan.FromSeconds(2));
        watch.Stop();
        Assert.True(watch.ElapsedMilliseconds >= 60, $"KillAsync returned too early: {watch.ElapsedMilliseconds}ms");
        Assert.True(connection.HasExited);
        Assert.Equal(0, connection.ExitCode);
        Assert.False(session.StopCalled);
    }

    [Fact]
    public async Task KillAsync_Stops_Process_When_Grace_Expires()
    {
        var session = new FakeSession();
        using var connection = new TerminalHostPtyConnection(session, Stream.Null);
        await connection.KillAsync(true, TimeSpan.FromMilliseconds(30));
        Assert.True(session.StopCalled);
        Assert.Equal(143, connection.ExitCode);
    }

    [Fact]
    public void Exited_Event_Raises_With_ExitCode_And_Updates_Property()
    {
        TerminalHostPtyConnection.ResetExitedCtorDiagForTest();
        var session = new FakeSession();
        using var connection = new TerminalHostPtyConnection(session, Stream.Null);
        int? raised = null;
        connection.ProcessExited += (_, e) => raised = e.ExitCode;
        session.Finish(7);
        Assert.Equal(7, connection.ExitCode);
        Assert.Equal(7, raised);
    }

    [Fact]
    public void Missing_ExitedArgs_Ctor_Still_Updates_ExitCode_And_Logs_Once()
    {
        TerminalHostPtyConnection.ResetExitedCtorDiagForTest();
        try
        {
            TerminalHostPtyConnection.ExitedArgsFactoryForTest = _ => null;
            var first = new FakeSession();
            using var connection = new TerminalHostPtyConnection(first, Stream.Null);
            var events = 0;
            connection.ProcessExited += (_, _) => events++;
            first.Finish(9);
            Assert.Equal(9, connection.ExitCode);
            Assert.Equal(0, events);

            var second = new FakeSession();
            using var other = new TerminalHostPtyConnection(second, Stream.Null);
            second.Finish(11);
            Assert.Equal(11, other.ExitCode);
            Assert.Equal(2, TerminalHostPtyConnection.ExitedCtorMissingEvents);
            Assert.Equal(1, TerminalHostPtyConnection.ExitedCtorDiagLogs);
        }
        finally
        {
            TerminalHostPtyConnection.ResetExitedCtorDiagForTest();
        }
    }

    private sealed class StalledStream : Stream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class FakeSession : IPtySession
    {
        private readonly TaskCompletionSource _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool StopCalled { get; private set; }
        public bool IsRunning { get; private set; } = true;
        public int ChildPid => 4242;
        public int ExitCode { get; private set; } = -1;
        public int Columns => 80;
        public int Rows => 24;
        public Stream WriterStream => Stream.Null;
        public Stream ReaderStream => Stream.Null;
        public string Diagnostics => "fake";

        public event Action<int>? Exited;

        public void Resize(int columns, int rows) { }

        public bool WaitForExit(int milliseconds) => _exit.Task.Wait(milliseconds);

        public void Stop()
        {
            StopCalled = true;
            Finish(143);
        }

        public void Finish(int code)
        {
            if (!IsRunning) return;
            IsRunning = false;
            ExitCode = code;
            _exit.TrySetResult();
            Exited?.Invoke(code);
        }

        public void Dispose() { }
    }
}
