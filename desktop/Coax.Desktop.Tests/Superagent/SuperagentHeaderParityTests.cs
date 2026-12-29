using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Coax.Acp;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Superagent;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;
using Microsoft.Extensions.AI;
using Xunit;
using Xunit.Abstractions;

namespace Coax.Desktop.Tests.Superagent;

/// <summary>
/// 对标 Grok Build 与 Super agent 实际发往 Messages 端点的请求头：
/// 用同一个假 Provider 分别接住 Grok 的 <c>-p</c> 回合和 Super 的一次调用，打印差异。
/// </summary>
public sealed class SuperagentHeaderParityTests : IDisposable
{
    private readonly string _root;
    private readonly ITestOutputHelper _output;

    public SuperagentHeaderParityTests(ITestOutputHelper output)
    {
        _output = output;
        _root = Path.Combine(Path.GetTempPath(), "coax-header-parity-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (Exception) { }
    }

    [Fact]
    public async Task Grok_Build_And_Super_Agent_Headers_Are_Comparable()
    {
        using var provider = new FakeAnthropicProvider();
        var workspace = Path.Combine(_root, "ws");
        Directory.CreateDirectory(workspace);
        File.WriteAllText(Path.Combine(workspace, "note.txt"), "first line\nsecond line\n");

        var home = Path.Combine(_root, "grok-home");
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, "config.toml"), $$"""
            [cli]
            auto_update = false
            use_leader = false

            [features]
            telemetry = false
            model_list_refresh = false

            [models]
            default = "fake-test"

            [model.fake-test]
            model = "fake-model"
            base_url = "{{provider.BaseUrl}}/v1"
            name = "Fake"
            api_backend = "messages"
            api_key = "test-key"
            context_window = 200000

            [model.fake-test.extra_headers]
            x-api-key = "test-key"
            anthropic-version = "2023-06-01"
            """);
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["GROK_HOME"] = home,
            ["GROK_MODELS_BASE_URL"] = provider.BaseUrl + "/v1",
            ["XAI_API_KEY"] = "test-key",
        };
        await RunProcessAsync(FindGrokExecutable(), [
            "-p", "probe headers",
            "-m", "fake-test",
            "--cwd", workspace,
            "--always-approve",
            "--no-memory",
            "--no-subagents",
            "--disable-web-search",
            "--output-format", "plain",
        ], workspace, environment, TimeSpan.FromSeconds(120));

        var model = new SuperagentModel(
            Key: provider.BaseUrl + "/super|fake-model",
            DisplayName: "Fake",
            ModelId: "fake-model",
            BaseUrl: provider.BaseUrl + "/super",
            ApiKey: "test-key",
            ApiKeyEnv: null,
            ContextWindow: 200_000,
            MaxOutputTokens: 8192,
            ReasoningEfforts: new Dictionary<string, string>(StringComparer.Ordinal),
            ExtraHeaders: new Dictionary<string, string>(StringComparer.Ordinal),
            Source: SuperagentModel.SourceGrok);
        using var client = new AnthropicMessagesChatClient(model, log: null,
            context: new SuperagentConversationContext(Path.Combine(_root, "super-store")));
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "probe headers")]);

        var grok = provider.Requests.First(r => r.Namespace == "default" && r.ToolCount > 0);
        var super = provider.Requests.First(r => r.Namespace == "super");
        _output.WriteLine("grok headers:");
        foreach (var (name, value) in grok.Headers.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
            _output.WriteLine($"  {name}: {Redact(name, value)}");
        _output.WriteLine("super headers:");
        foreach (var (name, value) in super.Headers.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
            _output.WriteLine($"  {name}: {Redact(name, value)}");

        // Grok Build 在 messages 请求上带的会话 / 客户端头；Super 必须同名存在。
        string[] shared =
        [
            "x-grok-session-id", "x-grok-conv-id", "x-grok-conv-group-id", "x-grok-agent-id",
            "x-grok-turn-idx", "x-grok-req-id", "x-grok-model-override",
            "x-grok-client-identifier", "x-grok-client-mode", "x-grok-client-version",
            "Authorization", "anthropic-version", "x-api-key",
        ];
        foreach (var name in shared)
        {
            Assert.True(grok.Headers.ContainsKey(name), "Grok 未发送 " + name);
            Assert.True(super.Headers.ContainsKey(name), "Super 未发送 " + name);
        }

        Assert.Equal(super.Headers["x-grok-session-id"], super.Headers["x-grok-conv-id"]);
        Assert.Equal("fake-model", super.Headers["x-grok-model-override"]);
        Assert.Equal("1", super.Headers["x-grok-turn-idx"]);
        Assert.True(Guid.TryParse(super.Headers["x-grok-session-id"], out _));
        Assert.True(Guid.TryParse(super.Headers["x-grok-agent-id"], out _));
        Assert.True(Guid.TryParse(super.Headers["x-grok-req-id"], out _));
    }

    [Fact]
    public async Task Super_Session_Sends_Persisted_Identity_And_Rotates_On_New_Conversation()
    {
        using var provider = new FakeAnthropicProvider();
        var workspace = Path.Combine(_root, "session-ws");
        Directory.CreateDirectory(workspace);
        File.WriteAllText(Path.Combine(workspace, "note.txt"), "first line\nsecond line\n");

        var ui = new SynchronousUiDispatcher();
        var model = new SuperagentModel(
            Key: provider.BaseUrl + "/session|fake-model",
            DisplayName: "Fake",
            ModelId: "fake-model",
            BaseUrl: provider.BaseUrl + "/session",
            ApiKey: "test-key",
            ApiKeyEnv: null,
            ContextWindow: 200_000,
            MaxOutputTokens: 8192,
            ReasoningEfforts: new Dictionary<string, string>(StringComparer.Ordinal),
            ExtraHeaders: new Dictionary<string, string>(StringComparer.Ordinal),
            Source: SuperagentModel.SourceGrok);
        var host = new FakeSuperagentToolHost(workspace);
        var storeRoot = Path.Combine(_root, "session-store");

        SuperagentSession NewSession()
        {
            var runtime = new SessionRuntime(ui)
            {
                LocalId = "super-header",
                IsSuperagent = true,
                StandaloneByteBudget = Coax.Acp.SessionMemoryBudget.PerSessionReservedBytes,
            };
            var tools = new SuperagentTools(host, new CoaxCommandRegistry(ui));
            return new SuperagentSession(runtime, ui, host, tools, new SuperagentStore(storeRoot),
                catalog: () => [model],
                transport: SuperagentLoopBridge.From((m, ctx) => new AnthropicMessagesChatClient(m, log: null, context: ctx)));
        }

        var first = NewSession();
        var mark = provider.Requests.Count;
        Assert.True(await first.SendAsync("first turn"));
        var seed = provider.Requests[mark];
        var sessionId = seed.Headers["x-grok-session-id"];
        Assert.False(string.IsNullOrWhiteSpace(sessionId));
        Assert.Equal("1", seed.Headers["x-grok-turn-idx"]);

        await WaitForPersistAsync(new SuperagentStore(storeRoot).SessionPath, "first turn",
            TimeSpan.FromSeconds(10));

        // 重启恢复：session 不变，turn 序号按已落盘回合递增。
        var second = NewSession();
        mark = provider.Requests.Count;
        Assert.True(await second.SendAsync("after restart"));
        var restored = provider.Requests[mark];
        Assert.Equal(sessionId, restored.Headers["x-grok-session-id"]);
        Assert.Equal("2", restored.Headers["x-grok-turn-idx"]);

        // 新对话：换 session，turn 回到 1。
        Assert.True(await second.StartNewConversationAsync());
        mark = provider.Requests.Count;
        Assert.True(await second.SendAsync("new conversation"));
        var rotated = provider.Requests[mark];
        Assert.NotEqual(sessionId, rotated.Headers["x-grok-session-id"]);
        Assert.Equal("1", rotated.Headers["x-grok-turn-idx"]);
    }

    private static async Task WaitForPersistAsync(string path, string marker, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                if (File.Exists(path) && File.ReadAllText(path).Contains(marker, StringComparison.Ordinal))
                    return;
            }
            catch (IOException) { /* 写入中，下一轮再读 */ }
            await Task.Delay(25);
        }
        throw new TimeoutException("会话状态没有在预期时间内落盘：" + path);
    }

    [Fact]
    public void Conversation_Identity_Persists_Across_Restart_And_Rotates_On_New_Conversation()
    {        var root = Path.Combine(_root, "identity-store");
        var first = new SuperagentConversationContext(root);
        var original = first.Snapshot();
        first.BeginTurn(7);
        Assert.Equal(7, first.Snapshot().TurnIndex);

        // 模拟进程重启：同一目录重新加载，session / agent 必须保持。
        var restored = new SuperagentConversationContext(root).Snapshot();
        Assert.Equal(original.SessionId, restored.SessionId);
        Assert.Equal(original.GroupId, restored.GroupId);
        Assert.Equal(original.AgentId, restored.AgentId);

        // 新对话：session / group 换新，agent 不变。
        first.NewConversation();
        var rotated = first.Snapshot();
        Assert.NotEqual(original.SessionId, rotated.SessionId);
        Assert.NotEqual(original.GroupId, rotated.GroupId);
        Assert.Equal(original.AgentId, rotated.AgentId);
        Assert.Equal(1, rotated.TurnIndex);

        var afterRotate = new SuperagentConversationContext(root).Snapshot();
        Assert.Equal(rotated.SessionId, afterRotate.SessionId);
    }

    private static string Redact(string name, string value) =>
        name.Contains("api-key", StringComparison.OrdinalIgnoreCase)
            ? "<redacted:" + value.Length + ">"
            : value;

    private static string FindGrokExecutable()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".grok", "bin", OperatingSystem.IsWindows() ? "grok.exe" : "grok");
        if (File.Exists(path)) return path;
        return "grok";
    }

    private static async Task RunProcessAsync(string executable, IReadOnlyList<string> arguments,
        string workingDirectory, IReadOnlyDictionary<string, string> environment, TimeSpan timeout)
    {
        var info = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        foreach (var (key, value) in environment) info.Environment[key] = value;

        using var process = Process.Start(info) ?? throw new InvalidOperationException("无法启动 " + executable);
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit((int)timeout.TotalMilliseconds))
        {
            try { process.Kill(true); } catch (Exception) { }
            throw new TimeoutException("grok 运行超时：" + string.Join(' ', arguments));
        }
        await Task.WhenAll(stdout, stderr);
        if (process.ExitCode != 0)
            throw new InvalidOperationException(
                $"grok 退出码 {process.ExitCode}\nstdout:\n{stdout.Result}\nstderr:\n{stderr.Result}");
    }
}
