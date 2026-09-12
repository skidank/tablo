using System.Windows;
using System.Windows.Controls;
using TabloTV.Core;

namespace TabloTV.App.Controls;

/// <summary>
/// Lays out a channel row's program cells proportionally across the visible time
/// window — the WPF counterpart of the macOS grid's GeometryReader/ZStack
/// positioning.
///
/// <para>Cells outside the window are arranged to zero size rather than filtered
/// out of the collection: the whole 24h of loaded airings stays bound, so paging
/// the window an hour is a re-arrange rather than a rebuild of every row's
/// visual tree.</para>
/// </summary>
public sealed class GuideRowPanel : Panel
{
    /// <summary>Gap between adjacent cells.</summary>
    private const double CellGap = 2;

    /// <summary>
    /// Minimum width for a sliver cell, so a short programme stays reachable.
    /// Driven by the current input device — 12px is fine for a mouse but is not
    /// a tappable target, so touch raises it (see App.ApplyInputMetrics).
    /// </summary>
    public static readonly DependencyProperty MinimumCellWidthProperty = DependencyProperty.Register(
        nameof(MinimumCellWidth),
        typeof(double),
        typeof(GuideRowPanel),
        new FrameworkPropertyMetadata(
            12.0,
            FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange));

    public double MinimumCellWidth
    {
        get => (double)GetValue(MinimumCellWidthProperty);
        set => SetValue(MinimumCellWidthProperty, value);
    }

    public static readonly DependencyProperty WindowStartProperty = DependencyProperty.Register(
        nameof(WindowStart),
        typeof(DateTimeOffset),
        typeof(GuideRowPanel),
        new FrameworkPropertyMetadata(
            default(DateTimeOffset),
            FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange));

    public static readonly DependencyProperty WindowEndProperty = DependencyProperty.Register(
        nameof(WindowEnd),
        typeof(DateTimeOffset),
        typeof(GuideRowPanel),
        new FrameworkPropertyMetadata(
            default(DateTimeOffset),
            FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange));

    public DateTimeOffset WindowStart
    {
        get => (DateTimeOffset)GetValue(WindowStartProperty);
        set => SetValue(WindowStartProperty, value);
    }

    public DateTimeOffset WindowEnd
    {
        get => (DateTimeOffset)GetValue(WindowEndProperty);
        set => SetValue(WindowEndProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        // Measure each child at the width it will actually be arranged to, so
        // TextBlock trimming produces an ellipsis instead of clipping mid-glyph.
        double width = double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width;
        double height = double.IsInfinity(availableSize.Height) ? 0 : availableSize.Height;

        foreach (UIElement child in InternalChildren)
        {
            Rect rect = RectFor(child, width, height);
            child.Measure(new Size(rect.Width, rect.Height));
        }
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (UIElement child in InternalChildren)
        {
            child.Arrange(RectFor(child, finalSize.Width, finalSize.Height));
        }
        return finalSize;
    }

    /// <summary>
    /// A zero-size rect at the origin — <b>not</b> <see cref="Rect.Empty"/>,
    /// whose location is positive infinity and which Arrange rejects.
    /// </summary>
    private static readonly Rect Hidden = new(0, 0, 0, 0);

    private Rect RectFor(UIElement child, double width, double height)
    {
        double total = (WindowEnd - WindowStart).TotalSeconds;
        if (total <= 0 || width <= 0
            || child is not FrameworkElement element
            || element.DataContext is not GuideAiring airing
            || airing.Start is not { } start
            || airing.End is not { } end
            || end <= WindowStart || start >= WindowEnd)
        {
            return Hidden;
        }

        DateTimeOffset clampedStart = start < WindowStart ? WindowStart : start;
        DateTimeOffset clampedEnd = end > WindowEnd ? WindowEnd : end;

        double rawX = (clampedStart - WindowStart).TotalSeconds / total * width;
        double rawWidth = ((clampedEnd - clampedStart).TotalSeconds / total * width) - CellGap;

        // Keep minimum-width sliver cells inside the row.
        double cellWidth = Math.Min(Math.Max(rawWidth, MinimumCellWidth), width);
        double x = Math.Min(Math.Max(rawX, 0), width - cellWidth);
        return new Rect(x, 0, cellWidth, height);
    }
}
