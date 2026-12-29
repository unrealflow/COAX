using System.Text;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;
using Xunit;
using Xunit.Abstractions;

namespace Coax.Desktop.Tests;

/// <summary>
/// 终端预执行门禁：固定规则（Remove-Item × 只读自动变量 / 受保护位置）与字节层兜底。
/// 事故形态见 docs/design/2026-12-29-terminal-destructive-guard.md。
/// </summary>
public sealed class TerminalDestructiveGuardTests
{
    private readonly ITestOutputHelper _output;

    public TerminalDestructiveGuardTests(ITestOutputHelper output) => _output = output;

    [Theory]
    [InlineData("Remove-Item -LiteralPath $home -Recurse -Force")]
    [InlineData("Remove-Item -LiteralPath $HOME -Recurse -Force")]
    [InlineData("Remove-Item -LiteralPath \"$home\" -Recurse -Force")]
    [InlineData("rm -Recurse -Force $HOME")]
    [InlineData("Remove-Item ~ -Recurse -WhatIf")]
    [InlineData("rm -rf ~")]
    [InlineData("Remove-Item -Path C:\\ -Recurse")]
    [InlineData("Remove-Item -LiteralPath \"$PSHOME\" -Recurse")]
    [InlineData("$home = \"C:\\scratch\"; Remove-Item -LiteralPath $home -Recurse -Force")]
    [InlineData("$Error = 1")]
    [InlineData("${HOME} = 'C:\\scratch'")]
    public void TerminalRules_Block_Delete_With_ReadOnly_Automatic_Variable(string command)
    {
        Assert.True(DestructiveCommandPolicy.TryFindViolation(command, hostRules: false, out var reason));
        Assert.False(string.IsNullOrWhiteSpace(reason));
    }

    [Theory]
    [InlineData("Remove-Item -Path \"$env:TEMP\\x\" -Recurse")]
    [InlineData("Remove-Item -Path \"$BUILD_DIR\\out\" -Recurse")]
    [InlineData("Remove-Item -Path C:\\Temp\\x -Recurse")]
    [InlineData("Remove-Item -Path .\\out -Recurse")]
    [InlineData("Remove-Item -Path ~/scratch -Recurse")]
    [InlineData("Remove-Item -Path \"$HOME\\out\" -Recurse")]
    [InlineData("Get-ChildItem | Remove-Item -Recurse")]
    [InlineData("Remove-Item -Path $homeBackup -Recurse")]
    [InlineData("$homeBackup = 1")]
    [InlineData("Write-Host 'cleanup done'")]
    public void TerminalRules_Allow_Ordinary_Variables_And_Subdirectories(string command)
    {
        Assert.False(DestructiveCommandPolicy.TryFindViolation(command, hostRules: false, out _));
    }

    [Theory]
    [InlineData("Remove-Item -Path C:\\Users\\Administrator\\Documents -Recurse")]
    [InlineData("Remove-Item -Path \"C:\\Users\" -Recurse")]
    [InlineData("Remove-Item -Path C:\\ -Recurse")]
    [InlineData("rm -rf ~")]
    [InlineData("rm -rf /")]
    [InlineData("Remove-Item -Path '%USERPROFILE%\\x' -Recurse")]
    [InlineData("Remove-Item -Path \"$env:USERPROFILE\" -Force")]
    public void HostRules_Block_Protected_Locations(string command)
    {
        Assert.True(DestructiveCommandPolicy.TryFindViolation(command, hostRules: true, out var reason));
        Assert.False(string.IsNullOrWhiteSpace(reason));
    }

    [Theory]
    [InlineData("Remove-Item -Path D:\\work\\out -Recurse")]
    [InlineData("Remove-Item -Path \"~/scratch\" -Recurse")]
    [InlineData("Remove-Item -Path \"$env:TEMP\\x\" -Recurse")]
    [InlineData("del /q C:\\Temp\\x")]
    [InlineData("git status")]
    public void HostRules_Allow_Ordinary_Cleanup(string command)
    {
        Assert.False(DestructiveCommandPolicy.TryFindViolation(command, hostRules: true, out _));
    }

    [Fact]
    public void InputGuard_Drops_Pasted_Script_And_Emits_Error()
    {
        var sink = new List<string>();
        var guard = new TerminalInputGuard(sink.Add);
        var command = Encoding.UTF8.GetBytes("$home = \"C:\\scratch\"; Remove-Item -LiteralPath $home -Recurse -Force\r");

        Assert.False(guard.TryAccept(command));
        var block = Assert.Single(sink);
        Assert.Contains("COAX 终端拦截", block);
        Assert.StartsWith("Write-Host", block);
        Assert.Contains("只读自动变量", block);
    }

    [Fact]
    public void InputGuard_Blocks_When_Typed_Character_Completes_The_Variable()
    {
        var sink = new List<string>();
        var guard = new TerminalInputGuard(sink.Add);
        foreach (var c in "Remove-Item -LiteralPath ") Assert.True(guard.TryAccept(Encoding.UTF8.GetBytes(c.ToString())));
        Assert.Empty(sink);
        foreach (var c in "$hom") Assert.True(guard.TryAccept(Encoding.UTF8.GetBytes(c.ToString())));
        Assert.Empty(sink);

        Assert.False(guard.TryAccept(Encoding.UTF8.GetBytes("e")));
        var block = Assert.Single(sink);
        // 行里已有未提交输入：先发 Ctrl+C 丢弃，再回写错误命令。
        Assert.StartsWith("\u0003Write-Host", block);
    }

    [Fact]
    public void InputGuard_Allows_Ordinary_Paste_And_Forwards_Nothing_On_Block()
    {
        var guard = new TerminalInputGuard(_ => { });
        Assert.True(guard.TryAccept(Encoding.UTF8.GetBytes("Remove-Item -LiteralPath C:\\Temp\\x -Recurse\r")));
        Assert.True(guard.TryAccept(Encoding.UTF8.GetBytes("Get-ChildItem\r")));
        Assert.False(guard.TryAccept(Encoding.UTF8.GetBytes("Remove-Item -LiteralPath \"$HOME\" -Force\r")));
    }

    [Fact]
    public void InputGuard_Ignores_Ansi_And_Bracketed_Paste_Markers()
    {
        Assert.Equal("ab", TerminalInputGuard.StripControlSequences("\u001b[200~a\u001b[201~b"));
        Assert.Equal("Remove-Item", TerminalInputGuard.StripControlSequences("\u001b[<0;10;5MRemove-Item\u001b]0;title\u0007"));

        var sink = new List<string>();
        var guard = new TerminalInputGuard(sink.Add);
        Assert.False(guard.TryAccept(Encoding.UTF8.GetBytes("\u001b[200~Remove-Item $home\u001b[201~")));
        Assert.Single(sink);
    }

    [Fact]
    public void GuardScript_Binds_Enter_And_Carries_The_Variable_List()
    {
        var script = TerminalGuardScript.Build();
        Assert.Contains("Set-PSReadLineKeyHandler -Chord Enter -Function ValidateAndAcceptLine", script);
        Assert.Contains("Set-PSReadLineOption -CommandValidationHandler", script);
        Assert.Contains("'HOME'", script);
        Assert.Contains("'Remove-Item'", script);
        Assert.Contains("__coaxRoVars", script);
    }

    [Fact]
    public void StartOptions_Inject_Guard_For_PowerShell_Without_History()
    {
        var vm = new TerminalViewModel(Path.GetTempPath(), action => action());
        var pwsh = vm.BuildStartOptions("pwsh.exe");
        Assert.NotNull(pwsh.InitScript);
        Assert.Contains("ValidateAndAcceptLine", pwsh.InitScript);
        Assert.Null(vm.BuildStartOptions("cmd.exe").InitScript);
    }

    /// <summary>
    /// 控件模式（Coax 默认路径）的输入写端：门禁在建 PTY 时挂上，拦截发生在命令字节入队之前。
    /// </summary>
    [Fact]
    public async Task InputGuard_Applies_To_ControlMode_Writer_Stream()
    {
        using var host = new TerminalHost();
        host.StartForControl(new TerminalStartOptions
        {
            Cwd = Path.GetTempPath(),
            ShellPath = "pwsh.exe",
            InitScript = TerminalGuardScript.Build(),
            Columns = 100,
            Rows = 30,
        });
        var input = host.InputStream;
        var output = host.OutputStream;
        Assert.NotNull(input);
        Assert.NotNull(output);

        var payload = Encoding.UTF8.GetBytes("$home = \"C:\\scratch\"\r");
        input!.Write(payload, 0, payload.Length);

        var seen = new StringBuilder();
        var reader = Task.Run(() =>
        {
            var buffer = new byte[8192];
            while (true)
            {
                var n = output!.Read(buffer, 0, buffer.Length);
                if (n <= 0) return;
                lock (seen) seen.Append(Encoding.UTF8.GetString(buffer, 0, n));
                lock (seen)
                {
                    if (seen.ToString().Contains("COAX 终端拦截", StringComparison.Ordinal)) return;
                }
            }
        });

        var finished = await Task.WhenAny(reader, Task.Delay(20_000));
        string text;
        lock (seen) text = seen.ToString();
        _output.WriteLine(text);
        Assert.Same(reader, finished);
        Assert.Contains("COAX 终端拦截", text);
    }

    /// <summary>
    /// 真实 ConPTY + pwsh：验证 PSReadLine 对程序化写入的输入调用 AST 门禁，命令被拒绝且没有提交执行。
    /// 命令带 <c>-WhatIf</c>，即使门禁失效也不会删除任何东西。
    /// </summary>
    [Fact]
    public async Task ShellGuard_Rejects_Protected_Operand_Before_Execution()
    {
        var output = new StringBuilder();
        using var host = new TerminalHost();
        host.DataReceived += text =>
        {
            lock (output) output.Append(text);
        };
        host.Start(new TerminalStartOptions
        {
            Cwd = Path.GetTempPath(),
            ShellPath = "pwsh.exe",
            InitScript = TerminalGuardScript.Build(),
            Columns = 100,
            Rows = 30,
        });

        await host.SendAsync("Remove-Item ~ -Recurse -WhatIf\r");

        var deadline = Environment.TickCount64 + 20_000;
        while (Environment.TickCount64 < deadline)
        {
            lock (output)
            {
                if (output.ToString().Contains("COAX 终端拦截", StringComparison.Ordinal)) break;
            }
            await Task.Delay(100);
        }

        string text;
        lock (output) text = output.ToString();
        _output.WriteLine(text);
        Assert.Contains("COAX 终端拦截", text);
    }
}
