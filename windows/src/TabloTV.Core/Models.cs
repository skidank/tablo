using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace TabloTV.Core;

// Properties marked `required` mirror the Swift models' non-optional fields:
// System.Text.Json throws when one is missing, and Lossy<T> turns that throw
// into a dropped item — exactly what Codable did.

public sealed class ServerInfo
{
    public sealed class ModelInfo
    {
        public int? Tuners { get; init; }
        public string? Name { get; init; }
    }

    public required string ServerId { get; init; }
    public required string Name { get; init; }
    public required string Version { get; init; }
    public string? LocalAddress { get; init; }
    public ModelInfo? Model { get; init; }

    /// <summary>
    /// Model name ("Tablo DUAL 128 GB") falling back to the device's own name.
    /// A XAML FallbackValue can't express this: it covers a missing binding path
    /// but not a resolved null, so <c>model.name: null</c> would render blank.
    /// </summary>
    [JsonIgnore]
    public string DisplayName => Model?.Name ?? Name;
}

/// <summary>
/// One entry from <c>GET /server/harddrives</c>. Always a list: a legacy Tablo
/// can pair its internal flash with attached USB/SATA storage. Sizes are bytes.
/// Only the fields the UI reads are decoded — an unread field arriving in an
/// unexpected shape would drop the whole (usually only) drive via Lossy,
/// silently hiding the gauge.
/// </summary>
public sealed class HardDrive
{
    public bool? Connected { get; init; }
    public long? Size { get; init; }
    public long? Free { get; init; }
}

public sealed class ChannelInfo
{
    public string? CallSign { get; init; }
    public string? Name { get; init; }
    public required int Major { get; init; }
    public required int Minor { get; init; }
    public string? Network { get; init; }
    public string? Resolution { get; init; }

    [JsonIgnore]
    public string DisplayNumber => $"{Major}.{Minor}";

    [JsonIgnore]
    public string DisplayName => CallSign ?? Name ?? DisplayNumber;
}

public sealed class GuideChannel
{
    public required int ObjectId { get; init; }
    public required string Path { get; init; }
    public required ChannelInfo Channel { get; init; }
}

public sealed class SnapshotImage
{
    public required int ImageId { get; init; }
}

public sealed class AiringDetails
{
    public sealed class ChannelRef
    {
        public int? ObjectId { get; init; }
        public string? Path { get; init; }
        public ChannelInfo? Channel { get; init; }
    }

    public string? Datetime { get; init; }
    public int? Duration { get; init; }
    public string? ShowTitle { get; init; }
    public ChannelRef? Channel { get; init; }
}

public sealed class VideoDetails
{
    public string? State { get; init; }
    public int? Duration { get; init; }
    public long? Size { get; init; }
    public int? Width { get; init; }
    public int? Height { get; init; }
}

public sealed class RecordingUserInfo
{
    public int? Position { get; init; }
    public bool? Watched { get; init; }
    public bool? Protected { get; init; }
}

public sealed class EpisodeInfo
{
    public string? Title { get; init; }
    public string? Description { get; init; }
    public int? Number { get; init; }
    public int? SeasonNumber { get; init; }
    public string? OrigAirDate { get; init; }
}

/// <summary>Sports recordings carry an <c>event</c> object instead of <c>episode</c>.</summary>
public sealed class EventInfo
{
    public string? Title { get; init; }
    public string? Description { get; init; }
}

/// <summary>Movie recordings carry <c>movie_airing</c> instead of <c>episode</c>.</summary>
public sealed class MovieAiring
{
    public int? ReleaseYear { get; init; }
    public string? FilmRating { get; init; }
}

public sealed class RecordingEpisode
{
    public required int ObjectId { get; init; }
    public required string Path { get; init; }
    public SnapshotImage? SnapshotImage { get; init; }
    public AiringDetails? AiringDetails { get; init; }
    public VideoDetails? VideoDetails { get; init; }
    public RecordingUserInfo? UserInfo { get; init; }
    public EpisodeInfo? Episode { get; init; }
    public EventInfo? Event { get; init; }
    public MovieAiring? MovieAiring { get; init; }

    [JsonIgnore]
    public string ShowTitle => AiringDetails?.ShowTitle ?? Event?.Title ?? "Untitled";

    [JsonIgnore]
    public string? EpisodeLabel
    {
        get
        {
            if (Episode is { } episode)
            {
                var parts = new List<string>(2);
                if (episode.SeasonNumber is { } season && episode.Number is { } number
                    && (season > 0 || number > 0))
                {
                    parts.Add($"S{season:00}E{number:00}");
                }
                if (!string.IsNullOrEmpty(episode.Title))
                {
                    parts.Add(episode.Title);
                }
                return parts.Count == 0 ? null : string.Join(" · ", parts);
            }
            if (Event?.Title is { Length: > 0 } eventTitle)
            {
                return eventTitle;
            }
            if (MovieAiring?.ReleaseYear is { } year)
            {
                return $"({year})";
            }
            return null;
        }
    }

    [JsonIgnore]
    public string? Summary => Episode?.Description ?? Event?.Description;

    [JsonIgnore]
    public DateTimeOffset? AirDate => TabloDates.Parse(AiringDetails?.Datetime);

    /// <summary>Title as shown in the player window and download filenames.</summary>
    [JsonIgnore]
    public string DisplayTitle =>
        EpisodeLabel is { } label ? $"{ShowTitle} – {label}" : ShowTitle;
}

// MARK: - Guide

public sealed class ScheduleInfo
{
    public string? State { get; init; }
}

public sealed class ShowRef
{
    public string? Title { get; init; }
    public string? Path { get; init; }
}

/// <summary>
/// One airing as returned by
/// <c>/views/livetv/channels/{id}?start=...&amp;duration=...</c> (the same
/// endpoint the official Kodi addon's grid uses).
/// </summary>
public sealed class GuideAiring : INotifyPropertyChanged
{
    public required string Path { get; init; }
    public string? Title { get; init; }
    public int? SeasonNumber { get; init; }
    public int? EpisodeNumber { get; init; }
    public string[]? Qualifiers { get; init; }
    public ShowRef? Series { get; init; }
    public ShowRef? Movie { get; init; }
    public ShowRef? Sport { get; init; }
    /// <summary>Present on full /batch objects (used by the Scheduled list).</summary>
    public EpisodeInfo? Episode { get; set; }

    // Settable: sports events arrive from the live-tv view without
    // airing_details; these get merged in from the full /batch object.
    private AiringDetails? _airingDetails;
    public AiringDetails? AiringDetails
    {
        get => _airingDetails;
        set
        {
            _airingDetails = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(Start));
            OnPropertyChanged(nameof(End));
            OnPropertyChanged(nameof(ShowTitle));
        }
    }

    private EventInfo? _event;
    public EventInfo? Event
    {
        get => _event;
        set
        {
            _event = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ShowTitle));
            OnPropertyChanged(nameof(EpisodeTitle));
        }
    }

    // Toggled live by the UI (record / cancel), so the guide dot and the
    // popover's button both have to track it.
    private ScheduleInfo? _schedule;
    public ScheduleInfo? Schedule
    {
        get => _schedule;
        set
        {
            _schedule = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsScheduled));
            OnPropertyChanged(nameof(IsConflicted));
        }
    }

    [JsonIgnore]
    public string ShowTitle =>
        AiringDetails?.ShowTitle ?? Series?.Title ?? Movie?.Title ?? Sport?.Title
        ?? Event?.Title ?? "Untitled";

    [JsonIgnore]
    public string? EpisodeTitle
    {
        get
        {
            string? title = Title ?? Episode?.Title ?? Event?.Title;
            return string.IsNullOrEmpty(title) || title == ShowTitle ? null : title;
        }
    }

    /// <summary>Path of the parent show (series/sport), used for series passes.</summary>
    [JsonIgnore]
    public string? ShowPath => Series?.Path ?? Sport?.Path;

    [JsonIgnore]
    public DateTimeOffset? Start => TabloDates.Parse(AiringDetails?.Datetime);

    [JsonIgnore]
    public DateTimeOffset? End =>
        Start is { } start && AiringDetails?.Duration is { } duration
            ? start.AddSeconds(duration)
            : null;

    [JsonIgnore]
    public bool IsScheduled => Schedule?.State == "scheduled";

    /// <summary>A "conflict" airing is still scheduled — cancelling must treat it as such.</summary>
    [JsonIgnore]
    public bool IsConflicted => Schedule?.State == "conflict";

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>Full airing object fetched lazily for the detail popover.</summary>
public sealed class GuideAiringDetail
{
    public EpisodeInfo? Episode { get; init; }
    public EventInfo? Event { get; init; }

    [JsonIgnore]
    public string? Summary => Episode?.Description ?? Event?.Description;
}

/// <summary>Show object subset for series passes: rule is "all", "new", or "none".</summary>
public sealed class ShowScheduleInfo
{
    public string? ScheduleRule { get; init; }
}

public sealed class WatchSession
{
    public string? Token { get; init; }
    public string? Expires { get; init; }
    public int? Keepalive { get; init; }
    public required string PlaylistUrl { get; init; }

    [JsonIgnore]
    public Uri? PlaylistUri =>
        Uri.TryCreate(PlaylistUrl, UriKind.Absolute, out Uri? uri) ? uri : null;
}

// MARK: - Storage

public enum StorageLevel
{
    Ok,
    Low,
    Critical,
}

/// <summary>Aggregate storage across every connected drive.</summary>
public sealed class StorageSummary
{
    public required long Free { get; init; }
    public required long Size { get; init; }

    /// <summary>
    /// Headroom on the *tightest* drive, which is what the warning tracks: a
    /// nearly-full internal flash beside a roomy USB disk still stops
    /// recordings, and summing the two would hide that entirely.
    /// </summary>
    public required long TightestFree { get; init; }

    public long Used => Math.Max(0, Size - Free);

    public double UsedFraction => Size > 0 ? (double)Used / Size : 0;

    // The device stops recording and eventually wedges its streaming server as a
    // drive approaches full, so these key off absolute headroom rather than a
    // percentage — a 4 GB sliver of a 2 TB disk is just as fatal as of a 128 GB one.
    public StorageLevel Level =>
        TightestFree < 5_000_000_000L ? StorageLevel.Critical
        : TightestFree < 15_000_000_000L ? StorageLevel.Low
        : StorageLevel.Ok;

    /// <summary>Totals across every connected drive, or null until the device reports usable storage.</summary>
    public static StorageSummary? From(IReadOnlyList<HardDrive> drives)
    {
        List<HardDrive> connected = drives.Where(d => d.Connected != false).ToList();
        long size = connected.Sum(d => d.Size ?? 0);
        if (size <= 0)
        {
            return null;
        }

        long free = connected.Sum(d => d.Free ?? 0);
        List<long> frees = connected.Where(d => d.Free is not null).Select(d => d.Free!.Value).ToList();
        return new StorageSummary
        {
            Free = free,
            Size = size,
            TightestFree = frees.Count > 0 ? frees.Min() : free,
        };
    }
}
