using LibVLCSharp.Shared;
using TabloTV.Core;

namespace TabloTV.VlcProbe;

/// <summary>
/// Plays a live channel through LivePlaylistProxy with LibVLC and reports what
/// the player layer can actually do with it: does it report a growing length,
/// is it seekable, does a backwards seek land where asked and keep playing, and
/// does a jump to the edge work. Those are precisely the behaviours the custom
/// controls bar (scrubber, −30s, LIVE badge / go-live) is built on.
/// </summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        string host = args.Length > 0 ? args[0] : "192.168.50.27";
        int buildSeconds = args.Length > 1 && int.TryParse(args[1], out int s) ? s : 75;

        var client = new TabloClient(host);
        List<GuideChannel> channels = await client.ChannelsAsync();
        GuideChannel channel = channels[0];
        Console.WriteLine($"Tuning {channel.Channel.DisplayNumber} {channel.Channel.DisplayName} …");

        WatchSession session = await client.WatchAsync(channel.Path);
        if (session.PlaylistUri is not { } master)
        {
            Console.WriteLine("No playlist URL.");
            return 1;
        }

        using var proxy = new LivePlaylistProxy(master);
        Uri local = await proxy.StartAsync();
        Console.WriteLine($"Proxy: {local}");

        // Fully qualified: `using TabloTV.Core` shadows LibVLCSharp's Core class.
        const string macLib = "/Applications/VLC.app/Contents/MacOS/lib";
        const string macPlugins = "/Applications/VLC.app/Contents/MacOS/plugins";
        if (OperatingSystem.IsMacOS() && Directory.Exists(macLib))
        {
            // libvlc finds its plugins by env var when loaded outside its bundle.
            Environment.SetEnvironmentVariable("VLC_PLUGIN_PATH", macPlugins);
            LibVLCSharp.Shared.Core.Initialize(macLib);
        }
        else
        {
            LibVLCSharp.Shared.Core.Initialize();
        }
        // Mirrors what the WPF player will pass: no interface, modest network
        // cache (the proxy's ring buffer is the real jitter insurance), and
        // headless output so this can run over SSH.
        using var libvlc = new LibVLC(
            "--no-video-title-show",
            "--network-caching=3000",
            "--vout=dummy",
            "--aout=dummy",
            "--no-osd");
        using var media = new Media(libvlc, local);
        using var player = new MediaPlayer(media);

        var opened = new TaskCompletionSource();
        player.Playing += (_, _) => opened.TrySetResult();
        player.EncounteredError += (_, _) => Console.WriteLine("  !! EncounteredError");

        player.Play();
        Task completed = await Task.WhenAny(opened.Task, Task.Delay(TimeSpan.FromSeconds(40)));
        if (completed != opened.Task)
        {
            Console.WriteLine("FAIL: never reached Playing state.");
            return 1;
        }
        Console.WriteLine($"Playing. IsSeekable={player.IsSeekable} CanPause={player.CanPause}");

        // Let the device's buffer (and VLC's view of the playlist) grow.
        Console.WriteLine($"Building buffer for {buildSeconds}s …");
        for (int i = 0; i < buildSeconds / 15; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(15));
            Console.WriteLine($"  t={player.Time / 1000.0:F1}s  length={player.Length / 1000.0:F1}s  " +
                              $"state={player.State} seekable={player.IsSeekable}");
        }

        long lengthMs = player.Length;
        long timeMs = player.Time;
        Console.WriteLine();
        Console.WriteLine($"Before seek: time={timeMs / 1000.0:F1}s length={lengthMs / 1000.0:F1}s " +
                          $"seekable={player.IsSeekable}");
        if (!player.IsSeekable)
        {
            Console.WriteLine("FAIL: stream reports not seekable — live pause/rewind is unavailable.");
            player.Stop();
            return 1;
        }

        // --- Backwards seek (the −30s button / scrubber drag) ---
        long target = Math.Max(0, timeMs - 30_000);
        Console.WriteLine($"Seeking back to {target / 1000.0:F1}s …");
        player.Time = target;
        await Task.Delay(TimeSpan.FromSeconds(5));
        long after = player.Time;
        Console.WriteLine($"  landed at {after / 1000.0:F1}s (state={player.State})");

        bool landed = Math.Abs(after - target) < 12_000;
        Console.WriteLine(landed ? "  OK: backwards seek landed near the target."
                                 : "  FAIL: backwards seek did not land near the target.");

        await Task.Delay(TimeSpan.FromSeconds(5));
        long advanced = player.Time;
        bool playing = advanced > after + 2_000;
        Console.WriteLine($"  5s later t={advanced / 1000.0:F1}s — " +
                          (playing ? "OK: still playing after the rewind." : "FAIL: playback stalled after rewind."));

        // --- Pause, hold, resume (the live pause the app rides the Tablo buffer for) ---
        Console.WriteLine();
        Console.WriteLine("Pausing for 20s …");
        player.Pause();
        await Task.Delay(TimeSpan.FromSeconds(20));
        Console.WriteLine($"  paused at t={player.Time / 1000.0:F1}s length={player.Length / 1000.0:F1}s " +
                          $"state={player.State}");
        player.Play();
        await Task.Delay(TimeSpan.FromSeconds(6));
        Console.WriteLine($"  resumed t={player.Time / 1000.0:F1}s length={player.Length / 1000.0:F1}s " +
                          $"state={player.State}");
        bool resumed = player.State == VLCState.Playing;

        // --- Jump to the live edge (the LIVE badge) ---
        //
        // A single Time = Length is not enough, and this is why the app pursues
        // the edge instead: VLC's reported Length freezes while paused and stays
        // stale for several seconds after resuming, so the first jump aims at an
        // edge that is already well behind the real one. Re-seek as the reported
        // length catches up, exactly as PlayerWindow's goLiveUntil window does.
        Console.WriteLine();
        Console.WriteLine($"Jumping to live edge (reported {player.Length / 1000.0:F1}s), pursuing …");
        const double toleranceSeconds = 10;
        DateTime deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            long observedEnd = player.Length;
            if (observedEnd - player.Time > toleranceSeconds * 1000)
            {
                player.Time = observedEnd;
            }
            else if (player.Time > 0)
            {
                break;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(500));
        }
        await Task.Delay(TimeSpan.FromSeconds(2));

        long atEdge = player.Time;
        double behind = (player.Length - atEdge) / 1000.0;
        Console.WriteLine($"  t={atEdge / 1000.0:F1}s length={player.Length / 1000.0:F1}s behind={behind:F1}s " +
                          $"state={player.State}");
        bool wentLive = player.State == VLCState.Playing && behind < 20;
        Console.WriteLine(wentLive ? "  OK: go-live reaches the edge when pursued."
                                   : "  FAIL: go-live did not reach the edge.");

        // --- Track enumeration (captions / alternate audio menus) ---
        Console.WriteLine();
        Console.WriteLine($"Audio tracks ({player.AudioTrackCount}):");
        foreach (var t in player.AudioTrackDescription)
        {
            Console.WriteLine($"  id={t.Id} name={t.Name}");
        }
        Console.WriteLine($"Subtitle/CC tracks ({player.SpuCount}):");
        foreach (var t in player.SpuDescription)
        {
            Console.WriteLine($"  id={t.Id} name={t.Name}");
        }

        player.Stop();
        Console.WriteLine();
        bool ok = landed && playing && resumed && wentLive;
        Console.WriteLine(ok ? "VLC live-seek probe OK." : "VLC live-seek probe FAILED.");
        return ok ? 0 : 1;
    }
}
