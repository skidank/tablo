using System.Windows;
using System.Windows.Controls;
using TabloTV.Core;

namespace TabloTV.App.Views;

public partial class UpcomingView : UserControl
{
    public UpcomingView()
    {
        InitializeComponent();
        // Not Loaded: all three pages are permanent children of one Grid and tab
        // switching only toggles Visibility, and WPF raises Loaded even for a
        // Collapsed element — so Loaded fired exactly once per window lifetime
        // and a recording scheduled from the phone app never appeared until the
        // toolbar Refresh was pressed. macOS re-runs its .task on every visit.
        IsVisibleChanged += OnIsVisibleChanged;
    }

    private async void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true && DataContext is AppModel model)
        {
            await model.LoadUpcomingAsync();
        }
    }

    private async void OnCancel(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: GuideAiring airing } button || DataContext is not AppModel model)
        {
            return;
        }
        button.IsEnabled = false;
        try
        {
            await model.CancelScheduledAsync(airing);
        }
        finally
        {
            button.IsEnabled = true;
        }
    }
}
