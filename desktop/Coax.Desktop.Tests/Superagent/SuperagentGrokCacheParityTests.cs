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
using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace Coax.Desktop.Tests.Superagent;

/// <summary>
/// 用本地假 Anthropic Provider 实测：同一模型、同一网关口径下，Super agent 的 prompt cache 命中率
/// 不得低于 Grok Build。两端各跑 16 个预热回合把上下文养到同一量级，再测量 3 个回合，
/// 每回合一次 read_file 工具循环（2 次模型调用）。
/// <para>
/// 命中率只读 Provider 自身的计数：Σ cached / Σ prompt，与 Grok Build 的
/// cached_prompt_tokens / prompt_tokens 同义；只统计带工具定义的主对话请求，
/// Grok 的 title / summary 辅助请求不计入。
/// </para>
/// </summary>
public sealed class SuperagentGrokCacheParityTests : IDisposable
{
    private const int WarmupTurns = 16;
    private static readonly string[] MeasuredPrompts =
    [
        "测量一：读取 note.txt 并记住第一行",
        "测量二：再读一次 note.txt",
        "测量三：最后再读一次 note.txt",
    ];

    private readonly string _root;
    private readonly ITestOutputHelper _output;

    public SuperagentGrokCacheParityTests(ITestOutputHelper output)
    {
        _output = output;
        _root = Path.Combine(Path.GetTempPath(), "coax-cache-parity-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (Exception) { }
    }

    [Fact]
    public async Task Superagent_CacheHitRate_Is_Not_Lower_Than_GrokBuild()
    {
        string grok;
        try
        {
            grok = GrokLocation.ResolveExecutable();
        }
        catch (FileNotFoundException)
        {
            throw SkipException.ForSkip("未安装 grok CLI：跳过 Super agent / Grok Build 缓存对照");
        }

        using var provider = new FakeAnthropicProvider();
        provider.Log = line => _output.WriteLine("  " + line);
        _output.WriteLine("fake provider = " + provider.BaseUrl);

        var grokRate = await RunGrokAsync(grok, provider);
        _output.WriteLine($"Grok Build   : {grokRate:P2}");

        provider.Reset();
        var superRate = await RunSuperAsync(provider);
        _output.WriteLine($"Super agent  : {superRate:P2}");

        Assert.True(grokRate > 0, "Grok Build 没有产生可统计的缓存命中");
        Assert.True(superRate > 0, "Super agent 没有产生可统计的缓存命中");
        Assert.True(superRate + 0.005 >= grokRate,
            $"Super agent 缓存命中率 {superRate:P2} 低于 Grok Build {grokRate:P2}");
    }

    private async Task<double> RunGrokAsync(string executable, FakeAnthropicProvider provider)
    {
        var providerBaseUrl = provider.BaseUrl;
        var home = Path.Combine(_root, "grok-home");
        var workspace = Path.Combine(_root, "grok-ws");
        Directory.CreateDirectory(home);
        Directory.CreateDirectory(workspace);
        File.WriteAllText(Path.Combine(workspace, "note.txt"), "first line\nsecond line\n");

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
            base_url = "{{providerBaseUrl}}/v1"
            name = "Fake"
            api_backend = "messages"
            api_key = "test-key"
            context_window = 200000
            """);

        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["GROK_HOME"] = home,
            ["GROK_MODELS_BASE_URL"] = providerBaseUrl + "/v1",
            ["XAI_API_KEY"] = "test-key",
        };

        // 先跑预热回合，把两端的上下文都养到同一量级；测量窗口只统计之后的 3 个回合。
        for (var i = 0; i < WarmupTurns; i++)
            await RunGrokTurnAsync(executable, workspace, environment, WarmupPrompt(i), continueSession: i > 0);

        provider.BeginMeasurement();
        foreach (var prompt in MeasuredPrompts)
            await RunGrokTurnAsync(executable, workspace, environment, prompt, continueSession: true);

        var requests = provider.ConversationRequests("default").ToArray();
        _output.WriteLine($"Grok measured requests: {requests.Length}");
        foreach (var request in requests)
            _output.WriteLine($"  grok provider prompt={request.PromptTokens} cached={request.CachedTokens} " +
                              $"rate={request.HitRate:P1} facade input={request.FacadeInputTokens}");
        _output.WriteLine($"  grok total prompt={requests.Sum(r => (long)r.PromptTokens)} " +
                          $"cached={requests.Sum(r => (long)r.CachedTokens)}");
        Assert.All(requests, request => Assert.Equal(request.PromptTokens,
            request.FacadeInputTokens + request.CachedTokens));
        for (var i = 1; i < requests.Length; i++)
        {
            if (requests[i].HitRate < 0.9)
                _output.WriteLine($"  divergence[{i}]: " + DescribeDivergence(requests[i - 1], requests[i]));
        }
        return Aggregate(requests);
    }

    private static string WarmupPrompt(int index) =>
        $"预热回合 {index}：" + new string((char)('a' + index % 26), 7000) + " 结束";

    private static async Task RunGrokTurnAsync(string executable, string workspace,
        IReadOnlyDictionary<string, string> environment, string prompt, bool continueSession)
    {
        var arguments = new List<string>();
        if (continueSession) arguments.Add("-c");
        arguments.AddRange([
            "-p", prompt,
            "-m", "fake-test",
            "--cwd", workspace,
            "--always-approve",
            "--no-memory",
            "--no-subagents",
            "--disable-web-search",
            "--output-format", "plain",
        ]);
        await RunProcessAsync(executable, arguments, workspace, environment, TimeSpan.FromSeconds(120));
    }

    private async Task<double> RunSuperAsync(FakeAnthropicProvider provider)
    {
        var providerBaseUrl = provider.BaseUrl;
        var workspace = Path.Combine(_root, "super-ws");
        Directory.CreateDirectory(workspace);
        File.WriteAllText(Path.Combine(workspace, "note.txt"), "first line\nsecond line\n");

        var ui = new SynchronousUiDispatcher();
        var runtime = new SessionRuntime(ui)
        {
            LocalId = "super",
            IsSuperagent = true,
            StandaloneByteBudget = Coax.Acp.SessionMemoryBudget.PerSessionReservedBytes,
        };
        var host = new FakeSuperagentToolHost(workspace);
        var registry = new CoaxCommandRegistry(ui);
        var tools = new SuperagentTools(host, registry);
        // 与生产同一条通用能力通道：工具清单来自 MCP 服务端，假 Provider 才会走 read_file 工具循环。
        await using var capability = SuperagentCapabilityServer.Start(registry, tools);
        var store = new SuperagentStore(Path.Combine(_root, "super-store"));
        var model = new SuperagentModel(
            Key: providerBaseUrl + "/super|fake-model",
            DisplayName: "Fake",
            ModelId: "fake-model",
            BaseUrl: providerBaseUrl + "/super",
            ApiKey: "test-key",
            ApiKeyEnv: null,
            ContextWindow: 200_000,
            MaxOutputTokens: 8192,
            ReasoningEfforts: new Dictionary<string, string>(StringComparer.Ordinal),
            ExtraHeaders: new Dictionary<string, string>(StringComparer.Ordinal),
            Source: SuperagentModel.SourceGrok);
        var session = new SuperagentSession(runtime, ui, host, tools, store,
            catalog: () => [model],
            transport: SuperagentLoopBridge.From((m, _) => new AnthropicMessagesChatClient(m)));
        session.ApplyCapability(capability.Url, capability.Token);

        // 与 Grok 同一套预热提示；上下文养到同一量级后再开测量窗口。
        for (var i = 0; i < WarmupTurns; i++)
            Assert.True(await session.SendAsync(WarmupPrompt(i)));

        provider.BeginMeasurement();
        foreach (var prompt in MeasuredPrompts)
            Assert.True(await session.SendAsync(prompt));

        var requests = provider.ConversationRequests("super").ToArray();
        _output.WriteLine("Super measured requests: " + requests.Length + ", cache breakpoints per request: " +
                          string.Join(", ", requests.Select(r => r.CacheBlocks)));
        foreach (var request in requests)
            _output.WriteLine($"  super provider prompt={request.PromptTokens} cached={request.CachedTokens} " +
                              $"rate={request.HitRate:P1} facade input={request.FacadeInputTokens} " +
                              $"tail={Tail(request.Canonical)}");
        _output.WriteLine($"  super total prompt={requests.Sum(r => (long)r.PromptTokens)} " +
                          $"cached={requests.Sum(r => (long)r.CachedTokens)}");
        Assert.All(requests, request => Assert.True(request.CacheBlocks >= 2,
            "每条 Super 请求都应在 system 与最后一条消息上带 cache_control"));
        Assert.All(requests, request => Assert.Equal(request.PromptTokens,
            request.FacadeInputTokens + request.CachedTokens));
        return Aggregate(requests);
    }

    private static string Tail(string text)
    {
        var tail = text.Length <= 260 ? text : text[^260..];
        return tail.Replace('\u0001', '|').Replace('\u0002', '|').Replace('\u0003', '|')
            .Replace('\u0004', '|').Replace('\u0005', '|').Replace('\u0006', '|')
            .Replace('\r', ' ').Replace('\n', ' ');
    }

    /// <summary>打印相邻两条请求的首个分歧点：回合首请求为何无法复用上一回合的前缀。</summary>
    private static string DescribeDivergence(FakeRequest previous, FakeRequest request)
    {
        var length = CommonPrefix(previous.Canonical, request.Canonical);
        return $"lcp={length}/{request.Canonical.Length} " +
               $"prev=[{Window(previous.Canonical, length)}] cur=[{Window(request.Canonical, length)}]";
    }

    private static int CommonPrefix(string left, string right)
    {
        var max = Math.Min(left.Length, right.Length);
        var index = 0;
        while (index < max && left[index] == right[index]) index++;
        return index;
    }

    private static string Window(string text, int offset)
    {
        var start = Math.Max(0, offset - 90);
        var end = Math.Min(text.Length, offset + 130);
        return text[start..end].Replace('\u0001', '|').Replace('\u0002', '|').Replace('\u0003', '|')
            .Replace('\u0004', '|').Replace('\r', ' ').Replace('\n', ' ');
    }

    private static double Aggregate(IReadOnlyList<FakeRequest> requests)
    {
        var prompt = requests.Sum(r => (long)r.PromptTokens);
        var cached = requests.Sum(r => (long)r.CachedTokens);
        return prompt == 0 ? 0 : (double)cached / prompt;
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
        foreach (var pair in environment) info.Environment[pair.Key] = pair.Value;

        using var process = Process.Start(info) ?? throw new InvalidOperationException("无法启动 " + executable);
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit((int)timeout.TotalMilliseconds))
        {
            try { process.Kill(true); } catch (Exception) { }
            var timedOut = stdout.Wait(1000) ? await stdout : "<pending>";
            var timedErr = stderr.Wait(1000) ? await stderr : "<pending>";
            throw new TimeoutException(
                $"grok 运行超时：{string.Join(' ', arguments)}\nstdout:\n{timedOut}\nstderr:\n{timedErr}");
        }
        var standardOutput = await stdout;
        var standardError = await stderr;
        if (process.ExitCode != 0)
            throw new InvalidOperationException(
                $"grok 退出码 {process.ExitCode}\nstdout:\n{standardOutput}\nstderr:\n{standardError}");
    }
}
