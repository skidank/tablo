using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using TabloTV.Core;

namespace TabloTV.App.Converters;

/// <summary>bool → Visibility. Pass "Invert" as the parameter to flip it.</summary>
public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        bool flag = value is true;
        if (parameter as string == "Invert")
        {
            flag = !flag;
        }
        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>non-null (and non-empty, for strings) → Visible. "Invert" flips it.</summary>
public sealed class NullToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        bool present = value is not null && value is not string { Length: 0 };
        if (parameter as string == "Invert")
        {
            present = !present;
        }
        return present ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is not true;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is not true;
}

/// <summary>
/// Byte counts in the Windows convention (1024-based, Explorer-style labels), so
/// the gauge agrees with what File Explorer reports for the same drive.
/// </summary>
public sealed class BytesConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        long bytes = value switch
        {
            long l => l,
            int i => i,
            _ => 0,
        };
        return Format(bytes);
    }

    public static string Format(long bytes)
    {
        string[] units = ["bytes", "KB", "MB", "GB", "TB"];
        double size = bytes;
        int unit = 0;
        while (size >= 1024 && unit < units.Length - 1)
        {
            size /= 1024;
            unit++;
        }
        return unit == 0
            ? $"{bytes:N0} {units[unit]}"
            : $"{size:0.#} {units[unit]}";
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// Storage headroom → tint. The level itself keys off absolute free space, not a
/// percentage — see <see cref="StorageSummary.Level"/>.
/// </summary>
public sealed class StorageLevelToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        string key = value switch
        {
            StorageLevel.Critical => "AppCriticalBrush",
            StorageLevel.Low => "AppWarningBrush",
            _ => "AppAccentBrush",
        };
        return Application.Current?.TryFindResource(key) as Brush ?? Brushes.Gray;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// [start, end, now] → is this airing on right now. The "now" input is ticked
/// once a minute by the guide view, which is what makes the highlight and the
/// now-line advance without re-querying the device.
/// </summary>
public sealed class IsOnNowConverter : IMultiValueConverter
{
    public object Convert(object?[] values, Type targetType, object? parameter, CultureInfo culture)
    {
        if (values.Length < 3
            || values[0] is not DateTimeOffset start
            || values[1] is not DateTimeOffset end
            || values[2] is not DateTimeOffset now)
        {
            return false;
        }
        return start <= now && now < end;
    }

    public object[] ConvertBack(object? value, Type[] targetTypes, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// Collection count → Visibility. Visible when empty; "Invert" for the opposite.
/// Bound against the collection's Count so it re-evaluates as items arrive.
/// </summary>
public sealed class EmptyToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        bool empty = value is int count && count == 0;
        if (parameter as string == "Invert")
        {
            empty = !empty;
        }
        return empty ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// [airing edge, window edge] → whether the programme runs past that edge of the
/// visible window, which is what the little chevrons in a cell indicate.
/// </summary>
public sealed class OutsideWindowConverter : IMultiValueConverter
{
    /// <summary>"Before" tests start &lt; windowStart; otherwise end &gt; windowEnd.</summary>
    public object Convert(object?[] values, Type targetType, object? parameter, CultureInfo culture)
    {
        if (values.Length < 2 || values[0] is not DateTimeOffset edge || values[1] is not DateTimeOffset bound)
        {
            return Visibility.Collapsed;
        }
        bool outside = parameter as string == "Before" ? edge < bound : edge > bound;
        return outside ? Visibility.Visible : Visibility.Collapsed;
    }

    public object[] ConvertBack(object? value, Type[] targetTypes, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Formats the visible guide window as "Fri 3:00 PM – 5:00 PM".</summary>
public sealed class WindowRangeConverter : IMultiValueConverter
{
    public object Convert(object?[] values, Type targetType, object? parameter, CultureInfo culture)
    {
        if (values.Length < 2 || values[0] is not DateTimeOffset start || values[1] is not DateTimeOffset end)
        {
            return string.Empty;
        }
        return $"{start.LocalDateTime:ddd h:mm tt} – {end.LocalDateTime:h:mm tt}";
    }

    public object[] ConvertBack(object? value, Type[] targetTypes, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Airing start/end → "3:00 PM – 3:30 PM" for the detail popover.</summary>
public sealed class AiringTimeRangeConverter : IMultiValueConverter
{
    public object Convert(object?[] values, Type targetType, object? parameter, CultureInfo culture)
    {
        if (values.Length < 2 || values[0] is not DateTimeOffset start || values[1] is not DateTimeOffset end)
        {
            return string.Empty;
        }
        return $"{start.LocalDateTime:ddd h:mm tt} – {end.LocalDateTime:h:mm tt}";
    }

    public object[] ConvertBack(object? value, Type[] targetTypes, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
