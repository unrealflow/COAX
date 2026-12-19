using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Coax.Acp;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// B1-2（S-05）：HostToolBridge 全部路径工具接入 WorkspacePolicy——绝对 / 相对越界、
/// junction 逃逸拒绝，工作区内正常路径与 artifacts 默认目录不受影响。
/// </summary>
public sealed class HostToolBridgePathTests : IDisposable
{
    private readonly string _root;
    private readonly string _outside;
    private readonly HostToolBridge _bridge;

    public HostToolBridgePathTests()
    {
        var id = Guid.NewGuid().ToString("N");
        _root = Path.Combine(Path.GetTempPath(), "coax-host-bridge-" + id);
        _outside = Path.Combine(Path.GetTempPath(), "coax-host-bridge-out-" + id);
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(Path.Combine(_root, "sub"));
        File.WriteAllText(Path.Combine(_root, "sub", "a.txt"), "needle");
        Directory.CreateDirectory(Path.Combine(_root, "artifacts"));
        File.WriteAllText(Path.Combine(_root, "artifacts", "out.txt"), "artifact");
        Directory.CreateDirectory(_outside);
        File.WriteAllText(Path.Combine(_outside, "secret.txt"), "secret");
        _bridge = new HostToolBridge(() => null, _root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (Exception) { /* 测试清理 */ }
        try { Directory.Delete(_outside, true); } catch (Exception) { /* 测试清理 */ }
    }

    private static async Task<AcpException> AssertRejectedAsync(HostToolBridge bridge, string name,
        JsonObject args)
    {
        var ex = await Assert.ThrowsAsync<AcpException>(
            () => bridge.DispatchAsync(name, args, CancellationToken.None));
        Assert.Equal("PATH_OUTSIDE_WORKSPACE", ex.Code);
        return ex;
    }

    [Fact]
    public async Task Normal_Workspace_Paths_Still_Work()
    {
        var listed = await _bridge.DispatchAsync("list_dir",
            new JsonObject { ["path"] = "sub" }, CancellationToken.None);
        Assert.Equal(Path.Combine(Path.GetFullPath(_root), "sub"), listed["path"]!.GetValue<string>());
        var entries = listed["entries"]!.AsArray();
        Assert.Contains(entries, e => e!["name"]!.GetValue<string>() == "a.txt");

        var found = await _bridge.DispatchAsync("file_search",
            new JsonObject { ["query"] = "a.txt", ["path"] = "." }, CancellationToken.None);
        Assert.Contains(found["matches"]!.AsArray(),
            m => m!.GetValue<string>().EndsWith("a.txt", StringComparison.OrdinalIgnoreCase));

        var grep = await _bridge.DispatchAsync("grep_search",
            new JsonObject { ["query"] = "needle", ["path"] = "sub" }, CancellationToken.None);
        Assert.Single(grep["matches"]!.AsArray());

        var created = await _bridge.DispatchAsync("create_directory",
            new JsonObject { ["path"] = "newdir/nested" }, CancellationToken.None);
        Assert.True(created["ok"]!.GetValue<bool>());
        Assert.True(Directory.Exists(Path.Combine(_root, "newdir", "nested")));
    }

    [Fact]
    public async Task ListDir_And_Search_Reject_Outside_And_Traversal()
    {
        var outside = Path.Combine(_outside, "secret.txt");
        await AssertRejectedAsync(_bridge, "list_dir", new JsonObject { ["path"] = outside });
        await AssertRejectedAsync(_bridge, "list_dir", new JsonObject { ["path"] = @"..\" + Path.GetFileName(_outside) });
        await AssertRejectedAsync(_bridge, "file_search", new JsonObject { ["query"] = "*", ["path"] = _outside });
        await AssertRejectedAsync(_bridge, "grep_search", new JsonObject { ["query"] = "secret", ["path"] = _outside });
    }

    [Fact]
    public async Task CreateDirectory_Rejects_Outside_And_Does_Not_Create_It()
    {
        var target = Path.Combine(_outside, "created-outside");
        await AssertRejectedAsync(_bridge, "create_directory", new JsonObject { ["path"] = target });
        Assert.False(Directory.Exists(target));
        await AssertRejectedAsync(_bridge, "create_directory",
            new JsonObject { ["path"] = Path.Combine("..", Path.GetFileName(_outside), "created2") });
    }

    [Fact]
    public async Task Artifacts_Only_Allows_Workspace_Directories()
    {
        var defaultResult = await _bridge.DispatchAsync("artifacts", new JsonObject(), CancellationToken.None);
        var root = defaultResult["root"]!.GetValue<string>();
        Assert.Equal(Path.Combine(Path.GetFullPath(_root), "artifacts"), root);
        Assert.True(defaultResult["count"]!.GetValue<int>() >= 1);

        var inside = await _bridge.DispatchAsync("artifacts",
            new JsonObject { ["path"] = "artifacts" }, CancellationToken.None);
        Assert.Equal(root, inside["root"]!.GetValue<string>());

        await AssertRejectedAsync(_bridge, "artifacts", new JsonObject { ["path"] = _outside });
        await AssertRejectedAsync(_bridge, "artifacts",
            new JsonObject { ["path"] = Path.Combine("..", Path.GetFileName(_outside)) });
    }

    [Fact]
    public async Task RunTerminal_Rejects_Outside_And_Missing_Cwd_And_Runs_Inside()
    {
        await AssertRejectedAsync(_bridge, "run_terminal",
            new JsonObject { ["command"] = "exit 0", ["cwd"] = _outside });
        await AssertRejectedAsync(_bridge, "run_terminal",
            new JsonObject { ["command"] = "exit 0", ["cwd"] = "missing-dir" });

        var ok = await _bridge.DispatchAsync("run_terminal",
            new JsonObject { ["command"] = "exit 0", ["cwd"] = "sub", ["timeoutMs"] = 15000 },
            CancellationToken.None);
        Assert.Equal(0, ok["exitCode"]!.GetValue<int>());
        Assert.Equal(Path.Combine(Path.GetFullPath(_root), "sub"), ok["cwd"]!.GetValue<string>());
    }

    [Fact]
    public async Task FileOpen_And_FileDiff_Validate_Path_Before_Window_Target()
    {
        var seen = new List<string?>();
        var bridge = new HostToolBridge(() => null, _root)
        {
            FileOpenTarget = path => seen.Add(path),
            FileDiffTarget = (path, _) =>
            {
                seen.Add(path);
                return Task.FromResult(true);
            },
        };

        await AssertRejectedAsync(bridge, "file_open",
            new JsonObject { ["path"] = Path.Combine(_outside, "secret.txt") });
        await AssertRejectedAsync(bridge, "file_open", new JsonObject { ["path"] = "../secret.txt" });
        await AssertRejectedAsync(bridge, "file_diff",
            new JsonObject { ["path"] = Path.Combine(_outside, "secret.txt") });
        Assert.Empty(seen);

        var opened = await bridge.DispatchAsync("file_open",
            new JsonObject { ["path"] = "sub/a.txt" }, CancellationToken.None);
        Assert.True(opened["ok"]!.GetValue<bool>());
        var diff = await bridge.DispatchAsync("file_diff", new JsonObject(), CancellationToken.None);
        Assert.True(diff["ok"]!.GetValue<bool>());
        Assert.Equal(["sub/a.txt", null], seen);
    }

    [Fact]
    public async Task Junction_To_Outside_Is_Rejected_Across_Path_Tools()
    {
        // 非 Windows 无 mklink / junction，平台跳过（xunit 2.9.2 无 Assert.Skip）。
        if (!OperatingSystem.IsWindows()) return;
        var link = Path.Combine(_root, "escape-link");
        var (ok, reason) = TryCreateJunction(link, _outside);
        Assert.True(ok, reason);

        await AssertRejectedAsync(_bridge, "list_dir", new JsonObject { ["path"] = "escape-link" });
        await AssertRejectedAsync(_bridge, "create_directory",
            new JsonObject { ["path"] = "escape-link/newdir" });
        await AssertRejectedAsync(_bridge, "file_search",
            new JsonObject { ["query"] = "*", ["path"] = "escape-link" });
        await AssertRejectedAsync(_bridge, "artifacts", new JsonObject { ["path"] = "escape-link" });
        await AssertRejectedAsync(_bridge, "run_terminal",
            new JsonObject { ["command"] = "exit 0", ["cwd"] = "escape-link" });
        await AssertRejectedAsync(_bridge, "file_open",
            new JsonObject { ["path"] = Path.Combine("escape-link", "secret.txt") });
        Assert.False(Directory.Exists(Path.Combine(_outside, "newdir")));
    }

    [Fact]
    public async Task Goto_File_Is_Validated_Before_Window_Target()
    {
        var seen = new List<(string Kind, string Id)>();
        var bridge = new HostToolBridge(() => null, _root)
        {
            GoToTarget = (kind, id) => seen.Add((kind, id)),
        };

        await AssertRejectedAsync(bridge, "goto",
            new JsonObject { ["kind"] = "file", ["id"] = Path.Combine(_outside, "secret.txt") });
        await AssertRejectedAsync(bridge, "goto",
            new JsonObject { ["kind"] = "file", ["id"] = "../secret.txt" });
        Assert.Empty(seen);

        var opened = await bridge.DispatchAsync("goto",
            new JsonObject { ["kind"] = "file", ["id"] = "sub/a.txt" }, CancellationToken.None);
        Assert.True(opened["ok"]!.GetValue<bool>());
        var session = await bridge.DispatchAsync("goto",
            new JsonObject { ["kind"] = "session", ["id"] = "session-1" }, CancellationToken.None);
        Assert.True(session["ok"]!.GetValue<bool>());
        Assert.Equal([("file", "sub/a.txt"), ("session", "session-1")], seen);
    }

    [Fact]
    public async Task Nested_Junction_Escapes_Are_Not_Traversed_By_Search_And_Artifacts()
    {
        // 非 Windows 无 mklink / junction，平台跳过（xunit 2.9.2 无 Assert.Skip）。
        if (!OperatingSystem.IsWindows()) return;
        var searchLink = Path.Combine(_root, "sub", "escape-link");
        var artifactsLink = Path.Combine(_root, "artifacts", "escape-link");
        var (searchOk, searchReason) = TryCreateJunction(searchLink, _outside);
        Assert.True(searchOk, searchReason);
        var (artifactsOk, artifactsReason) = TryCreateJunction(artifactsLink, _outside);
        Assert.True(artifactsOk, artifactsReason);

        var found = await _bridge.DispatchAsync("file_search",
            new JsonObject { ["query"] = "*", ["path"] = "." }, CancellationToken.None);
        var names = found["matches"]!.AsArray().Select(m => m!.GetValue<string>()).ToList();
        Assert.DoesNotContain(names, p => p.Contains("secret.txt", StringComparison.OrdinalIgnoreCase)
                                         || p.StartsWith(Path.GetFullPath(_outside), StringComparison.OrdinalIgnoreCase));

        var grep = await _bridge.DispatchAsync("grep_search",
            new JsonObject { ["query"] = "secret", ["path"] = "." }, CancellationToken.None);
        Assert.Empty(grep["matches"]!.AsArray());

        var artifacts = await _bridge.DispatchAsync("artifacts", new JsonObject(), CancellationToken.None);
        Assert.Equal(1, artifacts["count"]!.GetValue<int>());
        var relative = artifacts["files"]!.AsArray().Select(f => f!["path"]!.GetValue<string>()).ToList();
        Assert.Equal(["out.txt"], relative);
    }

    private static (bool Ok, string Reason) TryCreateJunction(string link, string target)
    {
        try
        {
            var start = new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{link}\" \"{target}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var process = Process.Start(start);
            if (process is null) return (false, "mklink 启动失败：Process.Start 返回 null");
            var stderr = process.StandardError.ReadToEnd();
            if (!process.WaitForExit(5000)) return (false, "mklink 超时");
            return (process.ExitCode == 0 && Directory.Exists(link),
                $"mklink 失败 exit={process.ExitCode} stderr={stderr.Trim()}");
        }
        catch (Exception ex)
        {
            return (false, "mklink 异常：" + ex.Message);
        }
    }
}
