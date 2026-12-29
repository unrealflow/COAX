using System.Linq;
using Coax.Desktop.Services.Superagent;
using Xunit;

namespace Coax.Desktop.Tests.Superagent;

/// <summary>Super agent 斜杠命令目录：命令匹配与「整段输入才清空」的判定。</summary>
public sealed class SuperagentCommandCatalogTests
{
    [Theory]
    [InlineData("/compact", "compact")]
    [InlineData("  /Compact  ", "compact")]
    [InlineData("/new", "new")]
    [InlineData("/history", "history")]
    [InlineData("/stop", "stop")]
    [InlineData("/help", "help")]
    public void Match_AcceptsOnlyABareRegisteredCommand(string text, string expected) =>
        Assert.Equal(expected, SuperagentCommands.Match(text));

    [Theory]
    [InlineData("")]
    [InlineData("/")]
    [InlineData("/unknown")]
    [InlineData("/compact extra")]
    [InlineData("/help\nnext")]
    [InlineData("hello /compact")]
    public void Match_RejectsCommandsWithTrailingContent(string text) =>
        Assert.Null(SuperagentCommands.Match(text));

    [Fact]
    public void IsCommandOnly_KeepsUserDraftAfterTheCommand()
    {
        Assert.True(SuperagentCommands.IsCommandOnly("/compact", "compact"));
        Assert.True(SuperagentCommands.IsCommandOnly(" /COMPACT ", "compact"));
        Assert.False(SuperagentCommands.IsCommandOnly("/compact explain the API", "compact"));
        Assert.False(SuperagentCommands.IsCommandOnly("/new", "compact"));
    }

    [Fact]
    public void Catalog_PublishesTheFiveRequiredCommandsInPanelOrder()
    {
        Assert.Equal(["compact", "new", "history", "stop", "help"],
            SuperagentCommands.All.Select(command => command.Name));
        Assert.All(SuperagentCommands.All,
            command => Assert.False(string.IsNullOrWhiteSpace(command.Description)));
    }
}
