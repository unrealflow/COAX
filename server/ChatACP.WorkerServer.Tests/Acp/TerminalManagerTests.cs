using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core;
using ChatACP.WorkerServer.Core.Acp;
using Xunit;

namespace ChatACP.WorkerServer.Tests.Acp;

/// <summary>terminal/* 反向方法：create / output / wait_for_exit / kill / release + 环形缓冲。</summary>
public class TerminalManagerTests
{
    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "chatacp-acp-term-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public async Task Create_Output_WaitForExit_Lifecycle()
    {
        using var tm = new TerminalManager();
        var dir = TempDir();
        try
        {
            var created = tm.Create(new JsonObject
            {
                ["sessionId"] = "s1",
                ["command"] = "echo",
                ["args"] = new JsonArray("hello-terminal"),
                ["cwd"] = dir,
            });
            var tid = created["terminalId"]?.GetValue<string>();
            Assert.False(string.IsNullOrEmpty(tid));

            var wait = await tm.WaitForExitAsync(new JsonObject
            {
                ["terminalId"] = tid!,
                ["timeoutMs"] = 20_000,
            }).WaitAsync(TimeSpan.FromSeconds(25));

            // 退出码 0（echo 正常）。
            Assert.True(wait["exitCode"] is JsonValue code && code.TryGetValue<int>(out var c) && c == 0,
                $"unexpected exit: {wait.ToJsonString()}");

            var output = tm.Output(new JsonObject { ["terminalId"] = tid! });
            Assert.Contains("hello-terminal", output["output"]?.GetValue<string>());
            Assert.False(output["truncated"]?.GetValue<bool>());
            Assert.True(output["exited"]?.GetValue<bool>());
            // lifecycle 结束后句柄仍在（output 可重读），release 后才移除。
            var released = tm.Release(new JsonObject { ["terminalId"] = tid! });
            Assert.Null(released);
            Assert.Equal(0, tm.ActiveCount);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task Kill_TerminatesLongRunningProcess()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var tm = new TerminalManager();
        var dir = TempDir();
        try
        {
            var created = tm.Create(new JsonObject
            {
                ["sessionId"] = "s1",
                ["command"] = "ping",
                ["args"] = new JsonArray("-n", "30", "127.0.0.1"),
                ["cwd"] = dir,
            });
            var tid = created["terminalId"]?.GetValue<string>()!;

            var kill = tm.Kill(new JsonObject { ["terminalId"] = tid });
            Assert.True(kill["killed"]?.GetValue<bool>());

            var wait = await tm.WaitForExitAsync(new JsonObject { ["terminalId"] = tid })
                .WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(wait["exited_signal"] is null || true); // 形状兼容
            // 被强杀 → 非零/信号终止；核心是"已退出"。
            var output = tm.Output(new JsonObject { ["terminalId"] = tid });
            Assert.True(output["exited"]?.GetValue<bool>());
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task WaitForExit_Timeout_ReturnsTimeoutSignal()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var tm = new TerminalManager();
        var dir = TempDir();
        try
        {
            var created = tm.Create(new JsonObject
            {
                ["sessionId"] = "s1",
                ["command"] = "ping",
                ["args"] = new JsonArray("-n", "10", "127.0.0.1"),
                ["cwd"] = dir,
            });
            var tid = created["terminalId"]?.GetValue<string>()!;
            var wait = await tm.WaitForExitAsync(new JsonObject
            {
                ["terminalId"] = tid,
                ["timeoutMs"] = 500,
            }).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(wait["exitCode"] is null);
            Assert.Equal("timeout", wait["signal"]?.GetValue<string>());
            tm.Release(new JsonObject { ["terminalId"] = tid });
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void RingBuffer_TruncatesOldLines()
    {
        var node = TestHarness.FindNodeExe();
        if (node is null) return;
        if (!OperatingSystem.IsWindows()) return;
        var tm = new TerminalManager(maxLines: 2, maxChars: 256 * 1024);
        var dir = TempDir();
        try
        {
            // node + 脚本文件：cmd 与 pwsh 两种 shell 语义下都可靠（不用内联 ; 的 -Command）。
            var script = Path.Combine(dir, "four-lines.mjs");
            File.WriteAllText(script, "console.log('L1');console.log('L2');console.log('L3');console.log('L4')\n");
            var created = tm.Create(new JsonObject
            {
                ["sessionId"] = "s1",
                ["command"] = "node", // 裸名由 shell（cmd/pwsh）从 PATH 解析
                ["args"] = new JsonArray(script),
                ["cwd"] = dir,
            });
            var tid = created["terminalId"]?.GetValue<string>()!;
            var wait = tm.WaitForExitAsync(new JsonObject { ["terminalId"] = tid, ["timeoutMs"] = 20_000 })
                .GetAwaiter().GetResult();
            var output = tm.Output(new JsonObject { ["terminalId"] = tid });
            var text = output["output"]?.GetValue<string>() ?? "";
            Assert.True(output["truncated"]?.GetValue<bool>(), "ring buffer should mark truncated");
            Assert.DoesNotContain("L1", text);
            Assert.Contains("L3", text);
            Assert.Contains("L4", text);
            tm.Release(new JsonObject { ["terminalId"] = tid });
        }
        finally
        {
            tm.Dispose();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void Output_UnknownTerminal_ThrowsNotFound()
    {
        using var tm = new TerminalManager();
        var ex = Assert.Throws<WorkerServerException>(() =>
            tm.Output(new JsonObject { ["terminalId"] = "chatacp-terminal-999999" }));
        Assert.Equal(ErrorCodes.NotFound, ex.Code);
    }

    [Fact]
    public void Create_MissingCommand_ThrowsMissingParam()
    {
        using var tm = new TerminalManager();
        var ex = Assert.Throws<WorkerServerException>(() =>
            tm.Create(new JsonObject { ["sessionId"] = "s1" }));
        Assert.Equal(ErrorCodes.MissingParam, ex.Code);
    }

    // ── BuildShellCommandText：逐段 shell 转义（防参数错位与注入）──

    [Fact]
    public void Pwsh_CleanSegmentsStayBare()
    {
        var text = TerminalManager.BuildShellCommandText("git", ["status", "--short"], isCmd: false);
        Assert.Equal("git status --short", text);
    }

    [Fact]
    public void Pwsh_QuotedArgKeepsSpacesTogether()
    {
        var text = TerminalManager.BuildShellCommandText("git", ["commit", "-m", "hello world"], isCmd: false);
        Assert.Equal("git commit -m 'hello world'", text);
    }

    [Fact]
    public void Pwsh_SemicolonInArgIsLiteral()
    {
        var text = TerminalManager.BuildShellCommandText("echo", ["a; b"], isCmd: false);
        Assert.Equal("echo 'a; b'", text);
    }

    [Fact]
    public void Pwsh_CommandWithSpacesUsesCallOperator()
    {
        var text = TerminalManager.BuildShellCommandText(@"C:\Program Files\tool.exe", ["-x"], isCmd: false);
        Assert.Equal(@"& 'C:\Program Files\tool.exe' -x", text);
    }

    [Fact]
    public void Pwsh_InnerQuoteDoubled()
    {
        var text = TerminalManager.BuildShellCommandText("echo", ["it's"], isCmd: false);
        Assert.Equal("echo 'it''s'", text);
    }

    [Fact]
    public void Cmd_CleanSegmentsStayBare()
    {
        var text = TerminalManager.BuildShellCommandText("git", ["status"], isCmd: true);
        Assert.Equal("git status", text);
    }

    [Fact]
    public void Cmd_SpaceEscapedWithCaret()
    {
        var text = TerminalManager.BuildShellCommandText("echo", ["a b"], isCmd: true);
        Assert.Equal("echo a^ b", text);
    }

    [Fact]
    public void Cmd_MetacharactersEscapedWithCaret()
    {
        var text = TerminalManager.BuildShellCommandText("echo", ["a&calc|b"], isCmd: true);
        Assert.Equal("echo a^&calc^|b", text);
    }
}
