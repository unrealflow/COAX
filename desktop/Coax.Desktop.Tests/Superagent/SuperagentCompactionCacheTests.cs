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
/// 长会话压缩前后的缓存命中率：用假 Provider 记录 Provider 自身 prompt / cached，
/// 上下文窗口压到 40K、单轮灌 15K 字符，让真实 Super agent 压缩链路在几轮内触发；连跑 3 次看稳定性。
/// <para>
/// 压缩会把 MAF 历史清空并用摘要 + 保留回合重新播种，因此压缩后第一条请求必然掉命中；
/// 这里统计压缩前稳定段、重播种请求、同轮与下一短回合的恢复情况。
/// </para>
/// </summary>
public sealed class SuperagentCompactionCacheTests
{
    private const int Runs = 3;
    private const int MaxFillTurns = 20;
    private const int PostCompactionTurns = 3;
    private const int FillerChars = 15000;

    private readonly ITestOutputHelper _output;

    public SuperagentCompactionCacheTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public async Task Compaction_Resets_Cache_Then_Recovers()
    {
        for (var run = 1; run <= Runs; run++)
        {
            var root = Path.Combine(Path.GetTempPath(), "coax-compact-cache-" + Guid.NewGuid().ToString("N")[..10]);
            Directory.CreateDirectory(root);
            try
            {
                using var provider = new FakeAnthropicProvider();
                var outcome = await RunOnceAsync(provider, root, run);
                _output.WriteLine($"run {run}: {outcome}");
            }
            finally
            {
                try { Directory.Delete(root, true); } catch (Exception) { }
            }
        }
    }

    private async Task<string> RunOnceAsync(FakeAnthropicProvider provider, string root, int run)
    {
        var workspace = Path.Combine(root, "ws");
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
        // 工具定义经真实 MCP 能力通道进入回合；没有工具时假 Provider 不发 tool_use，压缩前后都统计不到请求。
        await using var capability = SuperagentCapabilityServer.Start(registry, tools);
        var store = new SuperagentStore(Path.Combine(root, "store"));
        var model = new SuperagentModel(
            Key: provider.BaseUrl + "/super|compact-model",
            DisplayName: "Compact",
            ModelId: "compact-model",
            BaseUrl: provider.BaseUrl + "/super",
            ApiKey: "test-key",
            ApiKeyEnv: null,
            ContextWindow: 40_000,
            MaxOutputTokens: 512,
            ReasoningEfforts: new Dictionary<string, string>(StringComparer.Ordinal),
            ExtraHeaders: new Dictionary<string, string>(StringComparer.Ordinal),
            Source: SuperagentModel.SourceGrok);
        var session = new SuperagentSession(runtime, ui, host, tools, store,
            catalog: () => [model],
            transport: SuperagentLoopBridge.From((m, _) => new AnthropicMessagesChatClient(m)));
        session.ApplyCapability(capability.Url, capability.Token);
        Assert.True(session.Available);

        provider.BeginMeasurement();
        var turnRanges = new List<(int Start, int End)>();
        var compactedAt = -1;
        for (var turn = 0; turn < MaxFillTurns; turn++)
        {
            var filler = new string((char)('a' + turn % 26), FillerChars);
            Assert.True(await session.SendAsync($"长会话第 {turn} 回合: {filler} 结束"));
            var end = provider.ConversationRequests("super").Count;
            turnRanges.Add((turnRanges.Count == 0 ? 0 : turnRanges[^1].End, end));
            if (compactedAt < 0 && runtime.Rows.OfType<CompactionRow>().Any())
            {
                compactedAt = turn;
                break;
            }
        }
        Assert.True(compactedAt >= 0, $"{MaxFillTurns} 轮内没有触发上下文压缩");

        // 后台压缩可能连续排队：等压缩卡数量稳定后再发短回合，避免把第二次重播种算进恢复段。
        var settled = -1;
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var count = runtime.Rows.OfType<CompactionRow>().Count();
            if (count == settled) break;
            settled = count;
            await Task.Delay(200);
        }
        // 已排队的后台压缩可能在大上下文收尾时连续执行：给它们一个完整的静默窗口。
        await Task.Delay(1500);
        settled = runtime.Rows.OfType<CompactionRow>().Count();
        var shortStart = provider.ConversationRequests("super").Count;

        // 压缩后只发短消息，避免再次击穿窗口，专注看重播种后的恢复。
        for (var turn = 0; turn < PostCompactionTurns; turn++)
        {
            Assert.True(await session.SendAsync($"压缩后第 {turn} 回合：继续"));
            var end = provider.ConversationRequests("super").Count;
            turnRanges.Add((turnRanges[^1].End, end));
        }

        var requests = provider.ConversationRequests("super").ToArray();
        var searchStart = turnRanges[Math.Max(0, compactedAt)].Start;
        var firstReseed = -1;
        for (var i = searchStart; i < requests.Length; i++)
        {
            // 正常增长回合的首个请求约 84–89% 命中；重播种只命中 system/tools 前缀。
            if (requests[i].HitRate < 0.7)
            {
                firstReseed = i;
                break;
            }
        }
        Assert.True(firstReseed >= 1, "压缩后没有出现重播种请求");

        var lastReseed = firstReseed;
        for (var i = shortStart - 1; i >= firstReseed; i--)
        {
            if (requests[i].HitRate < 0.7)
            {
                lastReseed = i;
                break;
            }
        }

        var pre = requests[Math.Max(0, firstReseed - 2)..firstReseed];
        var transition = requests[lastReseed..Math.Min(requests.Length, lastReseed + 2)];
        // 取最后一个短回合：把排队压缩的重播种都消化掉，看稳定后的恢复。
        var post = requests[Math.Max(shortStart, requests.Length - 2)..];

        var preRate = Rate(pre);
        var transitionRate = Rate(transition);
        var postRate = Rate(post);
        var firstTransition = requests[firstReseed].HitRate;
        var recovery = transition.Length > 1 ? transition[1].HitRate : 0;

        _output.WriteLine($"run {run}: compactedAtTurn={compactedAt} compactions={settled} " +
                          $"pre={preRate:P2} ({pre.Length} req) firstReseed={firstTransition:P2} " +
                          $"lastReseed={requests[lastReseed].HitRate:P2} sameTurnRecovery={recovery:P2} " +
                          $"post={postRate:P2} ({post.Length} req)");
        foreach (var request in transition)
            _output.WriteLine($"  transition prompt={request.PromptTokens} cached={request.CachedTokens} " +
                              $"rate={request.HitRate:P2}");

        Assert.True(firstTransition < preRate - 0.2,
            $"压缩重播种命中率 {firstTransition:P2} 应明显低于压缩前 {preRate:P2}");
        Assert.True(recovery > 0.95, $"压缩当轮第二次调用应恢复：{recovery:P2}");
        Assert.True(post.Length == 0 || postRate > 0.95,
            $"压缩后短回合命中率应恢复：{postRate:P2}");

        return $"pre={preRate:P2} firstReseed={firstTransition:P2} " +
               $"transition={transitionRate:P2} sameTurnRecovery={recovery:P2} post={postRate:P2}";
    }

    private static double Rate(IReadOnlyList<FakeRequest> requests)
    {
        var prompt = requests.Sum(request => (long)request.PromptTokens);
        var cached = requests.Sum(request => (long)request.CachedTokens);
        return prompt == 0 ? 0 : cached / (double)prompt;
    }
}
