using System.Windows;
using SDM.App.ViewModels;

namespace SDM.App.Views;

public partial class IdentifyWindow : Window
{
    public IdentifyWindow() => InitializeComponent();

    /// <summary>Shows the window; returns the user's answer and whether "remember this server folder" was ticked.</summary>
    public static (SDM.Core.Media.MediaIdentity? Identity, bool Remember) Ask(Window? owner, IdentifyViewModel vm)
    {
        var window = new IdentifyWindow { DataContext = vm, Owner = owner };
        vm.Closed += ok => { window.DialogResult = ok; };
        return window.ShowDialog() == true ? (vm.Result, vm.Remember && vm.CanRemember) : (null, false);
    }
}
