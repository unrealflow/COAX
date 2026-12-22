using System;
using System.Collections.Generic;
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

    private GrokSession NewSession(bool allowShell = false, IReadOnlySet<string>? envAllow = null) =>
        new(new GrokSessionOptions
        {
            Cwd = _root,
            LeaderEnabled = false,
            FsBridgeEnabled = false,
            TerminalBridgeEnabled = true,
            TerminalAllowShell = allowShell,
            TerminalEnvAllow = envAllow,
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
        // 非 Windows 无 mklink / junction，平台跳过（xunit 2.9.2 无 Assert.Skip）。
        if (!OperatingSystem.IsWindows()) return;
        var link = Path.Combine(_root, "link-out");
        var (ok, reason) = TryCreateJunction(link, _outside);
        Assert.True(ok, reason);

        Assert.False(GrokTerminalPolicy.TryResolveCwd(_root, "link-out", out _, out var error));
        Assert.NotNull(error);
    }

    [Fact]
    public void WithLog_Preserves_Terminal_Policies_And_WithExtraEnv_Merges_Without_Mutating()
    {
        var envAllow = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "COAX_EXTRA" };
        var original = new GrokSessionOptions
        {
            Cwd = _root,
            TerminalAllowShell = true,
            TerminalEnvAllow = envAllow,
            ExtraEnv = new Dictionary<string, string> { ["A"] = "1" },
        };

        var cloned = original.WithLog(_ => { });
        Assert.True(cloned.TerminalAllowShell);
        Assert.Same(envAllow, cloned.TerminalEnvAllow);
        Assert.Equal("1", cloned.ExtraEnv["A"]);
        Assert.NotNull(cloned.Log);

        var merged = cloned.WithExtraEnv(new Dictionary<string, string>
        {
            ["A"] = "2",
            ["COAX_TODO_BRIDGE_URL"] = "http://127.0.0.1:1",
            ["COAX_TODO_BRIDGE_TOKEN"] = "tok",
        });
        Assert.Equal("2", merged.ExtraEnv["A"]);
        Assert.Equal("http://127.0.0.1:1", merged.ExtraEnv["COAX_TODO_BRIDGE_URL"]);
        Assert.Equal("1", cloned.ExtraEnv["A"]);
        Assert.True(merged.TerminalAllowShell);
        Assert.Same(envAllow, merged.TerminalEnvAllow);

        var agentEnv = GrokLaunchProfile.BuildAgentEnv(0, merged.ExtraEnv);
        Assert.Equal("http://127.0.0.1:1", agentEnv["COAX_TODO_BRIDGE_URL"]);
        Assert.Equal("tok", agentEnv["COAX_TODO_BRIDGE_TOKEN"]);
    }

    [Fact]
    public void Env_Policy_Allows_Whitelist_And_Explicit_Extensions_Only()
    {
        // 白名单：显示 / 本地化键放行（大小写不敏感）。
        foreach (var key in (string[])
                 [
                     "LANG", "lang", "LC_ALL", "LC_CTYPE", "LC_MESSAGES", "TZ", "TERM",
                     "COLUMNS", "LINES", "NO_COLOR", "FORCE_COLOR", "CLICOLOR", "CLICOLOR_FORCE",
                 ])
        {
            Assert.True(GrokTerminalPolicy.IsAllowedEnvKey(key), key);
        }

        // 原黑名单覆盖的可执行解析 / 注入键与工具解释键一律拒绝（fail-closed）。
        foreach (var key in (string[])
                 [
                     "PATH", "path", "COMSPEC", "SystemRoot", "LD_PRELOAD", "PSModulePath",
                     "GIT_SSH_COMMAND", "NODE_OPTIONS", "PYTHONPATH", "__COMPAT_LAYER", "HTTP_PROXY",
                     "PAGER", "GIT_PAGER", "GIT_EDITOR", "EDITOR", "VISUAL", "LESS", "SSH_AUTH_SOCK",
                     "COAX_EXTRA", " ", "",
                 ])
        {
            Assert.False(GrokTerminalPolicy.IsAllowedEnvKey(key), key);
        }

        // 显式策略扩展：仅在会话显式传入的集合内放行。
        var extra = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "COAX_EXTRA" };
        Assert.True(GrokTerminalPolicy.IsAllowedEnvKey("COAX_EXTRA", extra));
        Assert.True(GrokTerminalPolicy.IsAllowedEnvKey("coax_extra", extra));
        Assert.False(GrokTerminalPolicy.IsAllowedEnvKey("PATH", extra));
    }

    [Fact]
    public void UseShell_Policy_Defaults_To_Shell_When_Omitted_And_Rejects_Explicit_Shell_Without_Strategy()
    {
        // Grok CLI omits `shell` and sends the full command line in `command`; keep the legacy shell path.
        Assert.True(GrokTerminalPolicy.TryResolveUseShell(null, allowShell: false, out var omitted, out _));
        Assert.True(omitted);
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

            // 省略 shell 沿用 Grok 的 shell 命令行契约（PowerShell 执行），不受显式 shell=true 策略影响。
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
    public async Task Terminal_Create_Env_Whitelist_Accepts_Display_Keys_And_Explicit_Extensions()
    {
        if (!OperatingSystem.IsWindows()) return;
        var unknownEnv = new JsonObject
        {
            ["command"] = "cmd.exe",
            ["args"] = new JsonArray("/c", "exit", "0"),
            ["env"] = new JsonObject { ["LANG"] = "C", ["COAX_EXTRA"] = "1" },
            ["shell"] = false,
        };
        await using (var session = NewSession())
        {
            var denied = await Assert.ThrowsAsync<AcpProtocolException>(() =>
                ReverseAsync(session, GrokProtocol.TerminalCreate, unknownEnv));
            Assert.Contains("COAX_EXTRA", denied.Message);
            Assert.Contains("terminal/create 拒绝", denied.Message);
        }

        var extra = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "COAX_EXTRA" };
        await using (var session = NewSession(envAllow: extra))
        {
            var created = (JsonObject)(await ReverseAsync(session, GrokProtocol.TerminalCreate, unknownEnv))!;
            var id = created["terminalId"]!.GetValue<string>();
            Assert.StartsWith("term-", id);
            await ReverseAsync(session, GrokProtocol.TerminalRelease, new JsonObject { ["terminalId"] = id });
        }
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
    public async Task Terminal_Create_Omitted_Shell_Runs_PowerShell_Command_Line()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var session = NewSession();
        var created = (JsonObject)(await ReverseAsync(session, GrokProtocol.TerminalCreate, new JsonObject
        {
            ["command"] = "Write-Output COAX-SHELL-OK; Get-Location",
        }))!;
        var id = created["terminalId"]!.GetValue<string>();
        var status = (JsonObject)(await ReverseAsync(session, GrokProtocol.TerminalWaitForExit, new JsonObject
        {
            ["terminalId"] = id,
            ["timeoutMs"] = 15_000,
        }))!;
        Assert.Equal(0, status["exitCode"]?.GetValue<int>());
        var output = (JsonObject)(await ReverseAsync(session, GrokProtocol.TerminalOutput,
            new JsonObject { ["terminalId"] = id }))!;
        var text = output["output"]?.GetValue<string>() ?? "";
        Assert.Contains("COAX-SHELL-OK", text);
        Assert.Contains(Path.GetFileName(_root), text, StringComparison.OrdinalIgnoreCase);
        await ReverseAsync(session, GrokProtocol.TerminalRelease, new JsonObject { ["terminalId"] = id });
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

    private static (bool Ok, string Reason) TryCreateJunction(string link, string target)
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
            if (process is null) return (false, "mklink 启动失败：Process.Start 返回 null");
            var stderr = process.StandardError.ReadToEnd();
            if (!process.WaitForExit(5_000)) return (false, "mklink 超时");
            return (process.ExitCode == 0 && Directory.Exists(link),
                $"mklink 失败 exit={process.ExitCode} stderr={stderr.Trim()}");
        }
        catch (Exception ex)
        {
            return (false, "mklink 异常：" + ex.Message);
        }
    }
}
