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
        foreach (var button in _owner.VirtualButtons)
            list.Add(new MarkdownCopyButtonPeer(_owner, this, button));
        return list.Count > 0 ? list : base.GetOrCreateChildrenCore();
    }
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
