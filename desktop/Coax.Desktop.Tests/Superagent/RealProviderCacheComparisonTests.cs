using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Coax.Acp;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Superagent;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;
using Xunit;
using Xunit.Abstractions;

namespace Coax.Desktop.Tests.Superagent;

/// <summary>
/// 真实端点短测：MyFlicker DeepSeek 模型，2 个回合，对比 Super agent 与 Grok Build。
/// 默认跳过；设置 COAX_REAL_CACHE_TEST=1 才跑。
/// <para>
/// 用量取两端从 Provider SSE 归一化出的结果：Super 读 <c>TurnUsage.Session</c>，
/// Grok 读临时 GROK_HOME 的 <c>unified.jsonl</c>（prompt_tokens / cached_prompt_tokens）。
/// 两个字段与 Grok Build 的定义一致：prompt 是完整 prompt，cached 是命中子集。
/// </para>
/// </summary>
public sealed class RealProviderCacheComparisonTests
{
    private const string DefaultModelId = "CLAUDE-MYFLICKER-DEEPSEEK_V4_FLASH_0731";
    private const string DefaultGrokKey = "myflickerbridge-claude-myflicker-deepseek-v4-flash-0731";

    private readonly ITestOutputHelper _output;

    public RealProviderCacheComparisonTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public async Task Super_And_Grok_Real_Cache_Rates()
    {
        if (Environment.GetEnvironmentVariable("COAX_REAL_CACHE_TEST") != "1")
        {
            _output.WriteLine("跳过：设置 COAX_REAL_CACHE_TEST=1 才跑真实端点");
            return;
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var health = await http.GetAsync("http://127.0.0.1:17889/health");
        Assert.True(health.IsSuccessStatusCode, "MyFlicker bridge 未运行");

        var root = Path.Combine(Path.GetTempPath(), "coax-real-cache-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(root);
        try
        {
            var modelId = Environment.GetEnvironmentVariable("COAX_REAL_MODEL_ID") ?? DefaultModelId;
            var grokKey = Environment.GetEnvironmentVariable("COAX_REAL_GROK_KEY") ?? DefaultGrokKey;
            var workspace = Path.Combine(root, "ws");
            Directory.CreateDirectory(workspace);
            File.WriteAllText(Path.Combine(workspace, "note.txt"), "alpha\nbeta\ngamma\n");
            var home = Path.Combine(root, "grok-home");
            Directory.CreateDirectory(home);
            File.WriteAllText(Path.Combine(home, "config.toml"), BuildGrokConfig());

            var model = SuperagentModelCatalog.Load().FirstOrDefault(candidate =>
                string.Equals(candidate.ModelId, modelId, StringComparison.OrdinalIgnoreCase));
            Assert.NotNull(model);
            Assert.True(model.HasCredentials, "模型没有解析到凭据");
            _output.WriteLine($"model: {model.DisplayName} [{model.ModelId}]");

            var logPath = Path.Combine(home, "logs", "unified.jsonl");
            var grokOffset = File.Exists(logPath) ? new FileInfo(logPath).Length : 0;
            var grokExe = GrokLocation.ResolveExecutable();
            await RunGrokAsync(grokExe, home, workspace, grokKey);
            await Task.Delay(500);
            var grok = ReadGrokUsage(logPath, grokOffset);

            var super = await RunSuperAsync(model, workspace, root);

            _output.WriteLine($"Grok  Build: calls={grok.Calls} prompt={grok.Prompt} cached={grok.Cached} " +
                              $"hit={Rate(grok.Prompt, grok.Cached):P2}");
            _output.WriteLine($"Super agent: calls={super.Calls} prompt={super.Prompt} cached={super.Cached} " +
                              $"hit={Rate(super.Prompt, super.Cached):P2}");
            if (grok.Cached is null)
                _output.WriteLine("Grok 没有 Provider cache 字段：该模型不上报缓存");
            if (super.Cached is null)
                _output.WriteLine("Super 没有 Provider cache 字段：该模型不上报缓存");

            Assert.True(grok.Calls > 0, "Grok 没有推理用量记录");
            Assert.True(super.Calls > 0, "Super agent 没有推理用量记录");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (Exception) { }
        }
    }

    private static double Rate(long prompt, long? cached) =>
        prompt <= 0 || cached is null ? 0 : cached.Value / (double)prompt;

    private async Task<(int Calls, long Prompt, long? Cached)> RunSuperAsync(
        SuperagentModel loaded, string workspace, string root)
    {
        var model = loaded with
        {
            MaxOutputTokens = 4096,
            ReasoningEfforts = new Dictionary<string, string>(StringComparer.Ordinal),
        };
        var ui = new SynchronousUiDispatcher();
        var runtime = new SessionRuntime(ui)
        {
            LocalId = "super",
            IsSuperagent = true,
            StandaloneByteBudget = Coax.Acp.SessionMemoryBudget.PerSessionReservedBytes,
        };
        var host = new FakeSuperagentToolHost(workspace);
        var tools = new SuperagentTools(host, new CoaxCommandRegistry(ui));
        var session = new SuperagentSession(runtime, ui, host, tools,
            new SuperagentStore(Path.Combine(root, "store")),
            catalog: () => [model],
            transport: SuperagentLoopBridge.From((m, _) => new AnthropicMessagesChatClient(m)));
        Assert.True(session.Available);
        Assert.True(await session.SendAsync("读取 note.txt 并复述第一行"));
        Assert.True(await session.SendAsync("再读一次 note.txt，并复述第二行"));

        var usage = runtime.TurnUsage?.Session;
        Assert.NotNull(usage);
        return (usage.ModelCalls ?? 0, usage.InputTokens ?? 0, usage.CachedReadTokens);
    }

    private static (int Calls, long Prompt, long? Cached) ReadGrokUsage(string path, long offset)
    {
        if (!File.Exists(path)) return (0, 0, null);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        stream.Seek(offset, SeekOrigin.Begin);
        using var reader = new StreamReader(stream);
        var calls = 0;
        long prompt = 0;
        long cached = 0;
        var sawCache = false;
        while (reader.ReadLine() is { } line)
        {
            if (!line.Contains("inference_done", StringComparison.Ordinal)) continue;
            try
            {
                using var document = JsonDocument.Parse(line);
                if (!document.RootElement.TryGetProperty("ctx", out var ctx) ||
                    !ctx.TryGetProperty("prompt_tokens", out var promptNode) ||
                    !promptNode.TryGetInt64(out var promptValue))
                    continue;
                calls++;
                prompt += promptValue;
                if (ctx.TryGetProperty("cached_prompt_tokens", out var cachedNode) &&
                    cachedNode.TryGetInt64(out var cachedValue))
                {
                    cached += cachedValue;
                    sawCache = true;
                }
            }
            catch (JsonException)
            {
                // 日志行被截断时跳过。
            }
        }
        return (calls, prompt, sawCache ? cached : null);
    }

    private static async Task RunGrokAsync(string executable, string home, string workspace, string modelKey)
    {
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["GROK_HOME"] = home,
        };
        await RunGrokTurnAsync(executable, workspace, environment, modelKey, "读取 note.txt 并复述第一行", false);
        await RunGrokTurnAsync(executable, workspace, environment, modelKey, "再读一次 note.txt，并复述第二行", true);
    }

    private static async Task RunGrokTurnAsync(string executable, string workspace,
        IReadOnlyDictionary<string, string> environment, string modelKey, string prompt, bool continueSession)
    {
        var arguments = new List<string>();
        if (continueSession) arguments.Add("-c");
        arguments.AddRange([
            "-p", prompt,
            "-m", modelKey,
            "--cwd", workspace,
            "--always-approve",
            "--no-memory",
            "--no-subagents",
            "--disable-web-search",
            "--output-format", "plain",
        ]);
        await RunProcessAsync(executable, arguments, workspace, environment, TimeSpan.FromSeconds(180));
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
            throw new TimeoutException($"grok 运行超时：{string.Join(' ', arguments)}");
        }
        var output = await stdout;
        var error = await stderr;
        if (process.ExitCode != 0)
            throw new InvalidOperationException(
                $"grok 退出码 {process.ExitCode}\nstdout:\n{output}\nstderr:\n{error}");
    }

    /// <summary>复制真实配置，只关闭自动更新与 leader；不打印 key。</summary>
    private static string BuildGrokConfig()
    {
        var source = File.ReadAllText(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".grok", "config.toml"));
        source = source.Replace("auto_update = true", "auto_update = false", StringComparison.Ordinal);
        return source.Replace("[cli]\ninstaller", "[cli]\nuse_leader = false\ninstaller", StringComparison.Ordinal);
    }
}
