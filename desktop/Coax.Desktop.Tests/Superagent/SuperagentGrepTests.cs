using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Superagent;
using Coax.Desktop.Services.Ui;
using Xunit;

namespace Coax.Desktop.Tests.Superagent;

/// <summary>
/// Super agent <c>grep</c> 工具：ripgrep 驱动后的契约（路径 / 行号 / 行文本、glob、截断、无匹配）
/// 与 rg 缺失时的报错 / 回退，并对照内置扫描器的命中集合。
/// </summary>
public sealed class SuperagentGrepTests : IDisposable
{
    private readonly string _root;
    private readonly string _outside;
    private readonly FakeSuperagentToolHost _host;
    private readonly SuperagentTools _tools;

    public SuperagentGrepTests()
    {
        var id = Guid.NewGuid().ToString("N");
        _root = Path.Combine(Path.GetTempPath(), "coax-superagent-grep-" + id);
        _outside = Path.Combine(Path.GetTempPath(), "coax-superagent-grep-outside-" + id);
        Directory.CreateDirectory(Path.Combine(_root, "sub"));
        Directory.CreateDirectory(Path.Combine(_root, ".hidden"));
        Directory.CreateDirectory(Path.Combine(_root, "bin"));
        Directory.CreateDirectory(_outside);
        File.WriteAllText(Path.Combine(_root, "notes.md"), "alpha\nbeta ripgrep gamma\n");
        File.WriteAllText(Path.Combine(_root, "code.txt"), "ripgrep in txt\n");
        File.WriteAllText(Path.Combine(_root, "sub", "deep.txt"), "ripgrep deep\n");
        File.WriteAllText(Path.Combine(_root, ".hidden", "secret.txt"), "ripgrep hidden\n");
        // ExcludedDirectories 中的 bin 不参与检索（与改造前的内置扫描器一致）。
        File.WriteAllText(Path.Combine(_root, "bin", "vendor.txt"), "ripgrep vendor\n");
        File.WriteAllText(Path.Combine(_root, "many.txt"),
            string.Join('\n', Enumerable.Range(1, 5).Select(i => "needle " + i)) + "\n");
        // NUL 字节让 rg 判定为二进制；内置扫描器会把它当文本读，这是本次改动的行为差。
        File.WriteAllBytes(Path.Combine(_root, "blob.bin"),
            [0x72, 0x69, 0x70, 0x67, 0x72, 0x65, 0x70, 0x00, 0x41]);
        File.WriteAllText(Path.Combine(_outside, "secret.txt"), "ripgrep outside\n");

        _host = new FakeSuperagentToolHost(_root);
        _tools = new SuperagentTools(_host, new CoaxCommandRegistry(new SynchronousUiDispatcher()));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (Exception) { }
        try { Directory.Delete(_outside, true); } catch (Exception) { }
    }

    [Fact]
    public async Task Grep_Returns_Workspace_Relative_Path_Line_And_Text()
    {
        var result = Parse(await _tools.GrepAsync("ws", "ripgrep gamma"));
        Assert.True(result["ok"]!.GetValue<bool>());
        Assert.Contains(result["data"]!["engine"]!.GetValue<string>(), new[] { "rg", "managed" });

        var match = Assert.Single(result["data"]!["matches"]!.AsArray());
        Assert.Equal("notes.md", match!["path"]!.GetValue<string>());
        Assert.Equal(2, match["line"]!.GetValue<int>());
        Assert.Equal("beta ripgrep gamma", match["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task Grep_Applies_Glob_Filter()
    {
        var txt = Parse(await _tools.GrepAsync("ws", "ripgrep", glob: "*.txt"));
        Assert.True(txt["ok"]!.GetValue<bool>());
        var txtPaths = txt["data"]!["matches"]!.AsArray()
            .Select(m => m!["path"]!.GetValue<string>()).OrderBy(p => p, StringComparer.Ordinal).ToList();
        Assert.Equal(new[] { ".hidden/secret.txt", "code.txt", "sub/deep.txt" }, txtPaths);

        var md = Parse(await _tools.GrepAsync("ws", "ripgrep", glob: "*.md"));
        var mdPaths = md["data"]!["matches"]!.AsArray().Select(m => m!["path"]!.GetValue<string>()).ToList();
        Assert.Equal(new[] { "notes.md" }, mdPaths);
    }

    [Fact]
    public async Task Grep_Returns_Empty_Result_When_Nothing_Matches()
    {
        var result = Parse(await _tools.GrepAsync("ws", "zzz-not-present"));
        Assert.True(result["ok"]!.GetValue<bool>());
        Assert.Empty(result["data"]!["matches"]!.AsArray());
        Assert.False(result["data"]!["truncated"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Grep_Truncates_At_Max_Results()
    {
        var limited = Parse(await _tools.GrepAsync("ws", "needle", maxResults: 2));
        Assert.True(limited["ok"]!.GetValue<bool>());
        Assert.Equal(2, limited["data"]!["matches"]!.AsArray().Count);
        Assert.True(limited["data"]!["truncated"]!.GetValue<bool>());

        var full = Parse(await _tools.GrepAsync("ws", "needle", maxResults: 10));
        Assert.Equal(5, full["data"]!["matches"]!.AsArray().Count);
        Assert.False(full["data"]!["truncated"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Grep_Rejects_Invalid_Pattern()
    {
        var result = Parse(await _tools.GrepAsync("ws", "(["));
        Assert.False(result["ok"]!.GetValue<bool>());
        Assert.Equal("PATTERN_INVALID", result["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task Grep_Managed_And_Ripgrep_Agree_On_Text_Fixture()
    {
        if (RipgrepLocator.Resolve(out _) is null) return;

        var managedJson = await WithEnvAsync(SuperagentGrep.EngineVariable, SuperagentGrep.ManagedEngine,
            () => _tools.GrepAsync("ws", "ripgrep"));
        var managed = Parse(managedJson);
        Assert.Equal("managed", managed["data"]!["engine"]!.GetValue<string>());

        var rgJson = await WithEnvAsync(SuperagentGrep.EngineVariable, SuperagentGrep.RipgrepEngine,
            () => _tools.GrepAsync("ws", "ripgrep"));
        var rg = Parse(rgJson);
        Assert.Equal("rg", rg["data"]!["engine"]!.GetValue<string>());

        // blob.bin 是二进制：rg 跳过、内置扫描器按文本读。除该文件的差异外命中集合必须一致。
        Assert.Equal(Signatures(managed), Signatures(rg));
    }

    [Fact]
    public async Task Grep_Respects_Gitignore_When_Ripgrep_Is_Used()
    {
        if (RipgrepLocator.Resolve(out _) is null) return;
        if (!TryGitInit(_root)) return;

        File.WriteAllText(Path.Combine(_root, "ignored.txt"), "ripgrep ignored\n");
        File.WriteAllText(Path.Combine(_root, ".gitignore"), "ignored.txt\n");

        var result = Parse(await WithEnvAsync(SuperagentGrep.EngineVariable, SuperagentGrep.RipgrepEngine,
            () => _tools.GrepAsync("ws", "ripgrep")));
        Assert.True(result["ok"]!.GetValue<bool>());
        var paths = result["data"]!["matches"]!.AsArray().Select(m => m!["path"]!.GetValue<string>()).ToList();
        Assert.Contains("notes.md", paths);
        Assert.DoesNotContain("ignored.txt", paths);
    }

    [Fact]
    public async Task Grep_Skips_Binary_Files_When_Ripgrep_Is_Used()
    {
        if (RipgrepLocator.Resolve(out _) is null) return;

        var result = Parse(await WithEnvAsync(SuperagentGrep.EngineVariable, SuperagentGrep.RipgrepEngine,
            () => _tools.GrepAsync("ws", "ripgrep")));
        Assert.True(result["ok"]!.GetValue<bool>());
        var paths = result["data"]!["matches"]!.AsArray().Select(m => m!["path"]!.GetValue<string>()).ToList();
        Assert.DoesNotContain("blob.bin", paths);
        Assert.Contains("notes.md", paths);
    }

    [Fact]
    public async Task Grep_Falls_Back_To_Managed_When_Ripgrep_Is_Missing()
    {
        var missing = Path.Combine(_root, "no-such-rg.exe");
        var result = Parse(await WithEnvAsync(SuperagentGrep.ExecutableVariable, missing, () =>
            WithEnvAsync(SuperagentGrep.EngineVariable, "auto", () => _tools.GrepAsync("ws", "ripgrep"))));

        Assert.True(result["ok"]!.GetValue<bool>());
        Assert.Equal("managed", result["data"]!["engine"]!.GetValue<string>());
        Assert.Contains("ripgrep", result["data"]!["warning"]!.GetValue<string>());
        Assert.NotEmpty(result["data"]!["matches"]!.AsArray());
    }

    [Fact]
    public async Task Grep_Reports_Missing_Ripgrep_When_Engine_Is_Forced()
    {
        var missing = Path.Combine(_root, "no-such-rg.exe");
        var result = Parse(await WithEnvAsync(SuperagentGrep.ExecutableVariable, missing, () =>
            WithEnvAsync(SuperagentGrep.EngineVariable, SuperagentGrep.RipgrepEngine,
                () => _tools.GrepAsync("ws", "ripgrep"))));

        Assert.False(result["ok"]!.GetValue<bool>());
        Assert.Equal("GREP_RG_MISSING", result["error"]!.GetValue<string>());
        Assert.Contains(SuperagentGrep.ExecutableVariable, result["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task Grep_Skips_Directory_Links_Pointing_Outside_The_Workspace()
    {
        var link = Path.Combine(_root, "escape");
        if (!TryCreateDirectoryLink(link, _outside)) return;

        var result = Parse(await _tools.GrepAsync("ws", "ripgrep outside"));
        Assert.True(result["ok"]!.GetValue<bool>());
        Assert.Empty(result["data"]!["matches"]!.AsArray());
    }

    private static List<string> Signatures(JsonObject result)
    {
        var matches = result["data"]!["matches"]!.AsArray()
            .Where(m => m!["path"]!.GetValue<string>() != "blob.bin")
            .Select(m => m!["path"]!.GetValue<string>() + ":" + m["line"]!.GetValue<int>() + ":" +
                         m["text"]!.GetValue<string>())
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToList();
        return matches;
    }

    private static async Task<T> WithEnvAsync<T>(string name, string? value, Func<Task<T>> action)
    {
        var previous = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, value);
        try
        {
            return await action();
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, previous);
        }
    }

    private static bool TryGitInit(string root)
    {
        try
        {
            var start = new ProcessStartInfo("git", ["init", "-q", root])
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var process = Process.Start(start);
            if (process is null) return false;
            process.WaitForExit(5000);
            return process.ExitCode == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool TryCreateDirectoryLink(string link, string target)
    {
        try
        {
            Directory.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception)
        {
            // Windows 未开开发者模式时退回到 junction（无需管理员）。
        }

        try
        {
            var start = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var process = Process.Start(start);
            if (process is null) return false;
            process.WaitForExit(5000);
            return Directory.Exists(link);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static JsonObject Parse(string json) => JsonNode.Parse(json)!.AsObject();
}
