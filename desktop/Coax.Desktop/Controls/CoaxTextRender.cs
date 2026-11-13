using Avalonia;
using Avalonia.Media;

namespace Coax.Desktop.Controls;

/// <summary>
/// 灰度抗锯齿开关（对标 nx <c>body{-webkit-font-smoothing:antialiased;-moz-osx-font-smoothing:grayscale}</c>）。
/// Skia 在 Windows 上缺省按子像素（ClearType）栅格化，字干左右会挂红/蓝彩边，10–13px 的界面字
/// 因此发糊、显粗（实测字素 R−B 标准差：参考 3–6，Coax 56–59）。
/// Avalonia 12 的 <see cref="TextOptions"/> 是 <see cref="Visual"/> 上的 internal 结构属性，
/// XAML 里设不到，这里包一层附加属性供样式声明。
/// 声明在控件自身，弹层（ComboBox 下拉 / ToolTip / Flyout / ContextMenu）里的文字才一起变干净：
/// 它们挂在独立的 PopupRoot 上，不经过 Window 的视觉树。
/// </summary>
public sealed class CoaxTextRender
{
    private CoaxTextRender()
    {
    }

    public static readonly AttachedProperty<TextRenderingMode> ModeProperty =
        AvaloniaProperty.RegisterAttached<CoaxTextRender, Visual, TextRenderingMode>("Mode");

    /// <summary>
    /// 字形网格拟合（hinting）开关。参考是浏览器：Chromium 在 Windows 上不做网格拟合，
    /// 只按分数坐标摆放字形，字干宽窄随字号自然变化。
    /// </summary>
    public static readonly AttachedProperty<TextHintingMode> HintingProperty =
        AvaloniaProperty.RegisterAttached<CoaxTextRender, Visual, TextHintingMode>("Hinting");

    static CoaxTextRender()
    {
        ModeProperty.Changed.AddClassHandler<Visual>((visual, e) =>
        {
            if (e.NewValue is TextRenderingMode mode && mode != TextRenderingMode.Unspecified)
            {
                TextOptions.SetTextRenderingMode(visual, mode);
            }
        });
        HintingProperty.Changed.AddClassHandler<Visual>((visual, e) =>
        {
            if (e.NewValue is TextHintingMode hinting && hinting != TextHintingMode.Unspecified)
            {
                TextOptions.SetTextHintingMode(visual, hinting);
            }
        });
    }
}
