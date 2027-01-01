using System;

namespace Coax.Desktop.Services;

/// <summary>
/// Chat 面板内容列的宽度口径：上限 920、两侧留白合计 32（左右各 16），随系统文字缩放同比放大。
/// 顶层页面（自动化 / TODO / 通知渠道 / 邮箱）的 <c>PageColumn</c> 与 Chat 会话流共用这一口径，
/// 保证一列内容在不同表面、不同窗口宽度下与 Chat 等宽且同样居中。
/// </summary>
public static class ChatColumnMetrics
{
    /// <summary>内容列宽度上限基数（dsh 实测 920）。</summary>
    public const double MaxWidthBase = 920;

    /// <summary>内容列两侧留白合计基数（左右各 16）。</summary>
    public const double SideInsetBase = 32;

    /// <summary>内容列宽度上限，与资源 <c>CoaxChatColumnMaxWidth</c> 同源。</summary>
    public static double MaxWidth => TextScale.Point(MaxWidthBase);

    /// <summary>内容列两侧留白合计（随文字缩放倍率放大）。</summary>
    public static double SideInset => SideInsetBase * TextScale.Factor;

    /// <summary>给定可用宽度时的内容列宽度：<c>min(上限, 可用宽 − 两侧留白)</c>。</summary>
    public static double WidthFor(double availableWidth)
    {
        if (!double.IsFinite(availableWidth)) return MaxWidth;
        return Math.Max(0, Math.Min(MaxWidth, availableWidth - SideInset));
    }
}
