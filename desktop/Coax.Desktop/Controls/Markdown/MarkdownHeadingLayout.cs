using Avalonia.Media;
using Coax.Desktop.Services;

namespace Coax.Desktop.Controls;

/// <summary>Markdown 标题级别 / 字重与段落外边距策略（U-06 自 MarkdownView 拆出的纯函数，行为等价）。</summary>
internal static class MarkdownHeadingLayout
{
    internal static (double top, double bottom) Margins(MdBlock block) => block switch
    {
        MdHeading heading => heading.Level switch
        {
            1 or 2 => (6, 3),
            3 => (5, 3),
            4 => (4, 2),
            _ => (4, 2),
        },
        MdImage => (2, 2),
        _ => (0, 0),
    };

    internal static int ClampLevel(int level) => Math.Clamp(level, 1, 6);

    /// <summary>参考端所有标题同为 600，层级靠字号。</summary>
    internal static FontWeight HeadingWeight(int level) => FontWeight.SemiBold;
}
