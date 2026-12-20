using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Coax.Desktop.Controls;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>U-03：会话流虚拟化面板 peer、受控 live region 播报与 Markdown 标题 HeadingLevel。</summary>
public sealed class TranscriptPanelAutomationPeerTests
{
    [Fact]
    public void PanelPeer_Reports_List_Type_Name_Children_And_Live_Setting()
    {
        var panel = new TranscriptVirtualizingPanel();
        var user = new UserRow("请列出当前目录文件");
        var agent = new AssistantRow("当前目录有 README.md");
        var tool = new ToolRow("call-1", "list", "list", ".");
        var c0 = new ContentPresenter { DataContext = user };
        var c1 = new ContentPresenter { DataContext = agent };
        var c2 = new ContentPresenter { DataContext = tool };
        panel.SetRealizedForTest(5, [c0, c1, c2], totalCount: 20);

        Assert.Equal(AutomationLiveSetting.Polite, AutomationProperties.GetLiveSetting(panel));
        Assert.Equal((5, 7, 20), panel.RealizedRangeForTest);
        var peer = ControlAutomationPeer.CreatePeerForElement(panel);
        Assert.IsType<TranscriptPanelAutomationPeer>(peer);
        Assert.Equal(AutomationControlType.List, peer!.GetAutomationControlType());
        Assert.Equal("TranscriptVirtualizingPanel", peer.GetClassName());
        Assert.Equal("会话流，第 6–8 行，共 20 行", peer.GetName());
        var children = peer.GetChildren();
        Assert.Equal(3, children.Count);
        Assert.All(children, child => Assert.IsType<TranscriptRowAutomationPeer>(child));
        Assert.Contains("用户", children[0].GetName());
        Assert.Contains("请列出当前目录文件", children[0].GetName());
        Assert.Contains("助手", children[1].GetName());
        Assert.Contains("当前目录有 README.md", children[1].GetName());
        Assert.Contains("工具", children[2].GetName());
        Assert.StartsWith("transcript-row-", children[0].GetAutomationId());
        Assert.False(peer.HasKeyboardFocus());

        // 已实现区间变化后名称摘要随之变化。
        var panel2 = new TranscriptVirtualizingPanel();
        panel2.SetRealizedForTest(10, [c2], totalCount: 20);
        var peer2 = ControlAutomationPeer.CreatePeerForElement(panel2);
        Assert.Equal("会话流，第 11–11 行，共 20 行", peer2!.GetName());
        Assert.Single(peer2.GetChildren());
    }

    [Fact]
    public void Selection_And_Select_Handler_Are_Exposed()
    {
        var panel = new TranscriptVirtualizingPanel();
        var user = new UserRow("hello");
        var agent = new AssistantRow("world");
        var c0 = new ContentPresenter { DataContext = user };
        var c1 = new ContentPresenter { DataContext = agent };
        panel.SetRealizedForTest(0, [c0, c1], totalCount: 2);
        user.IsSelected = true;
        TranscriptRow? selectedRow = null;
        panel.SelectRowHandler = row => selectedRow = row;

        var peer = ControlAutomationPeer.CreatePeerForElement(panel);
        var selectionProvider = Assert.IsAssignableFrom<ISelectionProvider>(peer);
        Assert.False(selectionProvider.CanSelectMultiple);
        Assert.False(selectionProvider.IsSelectionRequired);
        var selection = selectionProvider.GetSelection();
        Assert.Single(selection);
        Assert.Contains("用户", selection[0].GetName());

        var items = peer!.GetChildren().Select(child => Assert.IsAssignableFrom<ISelectionItemProvider>(child)).ToList();
        Assert.Equal(2, items.Count);
        Assert.True(items[0].IsSelected);
        Assert.False(items[1].IsSelected);
        Assert.NotNull(items[0].SelectionContainer);
        items[1].Select();
        Assert.Same(agent, selectedRow);
        Assert.Equal(-1, panel.FocusedIndexForTest);

        // 无宿主回调时 peer Select 回落为单选当前已实现行。
        panel.SelectRowHandler = null;
        items[1].Select();
        Assert.False(user.IsSelected);
        Assert.True(agent.IsSelected);
    }

    [Fact]
    public void StreamingAppends_StayQuiet_Until_QuietWindow_Or_TurnSeal()
    {
        var panel = new TranscriptVirtualizingPanel();
        var first = new AssistantRow("a0");
        var rows = new List<object?> { first };
        var c0 = new ContentPresenter { DataContext = first };
        panel.SetRealizedForTest(0, [c0], totalCount: 1);
        panel.NoteItemsChangedForTest(rows,
            new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, first, 0));
        var raises = panel.RaiseCountForTest;

        for (var i = 1; i <= 200; i++)
        {
            var row = new AssistantRow("a" + i);
            rows.Add(row);
            panel.NoteItemsChangedForTest(rows,
                new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, row, rows.Count - 1));
        }
        // 流式分片期间只更新内部计数，不 raise。
        Assert.InRange(panel.RaiseCountForTest - raises, 0, 2);

        // 静默窗口到期才播报一次，文本限长。
        panel.FlushQuietAnnouncementForTest();
        Assert.Equal(raises + 1, panel.RaiseCountForTest);
        Assert.False(string.IsNullOrWhiteSpace(panel.LiveAnnouncementForTest));
        Assert.True(panel.LiveAnnouncementForTest.Length <= 200);
        Assert.Contains("共 201 行", panel.LiveAnnouncementForTest);

        // 可见行角色集合变化立即播报。
        var tool = new ToolRow("call-2", "read", "read", "a.txt");
        rows.Add(tool);
        var c1 = new ContentPresenter { DataContext = tool };
        panel.SetRealizedForTest(0, [c0, c1], totalCount: rows.Count);
        panel.NoteItemsChangedForTest(rows,
            new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, tool, rows.Count - 1));
        Assert.Equal(raises + 2, panel.RaiseCountForTest);
        Assert.Contains("工具", panel.LiveAnnouncementForTest);

        // 回合封口强制播报一次。
        panel.NotifyTurnSealed();
        Assert.Equal(raises + 3, panel.RaiseCountForTest);
    }

    [Fact]
    public void MarkdownPeer_Exposes_HeaderItems_With_Heading_Levels()
    {
        var doc = new MarkdownView { Width = 600, Text = "# 一级\n\n## 二级\n\n#### 四级\n\n段落\n" };
        doc.Rebuild();
        var peer = ControlAutomationPeer.CreatePeerForElement(doc);
        Assert.NotNull(peer);
        var headings = peer!.GetChildren().OfType<MarkdownHeadingPeer>().ToList();
        Assert.Equal(new[] { 1, 2, 4 }, headings.Select(h => h.GetHeadingLevel()).ToArray());
        Assert.All(headings, h => Assert.Equal(AutomationControlType.HeaderItem, h.GetAutomationControlType()));
        Assert.Equal(new[] { "一级", "二级", "四级" }, headings.Select(h => h.GetName()).ToArray());
    }
}
