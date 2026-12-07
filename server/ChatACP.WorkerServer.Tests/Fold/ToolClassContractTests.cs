using Coax.Acp;
using Xunit;

namespace ChatACP.WorkerServer.Tests.Fold;

/// <summary>工具名到语义类别的分派：ACP kind 粒度不足以区分 grep / web_search / memory_search。</summary>
public sealed class ToolClassContractTests
{
    [Fact]
    public void GrepStaysPlainSearchEvenThoughAcpKindIsSearch()
    {
        Assert.Equal(ToolVerb.Search, ToolClassContract.Classify("GrokBuild:grep", "search"));
        Assert.Equal(ToolVerb.Search, ToolClassContract.Classify("grep", null));
    }

    [Fact]
    public void WebSearchWinsOverItsCoarseAcpSearchKind()
    {
        Assert.Equal(ToolVerb.WebSearch, ToolClassContract.Classify("GrokBuild:web_search", "search"));
        Assert.Equal(ToolVerb.WebSearch, ToolClassContract.Classify("web_search", "search"));
    }

    [Fact]
    public void WebFetchIsItsOwnVerbAndKeepsCallCountSemantics()
    {
        Assert.Equal(ToolVerb.WebFetch, ToolClassContract.Classify("GrokBuild:web_fetch", "fetch"));
        Assert.False(ToolClassContract.Classify("web_fetch", "fetch") == ToolVerb.WebSearch);
    }

    [Fact]
    public void MemorySearchAndSearchToolComeFromTheirOtherKind()
    {
        Assert.Equal(ToolVerb.MemorySearch, ToolClassContract.Classify("memory_search", "other"));
        Assert.Equal(ToolVerb.MemorySearch, ToolClassContract.Classify("memory_get", "read"));
        Assert.Equal(ToolVerb.IntegrationSearch, ToolClassContract.Classify("search_tool", "other"));
    }

    [Fact]
    public void KindIsTheFallbackWhenTheNameIsMissing()
    {
        Assert.Equal(ToolVerb.Read, ToolClassContract.Classify(null, "read"));
        Assert.Equal(ToolVerb.WebFetch, ToolClassContract.Classify("", "fetch"));
        Assert.Equal(ToolVerb.Search, ToolClassContract.Classify("tool", "search"));
        Assert.Equal(ToolVerb.Other, ToolClassContract.Classify("mcp__server__action", "other"));
    }

    [Fact]
    public void RunMembershipIncludesCommandsAndExcludesEdits()
    {
        Assert.True(ToolClassContract.JoinsRun(ToolVerb.Search));
        Assert.True(ToolClassContract.JoinsRun(ToolVerb.WebSearch));
        Assert.True(ToolClassContract.JoinsRun(ToolVerb.WebFetch));
        Assert.True(ToolClassContract.JoinsRun(ToolVerb.MemorySearch));
        Assert.True(ToolClassContract.JoinsRun(ToolVerb.IntegrationSearch));
        Assert.True(ToolClassContract.JoinsRun(ToolVerb.Execute));
        Assert.False(ToolClassContract.JoinsRun(ToolVerb.Edit));
        Assert.False(ToolClassContract.JoinsRun(ToolVerb.Other));
    }

    [Fact]
    public void McpDispatchIsStandaloneAndLabelOnly()
    {
        // Grok tool/mod.rs: verb_group_kind() 对 UseTool 返回 None（独立成行、断开 run），
        // 只有 label_kind() 归 McpCall，用于聚合/截断组头计数。
        Assert.Equal(ToolVerb.McpCall, ToolClassContract.Classify("use_tool", "other"));
        Assert.Equal(ToolVerb.McpCall, ToolClassContract.Classify(null, "use_tool"));
        Assert.False(ToolClassContract.JoinsRun(ToolVerb.McpCall));
        Assert.Null(ToolClassContract.Family(ToolVerb.McpCall));
        Assert.Equal("mcp_call", ToolClassContract.Key(ToolVerb.McpCall));
        Assert.Equal("调用 2 个 MCP 工具", ToolLabelContract.LabelOf("mcp_call", 2, running: false));
        Assert.Equal("正在调用 1 个 MCP 工具", ToolLabelContract.LabelOf("mcp_call", 1, running: true));
    }

    [Fact]
    public void McpTitleSplitsServerAndActionLikeGrok()
    {
        // Grok mcp_titleize_segment 只按 '_' 分词、首字母大写；server 里的 '-' 原样保留。
        Assert.Equal("Chatacp-tools View Image",
            ToolClassContract.McpTitle("chatacp-tools__view_image", "use_tool"));
        Assert.Equal("View Image", ToolClassContract.McpTitle("view_image", "use_tool"));
        // 拿不到 _meta 里的工具名时，Grok 用 tool_call.title 兜底并同样切词（tracker.rs:2205）。
        Assert.Equal("Chatacp-tools View Image",
            ToolClassContract.McpTitle(null, "chatacp-tools__view_image"));
        Assert.Equal("Use Tool", ToolClassContract.McpTitle(null, "use_tool"));
        Assert.Equal("MCP", ToolClassContract.McpTitle("  ", null));
    }

    [Fact]
    public void KeysAreStablePerVerb()
    {
        Assert.Equal("web_search", ToolClassContract.Key(ToolVerb.WebSearch));
        Assert.Equal("web_fetch", ToolClassContract.Key(ToolVerb.WebFetch));
        Assert.Equal("memory_search", ToolClassContract.Key(ToolVerb.MemorySearch));
        Assert.Equal("search", ToolClassContract.Key(ToolVerb.Search));
        Assert.Equal("read", ToolClassContract.Key(ToolVerb.Read));
        Assert.Equal("other", ToolClassContract.Key(ToolVerb.Other));
    }

    [Fact]
    public void PlainSearchStaysFoldableWhenFailedOrEmpty()
    {
        // Grok search.rs:521-525：普通 Search 无条件可折，空结果与失败原因都要能展开。
        Assert.True(ToolClassContract.IsFoldable(ToolVerb.Search, false, false, false, false, false));
        Assert.True(ToolClassContract.IsFoldable(ToolVerb.Search, true, false, false, false, false));
    }

    [Fact]
    public void SearchToolAndMemorySearchRequireSuccessAndPreview()
    {
        Assert.False(ToolClassContract.IsFoldable(ToolVerb.IntegrationSearch, true, true, false, false, false));
        Assert.False(ToolClassContract.IsFoldable(ToolVerb.MemorySearch, false, false, false, false, false));
        Assert.True(ToolClassContract.IsFoldable(ToolVerb.MemorySearch, false, true, false, false, false));
    }

    [Fact]
    public void WebFetchNeedsSuccessButWebSearchCanShowItsError()
    {
        Assert.False(ToolClassContract.IsFoldable(ToolVerb.WebFetch, true, true, false, false, false));
        Assert.True(ToolClassContract.IsFoldable(ToolVerb.WebSearch, true, false, false, false, false));
        Assert.False(ToolClassContract.IsFoldable(ToolVerb.WebFetch, false, false, false, false, false));
    }

    [Fact]
    public void ReadAndEditFoldOnTheirOwnSections()
    {
        Assert.False(ToolClassContract.IsFoldable(ToolVerb.Read, false, false, false, false, false));
        Assert.True(ToolClassContract.IsFoldable(ToolVerb.Read, false, false, false, true, false));
        Assert.True(ToolClassContract.IsFoldable(ToolVerb.Edit, false, false, false, false, true));
        Assert.True(ToolClassContract.IsFoldable(ToolVerb.Edit, true, false, false, false, false));
    }
}
