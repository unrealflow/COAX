using Avalonia.Controls;
using Avalonia.Media;
using Coax.Desktop.Services;

namespace Coax.Spike;

/// <summary>
/// 调色板对比度验收：说明文字用的 muted 档位必须过 WCAG AA（正文 4.5:1），
/// 装饰用的 45/65 档位只服务描边与图标。数值来自真实的资源构建路径
/// （<see cref="CoaxPalette.Apply(IResourceDictionary)"/>），不是另算一份。
/// </summary>
internal static class PaletteScenario
{
    public static void Run(List<string> failures)
    {
        var res = new ResourceDictionary();
        CoaxPalette.Fallback.Apply(res);

        var bg = ColorOf(res, "CoaxBg");
        var muted = ColorOf(res, "CoaxMuted");
        var body = ColorOf(res, "CoaxMutedBody");
        var muted65 = ColorOf(res, "CoaxMuted65");
        var muted45 = ColorOf(res, "CoaxMuted45");

        var cMuted = Contrast(muted, bg);
        var cBody = Contrast(body, bg);
        var c65 = Contrast(muted65, bg);
        var c45 = Contrast(muted45, bg);

        Console.WriteLine($"  [PALETTE] bg=#{bg.R:x2}{bg.G:x2}{bg.B:x2} " +
                          $"muted={cMuted:0.00} body={cBody:0.00} muted65={c65:0.00} muted45={c45:0.00}");

        Check(failures, "VM-PALETTE-BODY-AA", cBody >= 4.5,
            $"body={cBody:0.00} (>=4.5)");
        Check(failures, "VM-PALETTE-BODY-GAIN", cBody > cMuted,
            $"body={cBody:0.00} muted={cMuted:0.00}");
        Check(failures, "VM-PALETTE-DECOR", c45 < 4.5,
            $"muted45={c45:0.00} 只用于描边");
    }

    private static Color ColorOf(ResourceDictionary res, string key) =>
        res.TryGetResource(key, null, out var value) && value is ISolidColorBrush brush
            ? brush.Color
            : throw new InvalidOperationException($"缺少调色板键 {key}");

    /// <summary>WCAG 2.1 相对亮度 + 对比度。</summary>
    private static double Contrast(Color a, Color b)
    {
        var la = RelativeLuminance(a);
        var lb = RelativeLuminance(b);
        var hi = Math.Max(la, lb);
        var lo = Math.Min(la, lb);
        return (hi + 0.05) / (lo + 0.05);
    }

    private static double RelativeLuminance(Color c) =>
        0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);

    private static double Channel(byte v)
    {
        var s = v / 255.0;
        return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
    }

    private static void Check(List<string> failures, string tag, bool ok, string detail)
    {
        Console.WriteLine($"  [{tag}] {(ok ? "PASS" : "FAIL")} {detail}");
        if (!ok) failures.Add($"palette: {tag} — {detail}");
    }
}
