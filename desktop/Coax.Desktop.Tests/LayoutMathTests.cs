using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

public sealed class LayoutMathTests
{
    [Fact]
    public void WideWindowKeepsPreferredColumns()
    {
        var r = LayoutMath.Resolve(1600, 280, 720, sidebarCollapsed: false, detailsOpen: true,
            detailsMaximized: false, narrowExpanded: false);

        Assert.False(r.Narrow);
        Assert.False(r.Overlay);
        Assert.Equal(280, r.SidebarColumn, 0.5);
        Assert.Equal(720, r.DetailsColumn, 0.5);
        Assert.False(r.DetailsSuppressed);
    }

    [Fact]
    public void NarrowWindowCollapsesToRail()
    {
        var r = LayoutMath.Resolve(900, 280, 720, sidebarCollapsed: false, detailsOpen: true,
            detailsMaximized: false, narrowExpanded: false);

        Assert.True(r.Narrow);
        Assert.True(r.Collapsed);
        Assert.Equal(LayoutMath.RailWidth, r.SidebarColumn, 0.5);
        // 900 宽、rail 56：右栏上限 900-56-400-4 = 440，中栏保底 400，三列正好铺满。
        Assert.Equal(440, r.DetailsColumn, 0.5);
        Assert.False(r.DetailsSuppressed);
    }

    [Fact]
    public void NarrowManuallyExpandedIsOverlayWithRailColumn()
    {
        var r = LayoutMath.Resolve(900, 280, 720, sidebarCollapsed: false, detailsOpen: true,
            detailsMaximized: false, narrowExpanded: true);

        Assert.True(r.Overlay);
        Assert.False(r.Collapsed);
        Assert.Equal(LayoutMath.RailWidth, r.SidebarColumn, 0.5);
    }

    [Fact]
    public void WideWindowClampsDetailsToCenterFloor()
    {
        // 1200 宽：右栏上限 1200-280-400-4 = 516，偏好 720 被夹到 516，三列正好铺满。
        var r = LayoutMath.Resolve(1200, 280, 720, sidebarCollapsed: false, detailsOpen: true,
            detailsMaximized: false, narrowExpanded: false);

        Assert.Equal(280, r.SidebarColumn, 0.5);
        Assert.Equal(516, r.DetailsColumn, 0.5);
    }

    [Fact]
    public void DetailsClosesWhenColumnsStillOverflow()
    {
        // 宽侧栏 600 时三列装不下：右栏先压到下限仍溢出，于是整列关闭。
        var r = LayoutMath.Resolve(1030, 600, 720, sidebarCollapsed: false, detailsOpen: true,
            detailsMaximized: false, narrowExpanded: false);

        Assert.Equal(600, r.SidebarColumn, 0.5);
        Assert.Equal(0, r.DetailsColumn, 0.5);
        Assert.True(r.DetailsSuppressed);
    }

    [Fact]
    public void MaximizedDetailsTakesRemainingWidth()
    {
        var r = LayoutMath.Resolve(1600, 280, 720, sidebarCollapsed: false, detailsOpen: true,
            detailsMaximized: true, narrowExpanded: false);

        Assert.True(r.Maximized);
        Assert.Equal(1600 - 280 - LayoutMath.SplitterWidth, r.DetailsColumn, 0.5);
    }

    [Fact]
    public void MainPanelActiveReleasesDetailsColumnAndRestoresPreference()
    {
        var page = LayoutMath.Resolve(1600, 280, 720, sidebarCollapsed: false, detailsOpen: true,
            detailsMaximized: false, narrowExpanded: false, mainPanelActive: true);

        Assert.Equal(0, page.DetailsColumn, 0.5);
        Assert.False(page.DetailsSuppressed);
        Assert.False(page.Maximized);

        // 顶层页期间最大化偏好不参与（返回 Conversation 后按原偏好恢复）。
        var maximized = LayoutMath.Resolve(1600, 280, 720, sidebarCollapsed: false, detailsOpen: true,
            detailsMaximized: true, narrowExpanded: false, mainPanelActive: true);
        Assert.Equal(0, maximized.DetailsColumn, 0.5);
        Assert.False(maximized.Maximized);

        var back = LayoutMath.Resolve(1600, 280, 720, sidebarCollapsed: false, detailsOpen: true,
            detailsMaximized: false, narrowExpanded: false, mainPanelActive: false);
        Assert.Equal(720, back.DetailsColumn, 0.5);
    }

    [Fact]
    public void ClosedDetailsLeavesNoSuppressedHint()
    {
        var r = LayoutMath.Resolve(1600, 280, 720, sidebarCollapsed: false, detailsOpen: false,
            detailsMaximized: false, narrowExpanded: false);

        Assert.Equal(0, r.DetailsColumn, 0.5);
        Assert.False(r.DetailsSuppressed);
    }
}
