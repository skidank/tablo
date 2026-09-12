using System.Diagnostics;
using TabloTV.Core;

namespace TabloTV.Probe;

/// <summary>
/// Exercises TabloTV.Core against a live device. Usage:
///   dotnet run -- [host] [command]
/// Commands: api (default), proxy, download-plan
/// </summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        string host = args.Length > 0 ? args[0] : "192.168.50.27";
        string command = args.Length > 1 ? args[1] : "api";

        // `selftest` needs no device, so allow it as the sole argument.
        if (args.Length == 1 && args[0] is "selftest")
        {
            host = string.Empty;
            command = args[0];
        }

        try
        {
            return command switch
            {
                "api" => await ApiAsync(host),
                "proxy" => await ProxyAsync(host),
                "download-plan" => await DownloadPlanAsync(host),
                "selftest" => await SelfTest.RunAsync(),
                _ => Fail($"Unknown command '{command}'."),
            };
        }
        catch (Exception e)
        {
            Console.WriteLine($"FAILED: {e.GetType().Name}: {e.Message}");
            return 1;
        }
    }

    private static int Fail(string message)
    {
        Console.WriteLine(message);
        return 1;
    }

    private static async Task<int> ApiAsync(string host)
    {
        var client = new TabloClient(host);

        Section("server/info");
        ServerInfo info = await client.ServerInfoAsync();
        Console.WriteLine($"  {info.Model?.Name ?? info.Name}  fw {info.Version}  tuners={info.Model?.Tuners}");

        Section("server/harddrives");
        List<HardDrive> drives = await client.HardDrivesAsync();
        StorageSummary? storage = StorageSummary.From(drives);
        Console.WriteLine(storage is null
            ? "  no usable storage reported"
            : $"  {drives.Count} drive(s)  {Gb(storage.Free)} free of {Gb(storage.Size)}  " +
              $"used={storage.UsedFraction:P1}  level={storage.Level}");

        Section("guide/channels");
        List<GuideChannel> channels = await client.ChannelsAsync();
        Console.WriteLine($"  {channels.Count} channels");
        foreach (GuideChannel ch in channels.Take(5))
        {
            Console.WriteLine($"    {ch.Channel.DisplayNumber,-6} {ch.Channel.DisplayName,-10} {ch.Channel.Network}");
        }

        Section("recordings/airings");
        var sw = Stopwatch.StartNew();
        List<RecordingEpisode> recordings = await client.RecordingsAsync();
        Console.WriteLine($"  {recordings.Count} recordings in {sw.ElapsedMilliseconds} ms");
        foreach (RecordingEpisode r in recordings.Take(5))
        {
            Console.WriteLine($"    {r.AirDate?.ToLocalTime():yyyy-MM-dd HH:mm}  {r.DisplayTitle}");
            Console.WriteLine($"      state={r.VideoDetails?.State} dur={r.VideoDetails?.Duration}s " +
                              $"pos={r.UserInfo?.Position} watched={r.UserInfo?.Watched}");
        }
        // Shape coverage: prove the movie/event variants decode rather than
        // silently vanishing through Lossy.
        Console.WriteLine($"  shapes: episode={recordings.Count(r => r.Episode is not null)} " +
                          $"event={recordings.Count(r => r.Event is not null)} " +
                          $"movie={recordings.Count(r => r.MovieAiring is not null)} " +
                          $"none={recordings.Count(r => r.Episode is null && r.Event is null && r.MovieAiring is null)}");

        Section("views/livetv (guide grid)");
        DateTimeOffset start = FloorToHalfHour(DateTimeOffset.UtcNow);
        int withAirings = 0, totalAirings = 0, missingTimes = 0, sports = 0;
        sw.Restart();
        foreach (GuideChannel ch in channels)
        {
            List<GuideAiring> airings = await client.GuideAiringsAsync(ch.ObjectId, start, 24 * 3600);
            if (airings.Count > 0)
            {
                withAirings++;
            }
            totalAirings += airings.Count;
            missingTimes += airings.Count(a => a.Start is null);
            sports += airings.Count(a => a.Sport is not null);
        }
        Console.WriteLine($"  {totalAirings} airings across {withAirings}/{channels.Count} channels " +
                          $"in {sw.ElapsedMilliseconds} ms");
        Console.WriteLine($"  sports airings={sports}  airings still missing a start time={missingTimes}");
        if (missingTimes > 0)
        {
            Console.WriteLine("  WARNING: the sports airing_details merge did not cover everything.");
        }

        Section("guide/airings?state=scheduled");
        List<GuideAiring> upcoming = await client.ScheduledAiringsAsync();
        Console.WriteLine($"  {upcoming.Count} scheduled ({upcoming.Count(a => a.IsConflicted)} conflicted)");
        foreach (GuideAiring a in upcoming.Take(5))
        {
            Console.WriteLine($"    {a.Start?.ToLocalTime():ddd MMM d HH:mm}  {a.ShowTitle}" +
                              $"{(a.EpisodeTitle is { } t ? " – " + t : "")}  state={a.Schedule?.State}");
        }

        Section("airing summary + series rule (read-only)");
        GuideAiring? sample = upcoming.FirstOrDefault(a => a.ShowPath is not null);
        if (sample is not null)
        {
            string? summary = await client.AiringSummaryAsync(sample.Path);
            string? rule = await client.ShowRuleAsync(sample.ShowPath!);
            Console.WriteLine($"  {sample.ShowTitle}: rule={rule ?? "(none)"}");
            Console.WriteLine($"  summary: {Truncate(summary, 120)}");
        }
        else
        {
            Console.WriteLine("  (nothing scheduled with a show path to sample)");
        }

        Console.WriteLine();
        Console.WriteLine("API probe OK.");
        return 0;
    }

    /// <summary>
    /// Tunes the first channel through LivePlaylistProxy and pulls segments the
    /// way a player would, to prove the rewrite + read-ahead path works.
    /// </summary>
    private static async Task<int> ProxyAsync(string host)
    {
        var client = new TabloClient(host);
        List<GuideChannel> channels = await client.ChannelsAsync();
        GuideChannel channel = channels[0];
        Console.WriteLine($"Tuning {channel.Channel.DisplayNumber} {channel.Channel.DisplayName} …");

        WatchSession session = await client.WatchAsync(channel.Path);
        Console.WriteLine($"  playlist: {session.PlaylistUrl}");
        Console.WriteLine($"  expires={session.Expires} keepalive={session.Keepalive}");
        if (session.PlaylistUri is not { } master)
        {
            return Fail("  no playlist URL");
        }

        var proxy = new LivePlaylistProxy(master);
        Uri local = await proxy.StartAsync();
        Console.WriteLine($"  proxy: {local}");

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var sw = Stopwatch.StartNew();
        string playlist = await http.GetStringAsync(local);
        Console.WriteLine($"  first playlist fetch: {playlist.Length} bytes in {sw.ElapsedMilliseconds} ms");

        string[] segments = playlist.Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith('#'))
            .ToArray();
        Console.WriteLine($"  {segments.Length} segments; media-sequence line: " +
                          $"{playlist.Split('\n').FirstOrDefault(l => l.Contains("MEDIA-SEQUENCE"))?.Trim()}");
        if (playlist.Contains("EXT-X-BYTERANGE"))
        {
            Console.WriteLine("  WARNING: byte-range tags survived the rewrite.");
        }

        // Distinct source files referenced — proves the multi-segw.ts handling.
        var sources = segments
            .Select(s => s.Split("s=").Skip(1).FirstOrDefault()?.Split('&').FirstOrDefault())
            .Where(s => s is not null)
            .Distinct()
            .ToList();
        Console.WriteLine($"  distinct source files referenced: {sources.Count}");

        // Pull from the live edge like a player joining at the end.
        int from = Math.Max(0, segments.Length - 12);
        long bytes = 0;
        sw.Restart();
        for (int i = from; i < segments.Length; i++)
        {
            byte[] data = await http.GetByteArrayAsync(new Uri(local, segments[i]));
            bytes += data.Length;
            if (data.Length > 0 && data[0] != 0x47)
            {
                Console.WriteLine($"  WARNING: segment {i} does not start with a TS sync byte (0x47).");
            }
        }
        Console.WriteLine($"  fetched {segments.Length - from} segments, {bytes / 1024} KiB " +
                          $"in {sw.ElapsedMilliseconds} ms " +
                          $"({bytes * 8.0 / 1_000_000 / Math.Max(1, sw.ElapsedMilliseconds) * 1000:F1} Mbps)");

        // Incremental refresh: a second fetch must cost only the new tail.
        await Task.Delay(TimeSpan.FromSeconds(6));
        sw.Restart();
        string playlist2 = await http.GetStringAsync(local);
        Console.WriteLine($"  refresh after 6s: {playlist2.Length} bytes " +
                          $"(+{playlist2.Length - playlist.Length}) in {sw.ElapsedMilliseconds} ms");
        if (!playlist2.StartsWith(playlist[..Math.Min(2000, playlist.Length)], StringComparison.Ordinal))
        {
            Console.WriteLine("  WARNING: playlist prefix changed between reloads — timeline is not stable.");
        }

        // A deep rewind must still serve correct bytes via the direct-fetch fallback.
        if (segments.Length > 50)
        {
            byte[] old = await http.GetByteArrayAsync(new Uri(local, segments[5]));
            Console.WriteLine($"  deep-rewind segment 5: {old.Length} bytes, " +
                              $"sync={(old.Length > 0 && old[0] == 0x47 ? "ok" : "BAD")}");
        }

        proxy.Stop();
        Console.WriteLine();
        Console.WriteLine("Proxy probe OK.");
        return 0;
    }

    /// <summary>
    /// Parses a finished recording's playlist into merged download spans without
    /// downloading it, to validate the byte-range merging.
    /// </summary>
    private static async Task<int> DownloadPlanAsync(string host)
    {
        var client = new TabloClient(host);
        List<RecordingEpisode> recordings = await client.RecordingsAsync();
        RecordingEpisode? finished = recordings.FirstOrDefault(r => r.VideoDetails?.State == "finished");
        if (finished is null)
        {
            return Fail("No finished recording to plan.");
        }

        Console.WriteLine($"Planning: {finished.DisplayTitle}");
        var downloader = new TabloDownloader(client);
        DownloadPlan plan = await downloader.PlanAsync(finished);
        Console.WriteLine($"  {plan.SegmentCount} playlist entries merged into {plan.Spans.Count} range requests");
        Console.WriteLine($"  total {plan.TotalBytes / 1024 / 1024} MiB across " +
                          $"{plan.Spans.Select(s => s.Uri).Distinct().Count()} source file(s)");
        foreach (DownloadSpan span in plan.Spans.Take(5))
        {
            Console.WriteLine($"    {span.Uri.Segments[^1]} [{span.Start}..{span.End}) = {span.Length} bytes");
        }
        Console.WriteLine();
        Console.WriteLine("Download-plan probe OK.");
        return 0;
    }

    private static DateTimeOffset FloorToHalfHour(DateTimeOffset d) =>
        DateTimeOffset.FromUnixTimeSeconds(d.ToUnixTimeSeconds() / 1800 * 1800);

    private static string Gb(long bytes) => $"{bytes / 1024.0 / 1024 / 1024:F1} GiB";

    private static string Truncate(string? text, int max) =>
        text is null ? "(none)" : text.Length <= max ? text : text[..max] + "…";

    private static void Section(string name)
    {
        Console.WriteLine();
        Console.WriteLine($"== {name} ==");
    }
}
