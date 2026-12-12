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
    [InlineData("ui", "ui")]
    [InlineData("terminal.create", "terminal_create")]
    [InlineData("terminal.list", "terminal_list")]
    [InlineData("terminal.read", "terminal_output")]
    [InlineData("terminal.wait", "terminal_wait_for_exit")]
    [InlineData("terminal.split", "terminal_split")]
    [InlineData("terminal.send", "terminal_send")]
    [InlineData("terminal.selection", "terminal_selection")]
    [InlineData("terminal.last-command", "terminal_last_command")]
    [InlineData("file.open", "file_open")]
    [InlineData("file.diff", "file_diff")]
    [InlineData("file.open-changed", "file_open_changed")]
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
            "worktree", "tab", "automations", "artifacts", "goto", "snapshot", "click", "ui",
        ];
        foreach (var verb in verbs) Assert.Contains(verb, CoaxIpcContract.ToolNames);
    }

    /// <summary>
    /// F5 完整清单（总纲 §3.3 F5）：worktree / terminal / file / tab / automations / artifacts / goto /
    /// snapshot / click 全在契约与白名单里。<c>terminal send</c> 与 <c>terminal wait --for tui-idle</c>
    /// 按 2026-12-10 复核裁决补齐（见 BACKLOG §4）。
    /// </summary>
    [Fact]
    public void PlanCommandFamiliesAreAllAdvertised()
    {
        string[] planTools =
        [
            "worktree",
            "terminal_create", "terminal_list", "terminal_output", "terminal_wait_for_exit", "terminal_split",
            "terminal_send",
            "file_open", "file_diff", "file_open_changed",
            "tab", "automations", "artifacts", "goto", "snapshot", "click", "ui",
        ];
        foreach (var tool in planTools)
        {
            Assert.Contains(tool, CoaxIpcContract.ToolNames);
            Assert.Contains(tool, Coax.Desktop.Services.HostToolBridge.ToolNames);
        }
    }

    [Fact]
    public void ExitCodesDistinguishPreconditions()
    {
        Assert.NotEqual(CoaxCli.ExitOk, CoaxCli.ExitNoBridge);
        Assert.NotEqual(CoaxCli.ExitNoBridge, CoaxCli.ExitToolError);
        Assert.NotEqual(CoaxCli.ExitToolError, CoaxCli.ExitBadArgs);
    }
}
