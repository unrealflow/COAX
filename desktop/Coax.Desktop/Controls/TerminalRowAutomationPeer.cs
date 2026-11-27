using Avalonia.Automation;
using Avalonia.Automation.Peers;

namespace Coax.Desktop.Controls;

/// <summary>
/// 单行终端正文的可访问节点（R9）：屏幕阅读器按行读，而不是只能从整块 Document 取文本。
/// </summary>
internal sealed class TerminalRowAutomationPeer(TerminalRowView owner) : ControlAutomationPeer(owner)
{
    protected override string GetClassNameCore() => "TerminalRow";

    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Text;

    protected override string GetNameCore() => owner.AutomationText;
}
