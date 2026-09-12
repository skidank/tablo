using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;

namespace TabloTV.Core;

/// <summary>
/// A tiny in-process HLS proxy on <c>127.0.0.1</c> that makes live playback
/// usable over a high-latency link (e.g. a VPN back home).
///
/// <para><b>The problem.</b> Over a VPN the LAN's assumptions break in two ways:
/// (1) the Tablo serves live TV as a <i>growing</i> event playlist — every
/// 1-second segment since tune-in stays listed, so the media playlist is
/// hundreds of KB and grows forever, and the player re-downloads the whole thing
/// on every ~1s reload; (2) far more importantly, each 1-second segment is a
/// separate HTTP request and the device answers each with a fixed ~250ms latency
/// (measured; not fixable with keep-alive). Many tiny requests never fill the
/// pipe — real per-segment throughput is ~5 Mbps, below the stream bitrate, so
/// playback falls behind and stalls. A single <i>large</i> read of the same bytes
/// gets ~30 Mbps, because the per-request latency is amortized.</para>
///
/// <para><b>The fix.</b> This proxy sits between the player and the Tablo,
/// entirely in-process on loopback. It fetches the Tablo playlist
/// <i>incrementally</i> with HTTP <c>Range</c> (after the first load only
/// newly-appended bytes cross the VPN) and re-serves it from localhost —
/// verbatim, not windowed, so the player sees the same growing, stable-timeline
/// playlist as the device and the live-edge/scrub math holds; and it reads
/// segment data (<c>segw.ts</c>) ahead of the play head in <i>large sequential
/// batches</i> into a bounded local ring buffer, then serves the player's many
/// small byte-range requests instantly from that buffer.</para>
///
/// <para>So the VPN sees a few big efficient transfers instead of hundreds of
/// small latency-bound ones. A direct-fetch fallback (see
/// <see cref="SegmentReader.DataAsync"/>) keeps playback correct even when a
/// request falls outside the buffer, so the optimization can never make things
/// <i>worse</i> than fetching straight from the device. Recordings are finite,
/// static playlists and play straight from the Tablo without this.</para>
/// </summary>
public sealed class LivePlaylistProxy : IDisposable
{
    private readonly Uri _masterUri;
    private readonly HttpClient _http;
    private readonly CancellationTokenSource _cts = new();

    private TcpListener? _listener;
    private PlaylistCache? _cache;
    private SegmentReader? _reader;
    private int _stopped;

    /// <summary>
    /// Cap on an HTTP request head we'll buffer before giving up — bodyless GETs
    /// are tiny; anything larger is a stuck or hostile connection.
    /// </summary>
    private const int MaxRequestHead = 32 * 1024;

    public LivePlaylistProxy(Uri master)
    {
        _masterUri = master;
        // One big read at a time is the whole point; allow a couple in flight.
        // The timeout is a total per-request budget, sized for a 16 MB batch on a
        // slow link rather than for a single small segment.
        _http = TabloClient.CreateHttpClient(TimeSpan.FromSeconds(45), maxConnectionsPerServer: 4);
    }

    /// <summary>
    /// Resolve the Tablo variant, bind a loopback-only listener, and return the
    /// <c>http://127.0.0.1:&lt;port&gt;/live.m3u8</c> URL to hand to the player.
    /// Transactional: on any throw the listener is closed and no background task
    /// is left running.
    /// </summary>
    public async Task<Uri> StartAsync(CancellationToken ct = default)
    {
        // The whole method is transactional, not just the bind: the *most*
        // likely failure is the variant fetch (device hiccup, 403, no variant),
        // and leaving that outside the try leaked _http and _cts on every one.
        try
        {
            Uri variant = await TabloClient.FirstVariantAsync(_masterUri, ct).ConfigureAwait(false)
                          ?? throw new TabloException("Live stream has no variant playlist.");

            var cache = new PlaylistCache(variant, _http);
            var reader = new SegmentReader(_http);
            _cache = cache;
            _reader = reader;

            // Bind loopback only, so the proxy isn't reachable from the LAN/VPN.
            // Assigned before Start(): TcpListener only unwinds its socket when
            // Listen fails, so a failed Bind would otherwise leave an open socket
            // that Stop()'s `_listener?.Stop()` could never reach.
            var listener = new TcpListener(IPAddress.Loopback, 0);
            _listener = listener;
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;

            // Start accepting and reading ahead only now that we're bound and
            // returning a URL, so a throw above can never leak a task.
            //
            // The token is read here, not inside the lambdas: those run on the
            // pool after StartAsync returns, and a caller that stops the proxy
            // immediately (the channel-surf guard does exactly that) can dispose
            // the source first — CancellationTokenSource.Token throws once
            // disposed. A token struct captured before disposal stays readable
            // and simply reports "already cancelled".
            CancellationToken token = _cts.Token;
            _ = Task.Run(() => AcceptLoopAsync(listener, token), CancellationToken.None);
            _ = Task.Run(() => reader.RunAsync(token), CancellationToken.None);

            return new Uri($"http://127.0.0.1:{port}/live.m3u8");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Must stay distinguishable: PlayerWindow.StartAsync treats
            // cancellation as a silent channel-surf and anything else as a
            // user-visible banner. Wrapping this would make every surf shout.
            //
            // The token check is what makes it a *cancel* rather than "any
            // OperationCanceledException": HttpClient's timeout is also an OCE,
            // and without this filter a slow device took the silent path and
            // wedged the player with no error and no Retry.
            Stop();
            throw;
        }
        catch (Exception e)
        {
            Stop();
            throw new TabloException($"Couldn't start the local stream proxy. ({e.Message})", e);
        }
    }

    public void Stop()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
        {
            return;
        }
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        try
        {
            _listener?.Stop();
        }
        catch (SocketException)
        {
        }
        _listener = null;
        _http.Dispose();
        _cts.Dispose();
    }

    public void Dispose() => Stop();

    // MARK: - Connection handling

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not ObjectDisposedException
                                      && e is not OperationCanceledException
                                      && !ct.IsCancellationRequested
                                      && Volatile.Read(ref _stopped) == 0)
            {
                // A peer that resets a connection still sitting in the backlog
                // makes `accept` itself fail (WSAECONNRESET/WSAECONNABORTED) —
                // and the player closes connections aggressively on every seek.
                // Treating that as fatal used to kill the accept loop for good
                // while the listener stayed bound, so subsequent requests
                // completed their handshake and then hung forever.
                try
                {
                    await Task.Delay(50, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                continue;
            }
            catch (Exception)
            {
                // Cancelled, disposed, or the listener really is gone.
                return;
            }
            _ = Task.Run(() => ServeAsync(client, ct), CancellationToken.None);
        }
    }

    private async Task ServeAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                using NetworkStream stream = client.GetStream();
                string? head = await ReadRequestHeadAsync(stream, ct).ConfigureAwait(false);
                if (head is null)
                {
                    return;
                }

                string requestLine = head.Split('\n').FirstOrDefault() ?? string.Empty;
                string[] parts = requestLine.Split(' ');
                string path = parts.Length > 1 ? parts[1] : string.Empty;
                string resource = path.Split('?')[0];

                switch (resource)
                {
                    case "/live.m3u8":
                        await ServePlaylistAsync(stream, ct).ConfigureAwait(false);
                        break;
                    case "/seg":
                        await ServeSegmentAsync(stream, path, ct).ConfigureAwait(false);
                        break;
                    default:
                        await SendAsync(stream, "404 Not Found", "text/plain", "not found"u8.ToArray(), ct)
                            .ConfigureAwait(false);
                        break;
                }
            }
            catch (Exception)
            {
                // The player closes connections aggressively (seeks, teardown);
                // a broken pipe here is routine, never fatal to the session.
            }
        }
    }

    private async Task ServePlaylistAsync(NetworkStream stream, CancellationToken ct)
    {
        if (_cache is not { } cache)
        {
            await SendAsync(stream, "404 Not Found", "text/plain", "not found"u8.ToArray(), ct).ConfigureAwait(false);
            return;
        }
        try
        {
            byte[] body = await cache.PlaylistAsync(ct).ConfigureAwait(false);
            await SendAsync(stream, "200 OK", "application/vnd.apple.mpegurl", body, ct).ConfigureAwait(false);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            await SendAsync(stream, "502 Bad Gateway", "text/plain", "upstream error"u8.ToArray(), ct)
                .ConfigureAwait(false);
        }
    }

    private async Task ServeSegmentAsync(NetworkStream stream, string path, CancellationToken ct)
    {
        // Each segment is a distinct URL carrying its source file (s) and byte
        // range (o, l), fetched with a plain GET. `s` must point at the Tablo —
        // never fetch an arbitrary host on a caller's behalf.
        if (_reader is not { } reader
            || ParseSeg(path) is not { } seg
            || !string.Equals(seg.Source.Host, _masterUri.Host, StringComparison.OrdinalIgnoreCase))
        {
            await SendAsync(stream, "404 Not Found", "text/plain", "not found"u8.ToArray(), ct).ConfigureAwait(false);
            return;
        }
        try
        {
            byte[] body = await reader.DataAsync(seg.Source, seg.Offset, seg.Length, ct).ConfigureAwait(false);
            await SendAsync(stream, "200 OK", "video/mp2t", body, ct).ConfigureAwait(false);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            await SendAsync(stream, "502 Bad Gateway", "text/plain", "upstream error"u8.ToArray(), ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Read until the end of the HTTP request head (<c>\r\n\r\n</c>); these are
    /// bodyless GETs, so that's the whole request. Bounded by
    /// <see cref="MaxRequestHead"/> so a connection that never terminates its
    /// head can't grow unboundedly.
    /// </summary>
    private static async Task<string?> ReadRequestHeadAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new MemoryStream();
        byte[] chunk = new byte[8 * 1024];
        while (true)
        {
            int read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false);
            if (read <= 0)
            {
                return null;
            }
            buffer.Write(chunk, 0, read);
            if (buffer.Length > MaxRequestHead)
            {
                return null;
            }

            byte[] sofar = buffer.GetBuffer();
            int end = IndexOfCrLfCrLf(sofar.AsSpan(0, (int)buffer.Length));
            if (end >= 0)
            {
                return Encoding.ASCII.GetString(sofar, 0, end);
            }
        }
    }

    private static int IndexOfCrLfCrLf(ReadOnlySpan<byte> data)
    {
        ReadOnlySpan<byte> terminator = "\r\n\r\n"u8;
        return data.IndexOf(terminator);
    }

    /// <summary>
    /// Parse <c>s</c> (percent-encoded source URL), <c>o</c> (offset) and
    /// <c>l</c> (length) from a <c>/seg?s=…&amp;o=…&amp;l=…</c> request path.
    /// </summary>
    internal static (Uri Source, long Offset, int Length)? ParseSeg(string path)
    {
        int question = path.IndexOf('?');
        if (question < 0)
        {
            return null;
        }

        string? sourceString = null;
        long? offset = null;
        int? length = null;
        foreach (string pair in path[(question + 1)..].Split('&'))
        {
            int equals = pair.IndexOf('=');
            if (equals <= 0)
            {
                continue;
            }
            string key = pair[..equals];
            string value = pair[(equals + 1)..];
            switch (key)
            {
                case "s":
                    sourceString = Uri.UnescapeDataString(value);
                    break;
                case "o":
                    offset = long.TryParse(value, out long o) ? o : null;
                    break;
                case "l":
                    length = int.TryParse(value, out int l) ? l : null;
                    break;
            }
        }

        if (sourceString is null
            || !Uri.TryCreate(sourceString, UriKind.Absolute, out Uri? source)
            || offset is not { } parsedOffset || parsedOffset < 0
            || length is not { } parsedLength || parsedLength <= 0)
        {
            return null;
        }
        return (source, parsedOffset, parsedLength);
    }

    /// <summary>
    /// Write an HTTP response. Header and body are written separately so the
    /// (potentially multi-MB) body isn't copied into a combined buffer first.
    /// </summary>
    private static async Task SendAsync(
        NetworkStream stream,
        string status,
        string contentType,
        byte[] body,
        CancellationToken ct)
    {
        string head = $"HTTP/1.1 {status}\r\n"
                      + $"Content-Type: {contentType}\r\n"
                      + $"Content-Length: {body.Length}\r\n"
                      + "Cache-Control: no-cache, no-store\r\n"
                      + "Connection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct).ConfigureAwait(false);
        if (body.Length > 0)
        {
            await stream.WriteAsync(body, ct).ConfigureAwait(false);
        }
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }
}

/// <summary>
/// Owns the running copy of the Tablo's growing live playlist and produces the
/// version the player sees. Serialized by a semaphore so concurrent player
/// reloads collapse onto one incremental fetch. The rewritten output is built up
/// as new lines arrive (never re-parsed from scratch), so a reload costs O(new
/// bytes), not O(whole session).
/// </summary>
internal sealed class PlaylistCache
{
    private readonly Uri _variant;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>
    /// Total Tablo playlist bytes fetched so far — the offset the next
    /// <c>Range</c> request continues from. The live playlist only ever grows
    /// (append-only, MEDIA-SEQUENCE fixed at 1), so earlier bytes never change.
    /// </summary>
    private long _bytesConsumed;

    /// <summary>
    /// Fetched bytes not yet ending on a newline — a partial trailing line held
    /// back until the rest arrives, so we never rewrite half a segment.
    /// </summary>
    private byte[] _pendingLine = [];

    /// <summary>Rewriter carry-over: an EXT-X-BYTERANGE awaiting its URI line.</summary>
    private (long Offset, long Length)? _pendingRange;

    /// <summary>The rewritten playlist the player sees, extended in place as lines arrive.</summary>
    private readonly MemoryStream _rewritten = new();

    internal PlaylistCache(Uri variant, HttpClient http)
    {
        _variant = variant;
        _http = http;
    }

    internal async Task<byte[]> PlaylistAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await RefreshAsync(ct).ConfigureAwait(false);
            return _rewritten.ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Pull just the bytes appended since last time and fold them into the rewritten output.</summary>
    private async Task RefreshAsync(CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, _variant);
        if (_bytesConsumed > 0)
        {
            request.Headers.Range = new RangeHeaderValue(_bytesConsumed, null);
        }

        using HttpResponseMessage response =
            await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);

        switch ((int)response.StatusCode)
        {
            case 200:
                // Full body (initial seed, or the server ignored Range) — start over.
                _bytesConsumed = 0;
                _pendingLine = [];
                _pendingRange = null;
                _rewritten.SetLength(0);
                Ingest(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
                break;
            case 206:
                Ingest(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
                break;
            case 416:
                break; // nothing new since last poll
            default:
                throw new TabloException($"Live playlist fetch failed (HTTP {(int)response.StatusCode}).");
        }
    }

    /// <summary>
    /// Rewrite newly-arrived source bytes and append to the output:
    /// <list type="bullet">
    /// <item>Keep EXT-X-MEDIA-SEQUENCE/durations verbatim — no windowing, no
    /// re-base — so the player sees the device's growing, stable timeline and
    /// the live-edge/scrubber math holds. (Free: we serve from localhost.)</item>
    /// <item>Fold each EXT-X-BYTERANGE into a <i>distinct</i> URL
    /// (<c>seg?s=…&amp;o=…&amp;l=…</c>) carrying its own source file, and drop the
    /// byte-range tag, so every segment is an ordinary self-contained HLS
    /// segment. Shared byte-range URIs make players treat them as one file and
    /// re-seek to offset 0; and the Tablo splits a stream across several
    /// <c>segw.ts</c> files whose offsets each restart at 0, so an offset is only
    /// meaningful paired with its file.</item>
    /// </list>
    /// </summary>
    private void Ingest(byte[] data)
    {
        _bytesConsumed += data.Length;

        byte[] buffer;
        if (_pendingLine.Length == 0)
        {
            buffer = data;
        }
        else
        {
            buffer = new byte[_pendingLine.Length + data.Length];
            _pendingLine.CopyTo(buffer, 0);
            data.CopyTo(buffer, _pendingLine.Length);
        }

        // Process only through the last complete line; carry the partial tail.
        int lastNewline = Array.LastIndexOf(buffer, (byte)'\n');
        if (lastNewline < 0)
        {
            _pendingLine = buffer;
            return;
        }
        _pendingLine = buffer[(lastNewline + 1)..];

        string text = Encoding.UTF8.GetString(buffer, 0, lastNewline + 1);
        var appended = new StringBuilder();
        foreach (string rawLine in text.Split('\n'))
        {
            string line = rawLine.EndsWith('\r') ? rawLine[..^1] : rawLine;
            if (line.Length == 0)
            {
                continue;
            }

            if (line.StartsWith("#EXT-X-BYTERANGE:", StringComparison.Ordinal))
            {
                // An offset-less range would be meaningless here: the rewritten
                // URI has to name an absolute position in its own source file.
                if (TabloClient.ParseByteRange(line) is { } parsed && parsed.Offset is { } start)
                {
                    _pendingRange = (start, parsed.Length);
                }
            }
            else if (line.StartsWith('#'))
            {
                appended.Append(line).Append('\n');
            }
            else if (_pendingRange is { } range && Uri.TryCreate(_variant, line, out Uri? absolute))
            {
                string encoded = Uri.EscapeDataString(absolute.AbsoluteUri);
                appended.Append("seg?s=").Append(encoded)
                        .Append("&o=").Append(range.Offset)
                        .Append("&l=").Append(range.Length)
                        .Append('\n');
                _pendingRange = null;
            }
            else
            {
                appended.Append(line).Append('\n'); // no usable byte range — pass URI through
                _pendingRange = null;
            }
        }

        byte[] encodedAppend = Encoding.UTF8.GetBytes(appended.ToString());
        _rewritten.Write(encodedAppend, 0, encodedAppend.Length);
    }
}

/// <summary>
/// Reads a <c>segw.ts</c> file ahead of the play head in large sequential
/// batches into a bounded ring buffer, and answers the player's small
/// per-segment requests from it. This turns the VPN's traffic from hundreds of
/// tiny latency-bound requests into a few big efficient ones.
///
/// <para>Read-ahead follows the file the play head is actually in: each request
/// names its own source file, and when that differs from the one we're buffering
/// (a ~5-min <c>segw.ts</c> rotation, or a rewind/seek into another file) we
/// re-anchor onto it. Correctness never depends on the read-ahead — any range
/// that isn't buffered (rewind past the ring, reader momentarily behind) is
/// fetched directly from that file, exactly what playback did before this
/// existed.</para>
/// </summary>
internal sealed class SegmentReader
{
    /// <summary>
    /// ~64 MB window of already-downloaded bytes; big reads amortize the
    /// device's per-request latency, and the buffer covers read-ahead plus a
    /// short rewind. Longer rewinds fall back to direct fetches.
    /// </summary>
    private const int RingSize = 64 * 1024 * 1024;

    /// <summary>
    /// Cap on a single upstream read. 16 MB is well past the point where
    /// throughput saturates (~30 Mbps in testing).
    /// </summary>
    private const int Chunk = 16 * 1024 * 1024;

    /// <summary>
    /// A batch is fetched atomically, so the request waiting on it can't be
    /// served until the whole batch lands. Start small (fast first frame / seek)
    /// and ramp toward <see cref="Chunk"/> so steady-state reads stay big.
    /// </summary>
    private const int InitialChunk = 1 * 1024 * 1024;

    /// <summary>Keep this far ahead of the play head when data is available.</summary>
    private const int ReadAhead = 24 * 1024 * 1024;

    /// <summary>
    /// A request this far beyond what we've fetched is a forward seek / go-live,
    /// not normal read-ahead lag — re-anchor rather than grind through the gap.
    /// </summary>
    private const int SeekJump = 8 * 1024 * 1024;

    private readonly HttpClient _http;
    private readonly Lock _gate = new();

    /// <summary>
    /// Allocated lazily on the first anchor (and uninitialized — we only ever
    /// read bytes we wrote), so a brief tune that never plays a segment doesn't
    /// commit 64 MB.
    /// </summary>
    private byte[]? _ring;

    /// <summary>Valid buffered bytes are the absolute range [_validStart, _downloaded).</summary>
    private long _validStart;
    private long _downloaded;

    /// <summary>End offset of the most recent request — where playback is reading now.</summary>
    private long _playFrontier;

    /// <summary>Current per-batch size, ramped from InitialChunk to Chunk.</summary>
    private int _batch = InitialChunk;

    /// <summary>
    /// The segw.ts file the ring is currently reading ahead on. Offsets in the
    /// ring only mean anything relative to this file; null until the first serve.
    /// </summary>
    private Uri? _currentSource;

    internal SegmentReader(HttpClient http) => _http = http;

    /// <summary>
    /// Serve one segment ([offset, offset+length) within <paramref name="source"/>).
    /// Read-ahead tracks the file of the current play head; everything else
    /// (deep rewinds, reader lag) is fetched directly so playback is always correct.
    /// </summary>
    internal async Task<byte[]> DataAsync(Uri source, long offset, int length, CancellationToken ct)
    {
        long end = offset + length - 1;

        bool rewindBeforeWindow;
        lock (_gate)
        {
            if (!SameUri(_currentSource, source))
            {
                // First request, or the play head moved to another file.
                _currentSource = source;
                Anchor(offset);
            }
            else if (offset > _downloaded + SeekJump)
            {
                Anchor(offset); // forward seek / go-live within the same file
            }
            _playFrontier = Math.Max(_playFrontier, end + 1);
            rewindBeforeWindow = offset < _validStart;
        }

        // Rewind before the buffered window: fetch directly, leave read-ahead alone.
        if (rewindBeforeWindow)
        {
            return await FetchRawAsync(source, offset, end, ct).ConfigureAwait(false);
        }

        // Wait briefly for the read-ahead loop to cover this range.
        long deadline = Environment.TickCount64 + 8000;
        while (true)
        {
            lock (_gate)
            {
                if (!SameUri(_currentSource, source) || _downloaded > end)
                {
                    break;
                }
            }
            if (Environment.TickCount64 >= deadline)
            {
                break;
            }
            await Task.Delay(25, ct).ConfigureAwait(false);
        }

        lock (_gate)
        {
            if (SameUri(_currentSource, source) && offset >= _validStart && end < _downloaded)
            {
                return ReadRing(offset, end);
            }
        }
        return await FetchRawAsync(source, offset, end, ct).ConfigureAwait(false); // reader too slow
    }

    /// <summary>
    /// Background read-ahead: keep pulling large batches on the current file
    /// until we're <see cref="ReadAhead"/> bytes past the play head, then idle.
    /// At a file's end (or the live edge) reads come back empty and we wait.
    /// </summary>
    internal async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Uri? source;
            long startOffset;
            int want;
            lock (_gate)
            {
                source = _currentSource;
                startOffset = _downloaded;
                long headroom = _playFrontier + ReadAhead - _downloaded;
                want = headroom > 0 ? (int)Math.Min(_batch, headroom) : 0;
            }

            if (source is null || want <= 0)
            {
                await DelayQuietlyAsync(80, ct).ConfigureAwait(false);
                continue;
            }

            bool backOff;
            try
            {
                byte[] data = await FetchRawAsync(source, startOffset, startOffset + want - 1, ct)
                    .ConfigureAwait(false);
                lock (_gate)
                {
                    // A request may have re-anchored (file change / seek) during
                    // the fetch; only commit if the target didn't move under us.
                    if (!SameUri(_currentSource, source) || _downloaded != startOffset)
                    {
                        backOff = false;
                    }
                    else if (data.Length == 0)
                    {
                        backOff = true; // at the edge
                    }
                    else
                    {
                        Append(data);
                        _batch = Math.Min(Chunk, _batch * 2);
                        backOff = false;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception)
            {
                backOff = true;
            }

            if (backOff)
            {
                await DelayQuietlyAsync(250, ct).ConfigureAwait(false);
            }
        }
    }

    private static async Task DelayQuietlyAsync(int milliseconds, CancellationToken ct)
    {
        try
        {
            await Task.Delay(milliseconds, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static bool SameUri(Uri? a, Uri? b) => a is not null && b is not null && a.Equals(b);

    // MARK: - Ring buffer

    private void Anchor(long offset)
    {
        _ring ??= GC.AllocateUninitializedArray<byte>(RingSize);
        _validStart = offset;
        _downloaded = offset;
        _playFrontier = offset;
        _batch = InitialChunk; // ramp again from small for a snappy seek
    }

    private void Append(byte[] data)
    {
        WriteRing(data, _downloaded);
        _downloaded += data.Length;
        if (_downloaded - _validStart > RingSize)
        {
            _validStart = _downloaded - RingSize;
        }
    }

    private void WriteRing(ReadOnlySpan<byte> data, long absoluteOffset)
    {
        byte[] ring = _ring!;
        int read = 0;
        long offset = absoluteOffset;
        while (read < data.Length)
        {
            int index = (int)(offset % RingSize);
            int n = Math.Min(data.Length - read, RingSize - index);
            data.Slice(read, n).CopyTo(ring.AsSpan(index, n));
            read += n;
            offset += n;
        }
    }

    private byte[] ReadRing(long start, long end)
    {
        byte[] ring = _ring!;
        int length = (int)(end - start + 1);
        byte[] result = new byte[length];
        int written = 0;
        long offset = start;
        while (written < length)
        {
            int index = (int)(offset % RingSize);
            int n = Math.Min(length - written, RingSize - index);
            ring.AsSpan(index, n).CopyTo(result.AsSpan(written, n));
            written += n;
            offset += n;
        }
        return result;
    }

    // MARK: - Upstream fetches

    private async Task<byte[]> FetchRawAsync(Uri source, long start, long end, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, source);
        request.Headers.Range = new RangeHeaderValue(start, end);

        using HttpResponseMessage response =
            await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);

        return (int)response.StatusCode switch
        {
            200 or 206 => await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false),
            416 => [], // requested past the current end of the file
            _ => throw new TabloException($"Segment fetch failed (HTTP {(int)response.StatusCode})."),
        };
    }
}
