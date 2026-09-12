using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;

namespace TabloTV.App.Views;

public partial class SettingsWindow : Window
{
    public SettingsWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) =>
            Controls.WindowTitleBarTheme.Apply(this, App.Current.IsDarkTheme);
        Loaded += (_, _) =>
        {
            HostBox.Text = Settings?.TabloHost ?? string.Empty;
            UpdateFolder();
        };
    }

    private AppSettings? Settings => DataContext as AppSettings;

    /// <summary>
    /// Raise the on-screen keyboard when the host field is focused by touch.
    ///
    /// <para>Windows only auto-invokes it for desktop apps in tablet mode, so on
    /// a touchscreen laptop the field focuses with no way to type into it.
    /// Launching TabTip.exe is the long-standing workaround — there is no
    /// supported API for a WPF app. Entirely best-effort: if it isn't there, or
    /// won't start, the user still has the tray keyboard button.</para>
    /// </summary>
    private void OnHostGotFocus(object sender, RoutedEventArgs e)
    {
        // IsTouchNow, not IsTouch: this runs from the promoted mouse-down, before
        // the release commits a pending mode flip.
        if (!Controls.InputModeWatcher.IsTouchNow)
        {
            return;
        }
        try
        {
            string tabTip = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles),
                @"microsoft shared\ink\TabTip.exe");
            if (File.Exists(tabTip))
            {
                Process.Start(new ProcessStartInfo(tabTip) { UseShellExecute = true });
            }
        }
        catch (Exception)
        {
        }
    }

    private void OnHostKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ApplyHost();
        }
    }

    private void OnHostLostFocus(object sender, RoutedEventArgs e) => ApplyHost();

    private void ApplyHost()
    {
        if (Settings is not { } settings)
        {
            return;
        }
        string host = HostBox.Text.Trim();
        // Writing the same value back would still fire the debounced refresh.
        if (host.Length > 0 && host != settings.TabloHost)
        {
            settings.TabloHost = host;
        }
    }

    private void OnChooseFolder(object sender, RoutedEventArgs e)
    {
        if (Settings is not { } settings)
        {
            return;
        }

        var dialog = new OpenFolderDialog
        {
            Title = "Choose a downloads folder",
            InitialDirectory = settings.ResolvedDownloadDirectory,
            Multiselect = false,
        };
        if (dialog.ShowDialog(this) == true)
        {
            settings.DownloadDirectory = dialog.FolderName;
            UpdateFolder();
        }
    }

    private void OnResetFolder(object sender, RoutedEventArgs e)
    {
        if (Settings is { } settings)
        {
            settings.DownloadDirectory = string.Empty;
            UpdateFolder();
        }
    }

    private void UpdateFolder()
    {
        if (Settings is not { } settings)
        {
            return;
        }
        FolderText.Text = settings.ResolvedDownloadDirectory;
        ResetButton.Visibility = string.IsNullOrEmpty(settings.DownloadDirectory)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
