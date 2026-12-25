using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Coax.Acp.Leader;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// 右栏状态栏 Grok Leader 会话面板：列表只列 resident、空 / 不可达态、关闭走 session/close
/// 后刷新与本地清理回调、状态栏显隐与单图标段，以及 leader 列表 wire 解析。
/// </summary>
public sealed class LeaderSessionsPanelTests
{
    private static GrokLeaderSession Session(string id, bool resident, string? title = "标题",
        string? cwd = @"D:\SDK\COAX", string? activity = "idle", long? last = 1) =>
        new(id, title, cwd, "model-a", "high", activity, resident, null, last);

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "desktop", "Coax.Desktop")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine(Root(), Path.Combine(parts)));

    [Fact]
    public void ParseList_Reads_Nested_Vendor_Result_And_Direct_Shape()
    {
        var nested = JsonNode.Parse("""
        {"result":{"sessions":[
          {"sessionId":"sid-1","title":"A","cwd":"D:\\SDK\\COAX","activity":"working","resident":true,"lastChangeUnixMs":123},
          {"sessionId":"sid-2","title":null,"cwd":"F:\\SDK\\x","activity":"dormant","resident":false,"lastChangeUnixMs":99}
        ]}}
        """)!.AsObject();
        var list = GrokLeaderSession.ParseList(nested);
        Assert.Equal(2, list.Count);
        Assert.Equal("sid-1", list[0].SessionId);
        Assert.Equal("A", list[0].Title);
        Assert.Equal("working", list[0].Activity);
        Assert.True(list[0].Resident);
        Assert.Equal(123, list[0].LastChangeUnixMs);
        Assert.Null(list[1].Title);
        Assert.False(list[1].Resident);

        var direct = JsonNode.Parse("""
        {"sessions":[{"sessionId":"sid-3","resident":true}]}
        """)!.AsObject();
        var single = GrokLeaderSession.ParseList(direct);
        Assert.Single(single);
        Assert.Equal("sid-3", single[0].SessionId);
        Assert.Empty(GrokLeaderSession.ParseList(null));
    }

    [Fact]
    public void Toggle_Loads_Only_Resident_And_Builds_Row_Fields()
    {
        IReadOnlyList<GrokLeaderSession>? data =
        [
            Session("01a29c9f-5d89-7433-9216-0257d0614f15", resident: true, title: "会话甲",
                cwd: @"D:\SDK\COAX", activity: "working", last: 200),
            Session("01a29cfb-fae6-7402-b862-4440f986c4e9", resident: false, title: "休眠", last: 300),
            Session("01a2989b-ccad-7393-9ed0-b871f2feb4f5", resident: true, title: null,
                cwd: @"E:\SDK\game", activity: null, last: 100),
        ];
        var item = new LeaderSessionsStatusBarItem(() => Task.FromResult<IReadOnlyList<GrokLeaderSession>?>(data),
            _ => Task.FromResult("closed"), available: true);

        Assert.True(item.IsAvailable);
        var segment = Assert.Single(item.Segments);
        Assert.Equal("IconRadioTower", segment.IconKey);
        Assert.False(segment.HasText);
        Assert.Equal("Grok Leader Sessions", item.ToolTip);

        item.TogglePanel();
        Assert.True(item.IsPanelOpen);
        Assert.Equal(2, item.Sessions.Count);
        var first = item.Sessions[0];
        Assert.Equal("01a29c9f-5d89-7433-9216-0257d0614f15", first.SessionId);
        Assert.Equal("会话甲", first.Title);
        Assert.Equal(@"D:\SDK\COAX", first.Cwd);
        Assert.Equal("working", first.Activity);
        Assert.Equal("01a29c9f", first.ShortId);
        Assert.Equal("(Untitled session)", item.Sessions[1].Title);
        Assert.Equal("—", item.Sessions[1].Activity);
        Assert.Equal("2 enabled", item.CountText);
        Assert.True(item.HasSessions);
        Assert.False(item.IsEmpty);

        item.TogglePanel();
        Assert.False(item.IsPanelOpen);
    }

    [Fact]
    public void Unreachable_And_Empty_States_Are_Distinguished()
    {
        IReadOnlyList<GrokLeaderSession>? data = null;
        var item = new LeaderSessionsStatusBarItem(() => Task.FromResult<IReadOnlyList<GrokLeaderSession>?>(data),
            _ => Task.FromResult("closed"), available: true);
        item.TogglePanel();
        Assert.True(item.HasError);
        Assert.Equal("Cannot connect to Grok Leader", item.ErrorText);
        Assert.False(item.IsEmpty);
        Assert.Empty(item.Sessions);

        item.ClosePanel();
        data = [];
        item.TogglePanel();
        Assert.False(item.HasError);
        Assert.Empty(item.Sessions);
        Assert.True(item.IsEmpty);
        Assert.Equal("0 enabled", item.CountText);
    }

    [Fact]
    public async Task Close_Success_Refreshes_Invokes_Local_Callback_And_Shows_Message()
    {
        var closedSid = "";
        var localSids = new List<string>();
        var listCalls = 0;
        IReadOnlyList<GrokLeaderSession>? data = [Session("sid-1", true, "待关会话", last: 2)];
        var item = new LeaderSessionsStatusBarItem(() =>
        {
            listCalls++;
            return Task.FromResult<IReadOnlyList<GrokLeaderSession>?>(data);
        }, sid =>
        {
            closedSid = sid;
            return Task.FromResult("closed");
        }, available: true, onLocalClosed: sid =>
        {
            localSids.Add(sid);
            return Task.CompletedTask;
        });

        item.TogglePanel();
        Assert.Single(item.Sessions);
        Assert.Equal(1, listCalls);

        data = [];
        await item.CloseSessionCommand.ExecuteAsync(item.Sessions[0]);

        Assert.Equal("sid-1", closedSid);
        Assert.Single(localSids);
        Assert.Equal("sid-1", localSids[0]);
        Assert.Equal(2, listCalls);
        Assert.Empty(item.Sessions);
        Assert.Contains("Closed", item.StatusMessage);
        Assert.Contains("待关会话", item.StatusMessage);
        Assert.False(item.IsClosing);
    }

    [Fact]
    public async Task Close_Failure_Keeps_Row_And_Shows_Failure_Message()
    {
        IReadOnlyList<GrokLeaderSession>? data = [Session("sid-1", true, "仍在运行")];
        var localCalled = false;
        var item = new LeaderSessionsStatusBarItem(() => Task.FromResult<IReadOnlyList<GrokLeaderSession>?>(data),
            _ => Task.FromResult("timeout"), available: true,
            onLocalClosed: _ =>
            {
                localCalled = true;
                return Task.CompletedTask;
            });

        item.TogglePanel();
        await item.CloseSessionCommand.ExecuteAsync(item.Sessions[0]);

        Assert.False(localCalled);
        Assert.Single(item.Sessions);
        Assert.Contains("Close failed", item.StatusMessage);
        Assert.Contains("timeout", item.StatusMessage);
    }

    [Fact]
    public void StatusBar_Shows_Leader_Item_Only_When_Available()
    {
        var item = new LeaderSessionsStatusBarItem(() => Task.FromResult<IReadOnlyList<GrokLeaderSession>?>([]),
            _ => Task.FromResult("closed"), available: false);
        var bar = new StatusBarViewModel();
        bar.Register(item);
        Assert.Empty(bar.RightItems);
        Assert.Contains(bar.AllItems, i => i.Id == "leader");

        item.SetAvailable(true);
        Assert.Single(bar.RightItems);
        Assert.Equal("leader", bar.RightItems[0].Id);
        Assert.Equal(StatusBarAlignment.Right, bar.RightItems[0].Alignment);
    }

    [Fact]
    public void Leader_StatusBar_And_Panel_Are_Wired_In_Views_And_Vm()
    {
        var main = Read("desktop", "Coax.Desktop", "Views", "MainWindow.axaml");
        Assert.Contains("x:Name=\"LeaderSessionsPopover\"", main);
        Assert.Contains("IsVisible=\"{Binding LeaderPanelOpen}\"", main);
        Assert.Contains("PointerPressed=\"OnLeaderPanelScrimPressed\"", main);
        Assert.Contains("Command=\"{Binding RefreshCommand}\"", main);
        Assert.Contains("LeaderSessions.CloseSessionCommand", main);
        Assert.Contains("Reading Grok Leader…", main);
        Assert.Contains("No active sessions", main);
        Assert.Contains("Content=\"Close\"", main);

        var vm = Read("desktop", "Coax.Desktop", "ViewModels", "MainWindowViewModel.LeaderSessions.cs");
        Assert.Contains("!Program.UseMockAgent && Program.UseLeader", vm);
        Assert.Contains("GrokLeaderControl.ListSessionsAsync", vm);
        Assert.Contains("GrokSession.LeaderCloseTimeoutMs", vm);
        Assert.Contains("CloseLocalLeaderSessionAsync", vm);
        Assert.Contains("InitLeaderSessions();", Read("desktop", "Coax.Desktop", "ViewModels",
            "MainWindowViewModel.cs"));

        var item = Read("desktop", "Coax.Desktop", "ViewModels", "StatusBar", "LeaderSessionsStatusBarItem.cs");
        Assert.Contains("StatusBarAlignment.Right", item);
        Assert.Contains("IconRadioTower", item);
        Assert.Contains("s.Resident", item);

        var overlays = Read("desktop", "Coax.Desktop", "ViewModels", "MainWindowViewModel.Overlays.cs");
        Assert.Contains("_leaderSessions?.ClosePanel();", overlays);
        var agent = Read("desktop", "Coax.Desktop", "ViewModels", "MainWindowViewModel.Agent.cs");
        Assert.Contains("|| LeaderPanelOpen;", agent);

        var statusBar = Read("desktop", "Coax.Desktop", "Views", "MainWindow.StatusBar.cs");
        Assert.Contains("OnLeaderPanelScrimPressed", statusBar);
        Assert.Contains("_vm?.LeaderSessions.ClosePanel();", statusBar);

        var flyout = Read("desktop", "Coax.Desktop", "Views", "MainWindow.FlyoutLayout.cs");
        Assert.Contains("\"LeaderSessionsPopover\"", flyout);
        Assert.Contains("PlaceLeaderSessionsPanel", flyout);
        Assert.Contains("\"statusBar:leader\"", flyout);
    }
}
