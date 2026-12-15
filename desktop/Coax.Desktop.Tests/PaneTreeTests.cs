using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>D1：右栏 pane 树与主 / 副组分屏（模型往返、拆组不丢终端、并组恢复）。</summary>
public sealed class PaneTreeTests
{
    private sealed class FakeHost : IDetailsTabsHost
    {
        public string Cwd { get; set; } = @"C:\ws";
        public List<TerminalTabRow> Tabs { get; } = [];
        public IReadOnlyList<TerminalTabRow> TerminalTabs => Tabs;
        public string ActiveTerminalId { get; set; } = "";
        public bool PaneStateApplied { get; set; }
        public bool TerminalOpen { get; set; }
        public int AgentRunningCount { get; set; }

        public TerminalTabRow CreateTerminalTab(string? title = null, TerminalProfileConfig? profile = null,
            IReadOnlyList<string>? restoreLines = null, string? tabId = null, string? tabColor = null,
            string? tabIcon = null)
        {
            var row = NewTab(tabId ?? "term-" + (Tabs.Count + 1), title ?? "终端 " + (Tabs.Count + 1));
            Tabs.Add(row);
            ActiveTerminalId = row.Id;
            return row;
        }

        public void EnsureTerminalStarted(TerminalTabRow row) { }
        public void CloseTerminalTab(string? id) { }
        public void ForceCloseTerminalTab(TerminalTabRow row) { }
        public void CloseAllTerminalTabs() { }
        public void RequestSourceControlRefresh() { }
        public void NotifyActiveTerminalChanged() { }
        public void NotifyTerminalListsChanged() { }
        public void NotifyMainPanels() { }
        public void ShowConversationPanel() { }
        public bool MainPanelActive { get; set; }
        public void FlushTrajectoryIfDirty() { }
    }

    private static TerminalTabRow NewTab(string id, string title) => new()
    {
        Id = id,
        Title = title,
        InitialTitle = title,
        Terminal = new TerminalViewModel(@"C:\ws", action => action(), scheduler: new ManualUiScheduler(),
            clipboard: new InMemoryClipboardService()),
    };

    [Fact]
    public void PaneTree_JsonRoundTripsLeafCountAndTabs()
    {
        var split = new PaneNode
        {
            Kind = PaneNodeKind.Split,
            First = PaneNode.Leaf([new PaneTabRef { Kind = 0 }]),
            Second = PaneNode.Leaf([new PaneTabRef { Kind = 1 }, new PaneTabRef { Kind = 2, TerminalId = "term-1" }]),
            Ratio = 0.33,
        };

        var json = JsonSerializer.Serialize(split);
        var back = JsonSerializer.Deserialize<PaneNode>(json)!;

        Assert.Equal(2, back.Leaves().Count());
        Assert.Equal(0.33, back.Ratio, 2);
        Assert.Equal(2, back.Second!.Tabs!.Count);
        Assert.Equal("term-1", back.Second.Tabs![1].TerminalId);
    }

    [Fact]
    public void SplitDetailsTab_MovesKindToSecondary_KeepsTerminals()
    {
        var host = new FakeHost();
        host.Tabs.Add(NewTab("term-1", "终端 1"));
        var details = new DetailsTabsViewModel(host);
        details.DetailsTab = 0;
        details.RefreshDetailsTabs();

        details.SplitDetailsTabCommand.Execute("1");

        Assert.True(details.GroupSplit);
        Assert.DoesNotContain(details.DetailsTabs, r => r.Key == "1");
        Assert.Contains(details.SecondaryTabs, r => r.Key == "1");
        // 终端留在主组：拆单个页签不搬其它页签。
        Assert.Contains(details.DetailsTabs, r => r.Key == "term-1");
        // 终端实例仍在，拆组只改条上归属。
        Assert.Single(host.Tabs);
    }

    [Fact]
    public void MergeDetailsGroups_RestoresPrimaryTabs()
    {
        var host = new FakeHost();
        var details = new DetailsTabsViewModel(host);
        details.FilesTabOpen = true;
        details.SplitDetailsTabCommand.Execute("1");
        Assert.True(details.GroupSplit);

        details.MergeDetailsGroupsCommand.Execute(null);

        Assert.False(details.GroupSplit);
        Assert.Empty(details.SecondaryTabs);
        Assert.Contains(details.DetailsTabs, r => r.Key == "1");
    }

    [Fact]
    public void BuildPaneTree_FlattensIntoSplitAndRestores()
    {
        var host = new FakeHost();
        host.Tabs.Add(NewTab("term-1", "终端 1"));
        var details = new DetailsTabsViewModel(host);
        details.DetailsTab = 101;
        details.RefreshDetailsTabs();
        details.SplitDetailsTabCommand.Execute("term-1");
        details.SetGroupRatio(0.35);

        var tree = details.BuildPaneTree();
        Assert.False(tree.IsLeaf);
        Assert.Equal(0.35, tree.Ratio, 2);
        Assert.Contains(tree.Second!.Tabs!, t => t.Kind == 2 && t.TerminalId == "term-1");

        // 冷启动等价：新 VM 按树恢复。
        var host2 = new FakeHost();
        host2.Tabs.Add(NewTab("term-1", "终端 1"));
        var restored = new DetailsTabsViewModel(host2);
        restored.RestorePaneTree(tree);
        restored.RefreshDetailsTabs();

        Assert.True(restored.GroupSplit);
        Assert.Contains(restored.SecondaryTabs, r => r.Key == "term-1");
        Assert.Equal(0.35, restored.GroupRatio, 2);
    }
}
