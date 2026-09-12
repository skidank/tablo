using System.Text;
using TabloTV.Core;

namespace TabloTV.Probe;

/// <summary>
/// Device-independent checks of the parts of the port most likely to be subtly
/// wrong: the live playlist rewrite across a <c>segw.ts</c> rotation, the
/// file-aware segment reader, incremental playlist refresh, and the downloader's
/// byte-range span merging.
/// </summary>
internal static class SelfTest
{
    private const int SegmentLength = 64 * 1024;

    private static int _passed;
    private static int _failed;

    public static async Task<int> RunAsync()
    {
        await ProxyRewriteAsync();
        SpanMerging();
        ByteRangeParsing();
        FileNameSanitizing();
        HostSanitizing();

        Console.WriteLine();
        Console.WriteLine($"{_passed} passed, {_failed} failed.");
        return _failed == 0 ? 0 : 1;
    }

    private static void Check(string what, bool ok, string? detail = null)
    {
        if (ok)
        {
            _passed++;
            Console.WriteLine($"  PASS  {what}");
        }
        else
        {
            _failed++;
            Console.WriteLine($"  FAIL  {what}{(detail is null ? "" : $"  — {detail}")}");
        }
    }

    private static async Task ProxyRewriteAsync()
    {
        Console.WriteLine();
        Console.WriteLine("== live proxy: rewrite, rotation, incremental refresh ==");

        // Two source files whose byte offsets both start at 0 — the case that
        // makes a single flat offset space serve the wrong content.
        const string tokenA = "AAAAAAAAAAAAAAAAAAAAAA";
        const string tokenB = "BBBBBBBBBBBBBBBBBBBBBB";
        byte[] contentA = FakeTablo.MakeContent(seed: 1, length: 40 * SegmentLength);
        byte[] contentB = FakeTablo.MakeContent(seed: 2, length: 30 * SegmentLength);

        int port = FreePort();
        using var device = new FakeTablo(port);
        device.AddFile(tokenA, contentA);
        device.AddFile(tokenB, contentB);
        device.AppendSegments(tokenA, fromOffset: 0, count: 20, segmentLength: SegmentLength);
        device.Start();

        using var proxy = new LivePlaylistProxy(new Uri(device.BaseUri, "master.m3u8"));
        Uri local = await proxy.StartAsync();

        using HttpClient http = TabloClient.CreateHttpClient(TimeSpan.FromSeconds(20));

        string playlist = await http.GetStringAsync(local);
        Check("byte-range tags are removed from the served playlist",
            !playlist.Contains("EXT-X-BYTERANGE", StringComparison.Ordinal));
        Check("MEDIA-SEQUENCE is passed through verbatim",
            playlist.Contains("#EXT-X-MEDIA-SEQUENCE:1", StringComparison.Ordinal));

        List<string> segments = SegmentUris(playlist);
        Check("all 20 segments are rewritten", segments.Count == 20, $"got {segments.Count}");

        // Every rewritten URI must carry its own source file plus offset/length.
        bool wellFormed = segments.Select((uri, i) =>
        {
            (Uri Source, long Offset, int Length)? parsed = ParseSeg(uri);
            return parsed is { } p
                   && p.Source.Query.Contains(tokenA, StringComparison.Ordinal)
                   && p.Offset == (long)i * SegmentLength
                   && p.Length == SegmentLength;
        }).All(ok => ok);
        Check("each segment URI carries its own file, offset and length", wellFormed);

        byte[] first = await http.GetByteArrayAsync(new Uri(local, segments[0]));
        Check("first segment bytes match file A",
            first.AsSpan().SequenceEqual(contentA.AsSpan(0, SegmentLength)));

        byte[] tenth = await http.GetByteArrayAsync(new Uri(local, segments[10]));
        Check("mid-playlist segment bytes match file A at its own offset",
            tenth.AsSpan().SequenceEqual(contentA.AsSpan(10 * SegmentLength, SegmentLength)));

        // --- Incremental refresh ---
        long before = device.PlaylistBytesServed;
        device.AppendSegments(tokenA, fromOffset: 20 * SegmentLength, count: 5, segmentLength: SegmentLength);
        string playlist2 = await http.GetStringAsync(local);
        long delta = device.PlaylistBytesServed - before;

        Check("refresh transfers only the appended tail", delta > 0 && delta < 600,
            $"{delta} bytes crossed for 5 new segments");
        Check("previously served playlist text is unchanged (stable timeline)",
            playlist2.StartsWith(playlist, StringComparison.Ordinal));
        Check("refreshed playlist has all 25 segments", SegmentUris(playlist2).Count == 25);

        // --- segw.ts rotation: file B's offsets restart at 0 ---
        device.AppendSegments(tokenB, fromOffset: 0, count: 10, segmentLength: SegmentLength);
        string playlist3 = await http.GetStringAsync(local);
        List<string> allSegments = SegmentUris(playlist3);
        Check("playlist spans both source files after rotation", allSegments.Count == 35);

        (Uri Source, long Offset, int Length)? rotated = ParseSeg(allSegments[25]);
        Check("the first segment after rotation points at file B with offset 0",
            rotated is { Offset: 0 } r && r.Source.Query.Contains(tokenB, StringComparison.Ordinal));

        // The payoff: offset 0 means file B's byte 0, not file A's.
        byte[] afterRotation = await http.GetByteArrayAsync(new Uri(local, allSegments[25]));
        Check("post-rotation segment serves file B's bytes, not file A's",
            afterRotation.AsSpan().SequenceEqual(contentB.AsSpan(0, SegmentLength)));

        byte[] deepInB = await http.GetByteArrayAsync(new Uri(local, allSegments[30]));
        Check("later file-B segment matches file B at its own offset",
            deepInB.AsSpan().SequenceEqual(contentB.AsSpan(5 * SegmentLength, SegmentLength)));

        // --- Deep rewind back into file A after the reader has moved on ---
        byte[] rewound = await http.GetByteArrayAsync(new Uri(local, allSegments[2]));
        Check("deep rewind into the previous file still serves correct bytes",
            rewound.AsSpan().SequenceEqual(contentA.AsSpan(2 * SegmentLength, SegmentLength)));

        // --- The proxy must not be an open relay ---
        var foreign = new Uri(local,
            $"seg?s={Uri.EscapeDataString("http://example.com/evil.ts")}&o=0&l=100");
        using HttpResponseMessage relay = await http.GetAsync(foreign);
        Check("refuses to fetch a source on another host",
            relay.StatusCode == System.Net.HttpStatusCode.NotFound,
            $"got {(int)relay.StatusCode}");

        proxy.Stop();
    }

    private static void SpanMerging()
    {
        Console.WriteLine();
        Console.WriteLine("== downloader: byte-range span merging ==");

        // Contiguous ranges over one file must collapse to a single request;
        // a new file must start a new span even though its offsets restart.
        var playlist = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:4\n");
        for (int i = 0; i < 100; i++)
        {
            playlist.Append("#EXTINF:1.0,\n")
                    .Append($"#EXT-X-BYTERANGE:1000@{i * 1000}\n")
                    .Append("chunk-a.ts\n");
        }
        for (int i = 0; i < 50; i++)
        {
            playlist.Append("#EXTINF:1.0,\n")
                    .Append($"#EXT-X-BYTERANGE:1000@{i * 1000}\n")
                    .Append("chunk-b.ts\n");
        }
        // A deliberate gap in the same file must not be merged across.
        playlist.Append("#EXTINF:1.0,\n#EXT-X-BYTERANGE:1000@90000\nchunk-b.ts\n");
        playlist.Append("#EXT-X-ENDLIST\n");

        (List<DownloadSpan> spans, int count) = InvokeParseSpans(
            playlist.ToString(), new Uri("http://device/stream/pl.m3u8"));

        Check("all playlist entries are counted", count == 151, $"got {count}");
        Check("contiguous ranges merge into one request per run", spans.Count == 3,
            $"got {spans.Count}");
        Check("first span covers the whole of chunk-a",
            spans[0].Start == 0 && spans[0].End == 100_000);
        Check("second span restarts at 0 for chunk-b",
            spans[1].Start == 0 && spans[1].End == 50_000
            && spans[1].Uri.AbsolutePath.EndsWith("chunk-b.ts", StringComparison.Ordinal));
        Check("a gap starts a new span rather than merging across it",
            spans[2].Start == 90_000 && spans[2].End == 91_000);
    }

    /// <summary>ParseSpans is private; reach it the same way the download path does.</summary>
    private static (List<DownloadSpan>, int) InvokeParseSpans(string playlist, Uri baseUri)
    {
        var method = typeof(TabloDownloader).GetMethod(
            "ParseSpans",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
            ?? throw new InvalidOperationException("ParseSpans not found");
        object result = method.Invoke(null, [playlist, baseUri])!;
        // A ValueTuple exposes Item1/Item2 as fields, not properties.
        var spans = (List<DownloadSpan>)result.GetType().GetField("Item1")!.GetValue(result)!;
        int count = (int)result.GetType().GetField("Item2")!.GetValue(result)!;
        return (spans, count);
    }

    private static void ByteRangeParsing()
    {
        Console.WriteLine();
        Console.WriteLine("== EXT-X-BYTERANGE parsing ==");

        Check("length@offset", TabloClient.ParseByteRange("#EXT-X-BYTERANGE:1234@5678")
            is { Length: 1234, Offset: 5678 });
        Check("bare length (offset continues previous range)",
            TabloClient.ParseByteRange("#EXT-X-BYTERANGE:999") is { Length: 999, Offset: null });
        Check("non-byterange line is rejected",
            TabloClient.ParseByteRange("#EXTINF:1.0,") is null);
        Check("garbage is rejected",
            TabloClient.ParseByteRange("#EXT-X-BYTERANGE:abc") is null);
    }

    private static void FileNameSanitizing()
    {
        Console.WriteLine();
        Console.WriteLine("== download filename sanitising (Windows rules) ==");

        var method = typeof(TabloDownloader).GetMethod(
            "SanitizeFileName",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        string Sanitize(string s) => (string)method.Invoke(null, [s])!;

        Check("illegal characters are replaced",
            !Sanitize("A/B\\C:D?E*F|G\"H<I>J").Intersect(@"/\:?*|""<>").Any());
        Check("trailing dot is stripped (Windows cannot create it)",
            !Sanitize("Episode 1.").EndsWith('.'));
        Check("reserved device name is escaped",
            !Sanitize("CON").Equals("CON", StringComparison.OrdinalIgnoreCase));
        Check("reserved name with extension-like suffix is escaped",
            Sanitize("AUX.The Return").StartsWith('_'));
        Check("an ordinary title is untouched",
            Sanitize("This Old House - S41E11") == "This Old House - S41E11");
        Check("an all-illegal title still yields a usable name",
            Sanitize("///").Length > 0);
    }

    private static void HostSanitizing()
    {
        Console.WriteLine();
        Console.WriteLine("== host sanitising ==");

        // Reaching the private BaseUri via a call that uses it.
        Check("scheme, path and port are stripped",
            new TabloClient("http://192.168.50.27:80/some/path").ImageUri(5)?.ToString()
            == "http://192.168.50.27:8885/images/5");
        Check("surrounding whitespace is tolerated",
            new TabloClient("  192.168.50.27  ").ImageUri(1)?.ToString()
            == "http://192.168.50.27:8885/images/1");
        Check("a hostname works as well as an IP",
            new TabloClient("tablo.local").ImageUri(1)?.ToString()
            == "http://tablo.local:8885/images/1");
        Check("empty host yields no URL rather than a malformed one",
            new TabloClient("").ImageUri(1) is null);
        Check("garbage host yields no URL",
            new TabloClient("!! not a host !!").ImageUri(1) is null);

        // .NET reads a zero-padded octet as octal and silently canonicalises the
        // host, so "192.168.50.027" used to resolve to 192.168.50.23 — a
        // different machine — while errors still quoted the typed address.
        // Routers routinely zero-pad octets in their DHCP tables.
        Check("zero-padded octet is not treated as octal",
            new TabloClient("192.168.50.027").ImageUri(1)?.ToString()
            == "http://192.168.50.27:8885/images/1");
        Check("multiple zero-padded octets are normalised",
            new TabloClient("192.168.050.027").ImageUri(1)?.ToString()
            == "http://192.168.50.27:8885/images/1");
        // "08" is invalid octal, so CheckHostName reports Dns and the literal
        // would otherwise be handed to the resolver as a hostname.
        Check("octet with an invalid-octal leading zero is normalised",
            new TabloClient("192.168.50.08").ImageUri(1)?.ToString()
            == "http://192.168.50.8:8885/images/1");
        Check("out-of-range octet yields no URL",
            new TabloClient("192.168.50.300").ImageUri(1) is null);
        // The normaliser's \d matches any Unicode decimal digit, but int.Parse
        // takes ASCII only — ImageUri must still return null, not throw.
        Check("non-ASCII digits yield no URL",
            new TabloClient("１９２.168.50.27").ImageUri(1) is null);
        // CheckHostName accepts this but UriBuilder throws while IDN-encoding it.
        Check("unpaired surrogate in the host yields no URL",
            new TabloClient("192.168.50.27\ud857").ImageUri(1) is null);
    }

    // MARK: - helpers

    private static List<string> SegmentUris(string playlist) =>
        playlist.Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith('#'))
            .ToList();

    private static (Uri Source, long Offset, int Length)? ParseSeg(string relative)
    {
        var method = typeof(LivePlaylistProxy).GetMethod(
            "ParseSeg",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        object? result = method.Invoke(null, ["/" + relative]);
        if (result is null)
        {
            return null;
        }
        Type t = result.GetType();
        return (
            (Uri)t.GetField("Item1")!.GetValue(result)!,
            (long)t.GetField("Item2")!.GetValue(result)!,
            (int)t.GetField("Item3")!.GetValue(result)!);
    }

    private static int FreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
