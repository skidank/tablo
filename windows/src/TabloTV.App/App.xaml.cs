using System.Windows;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using Microsoft.Win32;
using TabloTV.App.Controls;
using TabloTV.App.Views;

namespace TabloTV.App;

public partial class App : Application
{
    private AppModel? _model;
    private LibVLC? _libVlc;
    private ResourceDictionary? _palette;

    /// <summary>
    /// One LibVLC instance for the whole process. Creating one per playback
    /// would re-scan the 600-odd plugin DLLs on every channel change.
    /// </summary>
    public LibVLC LibVlc
    {
        get
        {
            if (_libVlc is null)
            {
                // Fully qualified: the sibling TabloTV.Core namespace would
                // otherwise shadow LibVLCSharp's Core class from in here.
                LibVLCSharp.Shared.Core.Initialize();
                _libVlc = new LibVLC(
                    // No VLC-drawn chrome: the app draws its own controls bar.
                    "--no-video-title-show",
                    "--no-osd",
                    // The proxy's read-ahead ring is the real jitter insurance;
                    // a big cache here would only delay the first frame, which
                    // at the live edge can only fill at 1×.
                    "--network-caching=3000",
                    // OTA broadcasts carry embedded CEA-608 captions; surface
                    // them as selectable tracks rather than burning them in.
                    "--sub-autodetect-file");
            }
            return _libVlc;
        }
    }

    public static new App Current => (App)Application.Current;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        ApplyPalette(IsSystemDarkTheme());
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;

        // Hit targets follow the input device; see InputModeWatcher.
        InputModeWatcher.Changed += ApplyInputMetrics;
        InputModeWatcher.Start();
        ApplyInputMetrics();

        // A crash in a background continuation should explain itself rather
        // than vanishing the window with no trace.
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        _model = new AppModel(AppSettings.Current);
        var window = new MainWindow { DataContext = _model };
        MainWindow = window;
        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        InputModeWatcher.Changed -= ApplyInputMetrics;
        _model?.Shutdown();
        // Settings saves are debounced; make sure the last one lands.
        AppSettings.Current.Flush();
        _libVlc?.Dispose();
        base.OnExit(e);
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category != UserPreferenceCategory.General)
        {
            return;
        }
        // Fires on a system thread.
        Dispatcher.BeginInvoke(() => ApplyPalette(IsSystemDarkTheme()));
    }

    /// <summary>
    /// Publish the metric set matching the current input device. Consumers use
    /// DynamicResource, so these re-flow live when the user puts the mouse down
    /// and reaches for the screen (or vice versa).
    ///
    /// <para>Touch numbers target Windows' ~40px minimum; mouse numbers are the
    /// original, denser values.</para>
    /// </summary>
    private void ApplyInputMetrics()
    {
        bool touch = InputModeWatcher.IsTouch;

        Resources["PlayerButtonPadding"] = new Thickness(touch ? 12 : 7);
        Resources["PlayerIconSize"] = touch ? 19.0 : 15.0;
        Resources["PlayerPathIconSize"] = touch ? 21.0 : 17.0;
        Resources["VolumeSliderWidth"] = touch ? 104.0 : 66.0;
        // Icon-only buttons (toolbar, guide chevrons, row delete/download/cancel)
        // are the app's smallest targets; 13px around a 14px glyph is ~40px.
        Resources["IconButtonPadding"] = new Thickness(touch ? 13 : 6);
        Resources["SidebarItemPadding"] = new Thickness(touch ? 14 : 10, touch ? 13 : 8, touch ? 14 : 10, touch ? 13 : 8);
        Resources["GuideRowHeight"] = touch ? 54.0 : 44.0;
        // A 12px sliver is untappable; at 44 a short programme is still reachable.
        Resources["GuideMinCellWidth"] = touch ? 44.0 : 12.0;
        Resources["RowButtonPadding"] = new Thickness(touch ? 18 : 14, touch ? 10 : 6, touch ? 18 : 14, touch ? 10 : 6);
    }

    /// <summary>Whether the app is currently rendering its dark palette.</summary>
    public bool IsDarkTheme { get; private set; }

    private void ApplyPalette(bool dark)
    {
        IsDarkTheme = dark;

        var palette = new ResourceDictionary
        {
            Source = new Uri(
                dark ? "Theme/Palette.Dark.xaml" : "Theme/Palette.Light.xaml",
                UriKind.Relative),
        };

        if (_palette is not null)
        {
            Resources.MergedDictionaries.Remove(_palette);
        }
        Resources.MergedDictionaries.Add(palette);
        _palette = palette;

        // Title bars are native and don't follow the palette on their own.
        foreach (Window window in Windows)
        {
            WindowTitleBarTheme.Apply(window, dark);
        }
    }

    private static bool IsSystemDarkTheme()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int value && value == 0;
        }
        catch (Exception)
        {
            return false; // Locked-down registry: light is the safer default.
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(
            $"{e.Exception.Message}\n\n{e.Exception.GetType().Name}",
            "TabloTV hit an unexpected error",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }
}
