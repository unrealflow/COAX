using System;
using System.IO;
using System.Linq;
using Coax.Desktop.Services.Contracts;
using Coax.Desktop.Services.Ui;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>UI remote surface: the contract exposes only the six user-operation primitives.</summary>
public sealed class UiContractTests
{
    [Fact]
    public void ActionSurfaceIsExactlyTheSixPrimitives()
    {
        Assert.Equal(
            new[] { "ui.click", "ui.drag", "ui.key", "ui.scroll", "ui.tree", "ui.type" },
            UiActionContract.Actions.OrderBy(a => a, StringComparer.Ordinal));
        Assert.All(UiActionContract.Actions, a => Assert.StartsWith("ui.", a));
    }

    [Fact]
    public void WriteActionsAreClickTypeKeyDrag()
    {
        Assert.True(UiActionContract.IsWrite(UiActionContract.Click));
        Assert.True(UiActionContract.IsWrite(UiActionContract.Type));
        Assert.True(UiActionContract.IsWrite(UiActionContract.Key));
        Assert.True(UiActionContract.IsWrite(UiActionContract.Drag));
        Assert.False(UiActionContract.IsWrite(UiActionContract.Tree));
        Assert.False(UiActionContract.IsWrite(UiActionContract.Scroll));
    }

    [Fact]
    public void ObserveModesCoverTheFourDocumentedModes()
    {
        Assert.Equal(
            new[] { "delta", "none", "patch", "summary" },
            UiActionContract.ObserveModes.OrderBy(a => a, StringComparer.Ordinal));
        Assert.Equal(UiActionContract.ObserveDelta, "delta");
    }

    [Theory]
    [InlineData("删除会话", "", true)]
    [InlineData("CloseButton", "关闭窗口", true)]
    [InlineData("session:01a2", "删除会话", true)]
    [InlineData("HistoryButton", "会话历史", false)]
    [InlineData("ComposerInput", "输入消息", false)]
    [InlineData("file:D:\\SDK\\COAX\\.gitattributes", "Move to Recycle Bin", true)]
    public void DangerousTargetsRequireConfirm(string id, string label, bool expected)
    {
        Assert.Equal(expected, UiActionContract.IsDangerousText(id, label));
    }

    [Fact]
    public void BridgeContractAdvertisesTheUiTool()
    {
        Assert.Contains(CoaxIpcContract.Tools.Ui, CoaxIpcContract.ToolNames);
        Assert.Contains(Coax.Desktop.Services.HostToolBridge.ToolNames, n => n == CoaxIpcContract.Tools.Ui);
    }

    /// <summary>
    /// Design doc §8: Services/Ui/* may read the tree and raise control events only.
    /// Command execution, service calls, ViewModel writes and internal shortcuts are forbidden.
    /// </summary>
    [Fact]
    public void UiSurfaceDoesNotCallInternalApis()
    {
        var dir = Path.Combine(FindRepoRoot(), "desktop", "Coax.Desktop", "Services", "Ui");
        Assert.True(Directory.Exists(dir), dir);
        string[] forbidden =
        [
            "Command.Execute(", "SendAsync(", "AutomationService.", "SourceControlGateway",
            "GoToTarget", "TerminalSendTarget", "AppSnapshotFactory",
        ];
        foreach (var file in Directory.EnumerateFiles(dir, "*.cs"))
        {
            var text = File.ReadAllText(file);
            foreach (var token in forbidden)
                Assert.False(text.Contains(token, StringComparison.Ordinal),
                    $"{Path.GetFileName(file)} calls {token}");
        }
    }

    [Fact]
    public void DuplicateIdsAreSuffixedDeterministically()
    {
        var ids = new[] { "ComposerInput", "ComposerInput", "HistoryButton", "ComposerInput",
            "ComposerInput#2", "ComposerInput#2" };
        Assert.Equal(
            new[] { "ComposerInput", "ComposerInput#2", "HistoryButton", "ComposerInput#3",
                "ComposerInput#2#2", "ComposerInput#2#3" },
            UiTreeReader.MakeUnique(ids));
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "desktop", "Coax.Desktop")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}
