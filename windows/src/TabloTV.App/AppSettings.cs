using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using TabloTV.App.Mvvm;
using TabloTV.Core;

namespace TabloTV.App;

/// <summary>
/// The Windows stand-in for the macOS app's <c>@AppStorage</c>: a small JSON
/// file under %APPDATA%\TabloTV. Writes are best-effort — a settings file that
/// can't be saved must never take the app down with it.
/// </summary>
public sealed class AppSettings : ObservableObject
{
    public const string DefaultHost = "192.168.50.27";

    private static readonly string Directory =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TabloTV");

    private static readonly string FilePath = Path.Combine(Directory, "settings.json");

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static AppSettings Current { get; private set; } = Load();

    private string _tabloHost = DefaultHost;
    private string _downloadDirectory = string.Empty;
    private double _playerVolume = 1.0;
    private bool _loaded;

    /// <summary>IP or hostname of the Tablo. The local API is on port 8885.</summary>
    public string TabloHost
    {
        get => _tabloHost;
        set
        {
            if (SetProperty(ref _tabloHost, value))
            {
                Save();
            }
        }
    }

    /// <summary>Empty means "use <see cref="ResolvedDownloadDirectory"/>'s default".</summary>
    public string DownloadDirectory
    {
        get => _downloadDirectory;
        set
        {
            if (SetProperty(ref _downloadDirectory, value))
            {
                Save();
                OnPropertyChanged(nameof(ResolvedDownloadDirectory));
            }
        }
    }

    /// <summary>0…1, mirroring the macOS app's stored player volume.</summary>
    public double PlayerVolume
    {
        get => _playerVolume;
        set
        {
            if (SetProperty(ref _playerVolume, Math.Clamp(value, 0, 1)))
            {
                Save();
            }
        }
    }

    [JsonIgnore]
    public string ResolvedDownloadDirectory
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(DownloadDirectory))
            {
                string expanded = Environment.ExpandEnvironmentVariables(DownloadDirectory);
                // Fully qualified, not merely rooted: IsPathRooted accepts the
                // drive-relative "C:Tablo", which would resolve against the
                // install directory rather than the drive root.
                if (Path.IsPathFullyQualified(expanded))
                {
                    return expanded;
                }
            }
            return TabloDownloader.DefaultDirectory;
        }
    }

    private static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                AppSettings? loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Json);
                if (loaded is not null)
                {
                    // System.Text.Json assigns JSON nulls straight through the
                    // setter regardless of nullable annotations, so a truncated
                    // or hand-edited file can leave these null. Repaired here
                    // rather than in the setter, so a user who clears the host in
                    // Settings still gets the explicit "not a valid address"
                    // error instead of silently reverting to the default.
                    loaded._tabloHost ??= DefaultHost;
                    loaded._downloadDirectory ??= string.Empty;
                    loaded._loaded = true;
                    return loaded;
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            // Corrupt or unreadable settings: start from defaults rather than
            // refusing to launch.
        }
        return new AppSettings { _loaded = true };
    }

    private Timer? _saveTimer;
    private readonly Lock _saveGate = new();

    /// <summary>
    /// Debounced: dragging the volume slider changes a setting dozens of times a
    /// second, and writing the file on each one would be pointless disk churn.
    /// </summary>
    private void Save()
    {
        // Property setters run during deserialization too; don't write the file
        // back out while we're still reading it.
        if (!_loaded)
        {
            return;
        }
        lock (_saveGate)
        {
            _saveTimer ??= new Timer(_ => WriteToDisk(), null, Timeout.Infinite, Timeout.Infinite);
            _saveTimer.Change(400, Timeout.Infinite);
        }
    }

    /// <summary>Write any pending change out now — called on app exit.</summary>
    public void Flush()
    {
        lock (_saveGate)
        {
            _saveTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        }
        WriteToDisk();
    }

    private void WriteToDisk()
    {
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            lock (_saveGate)
            {
                File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}
