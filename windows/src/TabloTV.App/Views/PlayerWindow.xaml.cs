using System.ComponentModel;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using TabloTV.Core;

// Aliased rather than `using System.Windows.Media`, which would make Media and
// MediaPlayer ambiguous against LibVLCSharp's types of the same names.
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using Colors = System.Windows.Media.Colors;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;

namespace TabloTV.App.Views;

/// <summary>
/// Single shared player window; retunes whenever <c>AppModel.NowPlaying</c>
/// changes. Port of the macOS PlayerScreen, with LibVLC in place of AVPlayer.
/// </summary>
public partial class PlayerWindow : Window
{
    private const int MaxRestarts = 3;

    /// <summary>
    /// The video sits in a child HWND and the controls bar in LibVLCSharp's own
    /// overlay window, so WPF mouse events over the picture aren't a dependable
    /// way to notice activity. Polling the real cursor position works no matter
    /// which window the pointer is actually over.
    /// </summary>
    private NativePoint _lastCursor;
    private bool _haveCursorBaseline;
    private IntPtr _handle;

    /// <summary>
    /// LibVLCSharp's video host is a native child window whose class was
    /// registered with the default (white) background brush. Any pixel VLC's
    /// video output hasn't painted shows that brush through: a large region
    /// while the vout is still sizing itself at startup, and a thin rim around
    /// the picture afterwards. Repainting it black makes the gaps read as
    /// ordinary letterboxing instead of flashing white panels.
    /// </summary>
    private bool _videoSurfaceBlackened;

    /// <summary>Owned for the process lifetime; the window class keeps referencing it.</summary>
    private static IntPtr _blackBrush;

    /// <summary>
    /// Seconds behind the edge within which we consider ourselves "at live".
    /// Measured against the device: LibVLC snaps a seek to a segment boundary,
    /// landing up to ~5s away from the requested time, so a tighter tolerance
    /// makes the LIVE badge flicker off immediately after a successful go-live.
    /// </summary>
    private const double LiveEdgeTolerance = 10;

    /// <summary>
    /// How long to keep chasing the live edge after a go-live.
    /// Also measured: LibVLC's reported Length freezes while paused and stays
    /// stale for several seconds <i>after</i> resuming before jumping to the
    /// real value, so a single seek aims at an edge that is already well behind.
    /// </summary>
    private static readonly TimeSpan GoLivePursuit = TimeSpan.FromSeconds(15);

    private AppModel? _model;
    private MediaPlayer? _player;
    private Media? _media;

    /// <summary>
    /// For live streams, the in-process localhost proxy that re-serves the
    /// Tablo's growing playlist so reloads stay cheap over a VPN. Null for
    /// recordings, which play straight from the device.
    /// </summary>
    private LivePlaylistProxy? _liveProxy;

    /// <summary>
    /// The target the current player was built for. Distinct from
    /// <c>model.NowPlaying</c>, which may already point at the next stream by the
    /// time teardown runs.
    /// </summary>
    private WatchTarget? _playingTarget;

    private CancellationTokenSource? _startCts;
    private CancellationTokenSource? _keepaliveCts;

    /// <summary>Master playlist of the current watch session, kept for the paused keepalive.</summary>
    private Uri? _keepaliveMaster;

    private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromMilliseconds(250) };

    private int _restartAttempts;
    private DateTimeOffset _startedAt = DateTimeOffset.MaxValue;

    // Transport state. Seekable range is [0, _seekEnd] — with LibVLC the
    // playlist always starts at zero, so only the end needs tracking.
    private bool _isPlaying;
    private bool _controlsVisible = true;
    private bool _scrubbing;
    private bool _hoveringBar;
    private DateTimeOffset _lastActivity = DateTimeOffset.MinValue;
    private double _currentSeconds;
    private double _seekEnd;

    /// <summary>
    /// Last observed live edge, anchored to wall clock: the edge advances one
    /// second per second even while paused, when the demuxer may stop refreshing
    /// the playlist and the observed length freezes.
    /// </summary>
    private (double Seconds, DateTimeOffset At)? _liveEdge;

    /// <summary>
    /// While set, a go-live is pending: a seek issued while paused can clamp to a
    /// stale range, so the tick re-seeks as fresh playlist data extends the
    /// range, until the edge is reached or this deadline passes.
    /// </summary>
    private DateTimeOffset? _goLiveUntil;

    private DateTimeOffset _lastPositionSync = DateTimeOffset.MinValue;
    private int _lastAudioCount = -1;
    private int _lastSpuCount = -1;

    /// <summary>Keeps <see cref="StartupCover"/> up until real frames are flowing.</summary>
    private bool _awaitingFirstFrame;

    public PlayerWindow()
    {
        InitializeComponent();

        DataContextChanged += OnDataContextChanged;
        Loaded += OnLoaded;
        Closed += OnClosed;
        PreviewKeyDown += OnPreviewKeyDown;
        SourceInitialized += (_, _) =>
            Controls.WindowTitleBarTheme.Apply(this, App.Current.IsDarkTheme);

        Overlay.MouseMove += (_, _) => ShowControls();
        Overlay.MouseLeftButtonDown += OnVideoClick;
        // Tap anywhere on the picture reveals the bar. The cursor poll can't see
        // a finger, so without this touch has no way to bring it back.
        Overlay.PreviewTouchDown += (_, e) =>
        {
            bool wasHidden = !_controlsVisible;
            ShowControls();
            if (wasHidden)
            {
                // Suppress promotion. Otherwise this handler reveals the bar and
                // the promoted MouseLeftButtonDown then sees _controlsVisible
                // already true, so OnVideoClick's "first click only reveals"
                // guard can never take and the reveal tap also pauses live TV.
                // Safe: ControlsBar is Collapsed while hidden, so there is
                // nothing interactive under the finger.
                e.Handled = true;
            }
        };
        // Same reason as OnClosed: never leave the pointer hidden behind when
        // focus moves to another window.
        Deactivated += (_, _) => Mouse.OverrideCursor = null;

        Scrubber.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler((_, _) => _scrubbing = true));
        Scrubber.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) => EndScrub()));

        // handledEventsToo: IsMoveToPointEnabled makes Slider's own class handler
        // mark PreviewMouseLeftButtonDown handled for every press off the thumb,
        // so a plain `+=` handler never ran and clicking the track never sought.
        Scrubber.AddHandler(
            UIElement.PreviewMouseLeftButtonDownEvent,
            new MouseButtonEventHandler((_, _) => _scrubbing = true),
            handledEventsToo: true);
        Scrubber.AddHandler(
            UIElement.PreviewMouseLeftButtonUpEvent,
            new MouseButtonEventHandler((_, _) => EndScrub()),
            handledEventsToo: true);

        // WPF takes no implicit capture for touch, so the up routes to whatever
        // the finger drifted onto — a few pixels off the slider and _scrubbing
        // latched true forever, freezing the scrubber and pinning the bar open.
        // Capture the contact and unwind on capture loss; EndScrub is idempotent.
        Scrubber.PreviewTouchDown += (_, e) =>
        {
            _scrubbing = true;
            Scrubber.CaptureTouch(e.TouchDevice);
        };
        Scrubber.PreviewTouchUp += (_, e) =>
        {
            Scrubber.ReleaseTouchCapture(e.TouchDevice);
            EndScrub();
        };
        Scrubber.LostTouchCapture += (_, _) => EndScrub();

        _tick.Tick += (_, _) => Tick();
    }

    // MARK: - Lifecycle

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_model is not null)
        {
            _model.PropertyChanged -= OnModelPropertyChanged;
        }
        _model = DataContext as AppModel;
        if (_model is not null)
        {
            _model.PropertyChanged += OnModelPropertyChanged;
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _player = new MediaPlayer(App.Current.LibVlc);
        _player.EndReached += OnEndReached;
        _player.EncounteredError += OnEncounteredError;
        Video.MediaPlayer = _player;

        double volume = _model?.Settings.PlayerVolume ?? 1.0;
        VolumeSlider.Value = volume;
        _player.Volume = (int)Math.Round(volume * 100);
        // Set explicitly: assigning Value = 0 when the slider already sits at
        // Minimum raises no ValueChanged, so a persisted volume of 0 would show
        // the speaker glyph rather than the mute one.
        UpdateVolumeIcon(volume);

        _tick.Start();
        ShowControls();
        Retune();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _tick.Stop();
        Teardown();
        // OverrideCursor is application-wide: leaving it hidden would blank the
        // pointer over the main window too.
        Mouse.OverrideCursor = null;

        MediaPlayer? player = _player;
        Media? media = _media;
        _player = null;
        _media = null;
        Video.MediaPlayer = null;
        if (player is not null)
        {
            player.EndReached -= OnEndReached;
            player.EncounteredError -= OnEncounteredError;
            // Stop off the UI thread: LibVLC can block here while it tears the
            // decoder down, and the window is already going away.
            Task.Run(() =>
            {
                try
                {
                    player.Stop();
                    player.Dispose();
                    // Media has no finalizer in LibVLCSharp, so the last-played
                    // libvlc_media_t would leak once per window open/close.
                    media?.Dispose();
                }
                catch (Exception)
                {
                }
            });
        }
        else
        {
            // Closed before OnLoaded ran, so there is no player to dispose it with.
            media?.Dispose();
        }

        if (_model is not null)
        {
            _model.PropertyChanged -= OnModelPropertyChanged;
            _model.NowPlaying = null;
        }
    }

    private void OnModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppModel.NowPlaying))
        {
            Retune();
        }
    }

    private void Retune()
    {
        if (!IsLoaded)
        {
            return;
        }
        Teardown();
        SetError(null);
        _restartAttempts = 0;

        if (_model?.NowPlaying is { } target)
        {
            _ = StartAsync(target, resumeAt: null);
        }
        else
        {
            UpdateStatusPanels(starting: false);
        }
    }

    // MARK: - Playback

    private async Task StartAsync(WatchTarget target, double? resumeAt)
    {
        _startCts?.Cancel();
        var cts = new CancellationTokenSource();
        _startCts = cts;
        CancellationToken ct = cts.Token;

        Title = target.Title;
        UpdateStatusPanels(starting: true);

        try
        {
            WatchSession session = await new TabloClient(_model!.Host).WatchAsync(target.Path, ct);
            if (ct.IsCancellationRequested || _model.NowPlaying != target)
            {
                return;
            }
            if (session.PlaylistUri is not { } master)
            {
                throw new TabloException("Tablo returned an invalid playlist URL.");
            }

            // Live plays through a localhost proxy that re-serves the Tablo's
            // ever-growing playlist (see LivePlaylistProxy) so reloads stay cheap
            // over a VPN; recordings are finite and play direct. The keepalive
            // still polls the Tablo playlist itself, not the proxy.
            Uri url;
            if (target.IsLive)
            {
                var proxy = new LivePlaylistProxy(master);
                url = await proxy.StartAsync(ct);
                if (ct.IsCancellationRequested || _model.NowPlaying != target)
                {
                    proxy.Stop();
                    return;
                }
                _liveProxy = proxy;
            }
            else
            {
                url = master;
            }

            if (_player is not { } player)
            {
                return;
            }

            var media = new Media(App.Current.LibVlc, url);
            // A recording is a finite file we can read ahead of freely; live can
            // only fill at 1× at the edge, so a large cache there would just
            // delay the first frame.
            media.AddOption(target.IsLive ? ":network-caching=3000" : ":network-caching=8000");

            // Live streams always start at the edge: a saved offset has no
            // reliable meaning across watch sessions (the tuner's buffer may have
            // been reset or reused since). Within a session, pause/rewind is fine
            // — the Tablo serves a growing playlist and the whole buffer stays
            // fetchable.
            if (!target.IsLive)
            {
                double resume = resumeAt ?? target.ResumePosition;
                if (resume > 5)
                {
                    media.AddOption($":start-time={(long)resume}");
                }
            }

            _media?.Dispose();
            _media = media;

            // Keepalive polls the Tablo playlist directly (not the localhost
            // proxy), so a paused session stays alive at the source.
            _keepaliveMaster = master;
            _playingTarget = target;
            _startedAt = DateTimeOffset.UtcNow;
            _lastAudioCount = -1;
            _lastSpuCount = -1;

            _awaitingFirstFrame = true;
            player.Play(media);
            // The cover and "Starting stream…" stay up until the tick sees
            // frames actually flowing.
            UpdateStatusPanels(starting: true);
            ShowControls();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Only a genuine channel-surf is silent. An HttpClient timeout is
            // also an OperationCanceledException, and swallowing that left the
            // window on "Starting stream…" forever with no way out.
        }
        catch (Exception ex)
        {
            if (_model?.NowPlaying == target)
            {
                SetError(ex.Message);
            }
        }
    }

    private void OnEndReached(object? sender, EventArgs e)
    {
        // LibVLC forbids re-entering the player from its own callback thread.
        Dispatcher.BeginInvoke(() =>
        {
            if (_playingTarget is not { } target)
            {
                return;
            }
            if (target.IsLive)
            {
                // Live should never end: the device tore the stream down (e.g. a
                // pause longer than its un-consumed backlog allows). Re-tune.
                HandleStreamFailure(target, position: null, detail: null);
            }
            else
            {
                _model?.MarkWatched(target.Path);
            }
        });
    }

    private void OnEncounteredError(object? sender, EventArgs e)
    {
        double position = _currentSeconds;
        Dispatcher.BeginInvoke(() =>
        {
            if (_playingTarget is { } target)
            {
                HandleStreamFailure(target, target.IsLive ? null : position, detail: null);
            }
        });
    }

    private void HandleStreamFailure(WatchTarget target, double? position, string? detail)
    {
        // Stale notification for a stream we already left.
        if (_model?.NowPlaying != target || _playingTarget != target)
        {
            return;
        }

        Teardown();
        if (_restartAttempts < MaxRestarts)
        {
            _restartAttempts++;
            _ = StartAsync(target, position);
        }
        else
        {
            SetError(detail
                     ?? "The stream keeps failing. The Tablo's tuners may be busy or the signal weak.");
        }
    }

    private void Teardown()
    {
        _startCts?.Cancel();
        _startCts = null;

        StopKeepalive();
        _keepaliveMaster = null;
        _liveProxy?.Stop();
        _liveProxy = null;

        // Final position sync for the stream we were actually playing — unless it
        // finished: MarkWatched has just reset the position to 0, and saving the
        // end frame here would make the next open resume at the very end and
        // instantly re-finish.
        if (_playingTarget is { IsLive: false } target && _model is not null)
        {
            double current = _currentSeconds;
            bool finished = _seekEnd > 0 && current >= _seekEnd - 5;
            if (current > 0 && !finished)
            {
                _model.SavePosition((int)current, target.Path);
            }
        }

        // Stop rather than Pause: Pause() is a toggle in LibVLC and would resume
        // an already-paused stream. Safe on the UI thread — the documented
        // deadlock is calling this from inside a libvlc event callback, and every
        // path into Teardown comes through the dispatcher.
        if (_player is { } player)
        {
            try
            {
                player.Stop();
            }
            catch (Exception)
            {
            }
        }

        _playingTarget = null;
        _awaitingFirstFrame = false;
        _isPlaying = false;
        _controlsVisible = true;
        _scrubbing = false;
        _currentSeconds = 0;
        _seekEnd = 0;
        _liveEdge = null;
        _goLiveUntil = null;
        _startedAt = DateTimeOffset.MaxValue;
        UpdateControlsVisibility();
    }

    // MARK: - Heartbeat

    private void Tick()
    {
        PollCursorActivity();

        if (_player is not { } player)
        {
            return;
        }

        EnsureVideoSurfaceIsBlack(player);

        DateTimeOffset now = DateTimeOffset.UtcNow;
        bool live = _playingTarget?.IsLive == true;

        long timeMs = player.Time;
        long lengthMs = player.Length;
        if (timeMs >= 0)
        {
            _currentSeconds = timeMs / 1000.0;
        }

        if (_awaitingFirstFrame)
        {
            // Time advancing past zero means the decoder is producing output, so
            // the vout has sized itself and it's safe to reveal the picture. The
            // deadline stops a stream that plays audio-only (or reports oddly)
            // from sitting behind a black cover forever.
            bool framesFlowing = player.IsPlaying && timeMs > 0;
            bool waitedLongEnough = now - _startedAt > TimeSpan.FromSeconds(8);
            if (framesFlowing || waitedLongEnough)
            {
                _awaitingFirstFrame = false;
                UpdateStatusPanels(starting: false);
            }
        }

        double? observedEnd = lengthMs > 0 ? lengthMs / 1000.0 : null;
        if (live)
        {
            if (observedEnd is { } end)
            {
                // Re-anchor only when the playlist actually grew: while paused the
                // reported length can freeze, and a stale value must not clobber
                // the extrapolated edge.
                if (end > (_liveEdge?.Seconds ?? 0))
                {
                    _liveEdge = (end, now);
                }
                _seekEnd = Math.Max(end, Extrapolated(now) ?? end);
            }
            else if (Extrapolated(now) is { } extrapolated)
            {
                _seekEnd = Math.Max(_seekEnd, extrapolated);
            }

            if (_goLiveUntil is { } deadline)
            {
                if (now > deadline || BehindLive <= LiveEdgeTolerance)
                {
                    _goLiveUntil = null;
                }
                else if (observedEnd is { } freshEnd && freshEnd - _currentSeconds > LiveEdgeTolerance)
                {
                    player.Time = (long)(freshEnd * 1000);
                    _currentSeconds = freshEnd;
                }
            }
        }
        else if (observedEnd is { } end)
        {
            _seekEnd = end;
        }

        bool playing = player.IsPlaying;
        if (playing != _isPlaying)
        {
            _isPlaying = playing;
            PlayPauseIcon.Text = (string)(playing
                ? FindResource("GlyphPause")
                : FindResource("GlyphPlay"));
            if (playing)
            {
                StopKeepalive();
            }
            else
            {
                // Pinned open while paused, like the macOS bar.
                _controlsVisible = true;
                UpdateControlsVisibility();
                StartKeepalive();
            }
        }

        // A stream that has played for a while is healthy again: forget earlier
        // auto-restarts so the by-design long-pause teardowns can't slowly
        // exhaust MaxRestarts over a long session.
        if (_restartAttempts > 0 && _isPlaying && now - _startedAt > TimeSpan.FromSeconds(30))
        {
            _restartAttempts = 0;
        }

        // Periodically sync the watch position back to the Tablo so resume works
        // in this app and the official ones.
        if (!live && _isPlaying && _playingTarget is { } target
            && now - _lastPositionSync > TimeSpan.FromSeconds(30))
        {
            _lastPositionSync = now;
            if (_currentSeconds > 0)
            {
                _model?.SavePosition((int)_currentSeconds, target.Path);
            }
        }

        UpdateScrubber();
        UpdateTimeLabel();
        UpdateLiveBadge(live);
        UpdateTrackButton(player);

        // Recover a latched scrub. A press on the slider *track* takes no mouse
        // capture — Slider's move-to-point class handler marks the preview
        // handled, so MouseLeftButtonDown is never promoted and the track's
        // RepeatButtons never capture either — so a release outside the slider
        // never routes through PreviewMouseLeftButtonUp and _scrubbing would stay
        // true for the rest of the session: frozen thumb, controls bar pinned
        // over the video. A real Thumb drag still holds the button down, and a
        // touch drag is covered by the capture, so this can't end one early.
        if (_scrubbing && !Scrubber.AreAnyTouchesCaptured
            && Mouse.LeftButton == MouseButtonState.Released)
        {
            EndScrub();
        }

        // Auto-hide after a few seconds of inactivity — but never while paused,
        // never out from under the pointer, and never mid-scrub (a drag delivers
        // no move events over the bar, so a slow drag must not time out).
        //
        // Touch gets longer: there is no hover to keep the bar alive while you
        // reach for a button, and no pointer movement to bring it back, so the
        // mouse timeout leaves a finger user chasing a bar that keeps vanishing.
        TimeSpan idleTimeout = TimeSpan.FromSeconds(Controls.InputModeWatcher.IsTouch ? 6 : 3);

        // A promoted MouseEnter latches _hoveringBar when a finger taps the bar,
        // and on a touch-only device no MouseLeave ever follows — so the hover
        // veto became permanently unsatisfiable and the bar never auto-hid.
        // OnBarTouchDown already refreshes _lastActivity, so a finger resting on
        // the bar still holds it open for the full window.
        bool hoverHolds = _hoveringBar && !Controls.InputModeWatcher.IsTouch;
        if (_controlsVisible && _isPlaying && !hoverHolds && !_scrubbing
            && now - _lastActivity > idleTimeout)
        {
            _controlsVisible = false;
            UpdateControlsVisibility();
        }
    }

    private double? Extrapolated(DateTimeOffset now) =>
        _liveEdge is { } edge ? edge.Seconds + (now - edge.At).TotalSeconds : null;

    /// <summary>Seconds behind the live edge; derived, single source of truth.</summary>
    private double BehindLive => Math.Max(0, _seekEnd - _currentSeconds);

    // MARK: - Controls

    private void UpdateScrubber()
    {
        if (_scrubbing)
        {
            return;
        }
        Scrubber.Maximum = Math.Max(1, _seekEnd);
        Scrubber.Value = Math.Clamp(_currentSeconds, 0, Scrubber.Maximum);
    }

    private void EndScrub()
    {
        if (!_scrubbing)
        {
            return;
        }
        _scrubbing = false;
        Seek(Scrubber.Value);
        ShowControls();
    }

    /// <summary>
    /// Live: how far behind the edge (empty at the edge — the badge covers it).
    /// Recordings: elapsed / total.
    /// </summary>
    private void UpdateTimeLabel()
    {
        if (_playingTarget is null)
        {
            TimeLabel.Text = string.Empty;
            return;
        }
        if (_playingTarget.IsLive)
        {
            double behind = BehindLive;
            TimeLabel.Text = behind > LiveEdgeTolerance ? "−" + Format(behind) : string.Empty;
            return;
        }
        TimeLabel.Text = $"{Format(_currentSeconds)} / {Format(Math.Max(_currentSeconds, _seekEnd))}";
    }

    private static string Format(double seconds)
    {
        int total = (int)Math.Round(Math.Max(0, seconds));
        return total >= 3600
            ? $"{total / 3600}:{total % 3600 / 60:00}:{total % 60:00}"
            : $"{total / 60}:{total % 60:00}";
    }

    private void UpdateLiveBadge(bool live)
    {
        LiveBadge.Visibility = live ? Visibility.Visible : Visibility.Collapsed;
        if (!live)
        {
            return;
        }
        bool atEdge = BehindLive <= LiveEdgeTolerance;
        LiveBadge.IsEnabled = !atEdge;
        LiveBadge.ToolTip = atEdge ? "At the live edge" : "Jump to the live edge";

        // Signal by hue, not opacity. Per-element Opacity compounded with the
        // PlayerButton template's disabled-state Opacity, which made the dot dim
        // in *both* states and the text brighter when behind live — inverted.
        LiveDot.Fill = atEdge ? LiveDotActive : LiveDotIdle;
        LiveText.Foreground = atEdge ? LiveTextActive : LiveTextIdle;
    }

    // Frozen and static: UpdateLiveBadge runs on every 250ms tick.
    private static readonly Brush LiveDotActive = Freeze(Color.FromRgb(0xFF, 0x4D, 0x4D));
    private static readonly Brush LiveDotIdle = Freeze(Color.FromRgb(0x8C, 0x8C, 0x8C));
    private static readonly Brush LiveTextActive = Freeze(Colors.White);
    private static readonly Brush LiveTextIdle = Freeze(Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF));

    private static Brush Freeze(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private void UpdateTrackButton(MediaPlayer player)
    {
        int audio = player.AudioTrackCount;
        int spu = player.SpuCount;
        if (audio == _lastAudioCount && spu == _lastSpuCount)
        {
            return;
        }
        _lastAudioCount = audio;
        _lastSpuCount = spu;

        // LibVLC counts the "Disable" pseudo-track in SpuCount, so a stream with
        // no captions reports 1. Only offer the menu when there's a real choice.
        bool hasChoice = spu > 1 || audio > 1;
        TracksButton.Visibility = hasChoice ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// The bar is only ever shown over an actual stream: with nothing tuned, or
    /// while the error panel is up, transport controls would act on nothing.
    /// </summary>
    private void UpdateControlsVisibility()
    {
        bool showable = _playingTarget is not null && ErrorPanel.Visibility != Visibility.Visible;
        ControlsBar.Visibility = showable && _controlsVisible ? Visibility.Visible : Visibility.Collapsed;

        // Hide the pointer only in full screen, and only while this player is
        // actually in front. OverrideCursor is application-wide, so a fullscreen
        // player ticking away behind the main window or Settings would otherwise
        // blank the pointer over those too.
        Mouse.OverrideCursor =
            showable && !_controlsVisible && _isFullScreen && PlayerIsForeground()
                ? Cursors.None
                : null;
    }

    /// <summary>
    /// True when this window — or a window it owns — is in the foreground.
    ///
    /// <para>A plain <c>IsActive</c> check is not enough: LibVLCSharp hosts the
    /// overlay in an owned window that it shows without suppressing activation,
    /// so <c>IsActive</c> can read false while the user is genuinely watching.</para>
    /// </summary>
    private bool PlayerIsForeground()
    {
        if (_handle == IntPtr.Zero)
        {
            _handle = new WindowInteropHelper(this).Handle;
        }
        if (_handle == IntPtr.Zero)
        {
            return false;
        }
        IntPtr foreground = GetForegroundWindow();
        return foreground != IntPtr.Zero && GetAncestor(foreground, GaRootOwner) == _handle;
    }

    private const uint GaRootOwner = 3;

    /// <summary>
    /// Reveal the bar whenever the pointer moves anywhere over this window,
    /// however the underlying move was routed.
    /// </summary>
    private void PollCursorActivity()
    {
        if (!GetCursorPos(out NativePoint cursor))
        {
            return;
        }

        bool moved = _haveCursorBaseline && (cursor.X != _lastCursor.X || cursor.Y != _lastCursor.Y);
        _lastCursor = cursor;
        _haveCursorBaseline = true;

        if (moved && CursorIsOverThisWindow(cursor))
        {
            ShowControls();
        }
    }

    private bool CursorIsOverThisWindow(NativePoint cursor)
    {
        if (_handle == IntPtr.Zero)
        {
            _handle = new WindowInteropHelper(this).Handle;
        }
        if (_handle == IntPtr.Zero || !GetWindowRect(_handle, out NativeRect bounds))
        {
            return false;
        }
        return cursor.X >= bounds.Left && cursor.X < bounds.Right
            && cursor.Y >= bounds.Top && cursor.Y < bounds.Bottom;
    }

    /// <summary>
    /// Swap the video host window's class background brush from the default
    /// white to black, once the handle exists. Done on the class rather than
    /// per-window because that's where the erase brush lives; the only windows
    /// of that class are LibVLCSharp's own video hosts.
    /// </summary>
    private void EnsureVideoSurfaceIsBlack(MediaPlayer player)
    {
        if (_videoSurfaceBlackened)
        {
            return;
        }

        IntPtr videoHwnd = player.Hwnd;
        if (videoHwnd == IntPtr.Zero)
        {
            return; // VideoView hasn't handed the handle over yet.
        }

        try
        {
            if (_blackBrush == IntPtr.Zero)
            {
                _blackBrush = CreateSolidBrush(0x00000000);
            }
            if (_blackBrush == IntPtr.Zero)
            {
                _videoSurfaceBlackened = true; // Don't retry every tick forever.
                return;
            }

            SetClassLongPtr(videoHwnd, GclpHbrBackground, _blackBrush);
            // Force one erase so the change shows before the next vout repaint.
            InvalidateRect(videoHwnd, IntPtr.Zero, true);
        }
        catch (Exception)
        {
            // Cosmetic only — never let this stop playback.
        }
        _videoSurfaceBlackened = true;
    }

    private const int GclpHbrBackground = -10;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    // DllImport rather than LibraryImport: the source generator emits unsafe
    // code, and enabling AllowUnsafeBlocks across the whole app for two trivial
    // blittable calls is a poor trade.
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr window, uint flags);

    // x64 only, which is all this app ships as.
    [DllImport("user32.dll", EntryPoint = "SetClassLongPtrW")]
    private static extern IntPtr SetClassLongPtr(IntPtr window, int index, IntPtr value);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateSolidBrush(uint color);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InvalidateRect(
        IntPtr window,
        IntPtr rect,
        [MarshalAs(UnmanagedType.Bool)] bool erase);

    /// <summary>Reveal the controls; the heartbeat fades them after 3s of inactivity.</summary>
    private void ShowControls()
    {
        if (!_controlsVisible)
        {
            _controlsVisible = true;
            UpdateControlsVisibility();
        }
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (now - _lastActivity > TimeSpan.FromMilliseconds(250))
        {
            _lastActivity = now;
        }
    }

    private void UpdateStatusPanels(bool starting)
    {
        bool hasTarget = _model?.NowPlaying is not null;
        bool error = ErrorPanel.Visibility == Visibility.Visible;

        StartingPanel.Visibility = starting && !error ? Visibility.Visible : Visibility.Collapsed;
        StartupCover.Visibility = starting && !error ? Visibility.Visible : Visibility.Collapsed;
        IdlePanel.Visibility = !hasTarget && !error ? Visibility.Visible : Visibility.Collapsed;
        UpdateControlsVisibility();
    }

    private void SetError(string? message)
    {
        ErrorText.Text = message ?? string.Empty;
        ErrorPanel.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
        if (message is not null)
        {
            StartingPanel.Visibility = Visibility.Collapsed;
            IdlePanel.Visibility = Visibility.Collapsed;
        }
        UpdateControlsVisibility();
    }

    // MARK: - Transport actions

    private void OnVideoClick(object sender, MouseButtonEventArgs e)
    {
        // Only a click on the video itself toggles playback; the controls bar
        // handles its own clicks and must not fall through.
        if (e.OriginalSource is FrameworkElement source && IsWithinControls(source))
        {
            return;
        }
        // With the bar hidden, the first click only brings it back: hunting for
        // the controls shouldn't cost you a pause.
        if (!_controlsVisible)
        {
            ShowControls();
            return;
        }
        TogglePlayPause();
    }

    private bool IsWithinControls(DependencyObject source)
    {
        for (DependencyObject? node = source; node is not null;
             node = System.Windows.Media.VisualTreeHelper.GetParent(node))
        {
            if (ReferenceEquals(node, ControlsBar))
            {
                return true;
            }
        }
        return false;
    }

    private void OnPlayPause(object sender, RoutedEventArgs e) => TogglePlayPause();

    private void TogglePlayPause()
    {
        if (_player is not { } player || _playingTarget is null)
        {
            return;
        }

        if (player.IsPlaying)
        {
            player.SetPause(true);
        }
        else
        {
            // Once LibVLC 3.x reaches Ended it has torn the input thread down, so
            // set_time, set_pause and even a bare Play() are all silent no-ops.
            // Only re-issuing the media re-opens it. Keyed off the player's own
            // state rather than a "are we near the end" heuristic, because the
            // last observed time can sit well short of the real duration.
            if (player.State is VLCState.Ended or VLCState.Stopped && _playingTarget is { } finished)
            {
                Teardown(); // clears _playingTarget, hence the capture above
                _restartAttempts = 0;
                _ = StartAsync(finished, resumeAt: 0);
                ShowControls();
                return;
            }
            player.SetPause(false);
        }
        ShowControls();
    }

    private void OnBack30(object sender, RoutedEventArgs e) => Skip(-30);

    private void OnForward30(object sender, RoutedEventArgs e) => Skip(30);

    private void Skip(double seconds)
    {
        Seek(_currentSeconds + seconds);
        ShowControls();
    }

    /// <summary>
    /// The single seek path: clamps to the known range, cancels any pending
    /// go-live, and updates the UI optimistically so the scrubber doesn't snap
    /// back before the next tick.
    /// </summary>
    private void Seek(double seconds)
    {
        if (_player is not { } player)
        {
            return;
        }
        _goLiveUntil = null;
        double clamped = Math.Clamp(seconds, 0, Math.Max(0, _seekEnd));
        player.Time = (long)(clamped * 1000);
        _currentSeconds = clamped;
        UpdateScrubber();
        UpdateTimeLabel();
    }

    private void OnGoLive(object sender, RoutedEventArgs e)
    {
        if (_player is not { } player)
        {
            return;
        }
        // Resume first: while paused the demuxer's view of the playlist is frozen
        // at the pause-time edge and a seek clamps to it. Playing makes it refresh;
        // the tick finishes the jump as fresh data extends the range.
        player.SetPause(false);
        Seek(_seekEnd);
        _goLiveUntil = DateTimeOffset.UtcNow + GoLivePursuit;
        ShowControls();
    }

    private void OnVolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_player is { } player)
        {
            player.Volume = (int)Math.Round(e.NewValue * 100);
        }
        if (_model is not null)
        {
            _model.Settings.PlayerVolume = e.NewValue;
        }
        UpdateVolumeIcon(e.NewValue);
        ShowControls();
    }

    private void UpdateVolumeIcon(double value) =>
        VolumeIcon.Text = (string)(value <= 0.001
            ? FindResource("GlyphMute")
            : FindResource("GlyphVolume"));

    private void OnBarMouseEnter(object sender, MouseEventArgs e) => _hoveringBar = true;

    private void OnBarMouseLeave(object sender, MouseEventArgs e) => _hoveringBar = false;

    /// <summary>
    /// Touch has no hover, so a finger on the bar has to count as activity
    /// explicitly or the auto-hide can fire between tapping and releasing.
    /// </summary>
    private void OnBarTouchDown(object sender, TouchEventArgs e) => ShowControls();

    private void OnRetry(object sender, RoutedEventArgs e)
    {
        SetError(null);
        _restartAttempts = 0;
        if (_model?.NowPlaying is { } target)
        {
            _ = StartAsync(target, resumeAt: null);
        }
    }

    // MARK: - Tracks

    /// <summary>
    /// Captions and alternate-audio selection. OTA broadcasts carry embedded
    /// CEA-608 captions, which LibVLC surfaces as ordinary subtitle tracks.
    /// </summary>
    private void OnTracks(object sender, RoutedEventArgs e)
    {
        if (_player is not { } player)
        {
            return;
        }

        var menu = new ContextMenu
        {
            PlacementTarget = TracksButton,
            Placement = PlacementMode.Top,
        };
        // Created parentless and hosted in its own Popup, so it inherits from
        // nothing — the Overlay's setter doesn't reach it.
        Stylus.SetIsPressAndHoldEnabled(menu, false);

        if (player.SpuCount > 0)
        {
            menu.Items.Add(new MenuItem { Header = "Subtitles", IsEnabled = false });
            foreach (var track in player.SpuDescription)
            {
                var item = new MenuItem
                {
                    Header = track.Name ?? $"Track {track.Id}",
                    IsCheckable = true,
                    IsChecked = player.Spu == track.Id,
                };
                int id = track.Id;
                item.Click += (_, _) =>
                {
                    player.SetSpu(id);
                    ShowControls();
                };
                menu.Items.Add(item);
            }
        }

        if (player.AudioTrackCount > 1)
        {
            if (menu.Items.Count > 0)
            {
                menu.Items.Add(new Separator());
            }
            menu.Items.Add(new MenuItem { Header = "Audio", IsEnabled = false });
            foreach (var track in player.AudioTrackDescription)
            {
                var item = new MenuItem
                {
                    Header = track.Name ?? $"Track {track.Id}",
                    IsCheckable = true,
                    IsChecked = player.AudioTrack == track.Id,
                };
                int id = track.Id;
                item.Click += (_, _) =>
                {
                    player.SetAudioTrack(id);
                    ShowControls();
                };
                menu.Items.Add(item);
            }
        }

        if (menu.Items.Count > 0)
        {
            menu.IsOpen = true;
        }
    }

    // MARK: - Keepalive

    /// <summary>
    /// Keep the watch session alive across a pause. The Tablo expires sessions
    /// after ~3 minutes without stream HTTP activity (the watch response's
    /// <c>keepalive: 165</c> is the interval hint) and has no keepalive endpoint —
    /// but any playlist fetch resets the clock, and the tuner keeps buffering even
    /// when no segments are downloaded (both verified against the device). A
    /// paused player stops fetching, so poll the playlist ourselves; while
    /// playing, its own fetches suffice.
    /// </summary>
    private void StartKeepalive()
    {
        if (_keepaliveCts is not null || _keepaliveMaster is not { } master)
        {
            return;
        }
        var cts = new CancellationTokenSource();
        _keepaliveCts = cts;
        _ = RunKeepaliveAsync(master, cts.Token);
    }

    private static async Task RunKeepaliveAsync(Uri master, CancellationToken ct)
    {
        using HttpClient http = TabloClient.CreateHttpClient(TimeSpan.FromSeconds(20));
        Uri url = master;
        try
        {
            // The session returns the master playlist; poll the variant it points
            // to (the fetch pattern of a real player).
            url = await TabloClient.FirstVariantAsync(master, ct) ?? master;
        }
        catch (Exception)
        {
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(60), ct);
                await http.GetByteArrayAsync(url, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            // Without the token filter a single slow poll (HttpClient's timeout
            // is an OperationCanceledException) ended the keepalive for good,
            // and the watch session expired ~3.5 min later mid-pause.
            catch (Exception)
            {
                // A failed poll isn't fatal; the next one may succeed.
            }
        }
    }

    private void StopKeepalive()
    {
        _keepaliveCts?.Cancel();
        _keepaliveCts = null;
    }

    // MARK: - Window modes

    private bool _isFullScreen;
    private WindowStyle _savedStyle;
    private ResizeMode _savedResize;
    private WindowState _savedState;

    private void OnToggleFullScreen(object sender, RoutedEventArgs e) => ToggleFullScreen();

    private void ToggleFullScreen()
    {
        if (_isFullScreen)
        {
            WindowStyle = _savedStyle;
            ResizeMode = _savedResize;
            WindowState = _savedState;
            FullScreenIcon.Text = (string)FindResource("GlyphFullScreen");
            _isFullScreen = false;
        }
        else
        {
            if (_isMini)
            {
                ExitMiniPlayer();
            }
            _savedStyle = WindowStyle;
            _savedResize = ResizeMode;
            _savedState = WindowState;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            // Toggling through Normal forces the maximize to re-measure against
            // the monitor, so a window already maximized still goes borderless.
            WindowState = WindowState.Normal;
            WindowState = WindowState.Maximized;
            FullScreenIcon.Text = (string)FindResource("GlyphBackToWindow");
            _isFullScreen = true;
        }
        ShowControls();
    }

    private bool _isMini;
    private Rect _savedBounds;

    /// <summary>
    /// Windows has no AirPlay and no system picture-in-picture for arbitrary
    /// apps, so "PiP" here is an always-on-top mini player — the same intent,
    /// implemented the way Windows media apps do it.
    /// </summary>
    private void OnPictureInPicture(object sender, RoutedEventArgs e)
    {
        if (_isMini)
        {
            ExitMiniPlayer();
        }
        else
        {
            EnterMiniPlayer();
        }
        ShowControls();
    }

    private void EnterMiniPlayer()
    {
        if (_isFullScreen)
        {
            ToggleFullScreen();
        }
        _savedBounds = new Rect(Left, Top, Width, Height);
        _savedStyle = WindowStyle;
        _savedState = WindowState;

        WindowState = WindowState.Normal;
        WindowStyle = WindowStyle.ToolWindow;
        Topmost = true;
        Width = 480;
        Height = 270;

        Rect work = SystemParameters.WorkArea;
        Left = work.Right - Width - 24;
        Top = work.Bottom - Height - 24;
        _isMini = true;
    }

    private void ExitMiniPlayer()
    {
        Topmost = false;
        WindowStyle = _savedStyle;
        if (_savedBounds.Width > 0)
        {
            Left = _savedBounds.Left;
            Top = _savedBounds.Top;
            Width = _savedBounds.Width;
            Height = _savedBounds.Height;
        }
        WindowState = _savedState;
        _isMini = false;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Space:
                TogglePlayPause();
                e.Handled = true;
                break;
            case Key.Left:
                Skip(-30);
                e.Handled = true;
                break;
            case Key.Right:
                Skip(30);
                e.Handled = true;
                break;
            case Key.F:
                ToggleFullScreen();
                e.Handled = true;
                break;
            case Key.Escape when _isFullScreen:
                ToggleFullScreen();
                e.Handled = true;
                break;
            case Key.Escape when _isMini:
                ExitMiniPlayer();
                e.Handled = true;
                break;
        }
        ShowControls();
    }
}
