using System.Net;
using System.Text;

namespace TabloTV.Probe;

/// <summary>
/// A stand-in for the device's :80 streaming server, good enough to exercise the
/// parts of <c>LivePlaylistProxy</c> that a short live tune can't reach —
/// specifically a <c>segw.ts</c> rotation, where the new file's byte offsets
/// restart at 0 and a proxy that assumed one flat offset space would serve bytes
/// from the wrong file.
/// </summary>
internal sealed class FakeTablo : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);
    private readonly List<string> _playlistLines = [];
    private readonly Lock _gate = new();

    /// <summary>Total playlist bytes actually transferred, to prove incremental refresh.</summary>
    public long PlaylistBytesServed { get; private set; }

    public int PlaylistRequests { get; private set; }

    public Uri BaseUri { get; }

    public FakeTablo(int port)
    {
        BaseUri = new Uri($"http://127.0.0.1:{port}/");
        _listener.Prefixes.Add(BaseUri.AbsoluteUri);

        _playlistLines.Add("#EXTM3U");
        _playlistLines.Add("#EXT-X-VERSION:4");
        _playlistLines.Add("#EXT-X-TARGETDURATION:1");
        _playlistLines.Add("#EXT-X-MEDIA-SEQUENCE:1");
    }

    /// <summary>Deterministic per-file content, so a wrong-file read is detectable.</summary>
    public static byte[] MakeContent(int seed, int length)
    {
        byte[] data = new byte[length];
        for (int i = 0; i < length; i++)
        {
            data[i] = (byte)(((i * 7) + (seed * 101) + 11) % 251);
        }
        return data;
    }

    public void AddFile(string token, byte[] content)
    {
        lock (_gate)
        {
            _files[token] = content;
        }
    }

    /// <summary>Append segments referencing <paramref name="token"/>, offsets restarting at 0 per file.</summary>
    public void AppendSegments(string token, int fromOffset, int count, int segmentLength)
    {
        lock (_gate)
        {
            for (int i = 0; i < count; i++)
            {
                int offset = fromOffset + (i * segmentLength);
                _playlistLines.Add("#EXTINF:1.000000,");
                _playlistLines.Add($"#EXT-X-BYTERANGE:{segmentLength}@{offset}");
                _playlistLines.Add($"/stream/segw.ts?{token}");
            }
        }
    }

    public void Start()
    {
        _listener.Start();
        _ = Task.Run(AcceptLoopAsync);
    }

    private async Task AcceptLoopAsync()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception)
            {
                return;
            }
            _ = Task.Run(() => Handle(context));
        }
    }

    private void Handle(HttpListenerContext context)
    {
        try
        {
            string path = context.Request.Url?.AbsolutePath ?? "/";
            string? query = context.Request.Url?.Query.TrimStart('?');

            if (path == "/master.m3u8")
            {
                byte[] body = Encoding.UTF8.GetBytes(
                    "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=5000000\nvariant.m3u8\n");
                Write(context, 200, "application/vnd.apple.mpegurl", body);
                return;
            }

            if (path == "/variant.m3u8")
            {
                byte[] full;
                lock (_gate)
                {
                    full = Encoding.UTF8.GetBytes(string.Join("\n", _playlistLines) + "\n");
                    PlaylistRequests++;
                }
                ServeRange(context, full, countAsPlaylist: true);
                return;
            }

            if (path == "/stream/segw.ts" && query is not null)
            {
                byte[]? content;
                lock (_gate)
                {
                    _files.TryGetValue(query, out content);
                }
                if (content is null)
                {
                    Write(context, 404, "text/plain", "no such file"u8.ToArray());
                    return;
                }
                ServeRange(context, content, countAsPlaylist: false);
                return;
            }

            Write(context, 404, "text/plain", "not found"u8.ToArray());
        }
        catch (Exception)
        {
            try
            {
                context.Response.Abort();
            }
            catch (Exception)
            {
            }
        }
    }

    /// <summary>
    /// Range semantics matching the device: an open-ended <c>bytes=N-</c> past
    /// the end is 416, otherwise 206 with the clamped tail.
    /// </summary>
    private void ServeRange(HttpListenerContext context, byte[] content, bool countAsPlaylist)
    {
        string? range = context.Request.Headers["Range"];
        if (range is null)
        {
            if (countAsPlaylist)
            {
                lock (_gate)
                {
                    PlaylistBytesServed += content.Length;
                }
            }
            Write(context, 200, "application/octet-stream", content);
            return;
        }

        string spec = range.Replace("bytes=", string.Empty, StringComparison.OrdinalIgnoreCase).Trim();
        string[] parts = spec.Split('-');
        if (!long.TryParse(parts[0], out long start))
        {
            Write(context, 416, "text/plain", []);
            return;
        }
        if (start >= content.Length)
        {
            Write(context, 416, "text/plain", []);
            return;
        }

        long end = parts.Length > 1 && long.TryParse(parts[1], out long parsedEnd)
            ? Math.Min(parsedEnd, content.Length - 1)
            : content.Length - 1;

        int length = (int)(end - start + 1);
        byte[] slice = new byte[length];
        Array.Copy(content, start, slice, 0, length);

        if (countAsPlaylist)
        {
            lock (_gate)
            {
                PlaylistBytesServed += length;
            }
        }
        context.Response.Headers["Content-Range"] = $"bytes {start}-{end}/{content.Length}";
        Write(context, 206, "application/octet-stream", slice);
    }

    private static void Write(HttpListenerContext context, int status, string contentType, byte[] body)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = contentType;
        context.Response.ContentLength64 = body.Length;
        if (body.Length > 0)
        {
            context.Response.OutputStream.Write(body, 0, body.Length);
        }
        context.Response.Close();
    }

    public void Dispose()
    {
        try
        {
            _listener.Stop();
            _listener.Close();
        }
        catch (Exception)
        {
        }
    }
}
