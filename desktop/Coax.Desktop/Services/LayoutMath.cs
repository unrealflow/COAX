namespace Coax.Desktop.Services;

/// <summary>A2：三列布局的解算结果（与 Avalonia 无关，可单测）。</summary>
public readonly record struct ResolvedLayout(
    bool Narrow,
    bool Overlay,
    bool Collapsed,
    bool Maximized,
    double SidebarPreference,
    double SidebarColumn,
    double DetailsColumn,
    double DetailsMax,
    bool DetailsSuppressed);

/// <summary>
/// A2：窗口三列（侧栏 / 中栏 / 右栏）宽度的纯函数。视图层只负责把结果写进
/// <c>ColumnDefinition</c>；滚动、动画、落盘等副作用留在 code-behind。
/// 收缩链与既有行为一致：右栏先压到下限 → 仍不够就整列关闭 → 侧栏最后让位。
/// </summary>
public static class LayoutMath
{
    public const double RailWidth = 56;
    public const double SidebarMin = 264;
    public const double SidebarMaxFloor = 420;
    public const double SidebarMaxCeiling = 720;
    public const double CenterMin = 400;
    public const double DetailsMin = 300;
    public const double SplitterWidth = 4;
    public const double AutoCollapseBelow = 1024;

    /// <summary>侧栏上限按窗口求值：宽屏最多 720，同时保证中栏至少 <see cref="CenterMin"/>。</summary>
    public static double SidebarMaxFor(double width, double details) =>
        Math.Min(SidebarMaxCeiling, Math.Max(SidebarMaxFloor, width - CenterMin - details - SplitterWidth));

    /// <summary>details 上限：扣掉中栏保底后的余量。</summary>
    public static double DetailsMaxFor(double width, double sidebar) =>
        Math.Max(DetailsMin, width - sidebar - CenterMin - SplitterWidth);

    /// <summary>
    /// 解析一帧的列宽。入参来自偏好值（持久化 / 拖动中）与窗口状态，输出不含任何副作用。
    /// <paramref name="narrowExpanded"/> 只在窄窗有意义：用户手动展开 = 覆盖层。
    /// <paramref name="mainPanelActive"/>：顶层页（TODO / 自动化）占据主区时释放右栏列宽；
    /// 不改 <paramref name="detailsOpen"/> 偏好，返回 Conversation 后按原偏好恢复。
    /// </summary>
    public static ResolvedLayout Resolve(double width, double sidebarPref, double detailsPref,
        bool sidebarCollapsed, bool detailsOpen, bool detailsMaximized, bool narrowExpanded,
        bool mainPanelActive = false)
    {
        if (!double.IsFinite(width) || width <= 0) width = 1440;
        var narrow = width < AutoCollapseBelow;
        var overlay = narrow && narrowExpanded && !sidebarCollapsed;
        var collapsed = sidebarCollapsed || (narrow && !narrowExpanded);
        var preference = collapsed
            ? RailWidth
            : Math.Clamp(sidebarPref, SidebarMin, SidebarMaxFor(width, 0));
        var sidebar = overlay ? RailWidth : preference;

        var detailsMax = DetailsMaxFor(width, sidebar);

        // 顶层页：中栏吃满剩余宽度，右栏列宽 0；最大化与收缩链都不参与（偏好保持原值）。
        if (mainPanelActive)
            return new ResolvedLayout(narrow, overlay, collapsed, false, preference, sidebar, 0, detailsMax, false);

        var details = detailsOpen ? Math.Clamp(detailsPref, DetailsMin, detailsMax) : 0;

        if (detailsMaximized && detailsOpen)
        {
            var maximized = Math.Max(DetailsMin, width - sidebar - SplitterWidth);
            return new ResolvedLayout(narrow, overlay, collapsed, true, preference, sidebar, maximized, detailsMax, false);
        }

        var overflow = sidebar + CenterMin + details + SplitterWidth - width;
        if (overflow > 0 && details > 0)
        {
            var shrink = Math.Min(overflow, Math.Max(0, details - DetailsMin));
            details -= shrink;
            overflow -= shrink;
        }
        if (overflow > 0 && details > 0)
        {
            overflow = Math.Max(0, overflow - details);
            details = 0;
        }
        if (overflow > 0 && !overlay) sidebar = Math.Max(SidebarMin, sidebar - overflow);

        var suppressed = detailsOpen && details == 0;
        return new ResolvedLayout(narrow, overlay, collapsed, false, preference, sidebar, details, detailsMax, suppressed);
    }
}
