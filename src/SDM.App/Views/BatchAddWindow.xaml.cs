using System.Windows;
using System.Windows.Controls;
using SDM.App.ViewModels;

namespace SDM.App.Views;

public partial class BatchAddWindow : Window
{
    public BatchAddWindow() => InitializeComponent();

    private BatchAddViewModel? Vm => DataContext as BatchAddViewModel;

    private void OnStart(object sender, RoutedEventArgs e) => Finish(scheduled: false, paused: false);

    private void OnQueue(object sender, RoutedEventArgs e) => Finish(scheduled: false, paused: true);

    private void OnSchedule(object sender, RoutedEventArgs e) => Finish(scheduled: true, paused: false);

    /// <summary>Right-click "Set series…" on a row.</summary>
    private void OnIdentifyItem(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: BatchItemViewModel item }) Vm?.IdentifyItem(item);
    }

    /// <summary>Right-click "Move to group ▸ group": the row takes that group's series / movie.</summary>
    private void OnMoveToGroup(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: BatchGroupViewModel group } menuItem
            && ItemsControl.ItemsControlFromItemContainer(menuItem) is MenuItem { DataContext: BatchItemViewModel item })
            Vm?.MoveToGroup(item, group);
    }

    private void Finish(bool scheduled, bool paused)
    {
        if (Vm is not { } vm) return;
        vm.Scheduled = scheduled;
        vm.AddPaused = paused;
        DialogResult = true;
    }
}
