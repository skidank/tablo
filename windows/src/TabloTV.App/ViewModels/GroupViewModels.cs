using TabloTV.Core;

namespace TabloTV.App.ViewModels;

/// <summary>Recordings for one show, newest first (the list's section).</summary>
public sealed class RecordingGroupViewModel
{
    public required string Show { get; init; }
    public required IReadOnlyList<RecordingViewModel> Episodes { get; init; }
}

/// <summary>One day's worth of scheduled airings.</summary>
public sealed class UpcomingDayViewModel
{
    public required string Day { get; init; }
    public required IReadOnlyList<UpcomingItemViewModel> Airings { get; init; }
}

/// <summary>One scheduled airing, with the bits the row displays precomputed.</summary>
public sealed class UpcomingItemViewModel
{
    public required GuideAiring Airing { get; init; }

    public string Time => Airing.Start is { } start
        ? start.ToLocalTime().ToString("h:mm tt")
        : string.Empty;

    public string Duration => Airing.AiringDetails?.Duration is { } seconds
        ? $"{seconds / 60} min"
        : string.Empty;

    public string ShowTitle => Airing.ShowTitle;

    public string? EpisodeTitle => Airing.EpisodeTitle;

    public bool HasEpisodeTitle => !string.IsNullOrEmpty(Airing.EpisodeTitle);

    public string Channel => Airing.AiringDetails?.Channel?.Channel is { } channel
        ? $"{channel.DisplayNumber} {channel.DisplayName}"
        : string.Empty;

    public bool HasChannel => Airing.AiringDetails?.Channel?.Channel is not null;

    public bool IsConflicted => Airing.IsConflicted;
}
