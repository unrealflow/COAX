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
        Assert.Equal("工作台", details.DetailsTabs[0].Title);
        Assert.Equal("源代码管理", details.DetailsTabs[2].Title);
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
}
