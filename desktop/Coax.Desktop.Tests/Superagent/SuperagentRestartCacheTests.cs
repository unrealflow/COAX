using System;
using System.Collections.Generic;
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

namespace Coax.Desktop.Tests.Superagent;

/// <summary>
/// 重启后继续上次会话的缓存命中率：同一 store 先跑 3 个回合，再用新 session 恢复并发送新消息，
/// 对比“同进程新回合首调”与“恢复后新回合首调”的 Provider 命中率和请求前缀。
/// <para>
/// 假 Provider 没有 TTL，恢复后的首调若仍然低命中，就能排除上游缓存过期，定位到会话状态序列化往返。
/// </para>
/// </summary>
public sealed class SuperagentRestartCacheTests : IDisposable
{
    private readonly string _root;
    private readonly ITestOutputHelper _output;

    public SuperagentRestartCacheTests(ITestOutputHelper output)
    {
        _output = output;
        _root = Path.Combine(Path.GetTempPath(), "coax-restart-cache-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (Exception) { }
    }

    [Fact]
    public async Task Restored_Session_First_Request_Reuses_The_Previous_Prefix()
    {
        using var provider = new FakeAnthropicProvider();
        provider.Log = line => _output.WriteLine("  " + line);

        var workspace = Path.Combine(_root, "ws");
        Directory.CreateDirectory(workspace);
        // 接近真实会话的单次工具输出量级：前缀越长，恢复路径上的任何重写越容易被命中率暴露。
        File.WriteAllText(Path.Combine(workspace, "note.txt"),
            string.Join("\n", Enumerable.Range(1, 400).Select(i => $"line {i} of the restart cache fixture")));

        var ui = new SynchronousUiDispatcher();
        var model = new SuperagentModel(
            Key: provider.BaseUrl + "/restart|fake-model",
            DisplayName: "Fake",
            ModelId: "fake-model",
            BaseUrl: provider.BaseUrl + "/restart",
            ApiKey: "test-key",
            ApiKeyEnv: null,
            ContextWindow: 200_000,
            MaxOutputTokens: 8192,
            ReasoningEfforts: new Dictionary<string, string>(StringComparer.Ordinal),
            ExtraHeaders: new Dictionary<string, string>(StringComparer.Ordinal),
            Source: SuperagentModel.SourceGrok);
        var host = new FakeSuperagentToolHost(workspace);
        var registry = new CoaxCommandRegistry(ui);
        var tools = new SuperagentTools(host, registry);
        // 工具面只经通用能力通道进入回合：测试一并走真实 MCP 服务端，否则请求没有工具定义
        // （假 Provider 不会发 tool_use，回合只有一次调用，缓存前缀断言失去意义）。
        await using var capability = SuperagentCapabilityServer.Start(registry, tools);
        var storeRoot = Path.Combine(_root, "store");
        var logs = new List<string>();
        void Collect(string line)
        {
            lock (logs) logs.Add(line);
        }

        SuperagentSession NewSession(string localId)
        {
            var runtime = new SessionRuntime(ui)
            {
                LocalId = localId,
                IsSuperagent = true,
                StandaloneByteBudget = Coax.Acp.SessionMemoryBudget.PerSessionReservedBytes,
            };
            var session = new SuperagentSession(runtime, ui, host, tools, new SuperagentStore(storeRoot),
                log: Collect,
                catalog: () => [model],
                transport: SuperagentLoopBridge.From((m, _) => new AnthropicMessagesChatClient(m, Collect)));
            session.ApplyCapability(capability.Url, capability.Token);
            return session;
        }

        var first = NewSession("super-a");
        for (var i = 1; i <= 6; i++)
            Assert.True(await first.SendAsync("warmup " + i));

        // 同进程新回合（基线）：上一回合结束到这一回合开始只隔几毫秒，缓存应当是热的。
        var baselineMark = provider.Requests.Count;
        Assert.True(await first.SendAsync("measure baseline"));
        var baseline = provider.Requests.Skip(baselineMark).ToArray();
        _output.WriteLine($"same-process turn requests={baseline.Length}");
        foreach (var request in baseline)
            _output.WriteLine($"  prompt={request.PromptTokens} cached={request.CachedTokens} rate={request.HitRate:P1}");
        Assert.True(baseline.Length >= 2, "同进程回合应包含工具循环的两次调用");
        var baselineFirst = baseline[0];

        // 等落盘包含本回合的 agentSession，再模拟进程重启。
        var sessionPath = new SuperagentStore(storeRoot).SessionPath;
        try
        {
            await WaitForPersistAsync(sessionPath, "measure baseline", TimeSpan.FromSeconds(10));
        }
        catch (TimeoutException)
        {
            var exists = File.Exists(sessionPath);
            var size = exists ? new FileInfo(sessionPath).Length : -1;
            lock (logs) _output.WriteLine($"persist timeout: exists={exists} size={size} logs={string.Join(" | ", logs)}");
            throw;
        }

        var restartMark = provider.Requests.Count;
        var second = NewSession("super-b");
        Assert.True(await second.SendAsync("after restart"));
        var restored = provider.Requests.Skip(restartMark).ToArray();
        _output.WriteLine($"restored turn requests={restored.Length}");
        foreach (var request in restored)
            _output.WriteLine($"  prompt={request.PromptTokens} cached={request.CachedTokens} rate={request.HitRate:P1}");
        Assert.True(restored.Length >= 2, "恢复后的回合也应包含工具循环的两次调用");
        var restoredFirst = restored[0];

        // 与重启前最后一条请求比对：恢复后的首条请求应当完整复用它作为前缀。
        var previousLast = provider.Requests[baselineMark + baseline.Length - 1];
        var lcp = CommonPrefix(previousLast.Canonical, restoredFirst.Canonical);
        _output.WriteLine($"prefix: lcp={lcp}/{previousLast.Canonical.Length} " +
                          $"prevLen={previousLast.Canonical.Length} curLen={restoredFirst.Canonical.Length}");
        _output.WriteLine($"  prev=[{Window(previousLast.Canonical, lcp)}]");
        _output.WriteLine($"  cur =[{Window(restoredFirst.Canonical, lcp)}]");

        _output.WriteLine($"baseline first rate={baselineFirst.HitRate:P1} " +
                          $"restored first rate={restoredFirst.HitRate:P1}");

        lock (logs)
        {
            _output.WriteLine($"client logs={logs.Count}");
            foreach (var line in logs) _output.WriteLine("  " + line);
        }
        Assert.Contains(logs, line => line.Contains("命中=", StringComparison.Ordinal));
        Assert.Contains(logs, line => line.Contains("公共前缀=", StringComparison.Ordinal));
        Assert.DoesNotContain(logs, line => line.Contains("失败=", StringComparison.Ordinal));

        Assert.True(baselineFirst.HitRate > 0.9,
            $"同进程新回合首调命中率只有 {baselineFirst.HitRate:P1}");
        Assert.True(restoredFirst.HitRate > 0.9,
            $"重启恢复后首调命中率只有 {restoredFirst.HitRate:P1}（前缀 lcp={lcp}）");

        // 对照：前缀结构完整，只让上游缓存过期。首调应整段未命中，同回合第二次调用立即恢复。
        provider.ExpireCache();
        var expiryMark = provider.Requests.Count;
        int logMark;
        lock (logs) logMark = logs.Count;
        Assert.True(await second.SendAsync("after expiry"));
        var expired = provider.Requests.Skip(expiryMark).ToArray();
        _output.WriteLine($"expired turn requests={expired.Length}");
        foreach (var request in expired)
            _output.WriteLine($"  prompt={request.PromptTokens} cached={request.CachedTokens} rate={request.HitRate:P1}");
        Assert.True(expired.Length >= 2, "过期后的回合也应包含工具循环的两次调用");
        Assert.Equal(0, expired[0].CachedTokens);
        Assert.True(expired[^1].HitRate > 0.5,
            $"缓存过期后同回合第二次调用应立即复用新前缀，实际 {expired[^1].HitRate:P1}");
        lock (logs)
            Assert.Contains(logs.Skip(logMark), line => line.Contains("cached=0", StringComparison.Ordinal));
    }

    private static async Task WaitForPersistAsync(string path, string marker, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                if (File.Exists(path))
                {
                    // 与原子替换并发：允许 Delete 共享，避免我们的读句柄挡住 File.Move 覆盖。
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(stream);
                    if (reader.ReadToEnd().Contains(marker, StringComparison.Ordinal))
                        return;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                /* 写入中 / 句柄竞争，下一轮再读 */
            }
            await Task.Delay(25);
        }
        throw new TimeoutException("会话状态没有在预期时间内落盘：" + path);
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
        var start = Math.Max(0, offset - 100);
        var end = Math.Min(text.Length, offset + 140);
        return text[start..end]
            .Replace('\u0001', '|').Replace('\u0002', '|').Replace('\u0003', '|').Replace('\u0004', '|')
            .Replace('\r', ' ').Replace('\n', ' ');
    }
}
