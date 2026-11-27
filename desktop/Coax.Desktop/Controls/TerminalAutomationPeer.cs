using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Coax.Desktop.Views;

namespace Coax.Desktop.Controls;

/// <summary>
/// 终端正文的可访问缓冲（R9）：UIA 把面板暴露成 Document，屏幕阅读器经 Value 模式读到最近
/// <see cref="LegacyTerminalPanel.AutomationLineLimit"/> 行文本；输出落定时由面板节流触发值变更通知。
/// </summary>
internal sealed class TerminalAutomationPeer(LegacyTerminalPanel owner) : ControlAutomationPeer(owner), IValueProvider
{
    public bool IsReadOnly => true;

    public string Value => owner.AutomationText();

    /// <summary>终端输出只读：屏幕阅读器不会写回。</summary>
    public void SetValue(string? value)
    {
    }

    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Document;

    protected override string GetClassNameCore() => "Terminal";

    /// <summary>
    /// 逐行子节点（R9）：把已实现的正文行各暴露成一个 Text peer，屏幕阅读器可以逐行读，
    /// 不再只能从整块 Document 里取一段文本。
    /// </summary>
    protected override IReadOnlyList<AutomationPeer>? GetChildrenCore()
    {
        var list = new List<AutomationPeer>();
        foreach (var row in owner.RealizedRows())
        {
            if (ControlAutomationPeer.CreatePeerForElement(row) is { } peer) list.Add(peer);
        }
        return list.Count > 0 ? list : base.GetChildrenCore();
    }

    internal void RaiseValueChanged(string? oldValue, string? newValue) =>
        RaisePropertyChangedEvent(ValuePatternIdentifiers.ValueProperty, oldValue, newValue);
}

