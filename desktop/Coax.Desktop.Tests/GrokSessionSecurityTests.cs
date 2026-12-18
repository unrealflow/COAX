using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ChatACP.WorkerServer.Core.Acp;
using Coax.Acp;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// S-03：无 <c>PermissionSelector</c> 时权限请求默认拒绝（cancelled）；反向终端桥校验
/// <c>cwd</c> 在工作区内（含 junction）、拒绝危险 env 键，并随会话关闭取消等待。
/// </summary>
public sealed class GrokSessionSecurityTests : IDisposable
{
    private readonly string _root;
    private readonly string _outside;

    public GrokSessionSecurityTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "coax-grok-sec-" + Guid.NewGuid().ToString("N"));
        _outside = Path.Combine(Path.GetTempPath(), "coax-grok-sec-out-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(Path.Combine(_root, "sub"));
        Directory.CreateDirectory(_outside);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (Exception) { /* 测试清理 */ }
        try { Directory.Delete(_outside, true); } catch (Exception) { /* 测试清理 */ }
    }

    private static readonly MethodInfo HandleReverse = typeof(GrokSession).GetMethod(
        "HandleReverseRequestAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static Task<object?> ReverseAsync(GrokSession session, string method, JsonObject p) =>
        (Task<object?>)HandleReverse.Invoke(session, [method, p])!;

    private static JsonObject PermissionPayload(string toolCallId = "tc-1") => new()
    {
        ["sessionId"] = "s1",
        ["toolCall"] = new JsonObject { ["toolCallId"] = toolCallId, ["title"] = "write file" },
        ["options"] = new JsonArray(
            new JsonObject { ["optionId"] = "allow_once", ["name"] = "Allow once", ["kind"] = "allow_once" },
            new JsonObject { ["optionId"] = "deny", ["name"] = "Deny", ["kind"] = "reject_once" }),
    };

    private GrokSession NewSession(bool allowShell = false) => new(new GrokSessionOptions
    {
        Cwd = _root,
        LeaderEnabled = false,
        FsBridgeEnabled = false,
        TerminalBridgeEnabled = true,
        TerminalAllowShell = allowShell,
    });

    [Fact]
    public async Task Permission_Without_Selector_Is_Cancelled()
    {
        await using var session = NewSession();
        var result = (JsonObject)(await ReverseAsync(session, GrokProtocol.SessionRequestPermission,
            PermissionPayload()))!;
        var outcome = result["outcome"]!.AsObject();
        Assert.Equal("cancelled", outcome["outcome"]!.GetValue<string>());
        Assert.Null(outcome["optionId"]);
    }

    [Fact]
    public async Task Permission_Uses_Selector_When_Injected()
    {
        await using var session = NewSession();
        GrokPermissionRequest? seen = null;
        session.PermissionSelector = request =>
        {
            seen = request;
            return Task.FromResult<string?>("allow_once");
        };
        var result = (JsonObject)(await ReverseAsync(session, GrokProtocol.SessionRequestPermission,
            PermissionPayload("tc-2")))!;
        var outcome = result["outcome"]!.AsObject();
        Assert.Equal("selected", outcome["outcome"]!.GetValue<string>());
        Assert.Equal("allow_once", outcome["optionId"]!.GetValue<string>());
        Assert.NotNull(seen);
        Assert.Equal("tc-2", seen!.ToolCallId);
        Assert.Equal(2, seen.Options.Count);
    }

    [Fact]
    public async Task Selector_Returning_Null_Is_Cancelled()
    {
        await using var session = NewSession();
        var called = 0;
        session.PermissionSelector = _ =>
        {
            called++;
            return Task.FromResult<string?>(null);
        };
        var result = (JsonObject)(await ReverseAsync(session, GrokProtocol.SessionRequestPermission,
            PermissionPayload("tc-3")))!;
        Assert.Equal(1, called);
        Assert.Equal("cancelled", result["outcome"]!["outcome"]!.GetValue<string>());
    }

    [Fact]
    public void Cwd_Policy_Accepts_Inside_And_Rejects_Escapes()
    {
        Assert.True(GrokTerminalPolicy.TryResolveCwd(_root, null, out var defaultCwd, out _));
        Assert.Equal(Path.GetFullPath(_root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            defaultCwd);

        Assert.True(GrokTerminalPolicy.TryResolveCwd(_root, "sub", out var subCwd, out _));
        Assert.StartsWith(Path.GetFullPath(_root), subCwd, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("sub", subCwd, StringComparison.OrdinalIgnoreCase);

        Assert.False(GrokTerminalPolicy.TryResolveCwd(_root, "..", out _, out var parentError));
        Assert.Contains("越出", parentError);
        Assert.False(GrokTerminalPolicy.TryResolveCwd(_root, Path.Combine("sub", "..", ".."), out _, out _));
        Assert.False(GrokTerminalPolicy.TryResolveCwd(_root, _outside, out _, out var absError));
        Assert.Contains("越出", absError);
        Assert.False(GrokTerminalPolicy.TryResolveCwd(_root, "missing", out _, out var missingError));
        Assert.Contains("不存在", missingError);
    }

    [Fact]
    public void Cwd_Policy_Rejects_Junction_To_Outside()
    {
        if (!OperatingSystem.IsWindows()) return;
        var link = Path.Combine(_root, "link-out");
        if (!TryCreateJunction(link, _outside)) return;

        Assert.False(GrokTerminalPolicy.TryResolveCwd(_root, "link-out", out _, out var error));
        Assert.NotNull(error);
    }

    [Fact]
    public void Env_Policy_Blocks_Executable_Resolution_Keys()
    {
        Assert.False(GrokTerminalPolicy.IsAllowedEnvKey("PATH"));
        Assert.False(GrokTerminalPolicy.IsAllowedEnvKey("path"));
        Assert.False(GrokTerminalPolicy.IsAllowedEnvKey("COMSPEC"));
        Assert.False(GrokTerminalPolicy.IsAllowedEnvKey("SystemRoot"));
        Assert.False(GrokTerminalPolicy.IsAllowedEnvKey("LD_PRELOAD"));
        Assert.False(GrokTerminalPolicy.IsAllowedEnvKey("PSModulePath"));
        Assert.False(GrokTerminalPolicy.IsAllowedEnvKey("GIT_SSH_COMMAND"));
        Assert.False(GrokTerminalPolicy.IsAllowedEnvKey("NODE_OPTIONS"));
        Assert.False(GrokTerminalPolicy.IsAllowedEnvKey("PYTHONPATH"));
        Assert.False(GrokTerminalPolicy.IsAllowedEnvKey("__COMPAT_LAYER"));
        Assert.False(GrokTerminalPolicy.IsAllowedEnvKey("HTTP_PROXY"));
        Assert.False(GrokTerminalPolicy.IsAllowedEnvKey(" "));
        Assert.True(GrokTerminalPolicy.IsAllowedEnvKey("COAX_EXTRA"));
    }

    [Fact]
    public void UseShell_Policy_Defaults_Deny_And_Allows_Only_With_Explicit_Strategy()
    {
        Assert.True(GrokTerminalPolicy.TryResolveUseShell(null, allowShell: false, out var direct, out _));
        Assert.False(direct);
        Assert.True(GrokTerminalPolicy.TryResolveUseShell(false, allowShell: false, out var noShell, out _));
        Assert.False(noShell);
        Assert.False(GrokTerminalPolicy.TryResolveUseShell(true, allowShell: false, out _, out var denied));
        Assert.Contains("shell=true", denied!);
        Assert.True(GrokTerminalPolicy.TryResolveUseShell(true, allowShell: true, out var shell, out _));
        Assert.True(shell);
    }

    [Fact]
    public async Task Terminal_Create_Rejects_Shell_True_By_Default_And_Accepts_With_Explicit_Strategy()
    {
        if (!OperatingSystem.IsWindows()) return;
        var shellRequest = new JsonObject
        {
            ["command"] = "cmd.exe",
            ["args"] = new JsonArray("/c", "exit", "0"),
            ["shell"] = true,
        };
        await using (var session = NewSession())
        {
            var error = await Assert.ThrowsAsync<AcpProtocolException>(() =>
                ReverseAsync(session, GrokProtocol.TerminalCreate, shellRequest));
            Assert.Contains("shell=true", error.Message);

            // 省略 shell 按 argv 直接执行，不受 shell 策略影响。
            var omitted = (JsonObject)(await ReverseAsync(session, GrokProtocol.TerminalCreate, new JsonObject
            {
                ["command"] = "cmd.exe",
                ["args"] = new JsonArray("/c", "exit", "0"),
            }))!;
            await ReverseAsync(session, GrokProtocol.TerminalRelease,
                new JsonObject { ["terminalId"] = omitted["terminalId"]!.GetValue<string>() });
        }

        await using var allowedSession = NewSession(allowShell: true);
        var created = (JsonObject)(await ReverseAsync(allowedSession, GrokProtocol.TerminalCreate, shellRequest))!;
        var id = created["terminalId"]!.GetValue<string>();
        Assert.StartsWith("term-", id);
        await ReverseAsync(allowedSession, GrokProtocol.TerminalRelease, new JsonObject { ["terminalId"] = id });
    }

    [Fact]
    public async Task Terminal_Create_Rejects_Escaped_Cwd_And_Blocked_Env()
    {
        await using var session = NewSession();

        var escaped = new JsonObject
        {
            ["command"] = "cmd.exe",
            ["args"] = new JsonArray("/c", "exit", "0"),
            ["cwd"] = "..",
            ["shell"] = false,
        };
        var escapeError = await Assert.ThrowsAsync<AcpProtocolException>(() =>
            ReverseAsync(session, GrokProtocol.TerminalCreate, escaped));
        Assert.Contains("terminal/create 拒绝", escapeError.Message);
        Assert.Contains("越出", escapeError.Message);

        var badEnv = new JsonObject
        {
            ["command"] = "cmd.exe",
            ["args"] = new JsonArray("/c", "exit", "0"),
            ["env"] = new JsonObject { ["PATH"] = @"C:\evil" },
            ["shell"] = false,
        };
        var envError = await Assert.ThrowsAsync<AcpProtocolException>(() =>
            ReverseAsync(session, GrokProtocol.TerminalCreate, badEnv));
        Assert.Contains("PATH", envError.Message);

        var absoluteEscape = new JsonObject
        {
            ["command"] = "cmd.exe",
            ["args"] = new JsonArray("/c", "exit", "0"),
            ["cwd"] = _outside,
            ["shell"] = false,
        };
        await Assert.ThrowsAsync<AcpProtocolException>(() =>
            ReverseAsync(session, GrokProtocol.TerminalCreate, absoluteEscape));
    }

    [Fact]
    public async Task Terminal_Create_Accepts_Default_And_Inside_Cwd()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var session = NewSession();
        var created = (JsonObject)(await ReverseAsync(session, GrokProtocol.TerminalCreate, new JsonObject
        {
            ["command"] = "cmd.exe",
            ["args"] = new JsonArray("/c", "exit", "0"),
            ["shell"] = false,
        }))!;
        var id = created["terminalId"]!.GetValue<string>();
        Assert.StartsWith("term-", id);

        var sub = (JsonObject)(await ReverseAsync(session, GrokProtocol.TerminalCreate, new JsonObject
        {
            ["command"] = "cmd.exe",
            ["args"] = new JsonArray("/c", "exit", "0"),
            ["cwd"] = "sub",
            ["shell"] = false,
        }))!;
        Assert.StartsWith("term-", sub["terminalId"]!.GetValue<string>());

        await ReverseAsync(session, GrokProtocol.TerminalRelease, new JsonObject { ["terminalId"] = id });
        await ReverseAsync(session, GrokProtocol.TerminalRelease,
            new JsonObject { ["terminalId"] = sub["terminalId"]!.GetValue<string>() });
    }

    [Fact]
    public async Task Terminal_Wait_Is_Cancelled_When_Session_Disposes()
    {
        if (!OperatingSystem.IsWindows()) return;
        var session = NewSession();
        var created = (JsonObject)(await ReverseAsync(session, GrokProtocol.TerminalCreate, new JsonObject
        {
            ["command"] = "cmd.exe",
            ["args"] = new JsonArray("/c", "ping", "-n", "60", "127.0.0.1"),
            ["shell"] = false,
        }))!;
        var id = created["terminalId"]!.GetValue<string>();

        var waitTask = ReverseAsync(session, GrokProtocol.TerminalWaitForExit, new JsonObject
        {
            ["terminalId"] = id,
            ["timeoutMs"] = 30_000,
        });
        await Task.Delay(100);
        Assert.False(waitTask.IsCompleted);

        await session.DisposeAsync();
        var finished = await Task.WhenAny(waitTask, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(waitTask, finished);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waitTask);
    }

    private static bool TryCreateJunction(string link, string target)
    {
        try
        {
            var psi = new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{link}\" \"{target}\"")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using var process = Process.Start(psi);
            if (process is null) return false;
            process.WaitForExit(5_000);
            return process.ExitCode == 0 && Directory.Exists(link);
        }
        catch (Exception)
        {
            return false;
        }
    }
}
