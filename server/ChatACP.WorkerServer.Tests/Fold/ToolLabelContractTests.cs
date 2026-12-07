using Coax.Acp;
using Xunit;

namespace ChatACP.WorkerServer.Tests.Fold;

/// <summary>
/// 动词组 / 截断组词表的回归测试：WebSearch 去重、WebFetch 计数、Subagent 混合态、
/// 普通 Search 与 SearchTool / MemorySearch 分桶、失败后缀。
/// </summary>
public sealed class ToolLabelContractTests
{
    [Fact]
    public void WebSearchCountsDistinctDomains()
    {
        var label = ToolLabelContract.Compose([
            new(ToolVerb.WebSearch, false, false, new[] { "a.example.com", "b.example.com" }),
            new(ToolVerb.WebSearch, false, false, new[] { "a.example.com", "c.example.com" }),
        ]);

        Assert.Equal("搜索 3 个网站", label);
    }

    [Fact]
    public void WebSearchWithoutSourcesFallsBackToCalls()
    {
        var label = ToolLabelContract.Compose([
            new(ToolVerb.WebSearch, false, false),
            new(ToolVerb.WebSearch, false, false),
        ]);

        Assert.Equal("搜索 2 个网站", label);
    }

    [Fact]
    public void WebFetchKeepsCallCountAndIgnoresSources()
    {
        var label = ToolLabelContract.Compose([
            new(ToolVerb.WebFetch, false, false, new[] { "docs.example.com" }),
            new(ToolVerb.WebFetch, false, false, new[] { "docs.example.com" }),
        ]);

        Assert.Equal("抓取 2 个网站", label);
    }

    [Fact]
    public void SubagentMixedStatesReportRunningAndDone()
    {
        var label = ToolLabelContract.Compose([
            new(ToolVerb.Subagent, true, false),
            new(ToolVerb.Subagent, false, false),
            new(ToolVerb.Subagent, false, false),
        ]);

        Assert.Equal("正在运行 1 个子任务，已完成 2 个", label);
    }

    [Fact]
    public void SubagentAllRunningUsesPresentTense()
    {
        var label = ToolLabelContract.Compose([
            new(ToolVerb.Subagent, true, false),
            new(ToolVerb.Subagent, true, false),
        ]);

        Assert.Equal("正在运行 2 个子任务", label);
    }

    [Fact]
    public void PlainSearchIsItsOwnBucket()
    {
        var label = ToolLabelContract.Compose([
            new(ToolVerb.Search, false, false),
            new(ToolVerb.WebSearch, false, false, new[] { "a.example.com", "b.example.com" }),
            new(ToolVerb.Search, false, false),
        ]);

        Assert.Equal("搜索 2 个模式，搜索 2 个网站", label);
    }

    [Fact]
    public void SearchToolAndMemorySearchAreSeparateBuckets()
    {
        var label = ToolLabelContract.Compose([
            new(ToolVerb.MemorySearch, false, false),
            new(ToolVerb.IntegrationSearch, false, false),
        ]);

        Assert.Equal("搜索 1 条记忆，搜索 1 个 MCP 工具", label);
    }

    [Fact]
    public void FailedSearchCitationsDoNotCountAsSources()
    {
        var label = ToolLabelContract.Compose([
            new(ToolVerb.WebSearch, false, true, new[] { "fail.example.com" }),
            new(ToolVerb.WebSearch, false, false, new[] { "ok.example.com" }),
        ]);

        Assert.Equal("搜索 1 个网站 · 1 个失败", label);
    }

    [Fact]
    public void RunningMemberPutsTheWholeGroupInPresentTense()
    {
        var label = ToolLabelContract.Compose([
            new(ToolVerb.Read, true, false),
            new(ToolVerb.Execute, true, false),
        ]);

        Assert.Equal("正在读取 1 个文件，正在执行 1 条命令", label);
    }
}