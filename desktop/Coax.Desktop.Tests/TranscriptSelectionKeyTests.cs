using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Coax.Desktop.Controls;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>U-16：会话流快捷键来源过滤、全选提示与菜单文案。</summary>
public sealed class TranscriptSelectionKeyTests
{
    private sealed class TestTarget : ITranscriptTextTarget, ITranscriptRowOwner
    {
        private readonly string _text;
        private bool _selected;
        private int _selEnd;

        public TestTarget(TranscriptRow row, int blockLength = 10)
        {
            Row = row;
            _text = new string('a', blockLength);
        }

        public TranscriptRow? Row { get; }

        public int BlockCount => 1;

        public int SelectAllCount { get; private set; }

        public bool TryHit(Point hostPoint, out TextTargetHit hit)
        {
            hit = new TextTargetHit(this, 0, 0);
            return true;
        }

        public void ApplySelection(TextTargetHit anchor, TextTargetHit focus)
        {
            _selected = true;
            _selEnd = _text.Length;
        }

        public void ClearSelection()
        {
            _selected = false;
            _selEnd = 0;
        }

        public void SelectAll()
        {
            SelectAllCount++;
            _selected = true;
            _selEnd = _text.Length;
        }

        public string GetSelectedText() => _selected ? _text[.._selEnd] : "";

        public string GetBlockText(int blockIndex) => _text;

        public int GetBlockLength(int blockIndex) => _text.Length;

        public Rect? GetBlockRect(int blockIndex) => new(0, 0, 100, 20);
    }

    private static (ScrollViewer Host, TranscriptSelection Selection) Build()
    {
        var host = new ScrollViewer();
        return (host, TranscriptSelection.AttachForTest(host));
    }

    [Fact]
    public void TextBoxSourceOrFocus_IsNeverIntercepted()
    {
        var (host, selection) = Build();
        var target = new TestTarget(new UserRow("r1"));
        selection.SetTargetsForTest([target]);
        selection.SetRealizedRangeForTest(0, 0);
        selection.SetRowCountForTest(1);
        var textBox = new TextBox { Text = "editable" };

        Assert.False(selection.HandleKeyForTest(Key.A, KeyModifiers.Control, textBox));
        Assert.False(selection.HandleKeyForTest(Key.C, KeyModifiers.Control, textBox));
        Assert.False(selection.HandleKeyForTest(Key.A, KeyModifiers.Control, host, textBox));
        Assert.False(selection.HandleKeyForTest(Key.C, KeyModifiers.Control, null, textBox));
        Assert.Equal(0, target.SelectAllCount);
        Assert.Equal("", selection.SelectedText);
    }

    [Fact]
    public void HostAndMarkdownSources_HandleCtrlA_AndModifiersAreChecked()
    {
        var (host, selection) = Build();
        var t1 = new TestTarget(new UserRow("r1"));
        var t2 = new TestTarget(new AssistantRow("r2"));
        selection.SetTargetsForTest([t1, t2]);
        selection.SetRealizedRangeForTest(0, 1);
        selection.SetRowCountForTest(2);
        var view = new MarkdownView { Text = "markdown" };
        var block = new SelectableTextBlock { Text = "block" };

        Assert.False(selection.HandleKeyForTest(Key.A, KeyModifiers.Control | KeyModifiers.Shift, host));
        Assert.False(selection.HandleKeyForTest(Key.A, KeyModifiers.Control | KeyModifiers.Alt, host));
        Assert.False(selection.HandleKeyForTest(Key.A, KeyModifiers.None, host));
        Assert.Equal(0, t1.SelectAllCount);

        Assert.True(selection.HandleKeyForTest(Key.A, KeyModifiers.Control, host));
        Assert.Equal(1, t1.SelectAllCount);
        Assert.Equal(1, t2.SelectAllCount);
        Assert.Equal("aaaaaaaaaa\naaaaaaaaaa", selection.SelectedText);

        Assert.True(selection.HandleKeyForTest(Key.A, KeyModifiers.Control, view));
        Assert.Equal(2, t1.SelectAllCount);

        Assert.True(selection.HandleKeyForTest(Key.A, KeyModifiers.Control, block));
        Assert.Equal(3, t1.SelectAllCount);
    }

    [Fact]
    public void SelectAll_PartialRealized_RaisesHintOnce_AndClearsWhenCoveringAll()
    {
        var (_, selection) = Build();
        var t1 = new TestTarget(new UserRow("r1"));
        var t2 = new TestTarget(new AssistantRow("r2"));
        selection.SetTargetsForTest([t1, t2]);
        selection.SetRealizedRangeForTest(0, 1);
        selection.SetRowCountForTest(3);
        var hints = new List<string>();
        selection.HintRequested += hints.Add;

        selection.SelectAll();
        Assert.Single(hints);
        Assert.Contains("Selected all currently shown content", hints[0]);
        Assert.Equal(hints[0], selection.LastHintForTest);
        Assert.Equal("aaaaaaaaaa\naaaaaaaaaa", selection.SelectedText);

        selection.SetRealizedRangeForTest(0, 2);
        selection.SelectAll();
        Assert.Single(hints);
        Assert.Null(selection.LastHintForTest);
        Assert.Equal("Select all shown content", TranscriptSelection.SelectAllMenuLabel);
    }
}
