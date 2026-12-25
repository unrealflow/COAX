using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>SidebarViewModel 的纯内存行为：当前标记、重命名卡片、agent 启动请求（plan §2.3 第 1 步）。</summary>
public sealed class SidebarViewModelTests
{
    private sealed class FakeHost : ISidebarHost
    {
        public string Cwd { get; set; } = @"C:\ws-a";
        public IReadOnlyCollection<string> ResidentWorkspaces { get; set; } = Array.Empty<string>();
        public IReadOnlyList<SessionTabRow>? ResidentAgents(string path) => null;
        public List<string> Opened { get; } = [];
        public List<string> Launched { get; } = [];
        public List<string> Problems { get; } = [];
        public int ConversationRequests { get; private set; }
        public void RequestOpenWorkspace(string path) => Opened.Add(path);
        public void RequestLaunchAgent(string path) => Launched.Add(path);
        public void ShowConversationPanel() => ConversationRequests++;
        public Task<string?> PickWorkspaceAsync() => Task.FromResult<string?>(null);
        public void ReportProblem(string message) => Problems.Add(message);
        public void OnWorkspaceRenamed() { }
        public string DefaultWorkspace => @"C:\fallback";
    }

    private static string TempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), "coax-sidebar-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    [Fact]
    public void SyncWorkspaceSelection_MarksCurrentRow()
    {
        var a = TempDir();
        var b = TempDir();
        try
        {
            var host = new FakeHost { Cwd = b };
            var sidebar = new SidebarViewModel(host);
            sidebar.Workspaces.Add(new WorkspaceRow(a, "a", false));
            sidebar.Workspaces.Add(new WorkspaceRow(b, "b", false));

            sidebar.SyncWorkspaceSelection();

            Assert.False(sidebar.Workspaces[0].IsCurrent);
            Assert.True(sidebar.Workspaces[1].IsCurrent);
        }
        finally
        {
            Directory.Delete(a, recursive: true);
            Directory.Delete(b, recursive: true);
        }
    }

    [Fact]
    public void RenameCard_OpensAndCancels()
    {
        var sidebar = new SidebarViewModel(new FakeHost());
        var row = new WorkspaceRow(@"C:\ws-a", "a", false);
        sidebar.Workspaces.Add(row);

        sidebar.RenameWorkspaceCommand.Execute(row);
        Assert.Same(row, sidebar.RenamingWorkspace);
        Assert.Equal("a", sidebar.RenameWorkspaceName);
        Assert.True(sidebar.HasRenamingWorkspace);

        sidebar.CancelRenameWorkspaceCommand.Execute(null);
        Assert.Null(sidebar.RenamingWorkspace);
        Assert.False(sidebar.HasRenamingWorkspace);
        Assert.Equal("", sidebar.RenameWorkspaceName);
    }

    [Fact]
    public void LaunchAgent_RequestsHostAndRejectsMissing()
    {
        var host = new FakeHost();
        var sidebar = new SidebarViewModel(host);
        var present = new WorkspaceRow(@"C:\ws-a", "a", false);
        var missing = new WorkspaceRow(@"C:\gone", "gone", false);
        missing.IsMissing = true;

        sidebar.LaunchAgentCommand.Execute(present);
        sidebar.LaunchAgentCommand.Execute(missing);

        Assert.Equal([@"C:\ws-a"], host.Launched);
        Assert.Single(host.Problems);
        Assert.Contains("Workspace directory not found", host.Problems[0]);
    }

    [Fact]
    public void OpenWorkspace_SkipsCurrentAndMissing()
    {
        var host = new FakeHost();
        var sidebar = new SidebarViewModel(host);
        var current = new WorkspaceRow(@"C:\ws-a", "a", true);
        var other = new WorkspaceRow(@"C:\ws-c", "c", false);

        sidebar.OpenWorkspaceCommand.Execute(current);
        Assert.Empty(host.Opened);
        // 点当前工作区不重开工作区，只把主面板收回 Conversation（面板路由 §5.5）。
        Assert.Equal(1, host.ConversationRequests);

        sidebar.OpenWorkspaceCommand.Execute(other);
        Assert.Equal([@"C:\ws-c"], host.Opened);
    }

    [Fact]
    public void SidebarFilter_Matches_Workspace_And_Agent_And_Reports_Empty()
    {
        var sidebar = new SidebarViewModel(new FakeHost());
        var wsA = new WorkspaceRow(@"C:\ws-alpha", "alpha", false);
        var wsB = new WorkspaceRow(@"C:\ws-beta", "beta", false);
        wsA.SetAgents([new SessionTabRow("local-a1", "修复登录问题")]);
        wsB.SetAgents([new SessionTabRow("local-b1", "整理文档")]);
        sidebar.Workspaces.Add(wsA);
        sidebar.Workspaces.Add(wsB);

        sidebar.ApplyFilter("alpha");
        Assert.True(wsA.IsFilterVisible);
        Assert.False(wsB.IsFilterVisible);
        Assert.True(wsA.Agents[0].IsFilterVisible);
        Assert.False(sidebar.FilterEmpty);

        sidebar.ApplyFilter("修复登录");
        Assert.True(wsA.IsFilterVisible);
        Assert.True(wsA.Agents[0].IsFilterVisible);
        Assert.False(wsB.IsFilterVisible);
        Assert.False(wsB.Agents[0].IsFilterVisible);

        sidebar.ApplyFilter("LOCAL-B1");
        Assert.False(wsA.IsFilterVisible);
        Assert.True(wsB.IsFilterVisible);
        Assert.True(wsB.Agents[0].IsFilterVisible);

        sidebar.ApplyFilter("zzzz-no-such");
        Assert.True(sidebar.FilterEmpty);
        Assert.False(wsA.IsFilterVisible);
        Assert.False(wsB.IsFilterVisible);

        sidebar.ApplyFilter("");
        Assert.False(sidebar.FilterEmpty);
        Assert.True(wsA.IsFilterVisible);
        Assert.True(wsB.IsFilterVisible);
        Assert.True(wsA.Agents[0].IsFilterVisible);
    }

    [Fact]
    public void SidebarFilter_Reapplies_When_Row_Or_Agent_Renamed()
    {
        var sidebar = new SidebarViewModel(new FakeHost());
        var row = new WorkspaceRow(@"C:\ws-alpha", "alpha", false);
        var agent = new SessionTabRow("local-a1", "旧标题");
        row.SetAgents([agent]);
        sidebar.Workspaces.Add(row);

        sidebar.ApplyFilter("新标题");
        Assert.False(row.IsFilterVisible);

        agent.Title = "新标题";
        Assert.True(row.IsFilterVisible);
        Assert.True(agent.IsFilterVisible);

        sidebar.ApplyFilter(" renamed ");
        Assert.False(row.IsFilterVisible);
        row.DisplayName = "Renamed";
        Assert.True(row.IsFilterVisible);
    }
}
