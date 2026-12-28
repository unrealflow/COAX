using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Superagent;
using Coax.Desktop.Services.Ui;
using Microsoft.Extensions.AI;
using Xunit;

namespace Coax.Desktop.Tests.Superagent;

/// <summary>P0 工具：<c>create_session</c> 限额、路径边界、只读工具与结构化错误。</summary>
public sealed class SuperagentToolsTests : IDisposable
{
    private readonly string _root;
    private readonly string _outside;
    private readonly FakeSuperagentToolHost _host;
    private readonly CoaxCommandRegistry _registry;
    private readonly SuperagentTools _tools;

    public SuperagentToolsTests()
    {
        var id = Guid.NewGuid().ToString("N");
        _root = Path.Combine(Path.GetTempPath(), "coax-superagent-tools-" + id);
        _outside = Path.Combine(Path.GetTempPath(), "coax-superagent-tools-outside-" + id);
        Directory.CreateDirectory(Path.Combine(_root, "sub", "nested"));
        Directory.CreateDirectory(Path.Combine(_root, "empty"));
        Directory.CreateDirectory(_outside);
        File.WriteAllText(Path.Combine(_root, "a.txt"), "0123456789");
        File.WriteAllText(Path.Combine(_root, "sub", "b.txt"), "B");
        File.WriteAllText(Path.Combine(_root, "sub", "nested", "c.txt"), "C");
        File.WriteAllText(Path.Combine(_outside, "secret.txt"), "secret");

        _host = new FakeSuperagentToolHost(_root);
        _registry = new CoaxCommandRegistry(new SynchronousUiDispatcher());
        CoaxCommandRegistry.RegisterSuperagentP0(_registry, _host);
        _tools = new SuperagentTools(_host, _registry);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (Exception) { }
        try { Directory.Delete(_outside, true); } catch (Exception) { }
    }

    [Fact]
    public async Task CreateSession_Is_Limited_To_One_Per_Turn()
    {
        _tools.BeginTurn();
        var first = Parse(await _tools.CreateSessionAsync("ws", "修登录"));
        Assert.True(first["ok"]!.GetValue<bool>());
        Assert.Equal("sess-1", first["data"]!["sessionId"]!.GetValue<string>());

        var second = Parse(await _tools.CreateSessionAsync("ws", "再建一个"));
        Assert.False(second["ok"]!.GetValue<bool>());
        Assert.Equal("LIMIT_CREATE_SESSION", second["error"]!.GetValue<string>());
        Assert.Equal(1, _host.CreateCalls);
    }

    [Fact]
    public async Task BeginTurn_Resets_The_Create_Limit()
    {
        _tools.BeginTurn();
        Assert.True(Parse(await _tools.CreateSessionAsync("ws", "一"))["ok"]!.GetValue<bool>());
        _tools.BeginTurn();
        Assert.True(Parse(await _tools.CreateSessionAsync("ws", "二"))["ok"]!.GetValue<bool>());
        Assert.Equal(2, _host.CreateCalls);
    }

    [Fact]
    public async Task CreateSession_Rejects_Unknown_Workspace_And_Empty_Task()
    {
        var unknown = Parse(await _tools.CreateSessionAsync("missing", "x"));
        Assert.Equal("WORKSPACE_NOT_FOUND", unknown["error"]!.GetValue<string>());

        var empty = Parse(await _tools.CreateSessionAsync("ws", "  "));
        Assert.Equal("TASK_REQUIRED", empty["error"]!.GetValue<string>());
        Assert.Equal(0, _host.CreateCalls);
    }

    [Fact]
    public async Task ReadFile_Reads_Outside_Workspace()
    {
        var traversal = ParseText(await _tools.ReadFileAsync("ws",
            "../" + Path.GetFileName(_outside) + "/secret.txt"));
        Assert.Equal("secret", traversal["data"]!["text"]!.GetValue<string>());

        var absolute = ParseText(await _tools.ReadFileAsync("ws", Path.Combine(_outside, "secret.txt")));
        Assert.Equal("secret", absolute["data"]!["text"]!.GetValue<string>());
        Assert.Equal(Path.GetFullPath(Path.Combine(_outside, "secret.txt")),
            absolute["data"]!["path"]!.GetValue<string>());
    }

    [Fact]
    public async Task ReadFile_Returns_Image_Content_Outside_Workspace()
    {
        var path = Path.Combine(_outside, "shot.png");
        // 1×1 PNG：不依赖 Skia 生成图片，验证 read_file 的图片分支与图像内容类型。
        File.WriteAllBytes(path, Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="));

        var result = await _tools.ReadFileAsync("ws", path);
        var contents = Assert.IsType<AIContent[]>(result);
        var caption = Assert.IsType<TextContent>(contents[0]);
        Assert.Contains("shot.png", caption.Text!);
        var image = Assert.IsType<DataContent>(contents[1]);
        Assert.Equal("image/png", image.MediaType);
        Assert.NotEmpty(image.Data.ToArray());
    }

    [Fact]
    public async Task ReadFile_Reads_Inside_Workspace_And_Truncates()
    {
        var full = ParseText(await _tools.ReadFileAsync("ws", "a.txt"));
        Assert.True(full["ok"]!.GetValue<bool>());
        Assert.Equal("0123456789", full["data"]!["text"]!.GetValue<string>());
        Assert.False(full["data"]!["truncated"]!.GetValue<bool>());

        var shortRead = ParseText(await _tools.ReadFileAsync("ws", "sub/b.txt", maxBytes: 0));
        Assert.True(shortRead["ok"]!.GetValue<bool>());
        Assert.Equal(1, shortRead["data"]!["bytes"]!.GetValue<int>());
        Assert.Equal("B", shortRead["data"]!["text"]!.GetValue<string>());

        var missing = ParseText(await _tools.ReadFileAsync("ws", "sub/missing.txt"));
        Assert.Equal("FILE_NOT_FOUND", missing["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task ListDir_Lists_One_Level_Only()
    {
        var root = Parse(await _tools.ListDirAsync("ws"));
        Assert.True(root["ok"]!.GetValue<bool>());
        var names = root["data"]!["entries"]!.AsArray().Select(e => e!["name"]!.GetValue<string>()).ToList();
        Assert.Contains("a.txt", names);
        Assert.Contains("sub", names);
        Assert.DoesNotContain("b.txt", names);

        var sub = Parse(await _tools.ListDirAsync("ws", "sub"));
        var subNames = sub["data"]!["entries"]!.AsArray().Select(e => e!["name"]!.GetValue<string>()).ToList();
        Assert.Contains("b.txt", subNames);
        Assert.Contains("nested", subNames);

        var outside = Parse(await _tools.ListDirAsync("ws", _outside));
        var outsideNames = outside["data"]!["entries"]!.AsArray().Select(e => e!["name"]!.GetValue<string>()).ToList();
        Assert.Contains("secret.txt", outsideNames);
        Assert.Equal(Path.GetFullPath(_outside), outside["data"]!["path"]!.GetValue<string>());
    }

    [Fact]
    public async Task SendMessage_And_StopTurn_Report_Unknown_Session()
    {
        Assert.True(Parse(await _tools.SendMessageAsync("s1", "你好"))["ok"]!.GetValue<bool>());
        Assert.Equal("SESSION_NOT_FOUND", Parse(await _tools.SendMessageAsync("nope", "你好"))["error"]!.GetValue<string>());
        Assert.True(Parse(await _tools.StopTurnAsync("s1"))["ok"]!.GetValue<bool>());
        Assert.Equal("SESSION_NOT_FOUND", Parse(await _tools.StopTurnAsync("nope"))["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task CoaxDo_Returns_Structured_Error_For_Unknown_Command()
    {
        var result = Parse(await _tools.DoAsync("session.delete"));
        Assert.False(result["ok"]!.GetValue<bool>());
        Assert.Equal("UNKNOWN_COMMAND", result["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task CoaxDo_Runs_A_Registered_Free_Command()
    {
        var arguments = JsonDocument.Parse("""{"workspace":"ws","status":"needs-you"}""").RootElement.Clone();
        var result = Parse(await _tools.DoAsync("todo.list", arguments));
        Assert.True(result["ok"]!.GetValue<bool>());
        var todo = Assert.Single(result["data"]!["todos"]!.AsArray());
        Assert.Equal("t1", todo!["id"]!.GetValue<string>());
        Assert.Equal("blocked", todo["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task CoaxDo_Session_Create_Shares_The_Per_Turn_Limit()
    {
        _tools.BeginTurn();
        var first = Parse(await _tools.DoAsync("session.create",
            JsonDocument.Parse("""{"workspace":"ws","task":"修复登录页"}""").RootElement.Clone()));
        Assert.True(first["ok"]!.GetValue<bool>());

        var second = Parse(await _tools.DoAsync("session.create",
            JsonDocument.Parse("""{"workspace":"ws","task":"再建一个独立会话"}""").RootElement.Clone()));
        Assert.False(second["ok"]!.GetValue<bool>());
        Assert.Equal("LIMIT_CREATE_SESSION", second["error"]!.GetValue<string>());
        Assert.Equal(1, _host.CreateCalls);
    }

    [Fact]
    public async Task Grep_Skips_Directory_Links_Pointing_Outside_The_Workspace()
    {
        var link = Path.Combine(_root, "escape");
        if (!TryCreateDirectoryLink(link, _outside))
        {
            // 当前账户 / 卷不允许建链接：路径边界已由 SuperagentPathsTests 覆盖。
            return;
        }

        var result = Parse(await _tools.GrepAsync("ws", "secret"));
        Assert.True(result["ok"]!.GetValue<bool>());
        Assert.Empty(result["data"]!["matches"]!.AsArray());
    }

    [Fact]
    public async Task ReadFile_Decodes_Utf16_With_Bom()
    {
        var path = Path.Combine(_root, "utf16.txt");
        File.WriteAllText(path, "你好", new System.Text.UnicodeEncoding(bigEndian: false, byteOrderMark: true));
        var result = ParseText(await _tools.ReadFileAsync("ws", "utf16.txt"));
        Assert.True(result["ok"]!.GetValue<bool>());
        Assert.Equal("你好", result["data"]!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task ReadFile_Rejects_Binary_Content()
    {
        var path = Path.Combine(_root, "blob.bin");
        File.WriteAllBytes(path, [0x41, 0x00, 0x42]);
        var result = ParseText(await _tools.ReadFileAsync("ws", "blob.bin"));
        Assert.Equal("BINARY_FILE", result["error"]!.GetValue<string>());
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
            var start = new System.Diagnostics.ProcessStartInfo("cmd.exe",
                $"/c mklink /J \"{link}\" \"{target}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var process = System.Diagnostics.Process.Start(start);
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

    /// <summary>read_file 的文本分支返回 JSON 字符串；图片分支返回 <see cref="AIContent"/> 数组。</summary>
    private static JsonObject ParseText(object result) => Parse(Assert.IsType<string>(result));
}
