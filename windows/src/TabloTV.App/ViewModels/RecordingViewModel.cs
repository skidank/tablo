using TabloTV.App.Mvvm;
using TabloTV.Core;

namespace TabloTV.App.ViewModels;

/// <summary>
/// One recording row, plus whatever the download queue is currently doing to it.
/// </summary>
public sealed class RecordingViewModel : ObservableObject
{
    private readonly AppModel _model;

    public RecordingViewModel(RecordingEpisode recording, AppModel model)
    {
        Recording = recording;
        _model = model;

        PlayCommand = new RelayCommand(Play);
        DownloadCommand = new RelayCommand(() => _model.Download(this));
        CancelDownloadCommand = new RelayCommand(() => _model.CancelDownload(this));
        RetryDownloadCommand = new RelayCommand(() =>
        {
            SetDownload(null);
            _model.Download(this);
        });
    }

    public RecordingEpisode Recording { get; }

    public string Path => Recording.Path;

    public string Headline => Recording.EpisodeLabel ?? Recording.ShowTitle;

    public string? Summary => Recording.Summary;

    public bool HasSummary => !string.IsNullOrEmpty(Recording.Summary);

    public bool IsRecordingNow => Recording.VideoDetails?.State == "recording";

    public bool IsFinished => Recording.VideoDetails?.State == "finished";

    public bool IsWatched => Recording.UserInfo?.Watched == true;

    public Uri? ThumbnailUri => Recording.SnapshotImage is { } image
        ? _model.Client.ImageUri(image.ImageId)
        : null;

    /// <summary>Air date, duration and channel, joined the way the macOS row shows them.</summary>
    public string MetaLine
    {
        get
        {
            var parts = new List<string>(3);
            if (Recording.AirDate is { } date)
            {
                parts.Add(date.ToLocalTime().ToString("MMM d, yyyy h:mm tt"));
            }
            if (Recording.VideoDetails?.Duration is { } duration)
            {
                parts.Add($"{duration / 60} min");
            }
            if (Recording.AiringDetails?.Channel?.Channel is { } channel)
            {
                parts.Add($"{channel.DisplayNumber} {channel.DisplayName}");
            }
            return string.Join("  ·  ", parts);
        }
    }

    // MARK: - Download state

    private DownloadPhase? _phase;
    private double _progress;
    private string? _message;

    public DownloadPhase? Phase => _phase;

    public double Progress => _progress;

    public string? Message => _message;

    public bool IsQueued => _phase == DownloadPhase.Queued;

    public bool IsDownloading => _phase == DownloadPhase.Downloading;

    public bool IsRemuxing => _phase == DownloadPhase.Remuxing;

    public bool IsFailedDownload => _phase == DownloadPhase.Failed;

    /// <summary>Cancellable while queued or transferring, but not mid-remux (a brief local step).</summary>
    public bool CanCancelDownload => _phase is DownloadPhase.Queued or DownloadPhase.Downloading;

    /// <summary>The download button only appears for a finished recording with nothing in flight.</summary>
    public bool CanStartDownload => _phase is null && IsFinished;

    public string ProgressText => $"{(int)(_progress * 100)}%";

    public void SetDownload(DownloadPhase? phase, double progress = 0, string? message = null)
    {
        _phase = phase;
        _progress = progress;
        _message = message;
        OnPropertyChanged(
            nameof(Phase), nameof(Progress), nameof(Message),
            nameof(IsQueued), nameof(IsDownloading), nameof(IsRemuxing), nameof(IsFailedDownload),
            nameof(CanCancelDownload), nameof(CanStartDownload), nameof(ProgressText));
    }

    public void SetProgress(double progress)
    {
        _progress = progress;
        OnPropertyChanged(nameof(Progress), nameof(ProgressText));
    }

    public RelayCommand PlayCommand { get; }
    public RelayCommand DownloadCommand { get; }
    public RelayCommand CancelDownloadCommand { get; }
    public RelayCommand RetryDownloadCommand { get; }

    private void Play() => _model.Play(new WatchTarget(
        Recording.Path,
        Recording.DisplayTitle,
        ResumePosition: _model.ResumePosition(Recording)));
}
