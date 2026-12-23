using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.VisualTree;
using Coax.Desktop.Services.Ui;

namespace Coax.Desktop.Services;

/// <summary>
/// G7：图标钮的可读名。XAML 里只写 ToolTip 的按钮，读屏拿不到名字；
/// 这里把 tooltip 文案补成 <see cref="AutomationProperties.Name"/>，并报告仍然缺名的按钮。
/// </summary>
public static class AccessibilityNames
{
    /// <summary>
    /// Positional ids minted by the most recent <see cref="Coverage"/> call: unique for that visual tree only.
    /// Reset on every Coverage run so ids from an earlier tree cannot taint a later stable id.
    /// </summary>
    private static HashSet<string> PositionalIds = new(StringComparer.Ordinal);

    internal static bool IsPositional(string? id) =>
        id is not null && (id.StartsWith("#", StringComparison.Ordinal)
            || PositionalIds.Contains(id)
            || (HasCollisionSuffix(id) && !HasDeclaredPrefix(id)));

    /// <summary>Path ids (#0/2) and collision-suffixed ids (Foo#2) are minted, never declared.</summary>
    private static bool HasCollisionSuffix(string id)
    {
        var hash = id.LastIndexOf('#');
        if (hash <= 0 || hash == id.Length - 1) return false;
        for (var i = hash + 1; i < id.Length; i++)
            if (!char.IsDigit(id[i])) return false;
        return true;
    }

    /// <summary>完整入口：补可读名后同步分配 AutomationId（探针与显式调用用）。</summary>
    public static (int Named, IReadOnlyList<string> Missing) Apply(Visual root)
    {
        var result = ApplyNames(root);
        Coverage(root);
        return result;
    }

    /// <summary>把树里所有可见、无名的交互控件补上名字，返回（补了几条，仍缺名的按钮）。</summary>
    public static (int Named, IReadOnlyList<string> Missing) ApplyNames(Visual root)
    {
        var named = 0;
        var missing = new List<string>();
        foreach (var control in root.GetVisualDescendants().OfType<Control>())
        {
            if (!control.IsEffectivelyVisible) continue;
            // 模板内部的重复控件（NumericUpDown 的加减格等）不进 Tab 序，也不需要独立读屏名。
            if (control.TemplatedParent is not null) continue;
            if (control is not (Button or CheckBox or RadioButton or ToggleButton or MenuItem or ListBoxItem or TabItem))
                continue;
            if (!string.IsNullOrWhiteSpace(AutomationProperties.GetName(control))) continue;
            var tip = ToolTip.GetTip(control)?.ToString();
            if (!string.IsNullOrWhiteSpace(tip))
            {
                AutomationProperties.SetName(control, tip!);
                named++;
                continue;
            }
            var text = control switch
            {
                MenuItem menu when menu.Header is string header && !string.IsNullOrWhiteSpace(header) => header,
                ContentControl content when content.Content is string s && !string.IsNullOrWhiteSpace(s) => s,
                ContentControl content when content.Content is TextBlock tb && !string.IsNullOrWhiteSpace(tb.Text) => tb.Text!,
                // 图标 + 文字的按钮常把文字包在面板里：取第一个有文本的后代。
                _ => control.GetVisualDescendants().OfType<TextBlock>()
                    .FirstOrDefault(x => !string.IsNullOrWhiteSpace(x.Text))?.Text,
            };
            if (!string.IsNullOrWhiteSpace(text))
            {
                AutomationProperties.SetName(control, text!);
                named++;
                continue;
            }
            // 只画图标又没 tooltip 的按钮：读屏会当成无名按钮，列出来供补文案。
            if (control is Button) missing.Add(Describe(control));
        }
        return (named, missing);
    }

    /// <summary>
    /// UI remote surface coverage: assigns AutomationIds to visible interactive controls.
    /// Identity order matches <c>ui.tree</c>: existing AutomationId, then x:Name, then
    /// accessibility name, then a structural key built from the nearest stable ancestor plus the
    /// control role (for example <c>SettingsScroll/ScrollBar:Vertical</c>). Ids that fall back to a
    /// visual-tree path (<c>#0/2/5</c>) or that need a numeric suffix to stay unique are
    /// positional: they are tracked in <see cref="PositionalIds"/> and surface as
    /// <c>unstable:true</c> in <c>ui.tree</c>.
    /// </summary>
    public static (int Named, int Interactive, int Generated, IReadOnlyList<string> Missing) Coverage(
        Visual root)
    {
        var positionalIds = new HashSet<string>(StringComparer.Ordinal);
        PositionalIds = positionalIds;
        var controls = root.GetVisualDescendants().OfType<Control>()
            .Where(control => control.IsEffectivelyVisible && control.TemplatedParent is null &&
                              UiTreeReader.IsInteractive(control))
            .ToList();
        var used = new HashSet<string>(StringComparer.Ordinal);

        // Pass 1 — identities the UI itself already declares.
        foreach (var control in controls)
        {
            var id = AutomationProperties.GetAutomationId(control);
            if (!string.IsNullOrWhiteSpace(id) && used.Add(id!))
            {
                if (IsPositional(id)) positionalIds.Add(id!);
                continue;
            }

            var fallback = control.Name;
            if (string.IsNullOrWhiteSpace(fallback)) fallback = AutomationProperties.GetName(control);
            if (string.IsNullOrWhiteSpace(fallback)) continue;

            var candidate = fallback!;
            if (!used.Add(candidate))
            {
                var suffix = 2;
                var baseKey = fallback;
                do { candidate = baseKey + "#" + suffix++; } while (!used.Add(candidate));
                positionalIds.Add(candidate);
            }

            AutomationProperties.SetAutomationId(control, candidate);
        }

        // Pass 2 — interactive controls without a declared identity. TemplatedParent != null is
        // excluded from `controls` above and stays a follow-up item (done doc §5/§9-7).
        foreach (var control in controls)
        {
            if (!string.IsNullOrWhiteSpace(AutomationProperties.GetAutomationId(control))) continue;

            var ancestor = StableAncestorId(control);
            var baseKey = ancestor is null ? PathId(control) : ancestor + "/" + RoleKey(control);
            var positional = ancestor is null;
            var candidate = baseKey;
            if (!used.Add(candidate))
            {
                var suffix = 2;
                do { candidate = baseKey + "#" + suffix++; } while (!used.Add(candidate));
                positional = true;
            }

            if (positional) positionalIds.Add(candidate);
            AutomationProperties.SetAutomationId(control, candidate);
        }

        var named = 0;
        var generated = 0;
        var missing = new List<string>();
        foreach (var control in controls)
        {
            var id = AutomationProperties.GetAutomationId(control);
            if (string.IsNullOrWhiteSpace(id))
            {
                missing.Add(DescribeRole(control));
                continue;
            }

            named++;
            if (IsPositional(id)) generated++;
        }

        return (named, controls.Count, generated, missing);
    }

    /// <summary>Nearest ancestor id that is not a positional fallback.</summary>
    private static string? StableAncestorId(Control control)
    {
        for (var visual = control.GetVisualParent(); visual is not null; visual = visual.GetVisualParent())
        {
            if (visual is not Control ancestor) continue;
            var id = AutomationProperties.GetAutomationId(ancestor);
            if (!string.IsNullOrWhiteSpace(id) && !IsPositional(id)) return id;
        }

        return null;
    }

    /// <summary>Role part of a structural key; disambiguates scroll bars by orientation.</summary>
    private static string RoleKey(Control control)
    {
        if (control is ScrollBar bar) return control.GetType().Name + ":" + bar.Orientation;
        if (control is RepeatButton repeat && repeat.Content is string text && text.Length > 0)
            return control.GetType().Name + ":" + text;
        return control.GetType().Name;
    }

    /// <summary>Visual-tree path used only when a control has no stable ancestor.</summary>
    private static string PathId(Visual visual)
    {
        var segments = new Stack<int>();
        var current = visual;
        while (current.GetVisualParent() is { } parent)
        {
            var children = parent.GetVisualChildren().ToList();
            var index = children.IndexOf(current);
            segments.Push(index < 0 ? 0 : index);
            current = parent;
            if (segments.Count > 12) break;
        }

        var builder = new System.Text.StringBuilder("#");
        while (segments.Count > 0) builder.Append(segments.Pop()).Append('/');
        return builder.Length > 1 ? builder.ToString(0, builder.Length - 1) : "#";
    }

    private static string DescribeRole(Control control) =>
        $"{control.GetType().Name}[name={control.Name ?? "-"}]";

    /// <summary>按钮的粗定位（类型 + 尺寸 + 所在行），供取证输出。</summary>
    private static string Describe(Control control) =>
        $"{control.GetType().Name}[{control.Bounds.Width:0}x{control.Bounds.Height:0}]";

    /// <summary>Declared dynamic id prefixes (path / name values may legitimately end with #digits).</summary>
    private static readonly string[] DeclaredIdPrefixes =
    [
        "quickopen:", "scm-list:", "scm-tree:", "scm-group:", "file:", "viewerTab:", "viewerTabClose:",
        "wsrail:", "workspace:", "agent:", "tab:", "tab2:", "session:", "mainPanel:",
        "todo:", "turn:", "turn-open:", "channel:", "channel-toggle:", "channel-test:",
        "channel-edit:", "job:", "job-toggle:", "job-run:", "job-edit:",
    ];

    private static bool HasDeclaredPrefix(string id)
    {
        foreach (var prefix in DeclaredIdPrefixes)
            if (id.StartsWith(prefix, StringComparison.Ordinal)) return true;
        return false;
    }
}
