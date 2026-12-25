using System;
using System.Collections.Generic;
using System.Linq;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>WorkbenchViewModel 的终端页签集合与命名 / 排序 / 存档快照（plan Phase 3 第 7 步）。</summary>
public sealed class WorkbenchViewModelTests
{
    private sealed class FakeHost : IWorkbenchHost, IDetailsTabsHost    {
        public FakeHost()
        {
            State = NewState(@"C:\ws");
            Details = new DetailsTabsViewModel(this);
        }

        public WorkbenchViewModel? Workbench { get; set; }

        public WorkspaceState State { get; }

        public DetailsTabsViewModel Details { get; }

        public IUiDispatcher Ui { get; } = new SynchronousUiDispatcher();

        public IUiScheduler Scheduler { get; } = new ManualUiScheduler();

        public string Cwd => State.Cwd;

        public bool IsWindowActive { get; set; } = true;

        public int AttentionHints { get; private set; }

        public void RaiseAttentionWindowHint() => AttentionHints++;

        public bool ShellIntegrationEnabled { get; set; }

        public bool TerminalOpen { get; set; }

        public bool IsBusy { get; set; }

        public SessionRuntime? ActiveSessionRuntime { get; set; }

        public string? ActiveSessionId { get; set; }

        public string ActiveSessionTitle { get; set; } = "";

        public string? CwdOfWorkspace(string workspaceId) => null;

        public void RaiseTerminalFileRef(string reference) { }

        public void RaiseAgentTerminalFocusRequested(string path, string? entryId) { }

        public void RaiseAgentTerminalDrawerOpened(AgentTerminalEntry entry) { }

        public void AppendToComposer(string text) => Appended.Add(text);

        public List<string> Appended { get; } = [];

        // ── IDetailsTabsHost ──
        public IReadOnlyList<TerminalTabRow> TerminalTabs => State.Terminals;

        public string ActiveTerminalId
        {
            get => State.ActiveTerminalId;
            set => State.ActiveTerminalId = value;
        }

        public bool PaneStateApplied { get; set; }

        public int AgentRunningCount => Workbench?.AgentTerminalRunningCount ?? 0;

        public TerminalTabRow CreateTerminalTab(string? title = null, TerminalProfileConfig? profile = null,
            IReadOnlyList<string>? restoreLines = null, string? tabId = null, string? tabColor = null,
            string? tabIcon = null) => Workbench!.CreateTerminalTab(title, profile, restoreLines, tabId, tabColor, tabIcon);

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

    private static readonly TerminalProfileConfig Profile = new("pwsh", "PowerShell", "pwsh.exe");

    private static WorkspaceState NewState(string cwd) => new()
    {
        Cwd = cwd,
        WorkspaceId = "ws-test",
        Automation = new AutomationService(cwd, _ => { }),
        Vpn = VpnService.Shared(cwd, _ => { }),
    };

    private static (FakeHost Host, WorkbenchViewModel Workbench) Create()
    {
        var host = new FakeHost();
        var workbench = new WorkbenchViewModel(host);
        host.Workbench = workbench;
        return (host, workbench);
    }

    [Fact]
    public void CreateTerminalTab_AssignsSequentialIdsAndActivates()
    {
        var (host, workbench) = Create();

        var first = workbench.CreateTerminalTab(null, Profile);
        var second = workbench.CreateTerminalTab(null, Profile);

        Assert.Equal("term-1", first.Id);
        Assert.Equal("term-2", second.Id);
        Assert.Equal("Terminal 1", first.Title);
        Assert.Equal("Terminal 2", second.Title);
        Assert.Equal("term-2", workbench.ActiveTerminalId);
        Assert.Equal(2, workbench.Terminals.Count);
        Assert.True(workbench.HasTerminalTab);
        Assert.Equal(1, workbench.ActiveTerminalIndex());
        Assert.Same(second.Terminal, workbench.ActiveTerminal);
        Assert.Same(host.State.Terminals, workbench.Terminals);
    }

    [Fact]
    public void CreateTerminalTab_RestoredIdContinuesSequence()
    {
        var (_, workbench) = Create();

        var restored = workbench.CreateTerminalTab("布局恢复", Profile, tabId: "term-7", tabColor: "#123456",
            tabIcon: "IconTerminal2");
        var next = workbench.CreateTerminalTab(null, Profile);

        Assert.Equal("term-7", restored.Id);
        Assert.Equal("#123456", restored.Color);
        Assert.Equal("IconTerminal2", restored.IconKey);
        Assert.Equal("term-8", next.Id);
    }

    [Fact]
    public void ForceCloseTerminalTab_ActivatesNeighborAndKeepsOrder()
    {
        var (_, workbench) = Create();
        var a = workbench.CreateTerminalTab(null, Profile);
        var b = workbench.CreateTerminalTab(null, Profile);
        var c = workbench.CreateTerminalTab(null, Profile);

        workbench.ForceCloseTerminalTab(b); // 活动页签被关：接住原位（右边一条）
        Assert.Equal(c.Id, workbench.ActiveTerminalId);

        workbench.ForceCloseTerminalTab(c); // 最右被关：回落左边一条
        Assert.Equal(a.Id, workbench.ActiveTerminalId);
        Assert.Single(workbench.Terminals);

        workbench.ForceCloseTerminalTab(a);
        Assert.False(workbench.HasTerminalTab);
        Assert.Equal("", workbench.ActiveTerminalId);
        Assert.Null(workbench.ActiveTerminal);
    }

    [Fact]
    public void MoveTerminalTab_ReordersWithinTerminalGroup()
    {
        var (_, workbench) = Create();
        var a = workbench.CreateTerminalTab(null, Profile);
        var b = workbench.CreateTerminalTab(null, Profile);
        var c = workbench.CreateTerminalTab(null, Profile);

        workbench.MoveTerminalTab(c.Id, 0);
        Assert.Equal([c.Id, a.Id, b.Id], workbench.Terminals.Select(t => t.Id));

        workbench.MoveTerminalTab(c.Id, 99); // 越界按末尾收敛
        Assert.Equal([a.Id, b.Id, c.Id], workbench.Terminals.Select(t => t.Id));
    }

    [Fact]
    public void RenameTerminalTab_PinsTitleAndTruncates()
    {
        var (_, workbench) = Create();
        var row = workbench.CreateTerminalTab(null, Profile);

        workbench.RenameTerminalTab(row.Id, "  " + new string('x', 60) + "  ");
        Assert.Equal(40, row.Title.Length);
        Assert.EndsWith("…", row.Title);
        Assert.True(row.UserTitled);
        Assert.Equal(row.Title, row.InitialTitle);
    }

    [Fact]
    public void SetTerminalTabColorAndIcon_ValidateValues()
    {
        var (_, workbench) = Create();
        var row = workbench.CreateTerminalTab(null, Profile);

        workbench.SetTerminalTabColor(row.Id, "#aabbcc");
        Assert.Equal("#aabbcc", row.Color);
        workbench.SetTerminalTabColor(row.Id, "red");
        Assert.Equal("", row.Color);

        workbench.SetTerminalTabIcon(row.Id, "IconSparkles");
        Assert.Equal("IconSparkles", row.IconKey);
        workbench.SetTerminalTabIcon(row.Id, "../escape");
        Assert.Equal("", row.IconKey);
    }

    [Fact]
    public void CloseAllTerminalTabs_ClearsState()
    {
        var (host, workbench) = Create();
        workbench.CreateTerminalTab(null, Profile);
        workbench.CreateTerminalTab(null, Profile);

        workbench.CloseAllTerminalTabs();

        Assert.Empty(host.State.Terminals);
        Assert.Equal("", host.State.ActiveTerminalId);
        Assert.False(workbench.HasTerminalTab);
    }

    [Fact]
    public void Snapshots_FollowTabOrder()
    {
        var (_, workbench) = Create();
        var a = workbench.CreateTerminalTab("甲", Profile, tabColor: "#111111", tabIcon: "IconTerminal");
        workbench.CreateTerminalTab("乙", Profile);

        Assert.Equal(["甲", "乙"], workbench.TerminalTitlesSnapshot());
        Assert.Equal([a.Id, "term-2"], workbench.TerminalIdsSnapshot());
        Assert.Equal(["#111111", ""], workbench.TerminalColorsSnapshot());
        Assert.Equal(["IconTerminal", ""], workbench.TerminalIconsSnapshot());
    }

    [Fact]
    public void AgentRunSummary_DegradesToRecordCount()
    {
        var (_, workbench) = Create();

        Assert.False(workbench.AgentTerminalsRunning);
        Assert.False(workbench.HasAgentTerminals);
        Assert.Equal("Agent runs (0)", workbench.AgentTerminalSummary);
    }

    [Fact]
    public void TerminalBell_RaisesAttentionAndOnScreenClearsIt()
    {
        var (host, _) = Create();
        var attention = new AttentionService();
        var workbench = new WorkbenchViewModel(host, attention);
        var row = workbench.CreateTerminalTab(null, Profile);

        host.IsWindowActive = false;
        row.Terminal.NotifyBell();
        Assert.Equal(1, attention.Count);
        Assert.Equal("terminal:" + row.Id, attention.Entries.Single().Source);

        host.IsWindowActive = true;
        host.Details.DetailsOpen = true;
        host.Details.DetailsTab = 2;
        Assert.True(host.Details.ShowTerminalPanel);
        row.Terminal.NotifyBell();
        Assert.Equal(0, attention.Count);
    }

    [Fact]
    public void Freeze_DefersAgentRunRefresh()
    {
        var (_, workbench) = Create();
        workbench.IsFrozen = true;
        workbench.RefreshAgentRunPage();
        Assert.True(workbench.IsFrozen);

        workbench.IsFrozen = false;
        Assert.False(workbench.IsFrozen);
    }
}
