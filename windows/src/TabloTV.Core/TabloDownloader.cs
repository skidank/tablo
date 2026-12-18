using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;

namespace TabloTV.Core;

public enum DownloadPhase
{
    Queued,
    Downloading,
    Remuxing,
    Failed,
}

/// <summary>One contiguous byte range of one source <c>.ts</c> chunk file.</summary>
public sealed class DownloadSpan
{
    public required Uri Uri { get; init; }
    public long? Start { get; init; }

    /// <summary>Exclusive.</summary>
    public long? End { get; init; }

    public long? Length => End - Start;

    public bool IsRanged => Start is not null && End is not null;
}

/// <summary>What a recording's download will actually request, before doing it.</summary>
public sealed class DownloadPlan
{
    public required Uri VariantUri { get; init; }
    public required IReadOnlyList<DownloadSpan> Spans { get; init; }

    /// <summary>Playlist entries before contiguous ranges were merged.</summary>
    public required int SegmentCount { get; init; }

    public required long TotalBytes { get; init; }
}

/// <summary>
/// Downloads a recording's HLS stream into a single file on disk.
///
/// <para>The Tablo's stream playlist is byterange-based: thousands of #EXTINF
/// entries point into a couple dozen large .ts chunk files. Contiguous ranges
/// over the same file are merged into one Range request each.</para>
/// </summary>
public sealed class TabloDownloader
{
    private readonly TabloClient _client;

    // Separate from the API client's: chunk reads are long-lived by design.
    private static readonly HttpClient Http = TabloClient.CreateHttpClient(TimeSpan.FromMinutes(10));

    public TabloDownloader(TabloClient client) => _client = client;

    /// <summary>
    /// Default landing spot: the user's Videos folder (Movies on macOS).
    ///
    /// <para><see cref="Environment.SpecialFolderOption.DoNotVerify"/> matters:
    /// the default option returns "" when the folder isn't physically present
    /// (Server/LTSC images, a deleted or redirected Videos folder), and
    /// <c>Path.Combine("", "Tablo")</c> is a <b>relative</b> path that would
    /// resolve against the install directory. DoNotVerify yields the real
    /// profile path without creating anything, which matters because Settings
    /// reads this purely to display it.</para>
    /// </summary>
    public static string DefaultDirectory
    {
        get
        {
            string videos = Environment.GetFolderPath(
                Environment.SpecialFolder.MyVideos, Environment.SpecialFolderOption.DoNotVerify);
            if (videos.Length == 0)
            {
                videos = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Videos");
            }
            return Path.Combine(videos, "Tablo");
        }
    }

    /// <summary>
    /// Resolve the playlist and work out the merged range requests without
    /// transferring anything.
    /// </summary>
    public async Task<DownloadPlan> PlanAsync(RecordingEpisode recording, CancellationToken ct = default)
    {
        WatchSession session = await _client.WatchAsync(recording.Path, ct).ConfigureAwait(false);
        if (session.PlaylistUri is not { } masterUri)
        {
            throw new TabloException("Tablo returned an invalid playlist URL.");
        }
        Uri variantUri = await TabloClient.FirstVariantAsync(masterUri, ct).ConfigureAwait(false)
                         ?? throw new TabloException("Couldn't find the stream playlist.");

        string playlist = await Http.GetStringAsync(variantUri, ct).ConfigureAwait(false);
        if (!playlist.Contains("#EXT-X-ENDLIST", StringComparison.Ordinal))
        {
            throw new TabloException("Recording is still in progress.");
        }

        (List<DownloadSpan> spans, int segmentCount) = ParseSpans(playlist, variantUri);
        if (spans.Count == 0)
        {
            throw new TabloException("Stream playlist has no segments.");
        }

        return new DownloadPlan
        {
            VariantUri = variantUri,
            Spans = spans,
            SegmentCount = segmentCount,
            TotalBytes = spans.Sum(s => s.Length ?? 0),
        };
    }

    /// <summary>
    /// Download a finished recording into <paramref name="directory"/>, returning
    /// the written file's path. Progress is reported 0…1.
    /// </summary>
    public async Task<string> DownloadAsync(
        RecordingEpisode recording,
        string directory,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        DownloadPlan plan = await PlanAsync(recording, ct).ConfigureAwait(false);

        string outputPath = UniqueOutputPath(recording, directory, "ts");
        // Transfer into a ".part" sidecar and rename on success. Writing straight
        // to the final name means a kill, crash or power cut leaves a truncated
        // file that is indistinguishable from a completed download — the catch
        // below only covers failures we actually observe.
        string partPath = outputPath + ".part";

        FileStream output;
        try
        {
            // Create, not CreateNew: a stale .part from a previous abrupt exit
            // must not block the retry.
            output = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None,
                bufferSize: 1 << 20, useAsync: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new TabloException(
                $"Couldn't create a file in {directory}. Check the downloads folder in Settings. ({e.Message})", e);
        }

        try
        {
            long written = 0;
            // Throttle progress reports. `source.ReadAsync` returns per socket
            // read (~16-64 KB), not per buffer, so reporting on every read posts
            // to the dispatcher 60-200x/sec for the whole transfer.
            long lastReportedBytes = 0;
            long lastReportTicks = Environment.TickCount64;

            byte[] buffer = new byte[4 << 20];
            await using (output.ConfigureAwait(false))
            {
                for (int index = 0; index < plan.Spans.Count; index++)
                {
                    ct.ThrowIfCancellationRequested();
                    DownloadSpan span = plan.Spans[index];

                    using var request = new HttpRequestMessage(HttpMethod.Get, span.Uri);
                    if (span.Start is { } start && span.End is { } end)
                    {
                        request.Headers.Range = new RangeHeaderValue(start, end - 1);
                    }

                    using HttpResponseMessage response = await Http
                        .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

                    int status = (int)response.StatusCode;
                    if (span.IsRanged)
                    {
                        // A 200 here would be the whole chunk file — appending it
                        // per-span silently corrupts the output. Require 206.
                        if (status != 206)
                        {
                            throw new TabloException($"Device ignored a Range request (HTTP {status}).");
                        }
                    }
                    else if (!response.IsSuccessStatusCode)
                    {
                        throw new TabloException($"Stream chunk fetch failed (HTTP {status}).");
                    }

                    Stream source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    await using (source.ConfigureAwait(false))
                    {
                        int read;
                        while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                        {
                            await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                            written += read;
                            // Sub-span progress: short recordings are only 1-2
                            // merged spans, so per-span updates would sit at 0%
                            // for minutes.
                            long now = Environment.TickCount64;
                            if (plan.TotalBytes > 0
                                && (now - lastReportTicks >= 250 || written - lastReportedBytes >= (1 << 20)))
                            {
                                lastReportTicks = now;
                                lastReportedBytes = written;
                                progress?.Report(Math.Min((double)written / plan.TotalBytes, 1));
                            }
                        }
                    }

                    if (plan.TotalBytes == 0)
                    {
                        progress?.Report((double)(index + 1) / plan.Spans.Count);
                    }
                }
            }

            // Land on 100% before the row flips to "Remuxing"; the throttle above
            // will usually have stopped a little short.
            if (plan.TotalBytes > 0)
            {
                progress?.Report(1);
            }

            // Re-uniquify: another download may have claimed the name while this
            // one was transferring.
            if (File.Exists(outputPath))
            {
                outputPath = UniqueOutputPath(recording, directory, "ts");
            }
            File.Move(partPath, outputPath);
            return outputPath;
        }
        catch
        {
            TryDelete(partPath);
            throw;
        }
    }

    private static (List<DownloadSpan> Spans, int SegmentCount) ParseSpans(string playlist, Uri baseUri)
    {
        var spans = new List<DownloadSpan>();
        (long Length, long? Offset)? pendingRange = null;
        var lastEnd = new Dictionary<string, long>(StringComparer.Ordinal);
        int segmentCount = 0;

        foreach (string raw in playlist.Split('\n'))
        {
            string line = raw.Trim();
            if (line.StartsWith("#EXT-X-BYTERANGE:", StringComparison.Ordinal))
            {
                if (TabloClient.ParseByteRange(line) is { } range)
                {
                    pendingRange = range;
                }
            }
            else if (line.Length > 0 && !line.StartsWith('#'))
            {
                segmentCount++;
                if (!Uri.TryCreate(baseUri, line, out Uri? uri))
                {
                    continue;
                }

                if (pendingRange is { } range)
                {
                    // Per HLS spec, a missing offset continues after the previous
                    // range of the same file.
                    long start = range.Offset ?? (lastEnd.TryGetValue(line, out long previous) ? previous : 0);
                    long end = start + range.Length;
                    lastEnd[line] = end;

                    DownloadSpan? last = spans.Count > 0 ? spans[^1] : null;
                    if (last is not null && last.Uri == uri && last.End == start)
                    {
                        spans[^1] = new DownloadSpan { Uri = uri, Start = last.Start, End = end };
                    }
                    else
                    {
                        spans.Add(new DownloadSpan { Uri = uri, Start = start, End = end });
                    }
                }
                else
                {
                    spans.Add(new DownloadSpan { Uri = uri });
                }
                pendingRange = null;
            }
        }
        return (spans, segmentCount);
    }

    public static string UniqueOutputPath(RecordingEpisode recording, string directory, string extension)
    {
        var name = new StringBuilder(recording.ShowTitle);
        if (recording.Episode is { } episode
            && episode.SeasonNumber is { } season && episode.Number is { } number
            && (season > 0 || number > 0))
        {
            name.Append($" - S{season:00}E{number:00}");
        }
        string? title = recording.Episode?.Title ?? recording.Event?.Title;
        if (!string.IsNullOrEmpty(title))
        {
            name.Append(" - ").Append(title);
        }

        string safe = SanitizeFileName(name.ToString());
        string path = Path.Combine(directory, $"{safe}.{extension}");
        int counter = 2;
        while (File.Exists(path))
        {
            path = Path.Combine(directory, $"{safe} ({counter}).{extension}");
            counter++;
        }
        return path;
    }

    /// <summary>
    /// Windows is fussier than macOS about filenames: beyond the illegal
    /// characters it rejects trailing dots/spaces and a handful of reserved
    /// device names, and a show legitimately called "Nova" or "Aux" would
    /// otherwise produce a file that cannot be created.
    /// </summary>
    internal static string SanitizeFileName(string name)
    {
        var illegal = new HashSet<char>(Path.GetInvalidFileNameChars());
        foreach (char c in @"/\:?%*|""<>")
        {
            illegal.Add(c);
        }

        var builder = new StringBuilder(name.Length);
        foreach (char c in name)
        {
            builder.Append(illegal.Contains(c) ? '-' : c);
        }

        string safe = builder.ToString().TrimEnd(' ', '.');
        if (safe.Length == 0)
        {
            safe = "Recording";
        }

        string stem = safe.Split('.')[0];
        string[] reserved =
        [
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        ];
        if (reserved.Contains(stem, StringComparer.OrdinalIgnoreCase))
        {
            safe = "_" + safe;
        }
        return safe;
    }

    // MARK: - Remux

    /// <summary>
    /// Locate ffmpeg: PATH first, then the places the common Windows installers
    /// put it. Optional — a missing ffmpeg just leaves the playable .ts.
    /// Only locations a standard user can't plant a binary in (or the user's own
    /// profile) are probed: C:\ffmpeg is deliberately absent, since any account
    /// can create it and the exe would then run as whoever downloads next.
    /// </summary>
    public static string? FindFFmpeg()
    {
        string exe = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";

        string? pathVariable = Environment.GetEnvironmentVariable("PATH");
        if (pathVariable is not null)
        {
            foreach (string directory in pathVariable.Split(Path.PathSeparator))
            {
                if (directory.Length == 0)
                {
                    continue;
                }
                try
                {
                    string candidate = Path.Combine(directory, exe);
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
                catch (ArgumentException)
                {
                    // A malformed PATH entry; skip it.
                }
            }
        }

        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string[] candidates = OperatingSystem.IsWindows()
            ?
            [
                @"C:\Program Files\ffmpeg\bin\ffmpeg.exe",
                @"C:\ProgramData\chocolatey\bin\ffmpeg.exe",
                Path.Combine(local, @"Microsoft\WinGet\Links\ffmpeg.exe"),
            ]
            : ["/opt/homebrew/bin/ffmpeg", "/usr/local/bin/ffmpeg", "/usr/bin/ffmpeg"];

        return candidates.FirstOrDefault(File.Exists);
    }

    /// <summary>
    /// Lossless remux .ts → .mp4 (copy codecs). Deletes the input on success.
    /// </summary>
    public static async Task<string> RemuxAsync(string input, string ffmpeg, CancellationToken ct = default)
    {
        // Uniquify the .mp4 separately: the .ts name being free doesn't mean the
        // .mp4 is (successful remuxes delete their .ts), and clobbering an
        // existing download would lose user data.
        string directory = Path.GetDirectoryName(input) ?? ".";
        string stem = Path.GetFileNameWithoutExtension(input);
        string output = Path.Combine(directory, stem + ".mp4");
        int counter = 2;
        while (File.Exists(output))
        {
            output = Path.Combine(directory, $"{stem} ({counter}).mp4");
            counter++;
        }

        var startInfo = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
        };
        foreach (string argument in new[]
                 {
                     "-nostdin", "-hide_banner", "-loglevel", "error",
                     "-i", input,
                     "-c", "copy", "-movflags", "+faststart",
                     output,
                 })
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new TabloException("Couldn't start ffmpeg.");
        }

        // Cooperative cancellation below only covers an exit we observe; this
        // covers being force-killed, crashing, or losing power mid-remux.
        ChildProcessReaper.Adopt(process);

        // Both pipes are drained concurrently with the wait: a glitchy OTA stream
        // makes `-c copy` spew per-packet errors, and an unread pipe fills its
        // buffer and deadlocks ffmpeg mid-write — hanging the whole queue.
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(ct);
        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        process.StandardInput.Close();

        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            TryDelete(output);
            throw;
        }

        string error = await stderrTask.ConfigureAwait(false);
        await stdoutTask.ConfigureAwait(false);

        if (process.ExitCode != 0)
        {
            TryDelete(output);
            string detail = error.Length > 300 ? error[..300] : error;
            throw new TabloException($"ffmpeg failed: {detail}");
        }

        TryDelete(input);
        return output;
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                // TerminateProcess is asynchronous: ffmpeg still holds the .mp4
                // handle open when Kill returns, so deleting it on the next line
                // would hit a sharing violation and leave a truncated file.
                process.WaitForExit(5000);
            }
        }
        catch (Exception)
        {
            // Already gone, or we lost the race with its exit.
        }
    }

    private static void TryDelete(string path)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
                return;
            }
            catch (IOException) when (attempt < 2)
            {
                // Antivirus or the search indexer can hold a handle for a moment
                // after the writer exits.
                Thread.Sleep(100);
            }
            catch (Exception)
            {
                // A partial file we couldn't clean up isn't worth failing over.
                return;
            }
        }
    }
}
