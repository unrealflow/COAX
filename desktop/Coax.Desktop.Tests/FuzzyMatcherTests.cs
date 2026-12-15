using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>FuzzyMatcher：命令面板 / 列表搜索的模糊与缩写匹配（含排序优先级）。</summary>
public sealed class FuzzyMatcherTests
{
    [Fact]
    public void EmptyQueryMatchesEverything()
    {
        Assert.Equal(1, FuzzyMatcher.Score("任意", ""));
        Assert.True(FuzzyMatcher.Matches("任意", null));
    }

    [Fact]
    public void ExactPrefixSubstringAndSubsequenceRankInOrder()
    {
        var exact = FuzzyMatcher.Score("compact", "compact");
        var prefix = FuzzyMatcher.Score("compact-session", "compact");
        var substring = FuzzyMatcher.Score("/compact", "compact");
        var acronym = FuzzyMatcher.Score("compact", "cpt");

        Assert.Equal(1300, exact);
        Assert.True(exact > prefix);
        Assert.True(prefix > substring);
        Assert.True(substring > acronym);
        Assert.True(acronym >= FuzzyMatcher.MatchThreshold);
    }

    [Fact]
    public void AcronymPrefersWordStarts()
    {
        // 词首命中（foo-bar）优先于散落命中（fxxoxxbxxr）。
        Assert.True(FuzzyMatcher.Score("foo-bar", "fb") > FuzzyMatcher.Score("fxxoxxbxxr", "fb"));
        Assert.True(FuzzyMatcher.Score("src/Coax.Desktop/App.axaml", "cda") >= FuzzyMatcher.MatchThreshold);
    }

    [Fact]
    public void CaseInsensitiveAndNoMatch()
    {
        Assert.Equal(1300, FuzzyMatcher.Score("COMPACT", "compact"));
        Assert.Equal(0, FuzzyMatcher.Score("compact", "xyz"));
        Assert.False(FuzzyMatcher.Matches("compact", "xyz"));
    }

    [Fact]
    public void ChineseCandidatesUseSameRules()
    {
        Assert.True(FuzzyMatcher.Matches("新会话", "新会"));
        Assert.True(FuzzyMatcher.Matches("导出 Markdown", "导出"));
        Assert.False(FuzzyMatcher.Matches("导出 Markdown", "导入"));
    }

    [Fact]
    public void WordStartHelperRecognizesSeparators()
    {
        Assert.True(FuzzyMatcher.IsWordStart("foo-bar", 4));
        Assert.True(FuzzyMatcher.IsWordStart("a/b", 2));
        Assert.False(FuzzyMatcher.IsWordStart("bar", 1));
    }
}
