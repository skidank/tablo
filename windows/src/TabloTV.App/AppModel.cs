using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using TabloTV.App.Mvvm;
using TabloTV.App.ViewModels;
using TabloTV.Core;

namespace TabloTV.App;

/// <summary>
/// All published app state. Port of the macOS app's single
/// <c>@MainActor ObservableObject</c>: every member here is touched only from
/// the WPF dispatcher thread, and every await resumes back onto it.
/// </summary>
public sealed class AppModel : ObservableObject
{
    public const int GuideWindowSeconds = 24 * 3600;

    /// <summary>Channels loaded at a time, to avoid hammering the device.</summary>
    private const int GuideConcurrency = 6;

    private readonly AppSettings _settings;

    public AppModel(AppSettings settings)
    {
        _settings = settings;
        // Seeded from the persisted setting so early callers (e.g. the Guide,
        // which loads at launch) don't race the first refresh for a valid host.
        Host = settings.TabloHost;
        settings.PropertyChanged += OnSettingsChanged;

        RefreshCommand = new RelayCommand(
            () =>
            {
                Refresh(_settings.TabloHost);
                LoadGuide(force: true);
            },
            () => !IsLoading);
        RetryUpcomingCommand = new AsyncRelayCommand(LoadUpcomingAsync);
        LoadGuideCommand = new RelayCommand(() => LoadGuide());
    }

    public AppSettings Settings => _settings;

    /// <summary>Stateless — one per call site, built from the current host.</summary>
    public TabloClient Client => new(Host);

    public string Host { get; private set; }

    // MARK: - Published state

    private ServerInfo? _serverInfo;
    public ServerInfo? ServerInfo
    {
        get => _serverInfo;
        private set => SetProperty(ref _serverInfo, value);
    }

    private IReadOnlyList<HardDrive> _hardDrives = [];
    public IReadOnlyList<HardDrive> HardDrives
    {
        get => _hardDrives;
        private set
        {
            _hardDrives = value;
            OnPropertyChanged(nameof(HardDrives), nameof(Storage), nameof(HasStorage));
        }
    }

    public StorageSummary? Storage => StorageSummary.From(_hardDrives);

    public bool HasStorage => Storage is not null;

    public ObservableCollection<GuideChannel> Channels { get; } = [];

    public ObservableCollection<GuideRowViewModel> GuideRows { get; } = [];

    public ObservableCollection<RecordingGroupViewModel> RecordingGroups { get; } = [];

    public ObservableCollection<UpcomingDayViewModel> UpcomingDays { get; } = [];

    private bool _isLoading;
    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (SetProperty(ref _isLoading, value))
            {
                OnPropertyChanged(nameof(IsDisconnected), nameof(ShowRecordingsEmptyState));
                RefreshCommand.RaiseCanExecuteChanged();
            }
        }
    }

    /// <summary>Footer shows "Not connected" only once a load has actually finished.</summary>
    public bool IsDisconnected => _serverInfo is null && !_isLoading;

    private string? _errorMessage;
    public string? ErrorMessage
    {
        get => _errorMessage;
        set => SetProperty(ref _errorMessage, value);
    }

    private WatchTarget? _nowPlaying;
    public WatchTarget? NowPlaying
    {
        get => _nowPlaying;
        set => SetProperty(ref _nowPlaying, value);
    }

    private DateTimeOffset? _guideStart;
    public DateTimeOffset? GuideStart
    {
        get => _guideStart;
        private set => SetProperty(ref _guideStart, value);
    }

    private bool _isGuideLoading;
    public bool IsGuideLoading
    {
        get => _isGuideLoading;
        private set => SetProperty(ref _isGuideLoading, value);
    }

    private bool _isUpcomingLoading;
    public bool IsUpcomingLoading
    {
        get => _isUpcomingLoading;
        private set
        {
            if (SetProperty(ref _isUpcomingLoading, value))
            {
                // ShowUpcomingError is loading-dependent, so it must be notified
                // here too — otherwise a failed *retry* never brings the panel
                // back, because re-assigning the same message raises nothing.
                OnPropertyChanged(nameof(ShowUpcomingEmptyState), nameof(ShowUpcomingError));
            }
        }
    }

    /// <summary>
    /// Shown inline in the Scheduled view, never as a modal alert — this load
    /// runs in the background (e.g. while downloads keep the device busy).
    /// </summary>
    private string? _upcomingError;
    public string? UpcomingError
    {
        get => _upcomingError;
        private set
        {
            if (SetProperty(ref _upcomingError, value))
            {
                OnPropertyChanged(nameof(ShowUpcomingError), nameof(ShowUpcomingEmptyState));
            }
        }
    }

    /// <summary>
    /// Only when there's nothing to show underneath it. The error panel has no
    /// background, so on a failed *re*load it would otherwise render straight
    /// over a perfectly good list of scheduled recordings.
    /// </summary>
    public bool ShowUpcomingError =>
        _upcomingError is not null && UpcomingDays.Count == 0 && !_isUpcomingLoading;

    public bool ShowUpcomingEmptyState =>
        UpcomingDays.Count == 0 && !_isUpcomingLoading && _upcomingError is null;

    public bool ShowRecordingsEmptyState => RecordingGroups.Count == 0 && !_isLoading;

    public RelayCommand RefreshCommand { get; }
    public RelayCommand LoadGuideCommand { get; }
    public AsyncRelayCommand RetryUpcomingCommand { get; }

    /// <summary>Raised when something asks to tune; the shell opens/raises the player window.</summary>
    public event EventHandler<WatchTarget>? PlayRequested;

    public void Play(WatchTarget target)
    {
        // WatchTarget is a record, so replaying the same programme would be an
        // equal value and SetProperty would raise nothing — leaving the player
        // sitting on a finished stream. Force the change through.
        if (NowPlaying == target)
        {
            NowPlaying = null;
        }
        NowPlaying = target;
        PlayRequested?.Invoke(this, target);
    }

    // MARK: - Refresh

    private Task? _refreshTask;
    private CancellationTokenSource? _refreshCts;

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppSettings.TabloHost))
        {
            Refresh(_settings.TabloHost, debounce: true);
        }
    }

    /// <summary>
    /// Cancels any in-flight refresh so a stale (old-host or slow) load can never
    /// overwrite newer data. <paramref name="debounce"/> is used while the user types.
    /// </summary>
    public void Refresh(string host, bool debounce = false)
    {
        _refreshCts?.Cancel();
        var cts = new CancellationTokenSource();
        _refreshCts = cts;
        _refreshTask = RunRefreshAsync(host, debounce, cts.Token);
    }

    private async Task RunRefreshAsync(string host, bool debounce, CancellationToken ct)
    {
        try
        {
            if (debounce)
            {
                await Task.Delay(600, ct);
            }
            await PerformRefreshAsync(host, ct);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task PerformRefreshAsync(string host, CancellationToken ct)
    {
        bool hostChanged = host != Host;
        Host = host;
        if (hostChanged)
        {
            // The guide still holds the previous device's data; drop it and
            // reload for the new host (waits on this refresh's channels).
            foreach (GuideRowViewModel row in GuideRows)
            {
                row.Airings = [];
            }
            GuideRows.Clear();
            Channels.Clear();
            GuideStart = null;
            // Likewise the footer's storage reading, which belongs to the old
            // device and must not linger if the new host fails to load.
            HardDrives = [];
            LoadGuide(force: true);
        }

        ErrorMessage = null;
        // No address yet (first launch): nothing to load, and not an error —
        // MainWindow opens Settings so the user can enter one.
        if (string.IsNullOrWhiteSpace(host))
        {
            ServerInfo = null;
            Channels.Clear();
            SetRecordings([]);
            IsLoading = false;
            OnPropertyChanged(nameof(IsDisconnected));
            return;
        }

        IsLoading = true;
        try
        {
            var client = new TabloClient(host);
            Task<ServerInfo> info = client.ServerInfoAsync(ct);
            Task<List<GuideChannel>> channels = client.ChannelsAsync(ct);
            Task<List<RecordingEpisode>> recordings = client.RecordingsAsync(ct);
            await Task.WhenAll(info, channels, recordings);
            ct.ThrowIfCancellationRequested();

            ServerInfo = await info;
            OnPropertyChanged(nameof(IsDisconnected));
            SetChannels(await channels);
            SetRecordings(await recordings);
            _localPositions.Clear();

            _ = LoadUpcomingAsync();
            LoadStorage();
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception e)
        {
            if (ct.IsCancellationRequested)
            {
                return;
            }
            ErrorMessage = e.Message;
        }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                IsLoading = false;
            }
        }
    }

    private void SetChannels(List<GuideChannel> channels)
    {
        Channels.Clear();
        foreach (GuideChannel channel in channels)
        {
            Channels.Add(channel);
        }

        // Rebuild rows, carrying over airings for channels that still exist so a
        // refresh doesn't blank a populated grid.
        Dictionary<int, IReadOnlyList<GuideAiring>> existing =
            GuideRows.ToDictionary(r => r.Channel.ObjectId, r => r.Airings);

        GuideRows.Clear();
        foreach (GuideChannel channel in channels)
        {
            var row = new GuideRowViewModel(channel, this);
            if (existing.TryGetValue(channel.ObjectId, out IReadOnlyList<GuideAiring>? airings))
            {
                row.Airings = airings;
            }
            GuideRows.Add(row);
        }
    }

    private readonly Dictionary<string, RecordingViewModel> _recordingsByPath = new(StringComparer.Ordinal);

    /// <summary>
    /// Recordings in the device's newest-first order. Kept alongside the
    /// by-path lookup because grouping depends on that order — a Dictionary's
    /// enumeration order is not a contract, and rebuilding from it would
    /// scramble episodes within a show after a delete.
    /// </summary>
    private List<RecordingViewModel> _recordingItems = [];

    private void SetRecordings(List<RecordingEpisode> recordings)
    {
        // Preserve in-flight download state across a refresh: the queue is keyed
        // by path and a reload must not orphan a transfer already running.
        var previous = new Dictionary<string, RecordingViewModel>(_recordingsByPath, StringComparer.Ordinal);
        _recordingsByPath.Clear();

        var items = new List<RecordingViewModel>(recordings.Count);
        foreach (RecordingEpisode recording in recordings)
        {
            RecordingViewModel item = previous.TryGetValue(recording.Path, out RecordingViewModel? existing)
                                      && existing.Phase is not null
                ? existing
                : new RecordingViewModel(recording, this);
            _recordingsByPath[recording.Path] = item;
            items.Add(item);
        }

        _recordingItems = items;
        RebuildRecordingGroups();
    }

    /// <summary>Recordings grouped by show, groups ordered by most recent recording.</summary>
    private void RebuildRecordingGroups()
    {
        RecordingGroups.Clear();
        IEnumerable<RecordingGroupViewModel> groups = _recordingItems
            .GroupBy(i => i.Recording.ShowTitle, StringComparer.Ordinal)
            .Select(g => new RecordingGroupViewModel { Show = g.Key, Episodes = g.ToList() })
            .OrderByDescending(
                g => g.Episodes.FirstOrDefault()?.Recording.AiringDetails?.Datetime ?? string.Empty,
                StringComparer.Ordinal);

        foreach (RecordingGroupViewModel group in groups)
        {
            RecordingGroups.Add(group);
        }
        OnPropertyChanged(nameof(ShowRecordingsEmptyState));
    }

    // MARK: - Guide

    /// <summary>
    /// Bumped on every load; in-flight loads from an older generation (e.g. for a
    /// previous host) discard their writes.
    /// </summary>
    private int _guideGeneration;

    /// <summary>
    /// Loads 24h of guide data for every channel, a few channels at a time.
    /// Runs in a model-owned task so a view disappearing can't cancel it
    /// mid-load. <paramref name="force"/> supersedes an in-flight load (used when
    /// the host changes).
    /// </summary>
    public void LoadGuide(bool force = false)
    {
        if (IsGuideLoading && !force)
        {
            return;
        }
        _guideGeneration++;
        int generation = _guideGeneration;
        IsGuideLoading = true;
        _ = RunGuideLoadAsync(generation);
    }

    private async Task RunGuideLoadAsync(int generation)
    {
        try
        {
            await PerformGuideLoadAsync(generation);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (generation == _guideGeneration)
            {
                IsGuideLoading = false;
            }
        }
    }

    private async Task PerformGuideLoadAsync(int generation)
    {
        TabloClient client = Client;
        DateTimeOffset start = FloorToHalfHour(DateTimeOffset.Now);
        GuideStart = start;

        // Wait for any in-flight refresh so we load against the channel list it's
        // about to publish (e.g. after a rescan) rather than a stale snapshot —
        // and to avoid duplicating its requests at launch.
        if (_refreshTask is { } refresh)
        {
            try
            {
                await refresh;
            }
            catch (Exception)
            {
                // The refresh reports its own errors.
            }
            if (generation != _guideGeneration)
            {
                return;
            }
        }

        if (GuideRows.Count == 0)
        {
            List<GuideChannel> channels;
            try
            {
                channels = await client.ChannelsAsync();
            }
            catch (Exception)
            {
                channels = [];
            }
            if (generation != _guideGeneration)
            {
                return;
            }
            if (GuideRows.Count == 0 && channels.Count > 0)
            {
                SetChannels(channels);
            }
        }

        List<GuideRowViewModel> rows = [.. GuideRows];
        bool loadedAny = false;

        // Publish each channel's cells the moment they land so the grid fills in
        // progressively rather than snapping in all at once at the end.
        for (int index = 0; index < rows.Count; index += GuideConcurrency)
        {
            List<GuideRowViewModel> slice = rows.Skip(index).Take(GuideConcurrency).ToList();
            await Task.WhenAll(slice.Select(async row =>
            {
                List<GuideAiring>? airings;
                try
                {
                    airings = await client.GuideAiringsAsync(row.Channel.ObjectId, start, GuideWindowSeconds);
                }
                catch (Exception)
                {
                    airings = null;
                }
                if (generation != _guideGeneration || airings is null)
                {
                    return;
                }
                row.Airings = airings;
                loadedAny = true;
            }));

            if (generation != _guideGeneration)
            {
                return;
            }
        }

        if (!loadedAny && rows.Count > 0)
        {
            ErrorMessage = "Couldn't load guide data from the Tablo.";
        }
    }

    public static DateTimeOffset FloorToHalfHour(DateTimeOffset value) =>
        DateTimeOffset.FromUnixTimeSeconds(value.ToUnixTimeSeconds() / 1800 * 1800).ToLocalTime();

    // MARK: - Scheduling

    public async Task ToggleScheduleAsync(GuideAiring airing)
    {
        // A conflicted airing is still scheduled — toggling it must cancel.
        bool on = !(airing.IsScheduled || airing.IsConflicted);
        try
        {
            ScheduleInfo? newSchedule = await Client.SetScheduledAsync(on, airing.Path);
            airing.Schedule = newSchedule ?? new ScheduleInfo { State = on ? "scheduled" : "none" };

            if (on)
            {
                await LoadUpcomingAsync();
            }
            else
            {
                // Kill any in-flight load so it can't resurrect this airing.
                _upcomingCts?.Cancel();
                RemoveUpcoming(airing.Path);
            }
        }
        catch (Exception e)
        {
            ErrorMessage = e.Message;
        }
    }

    /// <summary>Cancel from the Scheduled list; also clears the dot in the guide.</summary>
    public async Task CancelScheduledAsync(GuideAiring airing)
    {
        try
        {
            await Client.SetScheduledAsync(false, airing.Path);
            // Kill any in-flight load so it can't resurrect this airing.
            _upcomingCts?.Cancel();
            RemoveUpcoming(airing.Path);

            // The grid holds a different GuideAiring instance for the same
            // airing; clear its dot too.
            foreach (GuideRowViewModel row in GuideRows)
            {
                foreach (GuideAiring candidate in row.Airings)
                {
                    if (candidate.Path == airing.Path)
                    {
                        candidate.Schedule = new ScheduleInfo { State = "none" };
                    }
                }
            }
        }
        catch (Exception e)
        {
            ErrorMessage = e.Message;
        }
    }

    /// <summary>
    /// Set a series-pass rule and refresh everything it affects. Returns the rule
    /// now in effect, or null on failure.
    /// </summary>
    public async Task<string?> SetShowRuleAsync(string rule, string showPath)
    {
        try
        {
            string? newRule = await Client.SetShowRuleAsync(rule, showPath);
            await LoadUpcomingAsync();
            // Scheduled-state dots across the whole grid may have changed.
            LoadGuide(force: true);
            return newRule ?? rule;
        }
        catch (Exception e)
        {
            ErrorMessage = e.Message;
            return null;
        }
    }

    // MARK: - Upcoming

    private CancellationTokenSource? _upcomingCts;
    private List<GuideAiring> _upcoming = [];

    /// <summary>
    /// Cancel-and-replace, like refresh: a stale in-flight load must never
    /// overwrite the list after the user cancels a recording from it.
    /// </summary>
    public async Task LoadUpcomingAsync()
    {
        _upcomingCts?.Cancel();
        var cts = new CancellationTokenSource();
        _upcomingCts = cts;
        CancellationToken ct = cts.Token;

        // No address yet: an empty list, not a "not a valid address" error.
        if (string.IsNullOrWhiteSpace(Host))
        {
            _upcoming = [];
            RebuildUpcomingDays();
            UpcomingError = null;
            IsUpcomingLoading = false;
            return;
        }

        IsUpcomingLoading = true;
        try
        {
            List<GuideAiring> list = await Client.ScheduledAiringsAsync(ct);
            if (ct.IsCancellationRequested)
            {
                return;
            }
            _upcoming = list;
            RebuildUpcomingDays();
            UpcomingError = null;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception e)
        {
            if (ct.IsCancellationRequested)
            {
                return;
            }
            UpcomingError = e.Message;
        }
        finally
        {
            // Reset only if this invocation still owns the CTS. A cancel-and-
            // replace caller assigns the new CTS synchronously before its first
            // await, so a superseded invocation correctly leaves the flag to its
            // replacement — but the bare-cancel callers (the off-branch of
            // ToggleScheduleAsync, and CancelScheduledAsync) never start one, and
            // testing `ct.IsCancellationRequested` there wedged the spinner on
            // forever and suppressed the "Nothing scheduled" state.
            if (ReferenceEquals(_upcomingCts, cts))
            {
                IsUpcomingLoading = false;
            }
        }
    }

    private void RemoveUpcoming(string path)
    {
        _upcoming.RemoveAll(a => a.Path == path);
        RebuildUpcomingDays();
    }

    private void RebuildUpcomingDays()
    {
        UpcomingDays.Clear();
        // Preserve the soonest-first ordering the device returned; group runs of
        // the same day rather than sorting by day name.
        var order = new List<string>();
        var groups = new Dictionary<string, List<UpcomingItemViewModel>>(StringComparer.Ordinal);
        foreach (GuideAiring airing in _upcoming)
        {
            string day = airing.Start is { } start
                ? start.ToLocalTime().ToString("dddd, MMMM d")
                : "Unknown date";
            if (!groups.TryGetValue(day, out List<UpcomingItemViewModel>? list))
            {
                list = [];
                groups[day] = list;
                order.Add(day);
            }
            list.Add(new UpcomingItemViewModel { Airing = airing });
        }

        foreach (string day in order)
        {
            UpcomingDays.Add(new UpcomingDayViewModel { Day = day, Airings = groups[day] });
        }
        OnPropertyChanged(nameof(ShowUpcomingEmptyState), nameof(ShowUpcomingError));
    }

    // MARK: - Recordings

    public async Task DeleteAsync(RecordingViewModel item)
    {
        try
        {
            await Client.DeleteRecordingAsync(item.Path);
            _recordingsByPath.Remove(item.Path);
            _recordingItems.Remove(item);
            RebuildRecordingGroups();
            // Deleting is the only way space is freed from in here, and there's
            // no periodic refresh — without this the gauge would sit unchanged
            // through a whole cleanup session. The device reclaims space a little
            // after the DELETE returns, so the figure can lag by a beat.
            LoadStorage();
        }
        catch (Exception e)
        {
            ErrorMessage = e.Message;
        }
    }

    /// <summary>
    /// Positions saved this session, so re-playing resumes correctly without a
    /// full refresh. Cleared on refresh (the Tablo is then authoritative).
    /// </summary>
    private readonly Dictionary<string, int> _localPositions = new(StringComparer.Ordinal);

    public int ResumePosition(RecordingEpisode recording) =>
        _localPositions.TryGetValue(recording.Path, out int local)
            ? local
            : recording.UserInfo?.Position ?? 0;

    /// <summary>Best-effort sync back to the Tablo; failures are ignored.</summary>
    public void SavePosition(int seconds, string path)
    {
        _localPositions[path] = seconds;
        TabloClient client = Client;
        _ = SafeAsync(() => client.SetPositionAsync(seconds, path));
    }

    public void MarkWatched(string path)
    {
        _localPositions[path] = 0;
        TabloClient client = Client;
        _ = SafeAsync(() => client.MarkWatchedAsync(path));
    }

    private static async Task SafeAsync(Func<Task> work)
    {
        try
        {
            await work();
        }
        catch (Exception)
        {
        }
    }

    // MARK: - Downloads

    private readonly List<RecordingViewModel> _downloadQueue = [];
    private RecordingViewModel? _currentDownload;
    private CancellationTokenSource? _currentDownloadCts;

    public void Download(RecordingViewModel item)
    {
        if (item.Phase is DownloadPhase.Queued or DownloadPhase.Downloading or DownloadPhase.Remuxing)
        {
            return;
        }
        item.SetDownload(DownloadPhase.Queued);
        _downloadQueue.Add(item);
        ProcessDownloadQueueIfIdle();
    }

    public void CancelDownload(RecordingViewModel item)
    {
        if (_currentDownload == item)
        {
            _currentDownloadCts?.Cancel();
        }
        else
        {
            _downloadQueue.Remove(item);
            item.SetDownload(null);
        }
    }

    private void ProcessDownloadQueueIfIdle()
    {
        if (_currentDownload is not null || _downloadQueue.Count == 0)
        {
            return;
        }
        RecordingViewModel item = _downloadQueue[0];
        _downloadQueue.RemoveAt(0);
        _currentDownload = item;
        var cts = new CancellationTokenSource();
        _currentDownloadCts = cts;
        _ = RunDownloadAsync(item, cts.Token);
    }

    private async Task RunDownloadAsync(RecordingViewModel item, CancellationToken ct)
    {
        try
        {
            await PerformDownloadAsync(item, ct);
        }
        finally
        {
            _currentDownload = null;
            _currentDownloadCts = null;
            ProcessDownloadQueueIfIdle();
        }
    }

    private async Task PerformDownloadAsync(RecordingViewModel item, CancellationToken ct)
    {
        string directory = _settings.ResolvedDownloadDirectory;
        try
        {
            Directory.CreateDirectory(directory);
        }
        catch (Exception)
        {
            // e.g. the chosen folder is on an unplugged external drive.
            item.SetDownload(DownloadPhase.Failed,
                message: $"Downloads folder {directory} is unavailable — choose another in Settings.");
            return;
        }

        item.SetDownload(DownloadPhase.Downloading);
        var downloader = new TabloDownloader(Client);
        // Created on the UI thread, so reports marshal back to it.
        var progress = new Progress<double>(item.SetProgress);

        try
        {
            string path = await downloader.DownloadAsync(item.Recording, directory, progress, ct);

            if (TabloDownloader.FindFFmpeg() is { } ffmpeg)
            {
                item.SetDownload(DownloadPhase.Remuxing);
                try
                {
                    path = await TabloDownloader.RemuxAsync(path, ffmpeg, ct);
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    // Remux failure keeps the playable .ts — not worth failing over.
                }
            }

            // Done: reveal the file in Explorer and clear the row state (it
            // wouldn't survive an app restart anyway).
            RevealInExplorer(path);
            item.SetDownload(null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            item.SetDownload(null);
        }
        // An unqualified catch here also swallowed HttpClient's timeout, which
        // surfaces as TaskCanceledException: the row silently reset to a Download
        // button, the partial file was deleted, and the queue moved on with no
        // explanation. Those now fall through to the failure case below.
        catch (Exception e)
        {
            item.SetDownload(DownloadPhase.Failed, message: e.Message);
        }
    }

    private static void RevealInExplorer(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception)
        {
            // Explorer being unavailable must not fail a completed download.
        }
    }

    // MARK: - Storage

    private CancellationTokenSource? _storageCts;

    /// <summary>
    /// Runs off the refresh's critical path (like the upcoming load) so a slow
    /// <c>/server/harddrives</c> can't hold <see cref="IsLoading"/> — and the
    /// whole window's Refresh button — for the full request timeout.
    ///
    /// <para>Writes only on success: a transient failure leaves the last good
    /// reading on screen rather than blanking the gauge. The host is re-checked
    /// after the await so a slow reply for a previous device can't land on a new
    /// one.</para>
    /// </summary>
    public void LoadStorage()
    {
        _storageCts?.Cancel();
        var cts = new CancellationTokenSource();
        _storageCts = cts;

        TabloClient client = Client;
        string host = Host;
        _ = LoadStorageAsync(client, host, cts.Token);
    }

    private async Task LoadStorageAsync(TabloClient client, string host, CancellationToken ct)
    {
        List<HardDrive> drives;
        try
        {
            drives = await client.HardDrivesAsync(ct);
        }
        catch (Exception)
        {
            return;
        }
        if (ct.IsCancellationRequested || host != Host)
        {
            return;
        }
        HardDrives = drives;
    }

    public void Shutdown()
    {
        _refreshCts?.Cancel();
        _upcomingCts?.Cancel();
        _storageCts?.Cancel();
        _currentDownloadCts?.Cancel();
        _settings.PropertyChanged -= OnSettingsChanged;
    }
}
