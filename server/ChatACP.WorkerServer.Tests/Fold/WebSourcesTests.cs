using Coax.Acp;
using Xunit;

namespace ChatACP.WorkerServer.Tests.Fold;

/// <summary>WebSearch 的引用网站按域名去重（Grok verb_group.rs 的 sources 口径）。</summary>
public sealed class WebSourcesTests
{
    [Fact]
    public void DeduplicatesHostsAcrossResults()
    {
        var hosts = WebSources.Extract(
            "- https://example.com/a\n- https://www.example.com/b\n- http://other.org/c");
        Assert.Equal(2, hosts.Count);
        Assert.Contains("example.com", hosts);
        Assert.Contains("other.org", hosts);
    }

    [Fact]
    public void StopsAtTrailingPunctuation()
    {
        var hosts = WebSources.Extract("see (https://docs.example.com/page).");
        Assert.Equal(new[] { "docs.example.com" }, hosts);
    }

    [Fact]
    public void IgnoresNonUrlsAndInvalidHosts()
    {
        Assert.Empty(WebSources.Extract("no links here"));
        Assert.Empty(WebSources.Extract("https://"));
        Assert.Empty(WebSources.Extract(""));
    }
}