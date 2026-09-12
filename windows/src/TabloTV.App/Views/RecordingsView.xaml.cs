using System.Windows;
using System.Windows.Controls;
using TabloTV.App.ViewModels;

namespace TabloTV.App.Views;

public partial class RecordingsView : UserControl
{
    public RecordingsView() => InitializeComponent();

    /// <summary>Shared by the context menu item and the row's delete button.</summary>
    private async void OnDelete(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: RecordingViewModel item } || DataContext is not AppModel model)
        {
            return;
        }

        // Deleting is irreversible and frees space on the device, so it always
        // asks first — the same confirmation the macOS app shows.
        MessageBoxResult answer = MessageBox.Show(
            $"Delete \"{item.Recording.DisplayTitle}\" from the Tablo?\n\nThis cannot be undone.",
            "Delete recording",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Warning,
            MessageBoxResult.Cancel);

        if (answer == MessageBoxResult.OK)
        {
            await model.DeleteAsync(item);
        }
    }
}
