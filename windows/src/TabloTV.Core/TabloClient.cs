using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TabloTV.Core;

/// <summary>
/// REST plumbing for a legacy Tablo's local API on port 8885. Stateless — one
/// instance per call site, built from the current host, exactly like the Swift
/// struct it's ported from.
/// </summary>
public sealed partial class TabloClient
{
    public const int ApiPort = 8885;

    public string Host { get; }

    public TabloClient(string host) => Host = host;

    /// <summary>
    /// The firmware rejects any request without a User-Agent —
    /// <c>403 "User-Agent header missing or invalid"</c> — but accepts any
    /// non-empty value. URLSession supplies one automatically, which is why the
    /// macOS app never had to set it; HttpClient sends none by default, so every
    /// client here must opt in or nothing works at all.
    /// </summary>
    public const string UserAgent = "TabloTV-Windows/1.0";

    /// <summary>
    /// Shared for connection pooling. The device gets slow to respond while it's
    /// serving large download chunks, hence the generous timeout.
    /// </summary>
    private static readonly HttpClient Http = CreateHttpClient(TimeSpan.FromSeconds(30));

    public static HttpClient CreateHttpClient(TimeSpan timeout, int maxConnectionsPerServer = 8)
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            // The Tablo is a small embedded server; don't stampede it.
            MaxConnectionsPerServer = maxConnectionsPerServer,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            AutomaticDecompression = DecompressionMethods.None,
        };
        var client = new HttpClient(handler) { Timeout = timeout };
        client.DefaultRequestHeaders.Add("User-Agent", UserAgent);
        return client;
    }

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Converters = { new LossyConverterFactory() },
        // Object paths and titles are plain ASCII-ish; nothing here is written
        // to HTML, so the default escaping is fine. Numbers stay strict so a
        // malformed field fails the item (and Lossy drops it) rather than
        // silently coercing.
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>
    /// Tolerates junk the user might paste into Settings: whitespace, a scheme
    /// prefix, a trailing slash/path, or an explicit port.
    /// </summary>
    private Uri BaseUri()
    {
        // Host can be null in practice: a hand-edited (or truncated) settings.json
        // with `"TabloHost": null` deserializes straight through the setter, and a
        // bare Trim() would then NRE past the readable-error guard below.
        string h = Host?.Trim() ?? string.Empty;
        int scheme = h.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0)
        {
            h = h[(scheme + 3)..];
        }
        int slash = h.IndexOf('/');
        if (slash >= 0)
        {
            h = h[..slash];
        }
        int colon = h.IndexOf(':');
        if (colon >= 0)
        {
            h = h[..colon];
        }

        h = NormalizeDottedQuad(h);

        // Never build a URL from unvalidated user input: an empty or malformed
        // host must surface as a readable error, not an exception from deep
        // inside the HTTP stack.
        if (h.Length == 0 || Uri.CheckHostName(h) == UriHostNameType.Unknown)
        {
            throw InvalidHost();
        }

        try
        {
            return new UriBuilder("http", h, ApiPort).Uri;
        }
        catch (UriFormatException)
        {
            // CheckHostName accepts some strings UriBuilder then rejects while
            // IDN-encoding them — an unpaired UTF-16 surrogate, for instance.
            // Must still be the readable error, not an escaping exception:
            // ImageUri's contract is "returns null, never throws".
            throw InvalidHost();
        }
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^\d{1,3}(\.\d{1,3}){3}$")]
    private static partial System.Text.RegularExpressions.Regex DottedQuad();

    /// <summary>
    /// Strip leading zeros from a dotted-quad host.
    ///
    /// <para>.NET applies BSD <c>inet_aton</c> semantics to IPv4 literals: an
    /// octet with a leading zero is read as <b>octal</b>, and Uri silently
    /// canonicalises the host to the reinterpreted address — so
    /// <c>192.168.50.027</c> becomes <c>192.168.50.23</c> and every request goes
    /// to the wrong machine, while the error banner still names the address the
    /// user typed. macOS' resolver is lenient, so the same value typed into the
    /// Mac app works; routers commonly zero-pad octets in their DHCP tables.</para>
    ///
    /// <para>Matched on string shape rather than on <see cref="Uri.CheckHostName"/>:
    /// for <c>192.168.50.08</c> the octet is invalid octal, so CheckHostName
    /// reports Dns and the literal would be handed to the resolver as a hostname.</para>
    /// </summary>
    private string NormalizeDottedQuad(string host)
    {
        if (!DottedQuad().IsMatch(host))
        {
            return host;
        }

        string[] parts = host.Split('.');
        var octets = new int[4];
        for (int i = 0; i < 4; i++)
        {
            // TryParse, not Parse: the regex's \d matches any Unicode decimal
            // digit (full-width, Arabic-Indic), which int.Parse rejects with a
            // FormatException — sailing past InvalidHost() and breaking
            // ImageUri's "returns null, never throws" contract.
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out octets[i])
                || octets[i] > 255)
            {
                throw InvalidHost();
            }
        }
        return string.Join('.', octets);
    }

    /// <summary>Always reports the address the user actually typed, not the sanitised form.</summary>
    private TabloException InvalidHost() =>
        new($"“{Host}” is not a valid Tablo address. Enter the device's IP, e.g. 192.168.50.27.");

    public Uri? ImageUri(int id)
    {
        try
        {
            return new Uri(BaseUri(), $"images/{id}");
        }
        catch (TabloException)
        {
            return null;
        }
    }

    public Task<ServerInfo> ServerInfoAsync(CancellationToken ct = default) =>
        GetAsync<ServerInfo>("/server/info", ct);

    public async Task<List<GuideChannel>> ChannelsAsync(CancellationToken ct = default)
    {
        List<string> paths = await GetAsync<List<string>>("/guide/channels", ct).ConfigureAwait(false);
        Dictionary<string, GuideChannel> byPath = await BatchAsync<GuideChannel>(paths, ct).ConfigureAwait(false);
        return byPath.Values
            .OrderBy(c => c.Channel.Major)
            .ThenBy(c => c.Channel.Minor)
            .ToList();
    }

    /// <summary>
    /// Storage totals. Lossy per-element so one odd drive entry (e.g. a USB disk
    /// mid-format) can't blank the whole reading.
    /// </summary>
    public async Task<List<HardDrive>> HardDrivesAsync(CancellationToken ct = default)
    {
        List<Lossy<HardDrive>> lossy = await GetAsync<List<Lossy<HardDrive>>>("/server/harddrives", ct)
            .ConfigureAwait(false);
        return lossy.Select(l => l.Value).OfType<HardDrive>().ToList();
    }

    public async Task<List<RecordingEpisode>> RecordingsAsync(CancellationToken ct = default)
    {
        List<string> paths = await GetAsync<List<string>>("/recordings/airings", ct).ConfigureAwait(false);
        Dictionary<string, RecordingEpisode> byPath = await BatchAsync<RecordingEpisode>(paths, ct)
            .ConfigureAwait(false);
        // Ordinal string compare on the raw ISO datetime, like the Swift version.
        return byPath.Values
            .OrderByDescending(r => r.AiringDetails?.Datetime ?? string.Empty, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Grid data: all airings on one channel within a time window. Lossy
    /// per-element decode so one odd airing can't blank the whole channel.
    /// </summary>
    public async Task<List<GuideAiring>> GuideAiringsAsync(
        int channelId,
        DateTimeOffset start,
        int durationSeconds,
        CancellationToken ct = default)
    {
        List<Lossy<GuideAiring>> lossy = await GetAsync<List<Lossy<GuideAiring>>>(
            $"/views/livetv/channels/{channelId}?start={TabloDates.QueryString(start)}&duration={durationSeconds}",
            ct).ConfigureAwait(false);
        List<GuideAiring> airings = lossy.Select(l => l.Value).OfType<GuideAiring>().ToList();

        // Sports events come back from this view with no airing_details at all
        // (no start time/duration), which would drop them from the grid. The
        // full object via /batch has the times — merge those in.
        List<GuideAiring> missing = airings.Where(a => a.AiringDetails?.Datetime is null).ToList();
        if (missing.Count > 0)
        {
            try
            {
                Dictionary<string, GuideAiring> full =
                    await BatchAsync<GuideAiring>(missing.Select(a => a.Path).ToList(), ct).ConfigureAwait(false);
                foreach (GuideAiring airing in missing)
                {
                    if (!full.TryGetValue(airing.Path, out GuideAiring? fullAiring))
                    {
                        continue;
                    }
                    airing.AiringDetails = fullAiring.AiringDetails;
                    airing.Event ??= fullAiring.Event;
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // Best effort, exactly like the Swift `try?`: a failed merge
                // costs those cells, not the channel.
            }
        }
        return airings;
    }

    /// <summary>Episode/event description, fetched lazily for the guide popover.</summary>
    public async Task<string?> AiringSummaryAsync(string path, CancellationToken ct = default)
    {
        GuideAiringDetail detail = await GetAsync<GuideAiringDetail>(path, ct).ConfigureAwait(false);
        return detail.Summary;
    }

    /// <summary>
    /// Schedule or cancel a recording of a guide airing. Returns the new
    /// schedule state. Same call the official Kodi addon makes.
    /// </summary>
    public async Task<ScheduleInfo?> SetScheduledAsync(bool on, string airingPath, CancellationToken ct = default)
    {
        byte[] data = await RawAsync(HttpMethod.Patch, airingPath, JsonBody(new { scheduled = on }), ct)
            .ConfigureAwait(false);
        return TryDecode<GuideAiring>(data)?.Schedule;
    }

    /// <summary>Everything queued to record (including conflicts), soonest first.</summary>
    public async Task<List<GuideAiring>> ScheduledAiringsAsync(CancellationToken ct = default)
    {
        List<string> scheduled = await GetAsync<List<string>>("/guide/airings?state=scheduled", ct)
            .ConfigureAwait(false);
        List<string> conflicted;
        try
        {
            conflicted = await GetAsync<List<string>>("/guide/airings?state=conflicted", ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            conflicted = [];
        }

        var paths = new HashSet<string>(scheduled, StringComparer.Ordinal);
        paths.UnionWith(conflicted);
        Dictionary<string, GuideAiring> byPath = await BatchAsync<GuideAiring>([.. paths], ct).ConfigureAwait(false);
        return byPath.Values
            .OrderBy(a => a.AiringDetails?.Datetime ?? string.Empty, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>Current series-pass rule for a show: "all", "new", or "none".</summary>
    public async Task<string?> ShowRuleAsync(string path, CancellationToken ct = default)
    {
        ShowScheduleInfo info = await GetAsync<ShowScheduleInfo>(path, ct).ConfigureAwait(false);
        return info.ScheduleRule;
    }

    /// <summary>
    /// Set a series-pass rule ("all" / "new" / "none"). Verified against the
    /// device: PATCH {show path} {"schedule": rule}.
    /// </summary>
    public async Task<string?> SetShowRuleAsync(string rule, string path, CancellationToken ct = default)
    {
        byte[] data = await RawAsync(HttpMethod.Patch, path, JsonBody(new { schedule = rule }), ct)
            .ConfigureAwait(false);
        return TryDecode<ShowScheduleInfo>(data)?.ScheduleRule;
    }

    public async Task<WatchSession> WatchAsync(string path, CancellationToken ct = default)
    {
        byte[] data = await RawAsync(HttpMethod.Post, path + "/watch", null, ct).ConfigureAwait(false);
        return Decode<WatchSession>(data, path + "/watch");
    }

    public Task DeleteRecordingAsync(string path, CancellationToken ct = default) =>
        RawAsync(HttpMethod.Delete, path, null, ct);

    // Verified against the device and the official Kodi addon: user_info updates
    // are a PATCH to the recording path with top-level keys.
    public Task SetPositionAsync(int seconds, string path, CancellationToken ct = default) =>
        RawAsync(HttpMethod.Patch, path, JsonBody(new { position = seconds }), ct);

    public Task MarkWatchedAsync(string path, CancellationToken ct = default) =>
        RawAsync(HttpMethod.Patch, path, JsonBody(new { watched = true }), ct);

    /// <summary>
    /// First variant URI in an HLS master playlist, resolved absolute. The
    /// Tablo's masters carry exactly one variant; both the player's session
    /// keepalive and the downloader need it.
    /// </summary>
    public static async Task<Uri?> FirstVariantAsync(Uri masterUri, CancellationToken ct = default)
    {
        string text;
        try
        {
            text = await Http.GetStringAsync(masterUri, ct).ConfigureAwait(false);
        }
        catch (TaskCanceledException e) when (!ct.IsCancellationRequested)
        {
            // HttpClient reports its own timeout as TaskCanceledException — an
            // OperationCanceledException carrying an *uncancelled* token. Callers
            // treat cancellation as a silent channel-surf, so letting a timeout
            // through unconverted strands the player on "Starting stream…" with
            // no error and no Retry. RawAsync already does this for :8885; this
            // is the same conversion for the :80 stream server.
            throw new TabloException($"The Tablo at {masterUri.Host} didn't respond in time.", e);
        }
        foreach (string rawLine in text.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length > 0 && !line.StartsWith('#'))
            {
                return Uri.TryCreate(masterUri, line, out Uri? resolved) ? resolved : null;
            }
        }
        return null;
    }

    /// <summary>
    /// Parse an <c>#EXT-X-BYTERANGE:</c> line's value: <c>length[@offset]</c>.
    /// The offset is optional — per the HLS spec a missing one continues after
    /// the previous range of the same resource. Shared by the downloader and the
    /// live proxy.
    /// </summary>
    public static (long Length, long? Offset)? ParseByteRange(string line)
    {
        const string prefix = "#EXT-X-BYTERANGE:";
        if (!line.StartsWith(prefix, StringComparison.Ordinal))
        {
            return null;
        }

        string[] parts = line[prefix.Length..].Split('@');
        if (parts.Length == 0 || !long.TryParse(parts[0].Trim(), out long length))
        {
            return null;
        }
        long? offset = parts.Length > 1 && long.TryParse(parts[1].Trim(), out long parsed) ? parsed : null;
        return (length, offset);
    }

    // MARK: - Plumbing

    private async Task<T> GetAsync<T>(string path, CancellationToken ct)
    {
        byte[] data = await RawAsync(HttpMethod.Get, path, null, ct).ConfigureAwait(false);
        return Decode<T>(data, path);
    }

    private async Task<Dictionary<string, T>> BatchAsync<T>(
        IReadOnlyList<string> paths,
        CancellationToken ct,
        int chunkSize = 50)
    {
        var result = new Dictionary<string, T>(StringComparer.Ordinal);
        for (int index = 0; index < paths.Count; index += chunkSize)
        {
            string[] chunk = paths.Skip(index).Take(chunkSize).ToArray();
            HttpContent body = JsonBody(chunk);
            byte[] data = await RawAsync(HttpMethod.Post, "/batch", body, ct).ConfigureAwait(false);
            var decoded = Decode<Dictionary<string, Lossy<T>>>(data, "/batch");
            foreach ((string key, Lossy<T> value) in decoded)
            {
                if (value.Value is { } item)
                {
                    result[key] = item;
                }
            }
        }
        return result;
    }

    private async Task<byte[]> RawAsync(HttpMethod method, string path, HttpContent? body, CancellationToken ct)
    {
        Uri baseUri = BaseUri();
        if (!Uri.TryCreate(baseUri.AbsoluteUri.TrimEnd('/') + path, UriKind.Absolute, out Uri? uri))
        {
            throw new TabloException($"Bad URL for {path}");
        }

        using var request = new HttpRequestMessage(method, uri) { Content = body };
        HttpResponseMessage response;
        try
        {
            response = await Http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct)
                .ConfigureAwait(false);
        }
        catch (HttpRequestException e)
        {
            throw new TabloException(
                $"Couldn't reach the Tablo at {Host}. Check it's powered on and on the same network. ({e.Message})", e);
        }
        catch (TaskCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new TabloException($"The Tablo at {Host} didn't respond in time.", e);
        }

        using (response)
        {
            byte[] data = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                string detail = Encoding.UTF8.GetString(data);
                throw new TabloException($"Tablo returned {(int)response.StatusCode} for {path}. {detail}");
            }
            return data;
        }
    }

    private static HttpContent JsonBody<T>(T value)
    {
        string json = JsonSerializer.Serialize(value, JsonOptions);
        return new StringContent(json, Encoding.UTF8, "application/json");
    }

    private static T Decode<T>(byte[] data, string path)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(data, JsonOptions)
                   ?? throw new TabloException($"Tablo returned an empty response for {path}.");
        }
        catch (JsonException e)
        {
            throw new TabloException($"Couldn't read the Tablo's response for {path}. ({e.Message})", e);
        }
    }

    /// <summary>Best-effort decode for PATCH replies, whose shape varies by firmware.</summary>
    private static T? TryDecode<T>(byte[] data) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(data, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
