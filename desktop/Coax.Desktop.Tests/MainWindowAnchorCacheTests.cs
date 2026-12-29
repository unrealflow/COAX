using System;
using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Coax.Desktop.Controls;
using Coax.Desktop.ViewModels;
using Coax.Desktop.Views;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>U-17：粘性提示节流判定与锚定窗口 presenter 缓存。</summary>
public sealed class MainWindowAnchorCacheTests
{
    [Fact]
    public void StickyGeometry_ThrottlesWithinHalfPixel()
    {
        Assert.False(MainWindow.StickyGeometryChanged(10, 1000, 500, 10, 1000, 500));
        Assert.False(MainWindow.StickyGeometryChanged(10.4, 1000.4, 500.4, 10, 1000, 500));
        Assert.True(MainWindow.StickyGeometryChanged(10.6, 1000, 500, 10, 1000, 500));
        Assert.True(MainWindow.StickyGeometryChanged(10, 1000.6, 500, 10, 1000, 500));
        Assert.True(MainWindow.StickyGeometryChanged(10, 1000, 500.6, 10, 1000, 500));
        Assert.True(MainWindow.StickyGeometryChanged(double.NaN, 1000, 500, 10, 1000, 500));
    }

    [Fact]
    public void AnchorWindow_ReusesCachedPresenters_Over90Ticks()
    {
        var primary = new UserRow("primary");
        var fallback = new AssistantRow("fallback");
        var primaryPresenter = new TranscriptRowHost { DataContext = primary };
        var fallbackPresenter = new TranscriptRowHost { DataContext = fallback };
        var rows = new List<(TranscriptRow Row, double Top, TranscriptRowHost? Presenter)>
        {
            (fallback, 210, fallbackPresenter),
        };
        TranscriptRowHost? cachedPrimary = primaryPresenter;
        var findCalls = 0;
        var lookups = 0;

        bool Usable(TranscriptRowHost? presenter, TranscriptRow row) =>
            presenter is not null && ReferenceEquals(presenter.DataContext, row);

        TranscriptRowHost? Find(TranscriptRow row)
        {
            findCalls++;
            return ReferenceEquals(row, primary) ? primaryPresenter : fallbackPresenter;
        }

        double? Top(TranscriptRowHost presenter) => ReferenceEquals(presenter, primaryPresenter) ? 105 : 220;

        for (var tick = 0; tick < 90; tick++)
        {
            var ok = MainWindow.TryMeasureAnchorCore(primary, 100, ref cachedPrimary, rows,
                Find, Top, Usable, out var delta, out var trusted, ref lookups);
            Assert.True(ok);
            Assert.True(trusted);
            Assert.Equal(5, delta);
        }
        Assert.Equal(0, findCalls);
        Assert.Equal(0, lookups);
        Assert.Same(primaryPresenter, cachedPrimary);

        // 缓存失效后只重查一次，随后继续命中。
        cachedPrimary = null;
        for (var tick = 0; tick < 90; tick++)
        {
            var ok = MainWindow.TryMeasureAnchorCore(primary, 100, ref cachedPrimary, rows,
                Find, Top, Usable, out var delta, out var trusted, ref lookups);
            Assert.True(ok);
            Assert.True(trusted);
            Assert.Equal(5, delta);
        }
        Assert.Equal(1, findCalls);
        Assert.Equal(1, lookups);
    }

    [Fact]
    public void AnchorWindow_FallbackRowCachesPresenter_AfterFirstLookup()
    {
        var fallback = new AssistantRow("fallback");
        var presenter = new TranscriptRowHost { DataContext = fallback };
        var rows = new List<(TranscriptRow Row, double Top, TranscriptRowHost? Presenter)>
        {
            (fallback, 210, null),
        };
        var findCalls = 0;
        var lookups = 0;
        TranscriptRowHost? cachedPrimary = null;

        bool Usable(TranscriptRowHost? p, TranscriptRow row) =>
            p is not null && ReferenceEquals(p.DataContext, row);

        TranscriptRowHost? Find(TranscriptRow row)
        {
            findCalls++;
            return presenter;
        }

        double? Top(TranscriptRowHost p) => 220;

        for (var tick = 0; tick < 90; tick++)
        {
            var ok = MainWindow.TryMeasureAnchorCore(null, double.NaN, ref cachedPrimary, rows,
                Find, Top, Usable, out var delta, out var trusted, ref lookups);
            Assert.True(ok);
            Assert.False(trusted);
            Assert.Equal(10, delta);
        }
        Assert.Equal(1, findCalls);
        Assert.Equal(1, lookups);
        Assert.Same(presenter, rows[0].Presenter);
    }
}
