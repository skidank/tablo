using TabloTV.App.Mvvm;
using TabloTV.Core;

namespace TabloTV.App.ViewModels;

/// <summary>
/// One channel row in the guide grid. Rows exist as soon as the channel list is
/// known — program cells fill in per channel as guide data arrives, so the grid
/// is never a blank screen while 25 channels load.
/// </summary>
public sealed class GuideRowViewModel : ObservableObject
{
    private readonly AppModel _model;

    public GuideRowViewModel(GuideChannel channel, AppModel model)
    {
        Channel = channel;
        _model = model;
        WatchCommand = new RelayCommand(Watch);
    }

    public GuideChannel Channel { get; }

    public string DisplayNumber => Channel.Channel.DisplayNumber;

    public string DisplayName => Channel.Channel.DisplayName;

    public string WatchTooltip => $"Watch {Channel.Channel.DisplayName}";

    private IReadOnlyList<GuideAiring> _airings = [];
    public IReadOnlyList<GuideAiring> Airings
    {
        get => _airings;
        set
        {
            _airings = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsAwaitingData));
        }
    }

    /// <summary>Drives the per-row spinner while this channel's cells are still loading.</summary>
    public bool IsAwaitingData => _airings.Count == 0;

    public RelayCommand WatchCommand { get; }

    /// <summary>
    /// Tunes straight from the channel label — works even before this row's
    /// guide data has arrived.
    /// </summary>
    private void Watch() => _model.Play(new WatchTarget(
        Channel.Path,
        $"{Channel.Channel.DisplayNumber} {Channel.Channel.DisplayName}",
        IsLive: true));
}
