using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Coax.Desktop.Controls;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>U-14 / U-17：虚拟化面板删估算、高度缓存求和与已实现行快照版本复用。</summary>
public sealed class TranscriptVirtualizingPanelTests
{
    [Fact]
    public void Panel_RemovedMeanEstimate_AndSumUsesBoundedBlockScan()
    {
        Assert.Null(typeof(TranscriptVirtualizingPanel).GetMethod(
            "EstimateElementSizeU", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public));
        Assert.Null(typeof(TranscriptVirtualizingPanel).GetField(
            "_lastEstimatedElementSizeU", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public));

        var panel = new TranscriptVirtualizingPanel();
        var items = Enumerable.Range(0, 10_000).Select(i => (object?)$"row-{i}").ToList();
        var first = panel.SumItemHeightsForTest(items, 0, items.Count);
        Assert.Equal(10_000 * 96.0, first);
        var builds = panel.HeightPrefixBuildsForTest;
        var scanBefore = panel.LastHeightScanForTest;
        var second = panel.SumItemHeightsForTest(items, 0, items.Count);
        Assert.Equal(first, second);
        Assert.Equal(builds, panel.HeightPrefixBuildsForTest);
        Assert.InRange(panel.LastHeightScanForTest, 1, 128);
        Assert.True(scanBefore <= 128);
    }

    [Fact]
    public void RealizedRowSnapshot_ReusesByVersion_AndTracksRealizedRange()
    {
        var panel = new TranscriptVirtualizingPanel();
        var r0 = new UserRow("r0");
        var r1 = new AssistantRow("r1");
        var r2 = new ThoughtRow("r2");
        var r3 = new UserRow("r3");
        var c0 = new ContentPresenter { DataContext = r0 };
        var c1 = new ContentPresenter { DataContext = r1 };
        var c2 = new ContentPresenter { DataContext = r2 };
        var c3 = new ContentPresenter { DataContext = r3 };

        panel.SetRealizedForTest(5, [c0, c1, c2]);
        var snapshot = panel.RealizedRowSnapshot;
        Assert.Equal(3, snapshot.Count);
        Assert.Equal((5, r0, (Control)c0), (snapshot[0].Index, (TranscriptRow)snapshot[0].Row, snapshot[0].Container));
        Assert.Equal(6, snapshot[1].Index);
        Assert.Same(r1, snapshot[1].Row);
        Assert.Same(c1, snapshot[1].Container);
        Assert.Equal(7, snapshot[2].Index);
        Assert.Same(r2, snapshot[2].Row);
        var builds = panel.RealizedSnapshotBuildsForTest;
        Assert.Equal(1, builds);

        // 同一版本重复读取不再重建。
        Assert.Same(snapshot, panel.RealizedRowSnapshot);
        Assert.Equal(builds, panel.RealizedSnapshotBuildsForTest);

        panel.BumpRealizedVersionForTest();
        var rebuilt = panel.RealizedRowSnapshot;
        Assert.Equal(builds + 1, panel.RealizedSnapshotBuildsForTest);
        Assert.Equal(3, rebuilt.Count);

        panel.SetRealizedForTest(10, [c2, c3]);
        var moved = panel.RealizedRowSnapshot;
        Assert.Equal(builds + 2, panel.RealizedSnapshotBuildsForTest);
        Assert.Equal(2, moved.Count);
        Assert.Equal(10, moved[0].Index);
        Assert.Same(r2, moved[0].Row);
        Assert.Equal(11, moved[1].Index);
        Assert.Same(r3, moved[1].Row);
        Assert.Same(c3, moved[1].Container);
    }
}
