using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace Ferry.App.Views;

public partial class DevicesView : UserControl
{
    public DevicesView() => InitializeComponent();

    void OnMoreClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button) return;
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }
}
