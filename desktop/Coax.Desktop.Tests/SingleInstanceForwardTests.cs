using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading.Tasks;
using ChatACP.WorkerServer.Core.Local;
using Coax.Desktop;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// B1-1（S-15）：单实例管道有界读取、超限断开，以及 Deliver 统一投递到 UI 调度器。
/// </summary>
[Collection("ProgramStatic")]
public sealed class SingleInstanceForwardTests
{
    [Fact]
    public void ReadBoundedLine_Reads_Normal_Line_And_Trims_CrLf()
    {
        using var reader = new StringReader("{\"cwd\":\"D:/ws\"}\r\n");
        var line = Program.ReadBoundedLine(reader, Program.MaxForwardLineChars, out var exceeded);
        Assert.False(exceeded);
        Assert.Equal("{\"cwd\":\"D:/ws\"}", line);
    }

    [Fact]
    public void ReadBoundedLine_Returns_Null_When_Overlong_Without_Newline()
    {
        var text = new string('a', Program.MaxForwardLineChars + 1);
        using var reader = new StringReader(text);
        var line = Program.ReadBoundedLine(reader, Program.MaxForwardLineChars, out var exceeded);
        Assert.True(exceeded);
        Assert.Null(line);
    }

    [Fact]
    public void ReadBoundedLine_Accepts_Exactly_Max_Chars()
    {
        var text = new string('a', Program.MaxForwardLineChars) + "\n";
        using var reader = new StringReader(text);
        var line = Program.ReadBoundedLine(reader, Program.MaxForwardLineChars, out var exceeded);
        Assert.False(exceeded);
        Assert.Equal(Program.MaxForwardLineChars, line!.Length);
    }

    [Fact]
    public async Task Overlong_Forward_Line_Is_Rejected_And_Connection_Disposed()
    {
        var name = "coax-test-forward-" + Guid.NewGuid().ToString("N");
        using var server = LocalEndpointPolicy.CreateUserPipe(name, PipeDirection.In, 1);
        var accept = server.WaitForConnectionAsync();
        using var client = new NamedPipeClientStream(".", name, PipeDirection.Out, PipeOptions.Asynchronous);
        await client.ConnectAsync(2000).WaitAsync(TimeSpan.FromSeconds(5));
        await accept.WaitAsync(TimeSpan.FromSeconds(5));

        var read = Task.Run(() =>
        {
            using var reader = new StreamReader(server, leaveOpen: true);
            _ = Program.ReadBoundedLine(reader, 1024, out var exceeded);
            return exceeded;
        });
        var payload = Encoding.UTF8.GetBytes(new string('x', 8192));
        var write = Task.Run(async () =>
        {
            try
            {
                await client.WriteAsync(payload, 0, payload.Length);
            }
            catch (IOException)
            {
                // 服务端超限断开：客户端写失败属预期。
            }
        });
        Assert.True(await read.WaitAsync(TimeSpan.FromSeconds(5)));
        // 生产循环在 exceeded=true 时离开 using 作用域即断开连接（StartPipeServer）；此处显式收尾并放掉写端。
        server.Dispose();
        await Task.WhenAny(write, Task.Delay(1000));
        Assert.False(server.IsConnected);
    }

    [Fact]
    public void Deliver_Posts_To_Ui_Thread_Before_Invoking_Forwarded()
    {
        var originalPost = Program.PostToUi;
        var posted = new List<Action>();
        Program.PostToUi = posted.Add;
        Program.ForwardRequest? seen = null;
        void Handler(Program.ForwardRequest request) => seen = request;
        Program.Forwarded += Handler;
        try
        {
            var request = new Program.ForwardRequest("D:/ws", "D:/ws/a.txt");
            Program.Deliver(request);

            // 管道线程只入队，不在当前线程直接触发订阅方。
            Assert.Null(seen);
            Assert.Single(posted);
            posted[0]();
            Assert.Same(request, seen);
        }
        finally
        {
            Program.Forwarded -= Handler;
            Program.PostToUi = originalPost;
            _ = Program.TakePendingForward();
        }
    }

    [Fact]
    public void Deliver_Without_Subscriber_Stores_Pending_For_Hook_Without_Posting()
    {
        var originalPost = Program.PostToUi;
        var posted = new List<Action>();
        Program.PostToUi = posted.Add;
        try
        {
            _ = Program.TakePendingForward();
            var request = new Program.ForwardRequest("D:/ws", null);
            Program.Deliver(request);
            // 复审 P1-1：平台尚未初始化时不能触碰 Dispatcher，无订阅者直接挂起。
            Assert.Empty(posted);
            Assert.Same(request, Program.TakePendingForward());
        }
        finally
        {
            Program.PostToUi = originalPost;
            _ = Program.TakePendingForward();
        }
    }

    [Fact]
    public void Deliver_Without_Subscriber_Uses_Default_PostToUi_Without_Touching_Dispatcher()
    {
        // 不替换 PostToUi：测试进程未初始化 Avalonia 平台，旧实现在这里会触碰 Dispatcher.UIThread。
        try
        {
            _ = Program.TakePendingForward();
            var request = new Program.ForwardRequest("D:/ws", "D:/ws/b.txt");
            Program.Deliver(request);
            Assert.Same(request, Program.TakePendingForward());
        }
        finally
        {
            _ = Program.TakePendingForward();
        }
    }

    [Fact]
    public void Deliver_Falls_Back_To_Pending_When_PostToUi_Throws()
    {
        var originalPost = Program.PostToUi;
        Program.PostToUi = _ => throw new InvalidOperationException("dispatcher unavailable");
        Program.ForwardRequest? seen = null;
        void Handler(Program.ForwardRequest request) => seen = request;
        Program.Forwarded += Handler;
        try
        {
            _ = Program.TakePendingForward();
            var request = new Program.ForwardRequest("D:/ws", null);
            Program.Deliver(request);
            Assert.Null(seen);
            Assert.Same(request, Program.TakePendingForward());
        }
        finally
        {
            Program.Forwarded -= Handler;
            Program.PostToUi = originalPost;
            _ = Program.TakePendingForward();
        }
    }
}
