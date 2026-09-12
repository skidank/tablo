using System.Globalization;

namespace TabloTV.Core;

/// <summary>
/// The Tablo emits ISO-8601 both with and without seconds
/// ("2026-06-10T16:00Z" / "2026-06-10T16:00:30Z"). Always UTC.
/// </summary>
public static class TabloDates
{
    private static readonly string[] Formats =
    [
        "yyyy-MM-dd'T'HH:mm:ss'Z'",
        "yyyy-MM-dd'T'HH:mm'Z'",
    ];

    private const DateTimeStyles Styles = DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal;

    public static DateTimeOffset? Parse(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        foreach (string format in Formats)
        {
            if (DateTimeOffset.TryParseExact(text, format, CultureInfo.InvariantCulture, Styles, out DateTimeOffset parsed))
            {
                return parsed;
            }
        }
        return null;
    }

    /// <summary>Format for <c>start=</c> query parameters, e.g. "2026-06-11T03:30Z".</summary>
    public static string QueryString(DateTimeOffset date) =>
        date.ToUniversalTime().ToString(Formats[1], CultureInfo.InvariantCulture);
}
