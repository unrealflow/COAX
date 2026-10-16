using Avalonia.Controls;

namespace Coax.Desktop.Views;

/// <summary>自动化面板（view 侧无逻辑，全部绑定 <c>AutomationPanelViewModel</c>）。</summary>
public partial class AutomationPanel : UserControl
{
    public AutomationPanel()
    {
        InitializeComponent();
    }
}
