using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;

namespace Coax.Desktop.Services;

/// <summary>
/// G7：图标钮的可读名。XAML 里只写 ToolTip 的按钮，读屏拿不到名字；
/// 这里把 tooltip 文案补成 <see cref="AutomationProperties.Name"/>，并报告仍然缺名的按钮。
/// </summary>
public static class AccessibilityNames
{
    /// <summary>把树里所有可见、无名的按钮补上名字，返回（补了几条，仍缺名的）。</summary>
    public static (int Named, IReadOnlyList<string> Missing) Apply(Visual root)
    {
        var named = 0;
        var missing = new List<string>();
        foreach (var button in root.GetVisualDescendants().OfType<Button>())
        {
            if (!button.IsEffectivelyVisible) continue;
            // 模板内部的重复按钮（NumericUpDown 的加减格等）不进 Tab 序，也不需要独立读屏名。
            if (button.TemplatedParent is not null) continue;
            if (!string.IsNullOrWhiteSpace(AutomationProperties.GetName(button))) continue;
            var tip = ToolTip.GetTip(button)?.ToString();
            if (!string.IsNullOrWhiteSpace(tip))
            {
                AutomationProperties.SetName(button, tip!);
                named++;
                continue;
            }
            var text = button.Content switch
            {
                string s when !string.IsNullOrWhiteSpace(s) => s,
                TextBlock tb when !string.IsNullOrWhiteSpace(tb.Text) => tb.Text!,
                // 图标 + 文字的按钮常把文字包在面板里：取第一个有文本的后代。
                _ => button.GetVisualDescendants().OfType<TextBlock>()
                    .FirstOrDefault(x => !string.IsNullOrWhiteSpace(x.Text))?.Text,
            };
            if (!string.IsNullOrWhiteSpace(text))
            {
                AutomationProperties.SetName(button, text!);
                named++;
                continue;
            }
            // 只画图标又没 tooltip：读屏会当成无名按钮，列出来供补文案。
            missing.Add(Describe(button));
        }
        return (named, missing);
    }

    /// <summary>按钮的粗定位（类型 + 尺寸 + 所在行），供取证输出。</summary>
    private static string Describe(Control control) =>
        $"{control.GetType().Name}[{control.Bounds.Width:0}x{control.Bounds.Height:0}]";
}
