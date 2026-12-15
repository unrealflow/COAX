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
        Assert.Contains("目录不存在", host.Problems[0]);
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
}
