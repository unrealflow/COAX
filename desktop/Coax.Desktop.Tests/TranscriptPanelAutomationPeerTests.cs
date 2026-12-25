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
        Assert.Equal("Transcript, lines 6–8 of 20", peer.GetName());
        var children = peer.GetChildren();
        Assert.Equal(3, children.Count);
        Assert.All(children, child => Assert.IsType<TranscriptRowAutomationPeer>(child));
        Assert.Contains("User", children[0].GetName());
        Assert.Contains("请列出当前目录文件", children[0].GetName());
        Assert.Contains("Assistant", children[1].GetName());
        Assert.Contains("当前目录有 README.md", children[1].GetName());
        Assert.Contains("Tool", children[2].GetName());
        Assert.StartsWith("transcript-row-", children[0].GetAutomationId());
        Assert.False(peer.HasKeyboardFocus());

        // 已实现区间变化后名称摘要随之变化。
        var panel2 = new TranscriptVirtualizingPanel();
        panel2.SetRealizedForTest(10, [c2], totalCount: 20);
        var peer2 = ControlAutomationPeer.CreatePeerForElement(panel2);
        Assert.Equal("Transcript, lines 11–11 of 20", peer2!.GetName());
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
        Assert.Contains("User", selection[0].GetName());

        var children = peer!.GetChildren();
        Assert.Same(selection[0], children[0]);
        var items = children.Select(child => Assert.IsAssignableFrom<ISelectionItemProvider>(child)).ToList();
        Assert.Equal(2, items.Count);
        Assert.True(items[0].IsSelected);
        Assert.False(items[1].IsSelected);
        Assert.NotNull(items[0].SelectionContainer);
        Assert.Same(selectionProvider, items[0].SelectionContainer);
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
    public void Row_Peers_Are_Reused_Across_GetChildren_And_GetSelection()
    {
        var panel = new TranscriptVirtualizingPanel();
        var user = new UserRow("first");
        var agent = new AssistantRow("second");
        var c0 = new ContentPresenter { DataContext = user };
        var c1 = new ContentPresenter { DataContext = agent };
        panel.SetRealizedForTest(0, [c0, c1], totalCount: 2);
        var peer = ControlAutomationPeer.CreatePeerForElement(panel)!;

        var first = peer.GetChildren();
        var second = peer.GetChildren();
        Assert.Equal(2, first.Count);
        Assert.Same(first[0], second[0]);
        Assert.Same(first[1], second[1]);

        agent.IsSelected = true;
        var selection = Assert.IsAssignableFrom<ISelectionProvider>(peer).GetSelection();
        Assert.Single(selection);
        Assert.Same(first[1], selection[0]);
        Assert.Same(peer.GetChildren()[1], selection[0]);
    }

    [Fact]
    public void Row_Peers_Are_Pruned_When_Equal_Count_Rotation_Swaps_Rows()
    {
        var panel = new TranscriptVirtualizingPanel();
        var rowA = new UserRow("old-a");
        var rowB = new AssistantRow("old-b");
        var c0 = new ContentPresenter { DataContext = rowA };
        var c1 = new ContentPresenter { DataContext = rowB };
        panel.SetRealizedForTest(0, [c0, c1], totalCount: 10);
        var peer = ControlAutomationPeer.CreatePeerForElement(panel)!;
        var before = peer.GetChildren();
        Assert.Equal(2, before.Count);

        // 等量换行：已实现行数不变，行实例与容器轮换。
        var rowC = new UserRow("new-c");
        var rowD = new AssistantRow("new-d");
        var c2 = new ContentPresenter { DataContext = rowC };
        var c3 = new ContentPresenter { DataContext = rowD };
        panel.SetRealizedForTest(2, [c2, c3], totalCount: 10);
        panel.BumpRealizedVersionForTest();
        var after = peer.GetChildren();
        Assert.Equal(2, after.Count);
        Assert.NotSame(before[0], after[0]);
        Assert.NotSame(before[1], after[1]);
        Assert.Contains("new-c", after[0].GetName());
        Assert.Contains("new-d", after[1].GetName());

        // 陈旧 peer 已清理：滚回首屏重建新 peer，不复用轮换前的实例。
        panel.SetRealizedForTest(0, [c0, c1], totalCount: 10);
        panel.BumpRealizedVersionForTest();
        var back = peer.GetChildren();
        Assert.Equal(2, back.Count);
        Assert.NotSame(before[0], back[0]);
        Assert.NotSame(before[1], back[1]);
    }

    [Fact]
    public void SelectionContainer_Falls_Back_When_Parent_Is_Missing_Or_Not_SelectionProvider()
    {
        var panel = new TranscriptVirtualizingPanel();
        var row = new UserRow("hello");
        var container = new ContentPresenter { DataContext = row };

        var noParent = new TranscriptRowAutomationPeer(panel, null!, 0, row, container);
        Assert.NotNull(noParent.SelectionContainer);
        Assert.False(noParent.SelectionContainer.CanSelectMultiple);
        Assert.False(noParent.SelectionContainer.IsSelectionRequired);
        Assert.Empty(noParent.SelectionContainer.GetSelection());
        Assert.Null(noParent.GetParent());

        var otherParent = ControlAutomationPeer.CreatePeerForElement(new Button());
        Assert.NotNull(otherParent);
        Assert.IsNotAssignableFrom<ISelectionProvider>(otherParent!);
        var foreign = new TranscriptRowAutomationPeer(panel, otherParent!, 0, row, container);
        Assert.NotNull(foreign.SelectionContainer);
        Assert.Empty(foreign.SelectionContainer.GetSelection());
        Assert.Same(otherParent, foreign.GetParent());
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
        Assert.Contains("of 201", panel.LiveAnnouncementForTest);

        // 可见行角色集合变化立即播报。
        var tool = new ToolRow("call-2", "read", "read", "a.txt");
        rows.Add(tool);
        var c1 = new ContentPresenter { DataContext = tool };
        panel.SetRealizedForTest(0, [c0, c1], totalCount: rows.Count);
        panel.NoteItemsChangedForTest(rows,
            new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, tool, rows.Count - 1));
        Assert.Equal(raises + 2, panel.RaiseCountForTest);
        Assert.Contains("Tool", panel.LiveAnnouncementForTest);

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
