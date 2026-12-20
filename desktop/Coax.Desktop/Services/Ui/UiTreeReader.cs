using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.VisualTree;
using Coax.Desktop.Controls;

namespace Coax.Desktop.Services.Ui;

/// <summary>
/// One normalized UI node: identity plus the state batch needed for delta observation.
/// The <see cref="Id"/> order is AutomationId -> x:Name -> unique label -> generated path.
/// Path ids are flagged unstable and are only valid for the snapshot that produced them.
/// </summary>
internal sealed record UiNode(
    string Id,
    string TopLevel,
    string Role,
    string? Label,
    string? Value,
    bool Enabled,
    bool Visible,
    bool Focused,
    bool? Selected,
    bool? Checked,
    bool? Expanded,
    double? ScrollOffset,
    Rect? Bounds,
    bool Unstable)
{
    public bool IsPopupRoot { get; init; }

    /// <summary>
    /// Visible text of a text control. Not serialized: settle detection needs to notice streaming
    /// text growth, which changes no structured field.
    /// </summary>
    public string? Text { get; init; }

    /// <summary>U-03：自绘 / 虚拟化控件的 AutomationPeer 类型名（仅会话流面板与 MarkdownView 读取）。</summary>
    public string? Peer { get; init; }
}

/// <summary>A node plus the live control it was read from. Never cache beyond the current request.</summary>
internal sealed record UiEntry(UiNode Node, Control Control, TopLevel Root);

internal sealed class UiSnapshot
{
    public required IReadOnlyList<UiEntry> Entries { get; init; }
    public required IReadOnlyList<string> TopLevels { get; init; }
    public required int Total { get; init; }
    public required bool Truncated { get; init; }

    public UiEntry? Find(string id) =>
        Entries.FirstOrDefault(e => string.Equals(e.Node.Id, id, StringComparison.Ordinal));
}

/// <summary>
/// Reads the visual tree of the main window plus every open popup top level.
/// Avalonia 12.1.4 exposes <see cref="TopLevel.OpenedPopups"/>; each popup's content is
/// <see cref="Popup.Child"/> and can be walked directly (overlay-layer popups are also
/// present in the window tree; the reader de-duplicates by control instance).
/// </summary>
internal static class UiTreeReader
{
    private const int MaxDepth = 40;
    private const int MaxScanned = 20_000;
    private const int DefaultInteractiveLimit = 400;
    private const int MaxLabelChars = 48;
    private const int MaxValueChars = 200;

    /// <summary>Capture the current UI. Must run on the UI thread.</summary>
    public static UiSnapshot Capture(TopLevel window, bool interactiveOnly, bool includeValues,
        bool includeBounds, int limit, string scope)
    {
        limit = Math.Clamp(limit, 1, 2000);
        var entries = new List<UiEntry>(256);
        var topLevels = new List<string>();
        var visited = new HashSet<Visual>();
        var scanned = 0;
        var total = 0;
        var truncated = false;

        var roots = new List<(string Id, Visual Root, TopLevel Top)>();
        if (scope is not "popups")
            roots.Add(("main", window, window));
        if (scope is not "window")
        {
            CollectPopups(window, "popup", roots, visited, topLevels, depth: 0);
        }
        topLevels.Insert(0, "main");

        foreach (var (rootId, rootVisual, rootTop) in roots)
        {
            if (entries.Count > limit) break;
            Walk(rootVisual, rootId, rootVisual, rootTop, 0, isPopupRoot: rootId != "main");
        }

        // Deterministic dedupe: keep the first occurrence, suffix later ones and mark them unstable.
        var used = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < entries.Count; i++)
        {
            var id = entries[i].Node.Id;
            var unique = UniqueId(id, used);
            if (unique == id) continue;
            entries[i] = new UiEntry(
                entries[i].Node with { Id = unique, Unstable = true },
                entries[i].Control, entries[i].Root);
        }

        return new UiSnapshot
        {
            Entries = entries,
            TopLevels = topLevels,
            Total = total,
            Truncated = truncated,
        };

        void CollectPopups(TopLevel host, string prefix, List<(string, Visual, TopLevel)> roots,
            HashSet<Visual> seen, List<string> ids, int depth)
        {
            if (depth > 4) return;
            IReadOnlyList<Popup> popups = host.OpenedPopups;
            for (var i = 0; i < popups.Count; i++)
            {
                var popup = popups[i];
                if (popup.Child is not { } child) continue;
                var name = string.IsNullOrWhiteSpace(child.Name)
                    ? $"{prefix}{i}:{child.GetType().Name}"
                    : child.Name!;
                var unique = ids.Contains(name) ? $"{name}#{i}" : name;
                ids.Add(unique);
                if (seen.Add(child))
                    roots.Add((unique, child, TopLevel.GetTopLevel(child) ?? host));
                CollectPopups(TopLevel.GetTopLevel(child) ?? host, unique + "/", roots, seen, ids,
                    depth + 1);
            }
        }

        void Walk(Visual visual, string topId, Visual root, TopLevel top, int depth, bool isPopupRoot)
        {
            if (depth > MaxDepth || scanned >= MaxScanned || entries.Count > limit) return;
            scanned++;
            var focused = top.FocusManager?.GetFocusedElement();
            if (visual is Control control && control.IsEffectivelyVisible)
            {
                if (isPopupRoot || IsInteractive(control) || !interactiveOnly)
                {
                    if (!interactiveOnly || IsInteractive(control) || isPopupRoot)
                    {
                        total++;
                        if (entries.Count < limit)
                        {
                            var node = Describe(control, topId, top, includeValues, includeBounds,
                                ReferenceEquals(focused, control), isPopupRoot);
                            entries.Add(new UiEntry(node, control, top));
                        }
                        else
                        {
                            truncated = true;
                        }
                    }
                }
            }

            foreach (var child in visual.GetVisualChildren())
            {
                if (!visited.Add(child)) continue;
                Walk(child, topId, root, top, depth + 1, isPopupRoot: false);
            }
        }
    }

    /// <summary>Interactive means "a user can act on it", not merely "it has a handler".</summary>
    internal static bool IsInteractive(Control control) => control switch
    {
        Button or TextBox or ComboBox or ComboBoxItem or CheckBox or RadioButton
            or Slider or TabItem or MenuItem or ListBoxItem or TreeViewItem or ScrollBar
            or ScrollViewer or GridSplitter => true,
        _ => control.Focusable,
    };

    /// <summary>
    /// Deterministic unique id: first occurrence keeps the base id; later ones get <c>#2</c>,
    /// <c>#3</c> … in document order. Pure over the supplied set (mutates the "used" set).
    /// </summary>
    internal static string UniqueId(string id, ISet<string> used)
    {
        if (used.Add(id)) return id;
        var suffix = 2;
        string candidate;
        do { candidate = id + "#" + suffix++; } while (!used.Add(candidate));
        return candidate;
    }

    /// <summary>Pure helper used by the duplicate-id unit test and by snapshot dedupe.</summary>
    internal static IReadOnlyList<string> MakeUnique(IReadOnlyList<string> ids)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        var result = new string[ids.Count];
        for (var i = 0; i < ids.Count; i++) result[i] = UniqueId(ids[i], used);
        return result;
    }

    /// <summary>
    /// 读取单个活控件（不走快照）。坐标命中可能落在未进快照的弹层控件上，危险检查仍要看到它的
    /// id / label，不能退回被点名的安全目标。单点路径沿用 <see cref="Describe"/> 的同一 id 顺序
    /// 与 unstable 口径；没有集合上下文，不做 <c>#n</c> 去重。
    /// </summary>
    internal static UiEntry DescribeEntry(Control control, TopLevel top)
    {
        var focused = ReferenceEquals(top.FocusManager?.GetFocusedElement(), control);
        return new UiEntry(Describe(control, "main", top, true, false, focused, false), control, top);
    }

    private static UiNode Describe(Control control, string topId, TopLevel top, bool includeValues,
        bool includeBounds, bool focused, bool isPopupRoot)
    {
        var automationId = AutomationProperties.GetAutomationId(control);
        var name = string.IsNullOrWhiteSpace(control.Name) ? null : control.Name;
        var label = ReadLabel(control);
        var id = !string.IsNullOrWhiteSpace(automationId)
            ? automationId!
            : name ?? label ?? GeneratedPath(control);
        var unstable = (string.IsNullOrWhiteSpace(automationId) && name is null && label is null)
            || AccessibilityNames.IsPositional(automationId);

        string? value = null;
        if (includeValues)
        {
            value = control switch
            {
                TextBox box => box.PasswordChar != '\0' ? "" : Clip(box.Text, MaxValueChars),
                _ => null,
            };
        }

        double? offset = control switch
        {
            ScrollViewer scroll => Math.Round(scroll.Offset.Y, 1),
            ScrollBar bar => Math.Round(bar.Value, 1),
            _ => null,
        };

        Rect? bounds = null;
        if (includeBounds && control.TranslatePoint(default, top) is { } origin)
            bounds = new Rect(origin, control.Bounds.Size);

        var text = control switch
        {
            TextBlock block => Clip(VisibleText(block), 512),
            _ => null,
        };

        string? peer = null;
        if (control is TranscriptVirtualizingPanel or MarkdownView)
            peer = ControlAutomationPeer.CreatePeerForElement(control)?.GetType().Name;

        return new UiNode(
            id,
            topId,
            control.GetType().Name,
            label,
            value,
            control.IsEffectivelyEnabled,
            control.IsEffectivelyVisible,
            focused,
            ReadSelected(control),
            ReadChecked(control),
            ReadExpanded(control),
            offset,
            bounds,
            unstable)
        {
            IsPopupRoot = isPopupRoot,
            Text = text,
            Peer = peer,
        };
    }

    private static string? ReadLabel(Control control)
    {
        var automationName = AutomationProperties.GetName(control);
        if (!string.IsNullOrWhiteSpace(automationName)) return Clip(automationName, MaxLabelChars);

        var tip = ToolTip.GetTip(control)?.ToString();
        if (!string.IsNullOrWhiteSpace(tip)) return Clip(tip, MaxLabelChars);

        switch (control)
        {
            case TextBox box when !string.IsNullOrWhiteSpace(box.PlaceholderText):
                return Clip(box.PlaceholderText, MaxLabelChars);
            case MenuItem item when item.Header is string header:
                return Clip(header, MaxLabelChars);
            case TabItem tab when tab.Header is string header:
                return Clip(header, MaxLabelChars);
            case Button { Content: string text } when !string.IsNullOrWhiteSpace(text):
                return Clip(text, MaxLabelChars);
            case Button { Content: TextBlock text } when !string.IsNullOrWhiteSpace(text.Text):
                return Clip(text.Text, MaxLabelChars);
            case Button button:
                return button.GetVisualDescendants().OfType<TextBlock>()
                    .Where(t => !string.IsNullOrWhiteSpace(t.Text))
                    .Select(t => Clip(t.Text, MaxLabelChars))
                    .FirstOrDefault();
        }

        return null;
    }

    private static bool? ReadSelected(Control control) => control switch
    {
        ListBoxItem item => item.IsSelected,
        TabItem tab => tab.IsSelected,
        TreeViewItem item => item.IsSelected,
        // Right-rail tabs are Buttons whose active state is the `active` style class, so the
        // normalized `selected` field has to read that class for `tab:` rows.
        Button button when IsTabId(AutomationProperties.GetAutomationId(button))
            => button.Classes.Contains("active"),
        _ => null,
    };

    private static bool IsTabId(string? id) =>
        id is not null && (id.StartsWith("tab:", StringComparison.Ordinal) ||
                            id.StartsWith("tab2:", StringComparison.Ordinal));

    private static bool? ReadChecked(Control control) => control switch
    {
        ToggleButton toggle => toggle.IsChecked,
        MenuItem item => item.IsChecked,
        _ => null,
    };

    private static bool? ReadExpanded(Control control) => control switch
    {
        TreeViewItem item => item.IsExpanded,
        Expander expander => expander.IsExpanded,
        ComboBox combo => combo.IsDropDownOpen,
        MenuItem item => item.IsSubMenuOpen,
        _ => null,
    };

    private static string GeneratedPath(Visual visual)
    {
        var segments = new Stack<int>();
        var current = visual;
        while (current.GetVisualParent() is { } parent)
        {
            var index = parent.GetVisualChildren().ToList().IndexOf(current);
            segments.Push(index < 0 ? 0 : index);
            current = parent;
            if (segments.Count > 12) break;
        }

        var builder = new StringBuilder("#");
        while (segments.Count > 0) builder.Append(segments.Pop()).Append('/');
        return builder.Length > 1 ? builder.ToString(0, builder.Length - 1) : "#";
    }

    private static string Clip(string? text, int max)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return text.Length <= max ? text : text[..max] + "…";
    }

    /// <summary>
    /// Markdown rows feed <see cref="TextBlock.Inlines"/> and leave <see cref="TextBlock.Text"/>
    /// empty, so settle detection has to read the inline runs.
    /// </summary>
    private static string VisibleText(TextBlock block)
    {
        if (block.Inlines is not { Count: > 0 } inlines) return block.Text ?? "";
        var builder = new StringBuilder(Math.Min(512, inlines.Count * 8));
        foreach (var inline in inlines)
        {
            switch (inline)
            {
                case Run run:
                    builder.Append(run.Text);
                    break;
                case Avalonia.Controls.Documents.LineBreak:
                    builder.Append('\n');
                    break;
            }

            if (builder.Length >= 512) break;
        }

        return builder.ToString();
    }
}
