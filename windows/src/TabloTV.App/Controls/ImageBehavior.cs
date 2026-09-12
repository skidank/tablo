using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using TabloTV.Core;

namespace TabloTV.App.Controls;

/// <summary>
/// Loads a recording snapshot into an <see cref="Image"/> from a URL.
///
/// <para>WPF's built-in remote <c>BitmapImage.UriSource</c> can't be used: it
/// fetches through its own HTTP stack, which sends no User-Agent, and the Tablo
/// answers any such request with <c>403 forbidden</c>. So the fetch goes through
/// the same configured client as the rest of the app.</para>
/// </summary>
public static class ImageBehavior
{
    private static readonly HttpClient Http = TabloClient.CreateHttpClient(TimeSpan.FromSeconds(20));

    /// <summary>
    /// Decoded thumbnails, keyed by URL. Snapshots are small and the list is
    /// re-scrolled constantly under virtualization, so re-fetching per recycle
    /// would hammer the device; the cap keeps a long library from growing this
    /// without bound.
    /// </summary>
    private static readonly Dictionary<Uri, BitmapImage> Cache = [];
    private static readonly Queue<Uri> CacheOrder = new();
    private const int MaxCachedImages = 300;

    public static readonly DependencyProperty SourceUriProperty = DependencyProperty.RegisterAttached(
        "SourceUri",
        typeof(Uri),
        typeof(ImageBehavior),
        new PropertyMetadata(null, OnSourceUriChanged));

    public static void SetSourceUri(DependencyObject element, Uri? value) =>
        element.SetValue(SourceUriProperty, value);

    public static Uri? GetSourceUri(DependencyObject element) =>
        (Uri?)element.GetValue(SourceUriProperty);

    private static async void OnSourceUriChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Image image)
        {
            return;
        }

        image.Source = null;
        if (e.NewValue is not Uri uri)
        {
            return;
        }

        if (Cache.TryGetValue(uri, out BitmapImage? cached))
        {
            image.Source = cached;
            return;
        }

        try
        {
            byte[] data = await Http.GetByteArrayAsync(uri);

            // The container may have been recycled onto a different recording
            // while this was in flight — dropping the result is correct, and
            // stops a fast scroll from flashing the wrong thumbnail.
            if (!ReferenceEquals(GetSourceUri(image), uri))
            {
                return;
            }

            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = new MemoryStream(data);
            // Snapshots are displayed at 120px wide; decoding at full size would
            // hold megabytes per row for no visible gain.
            bitmap.DecodePixelWidth = 240;
            bitmap.EndInit();
            bitmap.Freeze();

            Remember(uri, bitmap);
            image.Source = bitmap;
        }
        catch (Exception)
        {
            // No thumbnail: the placeholder behind it stays visible.
        }
    }

    private static void Remember(Uri uri, BitmapImage bitmap)
    {
        if (Cache.ContainsKey(uri))
        {
            return;
        }
        Cache[uri] = bitmap;
        CacheOrder.Enqueue(uri);
        while (CacheOrder.Count > MaxCachedImages)
        {
            Cache.Remove(CacheOrder.Dequeue());
        }
    }
}
