using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using TabloTV.App.ViewModels;
using TabloTV.Core;

namespace TabloTV.App.Views;

/// <summary>
/// Programme detail popover: description, and the record / series-pass actions.
/// A single instance is reused by the guide, so every load is guarded by a token
/// — a slow summary fetch must not land on the next programme the user clicks.
/// </summary>
public partial class AiringDetailView : UserControl
{
    private AppModel? _model;
    private GuideAiring? _airing;
    private GuideChannel? _channel;
    private string? _showRule;
    private int _token;

    public AiringDetailView() => InitializeComponent();

    public void Show(GuideAiring airing, AppModel model, GuideRowViewModel? row = null)
    {
        if (_airing is not null)
        {
            _airing.PropertyChanged -= OnAiringChanged;
        }

        _airing = airing;
        _model = model;
        _channel = row?.Channel;
        _showRule = null;
        int token = ++_token;

        airing.PropertyChanged += OnAiringChanged;

        TitleText.Text = airing.ShowTitle;

        SubtitleText.Text = airing.EpisodeTitle ?? string.Empty;
        SubtitleText.Visibility = airing.EpisodeTitle is null ? Visibility.Collapsed : Visibility.Visible;

        MetaText.Text = BuildMeta(airing);
        SummaryText.Text = string.Empty;
        SummaryText.Visibility = Visibility.Collapsed;

        WatchButton.Visibility = IsOnNow(airing) && _channel is not null
            ? Visibility.Visible
            : Visibility.Collapsed;

        SeriesMenu.Visibility = Visibility.Collapsed;
        UpdateRecordButton();

        _ = LoadDetailAsync(airing, model, token);
    }

    private string BuildMeta(GuideAiring airing)
    {
        var parts = new List<string>(2);
        if (airing.Start is { } start && airing.End is { } end)
        {
            parts.Add($"{start.LocalDateTime:ddd h:mm tt} – {end.LocalDateTime:h:mm tt}");
        }
        if (_channel is { } channel)
        {
            parts.Add($"{channel.Channel.DisplayNumber} {channel.Channel.DisplayName}");
        }
        return string.Join("   ", parts);
    }

    private static bool IsOnNow(GuideAiring airing)
    {
        if (airing.Start is not { } start || airing.End is not { } end)
        {
            return false;
        }
        DateTimeOffset now = DateTimeOffset.Now;
        return start <= now && now < end;
    }

    private async Task LoadDetailAsync(GuideAiring airing, AppModel model, int token)
    {
        string? summary = null;
        try
        {
            summary = await model.Client.AiringSummaryAsync(airing.Path);
        }
        catch (Exception)
        {
            // A missing description just leaves the block empty.
        }

        if (token != _token)
        {
            return;
        }
        if (!string.IsNullOrEmpty(summary))
        {
            SummaryText.Text = summary;
            SummaryText.Visibility = Visibility.Visible;
        }

        if (airing.ShowPath is not { } showPath)
        {
            return;
        }
        try
        {
            string? rule = await model.Client.ShowRuleAsync(showPath);
            if (token != _token)
            {
                return;
            }
            _showRule = rule;
            UpdateSeriesMenu();
        }
        catch (Exception)
        {
            // Parity with macOS, which uses `try?` and marks the rule loaded
            // regardless: an unreadable rule still offers Record All / Record
            // New, and only "Cancel Series Pass" is withheld. Hiding the whole
            // menu made the series-pass feature silently unreachable, since this
            // call never surfaces in the error banner.
            //
            // The token re-check is essential: one AiringDetailView instance is
            // reused for every cell, so without it a slow failing fetch for
            // programme A would reveal the menu on programme B's popover — and
            // SetRule would then PATCH B's show path.
            if (token != _token)
            {
                return;
            }
            _showRule = null;
            UpdateSeriesMenu();
        }
    }

    private void UpdateSeriesMenu()
    {
        SeriesMenu.Visibility = Visibility.Visible;
        SeriesRoot.Header = _showRule switch
        {
            "all" => "Pass: All",
            "new" => "Pass: New",
            _ => "Series",
        };

        bool hasPass = _showRule is "all" or "new";
        SeriesSeparator.Visibility = hasPass ? Visibility.Visible : Visibility.Collapsed;
        CancelPassItem.Visibility = hasPass ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnAiringChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(GuideAiring.Schedule) or nameof(GuideAiring.IsScheduled))
        {
            UpdateRecordButton();
        }
    }

    private void UpdateRecordButton()
    {
        if (_airing is null)
        {
            return;
        }
        // A conflicted airing is still scheduled — the button must offer to cancel.
        bool scheduled = _airing.IsScheduled || _airing.IsConflicted;
        RecordLabel.Text = scheduled
            ? _airing.IsConflicted ? "Cancel Recording (Conflict)" : "Cancel Recording"
            : "Record";
        RecordDot.Opacity = scheduled ? 1.0 : 0.45;
    }

    private void OnWatch(object sender, RoutedEventArgs e)
    {
        if (_model is null || _channel is not { } channel)
        {
            return;
        }
        _model.Play(new WatchTarget(
            channel.Path,
            $"{channel.Channel.DisplayNumber} {channel.Channel.DisplayName}",
            IsLive: true));
        Close();
    }

    private async void OnToggleRecord(object sender, RoutedEventArgs e)
    {
        if (_model is null || _airing is null)
        {
            return;
        }
        RecordButton.IsEnabled = false;
        try
        {
            await _model.ToggleScheduleAsync(_airing);
        }
        finally
        {
            RecordButton.IsEnabled = true;
        }
        UpdateRecordButton();
    }

    private void OnRecordAll(object sender, RoutedEventArgs e) => SetRule("all");

    private void OnRecordNew(object sender, RoutedEventArgs e) => SetRule("new");

    private void OnCancelPass(object sender, RoutedEventArgs e) => SetRule("none");

    private async void SetRule(string rule)
    {
        if (_model is null || _airing?.ShowPath is not { } showPath)
        {
            return;
        }
        int token = _token;
        string? newRule = await _model.SetShowRuleAsync(rule, showPath);
        if (token != _token || newRule is null)
        {
            return;
        }
        _showRule = newRule;
        UpdateSeriesMenu();
    }

    private void Close()
    {
        if (Parent is System.Windows.Controls.Primitives.Popup popup)
        {
            popup.IsOpen = false;
        }
    }
}
