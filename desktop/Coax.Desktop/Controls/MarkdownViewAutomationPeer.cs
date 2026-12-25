using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;

namespace Coax.Desktop.Controls;

/// <summary>
/// 自绘 Markdown 正文的可访问节点：控件级文本（Name 用受限摘要，HelpText 给整段文本），
/// 复制按钮作为虚子节点暴露 Invoke，不再生成真实子控件。
/// </summary>
internal sealed class MarkdownViewAutomationPeer(MarkdownView owner) : ControlAutomationPeer(owner)
{
    private readonly MarkdownView _owner = owner;

    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Document;

    protected override string GetClassNameCore() => "MarkdownView";

    protected override string GetNameCore() => _owner.AutomationSummary;

    protected override string? GetHelpTextCore()
    {
        var text = _owner.AutomationText;
        return text.Length <= 4000 ? text : text[..4000] + "…";
    }

    protected override IReadOnlyList<AutomationPeer> GetOrCreateChildrenCore()
    {
        var list = new List<AutomationPeer>();
        // U-03：标题块作为 HeaderItem 虚子节点暴露 HeadingLevel（自绘 TextLayout 无子控件）。
        foreach (var heading in _owner.AutomationHeadings)
            list.Add(new MarkdownHeadingPeer(_owner, this, heading.BlockIndex, heading.Level, heading.Text));
        foreach (var button in _owner.VirtualButtons)
            list.Add(new MarkdownCopyButtonPeer(_owner, this, button));
        return list.Count > 0 ? list : base.GetOrCreateChildrenCore();
    }
}

/// <summary>U-03：Markdown 标题的虚节点，向读屏暴露 HeaderItem 与 HeadingLevel（1–6）。</summary>
internal sealed class MarkdownHeadingPeer(
    MarkdownView owner,
    AutomationPeer parent,
    int blockIndex,
    int level,
    string text) : AutomationPeer
{
    private AutomationPeer? _parent = parent;

    internal int HeadingLevel => level;

    protected override bool TrySetParent(AutomationPeer? parent)
    {
        _parent = parent;
        return true;
    }

    protected override void BringIntoViewCore()
    {
        // 标题是绘制出来的文本块，没有独立可视对象；随控件整体进入视口即可。
    }

    protected override string? GetAcceleratorKeyCore() => null;

    protected override string? GetAccessKeyCore() => null;

    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.HeaderItem;

    protected override string? GetAutomationIdCore() => "md-heading-" + blockIndex;

    protected override Rect GetBoundingRectangleCore() => owner.HeadingRect(blockIndex);

    protected override IReadOnlyList<AutomationPeer> GetOrCreateChildrenCore() => [];

    protected override string GetClassNameCore() => "MarkdownHeading";

    protected override int GetHeadingLevelCore() => level;

    protected override AutomationPeer? GetLabeledByCore() => null;

    protected override string GetNameCore() => string.IsNullOrWhiteSpace(text) ? "Heading " + level : text;

    protected override AutomationPeer? GetParentCore() => _parent;

    protected override bool HasKeyboardFocusCore() => false;

    protected override bool IsContentElementCore() => true;

    protected override bool IsControlElementCore() => true;

    protected override bool IsEnabledCore() => owner.IsEffectivelyEnabled;

    protected override bool IsKeyboardFocusableCore() => false;

    protected override void SetFocusCore()
    {
    }

    protected override bool ShowContextMenuCore() => false;
}

/// <summary>代码 / JSON 卡复制按钮的虚节点（无真实控件，Invoke 走控件内部入口）。</summary>
internal sealed class MarkdownCopyButtonPeer(MarkdownView owner, AutomationPeer parent, MarkdownView.VirtualButton button)
    : AutomationPeer, IInvokeProvider
{
    private AutomationPeer? _parent = parent;

    protected override bool TrySetParent(AutomationPeer? parent)
    {
        _parent = parent;
        return true;
    }

    protected override void BringIntoViewCore()
    {
        // 按钮是绘制出来的命中区，没有独立可视对象；随控件整体进入视口即可。
    }

    protected override string? GetAcceleratorKeyCore() => null;

    protected override string? GetAccessKeyCore() => null;

    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Button;

    protected override string? GetAutomationIdCore() => "md-copy-" + button.Index;

    protected override Rect GetBoundingRectangleCore() => owner.ButtonRect(button.Index);

    protected override IReadOnlyList<AutomationPeer> GetOrCreateChildrenCore() => [];

    protected override string GetClassNameCore() => "MarkdownCopyButton";

    protected override AutomationPeer? GetLabeledByCore() => null;

    protected override string GetNameCore() => button.Name;

    protected override AutomationPeer? GetParentCore() => _parent;

    protected override bool HasKeyboardFocusCore() => owner.IsFocused;

    protected override bool IsContentElementCore() => false;

    protected override bool IsControlElementCore() => true;

    protected override bool IsEnabledCore() => owner.IsEffectivelyEnabled;

    protected override bool IsKeyboardFocusableCore() => true;

    protected override void SetFocusCore() => owner.FocusVirtualButton(button.Index);

    protected override bool ShowContextMenuCore() => false;

    public void Invoke() => owner.SelectVirtualButton(button.Index);
}
