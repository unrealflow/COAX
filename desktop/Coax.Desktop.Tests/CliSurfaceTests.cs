using Coax.Desktop;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Contracts;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>F5：CLI 脚本面与宿主桥白名单同源，别名不漏。出口码区分前置条件。</summary>
public sealed class CliSurfaceTests
{
    [Theory]
    [InlineData("worktree", "worktree")]
    [InlineData("wt", "worktree")]
    [InlineData("tab", "tab")]
    [InlineData("automations", "automations")]
    [InlineData("cron", "automations")]
    [InlineData("artifacts", "artifacts")]
    [InlineData("goto", "goto")]
    [InlineData("snapshot", "snapshot")]
    [InlineData("click", "click")]
    [InlineData("terminal.create", "terminal_create")]
    [InlineData("terminal.selection", "terminal_selection")]
    [InlineData("terminal.last-command", "terminal_last_command")]
    public void AliasesResolveToAdvertisedTools(string verb, string tool)
    {
        Assert.Equal(tool, CoaxCli.ToolFor(verb));
        Assert.Contains(tool, CoaxIpcContract.ToolNames);
    }

    [Fact]
    public void EveryRegisteredToolIsAdvertisedByBridge()
    {
        Assert.Equal(
            Coax.Desktop.Services.HostToolBridge.ToolNames.OrderBy(n => n, StringComparer.Ordinal),
            CoaxIpcContract.ToolNames.OrderBy(n => n, StringComparer.Ordinal));
    }

    [Fact]
    public void ScriptSurfaceCoversWorktreeTabAutomationsArtifactsGotoSnapshotClick()
    {
        string[] verbs =
        [
            "worktree", "tab", "automations", "artifacts", "goto", "snapshot", "click",
        ];
        foreach (var verb in verbs) Assert.Contains(verb, CoaxIpcContract.ToolNames);
    }

    [Fact]
    public void ExitCodesDistinguishPreconditions()
    {
        Assert.NotEqual(CoaxCli.ExitOk, CoaxCli.ExitNoBridge);
        Assert.NotEqual(CoaxCli.ExitNoBridge, CoaxCli.ExitToolError);
        Assert.NotEqual(CoaxCli.ExitToolError, CoaxCli.ExitBadArgs);
    }
}
