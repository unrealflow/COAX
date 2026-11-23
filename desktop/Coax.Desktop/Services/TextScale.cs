using System;

namespace Coax.Desktop.Services;

/// <summary>
/// G6：把 Windows 的「文字缩放」（设置 → 辅助功能 → 文本大小）作为界面字号基准。
/// Avalonia 12 的 <c>IPlatformSettings</c> 只有触控尺寸 / 长按 / 热键与配色，没有文字缩放，
/// 因此直接读 <c>HKCU\Software\Microsoft\Accessibility\TextScaleFactor</c>（100–225）。
/// 取证用 <c>COAX_TEXT_SCALE</c>（百分数）模拟系统倍率，其余情况按 100% 走。
/// </summary>
public static class TextScale
{
    /// <summary>Windows 允许的下限（100%）。</summary>
    public const double Min = 1.0;

    /// <summary>Windows 允许的上限（225%）；再大只会把一屏塞不下两行字。</summary>
    public const double Max = 2.25;

    private static double? _factor;

    /// <summary>用户倍率（1.0–2.25）。进程内只读一次：改设置要重启（与系统其它应用一致）。</summary>
    public static double Factor => _factor ??= Read();

    /// <summary>把逻辑字号按用户倍率放大。</summary>
    public static double Point(double baseSize) => Math.Round(baseSize * Factor, 1);

    /// <summary>状态行 / 探针用的可读倍率。</summary>
    public static string Describe => $"{Factor * 100:0}%";

    /// <summary>取证脚本覆写倍率（不带则读系统设置）。</summary>
    public static void Override(double factor) => _factor = Math.Clamp(factor, Min, Max);

    private static double Read()
    {
        if (double.TryParse(Environment.GetEnvironmentVariable("COAX_TEXT_SCALE"), out var pct) && pct > 0)
            return Math.Clamp(pct / 100.0, Min, Max);
        if (!OperatingSystem.IsWindows()) return 1.0;
        try
        {
            var raw = Microsoft.Win32.Registry.GetValue(
                @"HKEY_CURRENT_USER\Software\Microsoft\Accessibility", "TextScaleFactor", null);
            if (raw is int stored && stored > 0) return Math.Clamp(stored / 100.0, Min, Max);
        }
        catch
        {
            // 读不到就按 100%：字号缩放只是显示偏好，不影响功能。
        }
        return 1.0;
    }
}
