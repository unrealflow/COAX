using System;
using System.Collections.Generic;
using System.Linq;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>DetailsTabsViewModel 的页签集合行为：条上顺序、选中回落、批量关闭（plan §2.3 第 2 步）。</summary>
public sealed class DetailsTabsViewModelTests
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
        public List<string> Closed { get; } = [];
        public List<string> Forced { get; } = [];
        public int ClosedAll { get; private set; }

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

        public void CloseTerminalTab(string? id) { if (id is not null) Closed.Add(id); }

        public void ForceCloseTerminalTab(TerminalTabRow row) { Forced.Add(row.Id); Tabs.Remove(row); }

        public void CloseAllTerminalTabs() { ClosedAll++; Tabs.Clear(); }

        public void RequestSourceControlRefresh() { }

        public void NotifyActiveTerminalChanged() { }

        public void NotifyTerminalListsChanged() { }

        public void NotifyMainPanels() { }

        public int ConversationRequests { get; private set; }

        public bool MainPanelActive { get; set; }

        public void ShowConversationPanel()
        {
            ConversationRequests++;
            MainPanelActive = false;
        }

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
    public void RefreshDetailsTabs_OrdersWorkbenchFilesTerminalsInspector()
    {
        var host = new FakeHost();
        host.Tabs.Add(NewTab("term-1", "终端 1"));
        host.Tabs.Add(NewTab("term-2", "终端 2"));
        var details = new DetailsTabsViewModel(host);
        details.InspectorTabOpen = true;
        details.AgentRunsTabOpen = true;
        details.SourceControlTabOpen = true;
        details.DetailsTab = 0;

        details.RefreshDetailsTabs();

        Assert.Equal(["0", "1", "5", "term-1", "term-2", "3", "4"], details.DetailsTabs.Select(t => t.Key));
        Assert.True(details.DetailsTabs[0].IsActive);
        Assert.Equal("Workbench", details.DetailsTabs[0].Title);
        Assert.Equal("Source Control", details.DetailsTabs[2].Title);
    }

    [Fact]
    public void VpnTab_OpensAfterAgentRuns_AndPanelVisibilityFollowsSelection()
    {
        var details = new DetailsTabsViewModel(new FakeHost());
        details.DetailsOpen = true;
        details.VpnTabOpen = true;
        details.RefreshDetailsTabs();

        Assert.Contains(details.DetailsTabs, t => t.Key == "6" && t.Title == "VPN");
        details.DetailsTab = DetailsTabsViewModel.VpnTabIndex;
        Assert.True(details.ShowVpnPanel);

        details.DetailsTab = 0;
        Assert.False(details.ShowVpnPanel);

        details.SetPaneTabOpen(DetailsTabsViewModel.VpnTabIndex, false);
        Assert.False(details.VpnTabOpen);
        Assert.DoesNotContain(details.DetailsTabs, t => t.Key == "6");
    }

    [Fact]
    public void ShowPanel_RequiresOpenAndSelectedAndTabOnStrip()
    {
        var details = new DetailsTabsViewModel(new FakeHost());
        details.DetailsTab = 0;
        Assert.False(details.ShowWorkbenchPanel);

        details.DetailsOpen = true;
        Assert.True(details.ShowWorkbenchPanel);
        Assert.False(details.ShowFilesPanel);

        details.DetailsTab = 1;
        Assert.False(details.ShowWorkbenchPanel);
        Assert.True(details.ShowFilesPanel);

        details.DetailsPickerOpen = true;
        Assert.False(details.ShowFilesPanel);
    }

    [Fact]
    public void SetPaneTabOpen_ClosesAndRefreshesStrip()
    {
        var host = new FakeHost();
        var details = new DetailsTabsViewModel(host);
        details.DetailsTab = 0;

        details.SetPaneTabOpen(0, false);

        Assert.DoesNotContain(details.DetailsTabs, t => t.Kind == DetailsTabKind.Workbench);
        // 工作台关掉后选中落到剩下的第一个（文件）。
        Assert.Equal(1, details.DetailsTab);
        Assert.True(details.FilesTabOpen);
    }

    [Fact]
    public void ApplyLayoutSelection_ClampsToOpenTabAndSuppressesAutoOpen()
    {
        var host = new FakeHost();
        var details = new DetailsTabsViewModel(host);
        details.WorkbenchTabOpen = false;
        details.FilesTabOpen = false;
        details.InspectorTabOpen = true;

        details.ApplyLayoutSelection(tab: 9, open: true);

        Assert.True(details.DetailsOpen);
        // 9 不在类内 → 退到条上的第一个（检查器 3）；抑制不会把工作台 / 文件重新放回条上。
        Assert.Equal(3, details.DetailsTab);
        Assert.False(details.WorkbenchTabOpen);
        Assert.False(details.FilesTabOpen);
    }

    [Fact]
    public void CloseOtherDetailsTabs_KeepsTargetAndClosesRest()
    {
        var host = new FakeHost();
        host.Tabs.Add(NewTab("term-1", "终端 1"));
        var details = new DetailsTabsViewModel(host);
        details.InspectorTabOpen = true;
        details.RefreshDetailsTabs();

        details.CloseOtherDetailsTabsCommand.Execute("term-1");

        Assert.Equal(["term-1"], details.DetailsTabs.Select(t => t.Key));
        Assert.Equal(2, details.DetailsTab);
        Assert.False(details.FilesTabOpen);
    }

    [Fact]
    public void NavigationActions_RequestConversationMainPanel()
    {
        // 面板路由 §5.5：点页签 / 页签面板 / 展开右栏 / 空态入口都是导航动作，先回 Conversation。
        var host = new FakeHost();
        var details = new DetailsTabsViewModel(host);
        details.DetailsOpen = false;

        details.SelectDetailsTabCommand.Execute("3");
        Assert.Equal(1, host.ConversationRequests);

        details.OpenDetailsTabCommand.Execute("1");
        Assert.Equal(2, host.ConversationRequests);

        details.ToggleDetailsPickerCommand.Execute(null);
        Assert.Equal(3, host.ConversationRequests);

        // 顶层页打开时展开 / 收起右栏都先回 Conversation；没有页面时只切右栏、不发导航请求。
        host.MainPanelActive = true;
        details.DetailsOpen = false;
        details.ToggleDetailsCommand.Execute(null);
        Assert.Equal(4, host.ConversationRequests);
        Assert.False(host.MainPanelActive);
        Assert.True(details.DetailsOpen);

        // 收起右栏（已无页面）不是导航：不重复回 Conversation。
        details.ToggleDetailsCommand.Execute(null);
        Assert.Equal(4, host.ConversationRequests);
    }

    [Fact]
    public void ToggleDetails_Returns_To_Conversation_Before_Collapsing_When_A_Page_Is_Open()
    {
        // 顶层页打开时右栏本来就不显示（DetailsPanelVisible=false），DetailsOpen 仍是 true；
        // Ctrl+Alt+B 必须先回 Conversation，再把这一个状态翻成收起。
        var host = new FakeHost { MainPanelActive = true };
        var details = new DetailsTabsViewModel(host);
        details.DetailsOpen = true;

        details.ToggleDetailsCommand.Execute(null);

        Assert.Equal(1, host.ConversationRequests);
        Assert.False(host.MainPanelActive);
        Assert.False(details.DetailsOpen);
    }
}
