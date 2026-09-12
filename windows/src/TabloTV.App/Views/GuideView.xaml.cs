using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using TabloTV.App.ViewModels;
using TabloTV.Core;

namespace TabloTV.App.Views;

public partial class GuideView : UserControl
{
    /// <summary>Fixed two-hour visible window, paged an hour at a time.</summary>
    private static readonly TimeSpan WindowLength = TimeSpan.FromHours(2);
    private static readonly TimeSpan PageLength = TimeSpan.FromHours(1);

    /// <summary>Must match the channel-label column width in the XAML.</summary>
    private const double LabelWidth = 96;
    private const double LabelGap = 2;

    private readonly DispatcherTimer _minuteTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    private readonly DispatcherTimer _staleTimer = new() { Interval = TimeSpan.FromMinutes(10) };

    private AppModel? _model;

    public GuideView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;

        _minuteTimer.Tick += (_, _) => Tick();
        _staleTimer.Tick += (_, _) => ReloadIfStale();

        Now = DateTimeOffset.Now;
        WindowStart = FloorToHalfHour(DateTimeOffset.Now);
    }

    // MARK: - Window state

    public static readonly DependencyProperty WindowStartProperty = DependencyProperty.Register(
        nameof(WindowStart),
        typeof(DateTimeOffset),
        typeof(GuideView),
        new PropertyMetadata(default(DateTimeOffset), OnWindowStartChanged));

    public static readonly DependencyProperty WindowEndProperty = DependencyProperty.Register(
        nameof(WindowEnd),
        typeof(DateTimeOffset),
        typeof(GuideView),
        new PropertyMetadata(default(DateTimeOffset)));

    /// <summary>Ticked twice a minute so "on now" highlights and the now-line advance.</summary>
    public static readonly DependencyProperty NowProperty = DependencyProperty.Register(
        nameof(Now),
        typeof(DateTimeOffset),
        typeof(GuideView),
        new PropertyMetadata(default(DateTimeOffset)));

    public DateTimeOffset WindowStart
    {
        get => (DateTimeOffset)GetValue(WindowStartProperty);
        set => SetValue(WindowStartProperty, value);
    }

    public DateTimeOffset WindowEnd
    {
        get => (DateTimeOffset)GetValue(WindowEndProperty);
        private set => SetValue(WindowEndProperty, value);
    }

    public DateTimeOffset Now
    {
        get => (DateTimeOffset)GetValue(NowProperty);
        private set => SetValue(NowProperty, value);
    }

    private static void OnWindowStartChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var view = (GuideView)d;
        view.WindowEnd = view.WindowStart + WindowLength;
        view.UpdateRuler();
        view.UpdateNowLine();
        view.UpdatePagingButtons();
    }

    /// <summary>Earliest window start the loaded data covers.</summary>
    private DateTimeOffset Earliest => _model?.GuideStart ?? DateTimeOffset.MinValue;

    /// <summary>Latest window start that still has data behind it.</summary>
    private DateTimeOffset Latest =>
        _model?.GuideStart is { } start
            ? start.AddSeconds(AppModel.GuideWindowSeconds) - WindowLength
            : DateTimeOffset.MaxValue;

    private static DateTimeOffset FloorToHalfHour(DateTimeOffset value) =>
        AppModel.FloorToHalfHour(value);

    // MARK: - Lifecycle

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_model is not null)
        {
            _model.PropertyChanged -= OnModelPropertyChanged;
            ((INotifyCollectionChanged)_model.GuideRows).CollectionChanged -= OnGuideRowsChanged;
        }

        _model = DataContext as AppModel;
        if (_model is null)
        {
            return;
        }

        _model.PropertyChanged += OnModelPropertyChanged;
        ((INotifyCollectionChanged)_model.GuideRows).CollectionChanged += OnGuideRowsChanged;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _minuteTimer.Start();
        _staleTimer.Start();
        Tick();
        LoadIfEmpty();

        // handledEventsToo: the ScrollViewer marks manipulation events handled for
        // its own panning. Guarded so a re-Loaded view doesn't stack handlers.
        if (!_swipeHooked)
        {
            _swipeHooked = true;
            RowScroller.AddHandler(
                ManipulationStartedEvent,
                new EventHandler<ManipulationStartedEventArgs>((_, _) => _swipeHandled = false),
                handledEventsToo: true);
            RowScroller.AddHandler(
                ManipulationDeltaEvent,
                new EventHandler<ManipulationDeltaEventArgs>(OnRowsManipulationDelta),
                handledEventsToo: true);
        }
    }

    private bool _swipeHooked;
    private bool _swipeHandled;

    /// <summary>
    /// Horizontal flick pages the visible window, like the chevrons.
    ///
    /// <para>Decided on Delta rather than Completed: a flick carries inertia, so
    /// Completed arrives about a second after the finger lifts and its
    /// TotalManipulation is inflated by the inertia travel.</para>
    /// </summary>
    private void OnRowsManipulationDelta(object? sender, ManipulationDeltaEventArgs e)
    {
        if (_swipeHandled)
        {
            return;
        }

        Vector translation = e.CumulativeManipulation.Translation;

        // Require a decisive horizontal gesture, so a slightly-off vertical
        // scroll doesn't jump an hour out from under the user.
        const double minimumSwipe = 80;
        if (Math.Abs(translation.X) < minimumSwipe || Math.Abs(translation.X) < Math.Abs(translation.Y) * 2)
        {
            return;
        }

        _swipeHandled = true; // one page per gesture

        // Drag content left (negative X) to move forward in time, matching the
        // direction the programmes themselves move.
        WindowStart = translation.X < 0
            ? Min(Latest, WindowStart + PageLength)
            : Max(Earliest, WindowStart - PageLength);
    }

    /// <summary>
    /// Swallow the "bounce the whole window" feedback WPF raises when a pan hits
    /// the end of the list; the guide is embedded in the shell, not a standalone
    /// scrolling surface, so wobbling the window is just noise.
    /// </summary>
    private void OnManipulationBoundaryFeedback(object sender, ManipulationBoundaryFeedbackEventArgs e) =>
        e.Handled = true;

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _minuteTimer.Stop();
        _staleTimer.Stop();
    }

    /// <summary>
    /// Re-fires when the channel list arrives from the main refresh, so a guide
    /// load that ran too early (or failed) gets another chance.
    /// </summary>
    private void OnGuideRowsChanged(object? sender, NotifyCollectionChangedEventArgs e) => LoadIfEmpty();

    private void LoadIfEmpty()
    {
        if (_model is null || !IsLoaded)
        {
            return;
        }
        if (_model.GuideRows.All(row => row.Airings.Count == 0))
        {
            _model.LoadGuide();
        }
    }

    private void OnModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(AppModel.GuideStart))
        {
            return;
        }
        // A new load started: snap the visible window to the present. The paging
        // bounds move with GuideStart, so refresh them even when the snapped
        // window start happens to be unchanged (which fires no DP callback).
        SnapToNow();
        UpdatePagingButtons();
    }

    private void Tick()
    {
        Now = DateTimeOffset.Now;
        UpdateNowLine();
    }

    /// <summary>
    /// Reload once we're into the final 4 hours of the loaded 24h window, so an
    /// app left open doesn't end up with a permanently stale guide.
    /// </summary>
    private void ReloadIfStale()
    {
        if (_model?.GuideStart is not { } start)
        {
            return;
        }
        if (DateTimeOffset.Now > start.AddSeconds(AppModel.GuideWindowSeconds - (4 * 3600)))
        {
            _model.LoadGuide();
        }
    }

    // MARK: - Paging

    private void OnPrevPage(object sender, RoutedEventArgs e) =>
        WindowStart = Max(Earliest, WindowStart - PageLength);

    private void OnNextPage(object sender, RoutedEventArgs e) =>
        WindowStart = Min(Latest, WindowStart + PageLength);

    private void OnNowPage(object sender, RoutedEventArgs e)
    {
        ReloadIfStale();
        SnapToNow();
    }

    private void SnapToNow() =>
        WindowStart = Max(Earliest, Min(Latest, FloorToHalfHour(DateTimeOffset.Now)));

    private void UpdatePagingButtons()
    {
        PrevButton.IsEnabled = WindowStart > Earliest;
        NextButton.IsEnabled = WindowStart < Latest;
    }

    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;

    // MARK: - Ruler and now-line

    private void UpdateRuler()
    {
        TextBlock[] slots = [Slot0, Slot1, Slot2, Slot3];
        for (int i = 0; i < slots.Length; i++)
        {
            slots[i].Text = WindowStart.AddMinutes(30 * i).LocalDateTime.ToString("h:mm tt");
        }
    }

    private void OnRowsHostSizeChanged(object sender, SizeChangedEventArgs e) => UpdateNowLine();

    private void UpdateNowLine()
    {
        double total = WindowLength.TotalSeconds;
        double gridWidth = RowsHost.ActualWidth - LabelWidth - LabelGap;

        if (total <= 0 || gridWidth <= 0 || Now < WindowStart || Now >= WindowEnd)
        {
            NowLine.Visibility = Visibility.Collapsed;
            return;
        }

        NowLine.Visibility = Visibility.Visible;
        NowLine.Height = Math.Max(0, RowsHost.ActualHeight);
        Canvas.SetLeft(NowLine, LabelWidth + LabelGap + ((Now - WindowStart).TotalSeconds / total * gridWidth));
        Canvas.SetTop(NowLine, 0);
    }

    // MARK: - Detail popover

    private void OnCellClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not GuideAiring airing || _model is null)
        {
            return;
        }

        // Re-open against the new target even if another cell's popover is up:
        // closing first makes Popup re-evaluate placement.
        DetailPopup.IsOpen = false;
        DetailView.Show(airing, _model, FindRow(button));
        DetailPopup.PlacementTarget = button;
        DetailPopup.IsOpen = true;
    }

    /// <summary>
    /// The cell binds to a GuideAiring, but the popover also needs the channel
    /// (to show it and to tune it) — which lives on the row above.
    /// </summary>
    private static GuideRowViewModel? FindRow(DependencyObject start)
    {
        for (DependencyObject? node = start; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is FrameworkElement { DataContext: GuideRowViewModel row })
            {
                return row;
            }
        }
        return null;
    }
}
