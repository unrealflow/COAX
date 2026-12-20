using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ChatACP.WorkerServer.Core.Acp;
using ChatACP.WorkerServer.Core.Workers;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Superagent;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// B4-6（§3.9）：桌面与 server Core 的跨端契约测试。
/// 桌面测试工程同时可见两端实现（Coax.Desktop + Coax.AcpHost → Core），是双实现同输入断言的唯一落点；
/// server 侧只保留单端现状钉住用例。
/// 归属结论：ACP 取消语义与写管线归 Core 单点；工作区路径解析 Core 单点（WorkspacePolicy）；
/// 原子写两份实现（Core 不能反向引用桌面）；日志脱敏尚未统一原语（本测试只钉住现状）。
/// </summary>
public sealed class CrossStackContractTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "desktop", "Coax.Desktop")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    [Fact]
    public async Task AtomicWrite_BothImplementations_WriteSameBytes_AndShareRetryTable()
    {
        var dir = Path.Combine(Path.GetTempPath(), "coax-contract-atomic-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var payload = Encoding.UTF8.GetBytes("contract 契约 原子写\r\nline2\n");
            var corePath = Path.Combine(dir, "core.txt");
            var desktopPath = Path.Combine(dir, "desktop.txt");

            ChatACP.WorkerServer.Core.Fs.AtomicFile.WriteAllBytes(corePath, payload);
            Coax.Desktop.Services.AtomicFile.WriteAllBytes(desktopPath, payload);

            Assert.Equal(payload, await File.ReadAllBytesAsync(corePath));
            Assert.Equal(payload, await File.ReadAllBytesAsync(desktopPath));
            Assert.Empty(Directory.GetFiles(dir, "*.tmp-*"));

            // 两端换名重试表一致。
            var coreTable = (int[])typeof(ChatACP.WorkerServer.Core.Fs.AtomicFile)
                .GetField("MoveRetryDelaysMs", BindingFlags.NonPublic | BindingFlags.Static)!
                .GetValue(null)!;
            var desktopTable = (int[])typeof(Coax.Desktop.Services.AtomicFile)
                .GetField("MoveRetryDelaysMs", BindingFlags.NonPublic | BindingFlags.Static)!
                .GetValue(null)!;
            Assert.Equal(new[] { 10, 20, 30, 50, 80, 80, 80 }, coreTable);
            Assert.Equal(coreTable, desktopTable);

            // 同口径：两端都在换名前 Flush(flushToDisk: true)。
            var repo = RepoRoot();
            var coreSource = File.ReadAllText(Path.Combine(repo, "server", "ChatACP.WorkerServer.Core", "Fs",
                "AtomicFile.cs"));
            var desktopSource = File.ReadAllText(Path.Combine(repo, "desktop", "Coax.Desktop", "Services",
                "AtomicFile.cs"));
            foreach (var source in new[] { coreSource, desktopSource })
            {
                var flush = source.IndexOf("Flush(flushToDisk: true)", StringComparison.Ordinal);
                Assert.True(flush > 0, "atomic write must flush to disk before rename");
                Assert.True(source.IndexOf("MoveWithRetry", flush, StringComparison.Ordinal) > flush,
                    "flush(flushToDisk: true) must precede MoveWithRetry");
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void PathResolution_WorkspacePolicy_And_WritePipeline_Resolve_Same_Inside_Paths()
    {
        var root = Path.Combine(Path.GetTempPath(), "coax-contract-path-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var outside = Path.Combine(Path.GetTempPath(), "coax-contract-outside-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            foreach (var input in new[] { "a.txt", @".\sub\b.txt", "sub/../c.txt" })
            {
                var pipelineAbs = WritePipeline.ResolveAbsolute(input, root);
                Assert.True(WorkspacePolicy.TryResolveInWorkspace(root, input, allowAbsolute: true,
                    requireExists: false, out var policyFull, out var error), error);
                var expected = Path.GetFullPath(Path.Combine(root, input));
                Assert.Equal(expected, pipelineAbs);
                Assert.Equal(expected.ToLowerInvariant(), policyFull.ToLowerInvariant());
            }

            // 越界输入：WorkspacePolicy 拒绝，写路径由 AssertWorkerWriteInWorkspace 拒绝；
            // 读路径 WritePipeline.ReadTextFile 当前只 ResolveAbsolute（已知缺口，钉住现状不改行为）。
            File.WriteAllText(outside, "outside-secret");
            Assert.False(WorkspacePolicy.TryResolveInWorkspace(root, outside, allowAbsolute: true,
                requireExists: false, out _, out _));
            Assert.Equal(Path.GetFullPath(outside), WritePipeline.ResolveAbsolute(outside, root));
            var gate = WorkerDuty.AssertWorkerWriteInWorkspace(outside, [root]);
            Assert.False(gate.Ok);
            Assert.Equal("outside-secret", WritePipeline.ReadTextFile(root, outside));
        }
        finally
        {
            try { File.Delete(outside); } catch { /* ignore */ }
            try { Directory.Delete(root, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public async Task CancelSemantics_SharedCoreAcpClient_FiltersBySession()
    {
        // ACP 取消语义归 Core 单点：desktop 经 Coax.Acp（GrokSession 门面 + Grok 拆分层）复用同一实现。
        var acpDir = Path.Combine(RepoRoot(), "desktop", "Coax.Acp");
        var grokSource = new StringBuilder(File.ReadAllText(Path.Combine(acpDir, "GrokSession.cs")));
        foreach (var file in Directory.GetFiles(Path.Combine(acpDir, "Grok"), "*.cs"))
            grokSource.Append('\n').Append(File.ReadAllText(file));
        Assert.Contains("_client.CancelPendingByMethod(GrokProtocol.SessionPrompt", grokSource.ToString());

        var duplex = new FakeDuplex();
        await using var client = new AcpClient { HoldOnDuplexClose = true };
        client.AttachDuplex(duplex);
        await duplex.ReadLoopStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var promptA = client.RequestAsync("session/prompt",
            new JsonObject { ["sessionId"] = "A", ["prompt"] = new JsonArray() }, 0);
        var promptB = client.RequestAsync("session/prompt",
            new JsonObject { ["sessionId"] = "B", ["prompt"] = new JsonArray() }, 0);
        // 写循环是异步的（B3-3），等两帧都上管道再断言。
        for (var i = 0; i < 100 && duplex.RequestsOf("session/prompt").Count < 2; i++)
            await Task.Delay(20);
        Assert.Equal(2, duplex.RequestsOf("session/prompt").Count);

        var released = client.CancelPendingByMethod("session/prompt",
            new OperationCanceledException("cancel A"), "A");
        Assert.Equal(1, released);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => promptA.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(promptB.IsCompleted);

        var releasedAll = client.CancelPendingByMethod("session/prompt",
            new OperationCanceledException("cancel all"));
        Assert.Equal(1, releasedAll);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => promptB.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void Redaction_DesktopImplementations_And_ServerEnvSanitize_DoNotLeakSecrets()
    {
        // 现状：桌面有多份独立脱敏（按形态替换），server 只有 env 白名单（语义不同，未统一原语）。
        const string secret = "sk-ant-api03-verysecretcontractvalue";
        const string bearer = "tok_contract_12345678";
        var shared = "Authorization: Bearer " + bearer + " api_key=" + secret;

        var model = new SuperagentModel("contract", "Contract", "claude-x", "https://api.anthropic.com",
            secret, null, null, null, new Dictionary<string, string>(), new Dictionary<string, string>(),
            SuperagentModel.SourceGrok);
        using var http = new HttpClient();
        using var anthropic = new AnthropicMessagesChatClient(model, http);
        var anthropicRedacted = anthropic.RedactForTest(shared);
        Assert.DoesNotContain(secret, anthropicRedacted);
        Assert.DoesNotContain(bearer, anthropicRedacted);

        var crashRedacted = CrashDump.Redact(shared);
        Assert.DoesNotContain(secret, crashRedacted);
        Assert.DoesNotContain(bearer, crashRedacted);

        var config = "{\"appSecret\":\"app-secret-value-123\",\"signSecret\":\"sign-secret-value-456\"," +
                     "\"webhook\":\"https://open.feishu.cn/open-apis/bot/v2/hook/token-abc\"}";
        var configRedacted = SuperagentConfigRead.Redact(config);
        Assert.DoesNotContain("app-secret-value-123", configRedacted);
        Assert.DoesNotContain("sign-secret-value-456", configRedacted);
        Assert.DoesNotContain("token-abc", configRedacted);

        var previousProvider = EnvSanitize.SystemProxyProvider;
        try
        {
            EnvSanitize.SystemProxyProvider = () => new Dictionary<string, string>();
            var sanitized = EnvSanitize.Sanitize(new Dictionary<string, string?>
            {
                ["PATH"] = "C:\\Windows",
                ["GITHUB_TOKEN"] = secret,
                ["AWS_SECRET_ACCESS_KEY"] = "aws-secret-123",
                ["COAX_MCP_TOKEN"] = bearer,
            });
            Assert.Equal("C:\\Windows", sanitized["PATH"]);
            Assert.False(sanitized.ContainsKey("GITHUB_TOKEN"));
            Assert.False(sanitized.ContainsKey("AWS_SECRET_ACCESS_KEY"));
            Assert.False(sanitized.ContainsKey("COAX_MCP_TOKEN"));
        }
        finally
        {
            EnvSanitize.SystemProxyProvider = previousProvider;
        }
    }

    private static string? Str(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private sealed class FakeDuplex : IAcpDuplex
    {
        private readonly object _gate = new();
        private Action<string>? _onLine;

        public TaskCompletionSource ReadLoopStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<JsonObject> Sent { get; } = [];

        public Task SendLineAsync(string line, CancellationToken ct = default)
        {
            if (JsonNode.Parse(line) is JsonObject msg)
            {
                lock (_gate) Sent.Add(msg);
            }
            return Task.CompletedTask;
        }

        public async Task RunReadLoopAsync(Action<string> onLine, CancellationToken ct)
        {
            lock (_gate) _onLine = onLine;
            ReadLoopStarted.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { /* 测试结束关闭 */ }
        }

        public Task CloseAsync() => Task.CompletedTask;

        public List<JsonObject> RequestsOf(string method)
        {
            lock (_gate) return Sent.Where(m => Str(m["method"]) == method).ToList();
        }
    }
}
