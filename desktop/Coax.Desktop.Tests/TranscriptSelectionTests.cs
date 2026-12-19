using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Coax.Desktop.Controls;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>U-08：转录选区协调器的采集缓存、增量 Apply、适配器生命周期与锚点恢复。</summary>
public sealed class TranscriptSelectionTests
{
    private sealed class FakeTarget : ITranscriptTextTarget, ITranscriptRowOwner
    {
        private readonly string _text;
        private bool _selected;
        private int _selStart;
        private int _selEnd;

        public FakeTarget(TranscriptRow row, int blocks = 1, int blockLength = 10)
        {
            Row = row;
            BlockCount = blocks;
            _text = new string('a', blockLength);
        }

        public TranscriptRow? Row { get; }

        public int BlockCount { get; }

        public int ApplyCount { get; private set; }

        public int ClearCount { get; private set; }

        public int SelectAllCount { get; private set; }

        public bool IsSelected => _selected;

        public int SelStart => _selStart;

        public int SelEnd => _selEnd;

        public bool TryHit(Point hostPoint, out TextTargetHit hit)
        {
            var block = Math.Clamp((int)hostPoint.X, 0, Math.Max(0, BlockCount - 1));
            hit = new TextTargetHit(this, block, Math.Clamp((int)hostPoint.Y, 0, GetBlockLength(block)));
            return true;
        }

        public void ApplySelection(TextTargetHit anchor, TextTargetHit focus)
        {
            ApplyCount++;
            _selected = true;
            var lo = Math.Min(anchor.CharIndex, focus.CharIndex);
            var hi = Math.Max(anchor.CharIndex, focus.CharIndex);
            _selStart = Math.Clamp(lo, 0, GetBlockLength(0));
            _selEnd = Math.Clamp(hi, 0, GetBlockLength(0));
        }

        public void ClearSelection()
        {
            ClearCount++;
            _selected = false;
            _selStart = 0;
            _selEnd = 0;
        }

        public void SelectAll()
        {
            SelectAllCount++;
            _selected = true;
            _selStart = 0;
            _selEnd = GetBlockLength(0);
        }

        public string GetSelectedText() => _selected ? _text[..Math.Clamp(_selEnd, 0, _text.Length)] : "";

        public string GetBlockText(int blockIndex) => _text;

        public int GetBlockLength(int blockIndex) => _text.Length;

        public Rect? GetBlockRect(int blockIndex) => new(0, blockIndex * 20, 100, 20);
    }

    private static (ScrollViewer Host, TranscriptSelection Selection) Build()
    {
        var host = new ScrollViewer();
        return (host, TranscriptSelection.AttachForTest(host));
    }

    private static TextTargetHit Hit(FakeTarget target, int charIndex = 0, int block = 0) =>
        new(target, block, charIndex);

    [Fact]
    public void DragAcrossThreeRows_CollectsOnce_AndRefreshesOnlyWhenRealizedRangeChanges()
    {
        var (_, selection) = Build();
        var t1 = new FakeTarget(new UserRow("r1"));
        var t2 = new FakeTarget(new UserRow("r2"));
        var t3 = new FakeTarget(new UserRow("r3"));
        selection.SetRealizedRangeForTest(0, 2);
        selection.SetTargetsForTest([t1, t2, t3]);
        Assert.Equal(1, selection.CollectCountForTest);

        selection.BeginDragForTest(Hit(t1, 1));
        selection.ApplyForTest(Hit(t1, 1), Hit(t2, 3));
        selection.ApplyForTest(Hit(t1, 1), Hit(t3, 4));
        selection.ApplyForTest(Hit(t1, 1), Hit(t3, 5));
        Assert.Equal(1, selection.CollectCountForTest);

        // realized 区间变化才重新采集。
        selection.SetRealizedRangeForTest(0, 1);
        selection.ApplyForTest(Hit(t1, 1), Hit(t3, 5));
        Assert.Equal(2, selection.CollectCountForTest);
    }

    [Fact]
    public void IncrementalApply_TouchesOnlyChangedTargets()
    {
        var (_, selection) = Build();
        var t1 = new FakeTarget(new UserRow("r1"));
        var t2 = new FakeTarget(new UserRow("r2"));
        var t3 = new FakeTarget(new UserRow("r3"));
        var t4 = new FakeTarget(new UserRow("r4"));
        selection.SetRealizedRangeForTest(0, 3);
        selection.SetTargetsForTest([t1, t2, t3, t4]);

        selection.BeginDragForTest(Hit(t1, 1));
        // t1 单目标选区：首次走全清再落选，之后只调用 t1。
        Assert.Equal(1, t1.ApplyCount);
        Assert.True(t1.IsSelected);
        Assert.Equal(0, t2.ApplyCount);
        Assert.Equal(0, t2.SelectAllCount);
        var clearBefore = (t1.ClearCount, t2.ClearCount, t3.ClearCount, t4.ClearCount);
        var applyBefore = t1.ApplyCount;

        selection.ApplyForTest(Hit(t1, 1), Hit(t4, 2));
        // 首尾局部选区，中间整块，不再全清：清空计数保持不变。
        Assert.Equal(applyBefore + 1, t1.ApplyCount);
        Assert.Equal(1, t2.SelectAllCount);
        Assert.Equal(1, t3.SelectAllCount);
        Assert.Equal(1, t4.ApplyCount);
        Assert.Equal(clearBefore, (t1.ClearCount, t2.ClearCount, t3.ClearCount, t4.ClearCount));

        // 扩展首尾位置：只更新变化的首尾目标，中间整块保持不动。
        var appliesBefore = (t1.ApplyCount, t4.ApplyCount);
        var wholeBefore = (t2.SelectAllCount, t3.SelectAllCount);
        selection.ApplyForTest(Hit(t1, 2), Hit(t4, 4));
        Assert.Equal(appliesBefore.Item1 + 1, t1.ApplyCount);
        Assert.Equal(appliesBefore.Item2 + 1, t4.ApplyCount);
        Assert.Equal(wholeBefore.Item1, t2.SelectAllCount);
        Assert.Equal(wholeBefore.Item2, t3.SelectAllCount);
        Assert.Equal(clearBefore, (t1.ClearCount, t2.ClearCount, t3.ClearCount, t4.ClearCount));

        // 收缩：t4 离开选区被清掉；t3 从整块变为边界，只对 t3 落局部选区。
        var t3WholeBefore = t3.SelectAllCount;
        var t3ApplyBefore = t3.ApplyCount;
        selection.ApplyForTest(Hit(t1, 2), Hit(t3, 1));
        Assert.Equal(clearBefore.Item4 + 1, t4.ClearCount);
        Assert.Equal(t3ApplyBefore + 1, t3.ApplyCount);
        Assert.Equal(t3WholeBefore, t3.SelectAllCount);
        Assert.Equal(clearBefore.Item1, t1.ClearCount);
        Assert.Equal(clearBefore.Item2, t2.ClearCount);
    }

    [Fact]
    public void AnchorTargetRemoved_RecoversToRealizedEdge_AndDragContinues()
    {
        var (_, selection) = Build();
        var t1 = new FakeTarget(new UserRow("r1"));
        var t2 = new FakeTarget(new UserRow("r2"));
        var t3 = new FakeTarget(new UserRow("r3"));
        selection.SetRealizedRangeForTest(0, 2);
        selection.SetTargetsForTest([t1, t2, t3]);
        selection.BeginDragForTest(Hit(t1, 2));
        selection.ApplyForTest(Hit(t1, 2), Hit(t2, 3));
        Assert.Equal(t1, selection.AnchorForTest!.Value.Target);

        // 行被虚拟化回收：r1 离开 realized 集合（锚点在视口上方，夹到首个已实体目标起点）。
        selection.SetTargetsForTest([t2, t3]);
        selection.ApplyForTest(Hit(t1, 2), Hit(t3, 1));
        var recovered = selection.AnchorForTest!.Value;
        Assert.Same(t2, recovered.Target);
        Assert.Equal(0, recovered.BlockIndex);
        Assert.Equal(0, recovered.CharIndex);
        Assert.Equal(0, t2.SelStart);
        Assert.Equal(1, t3.SelEnd);

        // 回收后继续拖选仍能扩展：锚点保持恢复后的 t2，新焦点 t3 被选中。
        selection.ApplyForTest(recovered, Hit(t3, 5));
        Assert.Same(t2, selection.AnchorForTest!.Value.Target);
        Assert.Equal(5, t3.SelEnd);
        Assert.True(t3.IsSelected);
    }

    [Fact]
    public void AnchorSameRowNewTarget_RemapsBlockAndClampsChar()
    {
        var (_, selection) = Build();
        var row = new UserRow("same");
        var oldTarget = new FakeTarget(row, blocks: 2, blockLength: 10);
        var newTarget = new FakeTarget(row, blocks: 2, blockLength: 8);
        var focusTarget = new FakeTarget(new UserRow("focus"));
        selection.SetRealizedRangeForTest(0, 1);
        selection.SetTargetsForTest([oldTarget, focusTarget]);
        selection.BeginDragForTest(Hit(oldTarget, 12, block: 1));
        selection.ApplyForTest(Hit(oldTarget, 12, block: 1), Hit(focusTarget, 2));

        // 同一行换了目标实例：按行匹配并夹取字符偏移（旧长度 10 → 新长度 8）。
        selection.SetTargetsForTest([newTarget, focusTarget]);
        selection.ApplyForTest(Hit(oldTarget, 12, block: 1), Hit(focusTarget, 2));
        var recovered = selection.AnchorForTest!.Value;
        Assert.Same(newTarget, recovered.Target);
        Assert.Equal(1, recovered.BlockIndex);
        Assert.Equal(8, recovered.CharIndex);
    }

    [Fact]
    public void ReleaseForTest_ClearsTargetsAndAdapters()
    {
        var (_, selection) = Build();
        selection.AddAdapterForTest(new SelectableTextBlock { Text = "可选中文本" });
        Assert.Equal(1, selection.AdapterCountForTest);

        selection.ReleaseForTest();
        Assert.Equal(0, selection.AdapterCountForTest);
        Assert.Null(selection.AnchorForTest);
    }
}
