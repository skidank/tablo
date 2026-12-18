using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using TabloTV.App.Controls;
using TabloTV.App.Converters;
using TabloTV.Core;

namespace TabloTV.App.Views;

public partial class MainWindow : Window
{
    private AppModel? _model;
    private PlayerWindow? _player;
    private SettingsWindow? _settings;

    public MainWindow()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += OnLoaded;
        SourceInitialized += (_, _) => WindowTitleBarTheme.Apply(this, App.Current.IsDarkTheme);
        NavList.SelectedIndex = 0;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_model is not null)
        {
            _model.PropertyChanged -= OnModelPropertyChanged;
            _model.PlayRequested -= OnPlayRequested;
        }

        _model = DataContext as AppModel;
        if (_model is null)
        {
            return;
        }

        _model.PropertyChanged += OnModelPropertyChanged;
        _model.PlayRequested += OnPlayRequested;
        UpdateServerFooter();
        UpdateStorageFooter();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _model?.Refresh(_model.Settings.TabloHost);
        // There's no default address, so first launch goes straight to
        // Settings to ask for one.
        if (_model is not null && string.IsNullOrWhiteSpace(_model.Settings.TabloHost))
        {
            OnSettingsClick(this, e);
        }
    }

    private void OnModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(AppModel.ServerInfo):
            case nameof(AppModel.IsLoading):
                UpdateServerFooter();
                break;
            case nameof(AppModel.HardDrives):
            case nameof(AppModel.Storage):
                UpdateStorageFooter();
                break;
        }
    }

    private void UpdateServerFooter() =>
        ServerDetail.Text = _model?.ServerInfo is { } info
            ? $"{_model.Host} · fw {info.Version}"
            : string.Empty;

    private void UpdateStorageFooter()
    {
        if (_model?.Storage is not { } storage)
        {
            return;
        }

        StorageText.Text = $"{BytesConverter.Format(storage.Free)} free of {BytesConverter.Format(storage.Size)}";
        StorageWarningIcon.Visibility =
            storage.Level == StorageLevel.Ok ? Visibility.Collapsed : Visibility.Visible;

        string tooltip = $"{BytesConverter.Format(storage.Used)} used of {BytesConverter.Format(storage.Size)}.";
        if (storage.Level != StorageLevel.Ok)
        {
            tooltip += " Low space — the Tablo stops recording and can stop streaming entirely once a drive fills.";
        }
        // Verified on the device: free + usage == size exactly, so this figure is
        // raw disk headroom. Per Tablo's docs auto-delete separately reserves
        // room for upcoming recordings, which this number does not account for.
        StorageTooltip.Text = tooltip +
            " This is raw free space and doesn't account for room the Tablo reserves for upcoming recordings.";
    }

    private void OnNavSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (NavList.SelectedItem is not ListBoxItem item || item.Tag is not string tag)
        {
            return;
        }

        TitleText.Text = tag;
        GuidePage.Visibility = tag == "Guide" ? Visibility.Visible : Visibility.Collapsed;
        ScheduledPage.Visibility = tag == "Scheduled" ? Visibility.Visible : Visibility.Collapsed;
        RecordingsPage.Visibility = tag == "Recordings" ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// Handled on the root Grid — see the XAML comment for why not the Window.
    /// These lists are embedded in the shell, not standalone scrolling surfaces,
    /// so WPF's over-pan feedback just wobbles the whole window.
    /// </summary>
    private void OnManipulationBoundaryFeedback(object sender, ManipulationBoundaryFeedbackEventArgs e) =>
        e.Handled = true;

    private void OnDismissError(object sender, RoutedEventArgs e)
    {
        if (_model is not null)
        {
            _model.ErrorMessage = null;
        }
    }

    private void OnSettingsClick(object sender, RoutedEventArgs e)
    {
        if (_settings is not null)
        {
            _settings.Activate();
            return;
        }
        _settings = new SettingsWindow { Owner = this, DataContext = _model?.Settings };
        _settings.Closed += (_, _) => _settings = null;
        _settings.Show();
    }

    /// <summary>
    /// Single shared player window, retuned in place — matching the macOS app's
    /// one `Window` scene rather than spawning a window per programme.
    /// </summary>
    private void OnPlayRequested(object? sender, WatchTarget target)
    {
        if (_player is null)
        {
            _player = new PlayerWindow { DataContext = _model };
            _player.Closed += (_, _) => _player = null;
            _player.Show();
        }
        else
        {
            if (_player.WindowState == WindowState.Minimized)
            {
                _player.WindowState = WindowState.Normal;
            }
            _player.Activate();
        }
    }
}
