using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Coax.Desktop.Views;

public partial class VpnPanel : UserControl
{
    public VpnPanel() => InitializeComponent();

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);
}
