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
            1 or 2 => (4, 2),
            3 => (3, 2),
            4 => (3, 1),
            _ => (2, 1),
        },
        MdImage => (2, 2),
        _ => (0, 0),
    };

    internal static int ClampLevel(int level) => Math.Clamp(level, 1, 6);

    internal static FontWeight HeadingWeight(int level) => level switch
    {
        1 or 2 or 3 or 4 => FontWeight.SemiBold,
        5 => FontWeight.Medium,
        _ => FontWeight.Normal,
    };
}