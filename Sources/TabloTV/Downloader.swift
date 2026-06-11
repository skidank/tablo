import Foundation

enum DownloadPhase: Equatable {
    case queued
    case downloading
    case remuxing
    case failed
}

struct DownloadState: Equatable {
    var phase: DownloadPhase
    var progress: Double = 0
    var message: String?
}

/// Downloads a recording's HLS stream into a single file on disk.
///
/// The Tablo's stream playlist is byterange-based: thousands of #EXTINF
/// entries point into a couple dozen large .ts chunk files. Contiguous
/// ranges over the same file are merged into one Range request each.
struct TabloDownloader {
    let client: TabloClient

    private struct Span {
        let url: URL
        let start: Int?
        let end: Int?  // exclusive

        var length: Int? {
            guard let start, let end else { return nil }
            return end - start
        }
    }

    func download(
        recording: RecordingEpisode,
        to directory: URL,
        progress: @escaping @Sendable (Double) -> Void
    ) async throws -> URL {
        let session = try await client.watch(path: recording.path)
        guard let masterURL = session.playlistURL else {
            throw TabloError(message: "Tablo returned an invalid playlist URL.")
        }
        let master = try await fetchText(masterURL)
        guard let variantLine = master.split(separator: "\n").map(String.init)
                .first(where: { !$0.hasPrefix("#") && !$0.isEmpty }),
              let variantURL = URL(string: variantLine, relativeTo: masterURL) else {
            throw TabloError(message: "Couldn't find the stream playlist.")
        }
        let playlist = try await fetchText(variantURL)
        guard playlist.contains("#EXT-X-ENDLIST") else {
            throw TabloError(message: "Recording is still in progress.")
        }
        let spans = parseSpans(playlist: playlist, base: variantURL)
        guard !spans.isEmpty else {
            throw TabloError(message: "Stream playlist has no segments.")
        }

        let totalBytes = spans.compactMap(\.length).reduce(0, +)
        let outputURL = Self.uniqueOutputURL(for: recording, in: directory, ext: "ts")
        guard FileManager.default.createFile(atPath: outputURL.path, contents: nil) else {
            throw TabloError(message: "Couldn't create a file in \(directory.path). Check the downloads folder in Settings (⌘,).")
        }
        let handle = try FileHandle(forWritingTo: outputURL)

        do {
            var written = 0
            for (index, span) in spans.enumerated() {
                try Task.checkCancellation()
                var req = URLRequest(url: span.url, timeoutInterval: 120)
                let isRanged = span.start != nil && span.end != nil
                if let s = span.start, let e = span.end {
                    req.setValue("bytes=\(s)-\(e - 1)", forHTTPHeaderField: "Range")
                }
                let (tempURL, response) = try await URLSession.shared.download(for: req)
                defer { try? FileManager.default.removeItem(at: tempURL) }
                let status = (response as? HTTPURLResponse)?.statusCode ?? 0
                if isRanged {
                    // A 200 here would be the whole chunk file — appending it
                    // per-span silently corrupts the output. Require 206.
                    guard status == 206 else {
                        throw TabloError(message: "Device ignored a Range request (HTTP \(status)).")
                    }
                } else if !(200..<300).contains(status) {
                    throw TabloError(message: "Stream chunk fetch failed (HTTP \(status)).")
                }
                let reader = try FileHandle(forReadingFrom: tempURL)
                defer { try? reader.close() }
                while let chunk = try reader.read(upToCount: 4 << 20), !chunk.isEmpty {
                    try handle.write(contentsOf: chunk)
                    written += chunk.count
                    // Per-chunk progress: short recordings are only 1-2 merged
                    // spans, so per-span updates would sit at 0% for minutes.
                    if totalBytes > 0 {
                        progress(min(Double(written) / Double(totalBytes), 1))
                    }
                }
                if totalBytes == 0 {
                    progress(Double(index + 1) / Double(spans.count))
                }
            }
            try handle.close()
        } catch {
            try? handle.close()
            try? FileManager.default.removeItem(at: outputURL)
            throw error
        }
        return outputURL
    }

    private func fetchText(_ url: URL) async throws -> String {
        let (data, _) = try await URLSession.shared.data(from: url)
        guard let text = String(data: data, encoding: .utf8) else {
            throw TabloError(message: "Playlist at \(url.lastPathComponent) is not text.")
        }
        return text
    }

    private func parseSpans(playlist: String, base: URL) -> [Span] {
        var spans: [Span] = []
        var pendingRange: (length: Int, offset: Int?)?
        var lastEnd: [String: Int] = [:]

        for raw in playlist.split(separator: "\n") {
            let line = raw.trimmingCharacters(in: .whitespaces)
            if line.hasPrefix("#EXT-X-BYTERANGE:") {
                let parts = line.dropFirst("#EXT-X-BYTERANGE:".count).split(separator: "@")
                if let length = parts.first.flatMap({ Int($0) }) {
                    pendingRange = (length, parts.count > 1 ? Int(parts[1]) : nil)
                }
            } else if !line.hasPrefix("#") && !line.isEmpty {
                guard let url = URL(string: line, relativeTo: base)?.absoluteURL else { continue }
                if let range = pendingRange {
                    // Per HLS spec, a missing offset continues after the
                    // previous range of the same file.
                    let start = range.offset ?? lastEnd[line] ?? 0
                    let end = start + range.length
                    lastEnd[line] = end
                    if let last = spans.last, last.url == url, last.end == start {
                        spans[spans.count - 1] = Span(url: url, start: last.start, end: end)
                    } else {
                        spans.append(Span(url: url, start: start, end: end))
                    }
                } else {
                    spans.append(Span(url: url, start: nil, end: nil))
                }
                pendingRange = nil
            }
        }
        return spans
    }

    static func uniqueOutputURL(for recording: RecordingEpisode, in directory: URL, ext: String) -> URL {
        var name = recording.showTitle
        if let ep = recording.episode, let s = ep.seasonNumber, let n = ep.number, s > 0 || n > 0 {
            name += String(format: " - S%02dE%02d", s, n)
        }
        if let title = recording.episode?.title ?? recording.event?.title, !title.isEmpty {
            name += " - \(title)"
        }
        let safe = name
            .components(separatedBy: CharacterSet(charactersIn: "/\\:?%*|\"<>"))
            .joined(separator: "-")
        var url = directory.appendingPathComponent(safe).appendingPathExtension(ext)
        var counter = 2
        while FileManager.default.fileExists(atPath: url.path) {
            url = directory.appendingPathComponent("\(safe) (\(counter))").appendingPathExtension(ext)
            counter += 1
        }
        return url
    }

    // MARK: - Remux

    static func findFFmpeg() -> URL? {
        for path in ["/opt/homebrew/bin/ffmpeg", "/usr/local/bin/ffmpeg", "/usr/bin/ffmpeg"] {
            if FileManager.default.isExecutableFile(atPath: path) {
                return URL(fileURLWithPath: path)
            }
        }
        return nil
    }

    /// Lossless remux .ts → .mp4 (copy codecs). Deletes the input on success.
    static func remux(_ input: URL, ffmpeg: URL) async throws -> URL {
        // Uniquify the .mp4 separately: the .ts name being free doesn't mean
        // the .mp4 is (successful remuxes delete their .ts), and clobbering
        // an existing download would lose user data.
        let dir = input.deletingLastPathComponent()
        let base = input.deletingPathExtension().lastPathComponent
        var output = dir.appendingPathComponent(base).appendingPathExtension("mp4")
        var counter = 2
        while FileManager.default.fileExists(atPath: output.path) {
            output = dir.appendingPathComponent("\(base) (\(counter))").appendingPathExtension("mp4")
            counter += 1
        }

        // stderr goes to a temp file, not a pipe: a glitchy OTA stream makes
        // -c copy spew per-packet errors, and an unread pipe fills its 64KB
        // buffer and deadlocks ffmpeg mid-write — hanging the whole queue.
        let errURL = FileManager.default.temporaryDirectory
            .appendingPathComponent("tablotv-ffmpeg-\(UUID().uuidString).log")
        FileManager.default.createFile(atPath: errURL.path, contents: nil)
        let errHandle = try FileHandle(forWritingTo: errURL)
        defer {
            try? errHandle.close()
            try? FileManager.default.removeItem(at: errURL)
        }

        let process = Process()
        process.executableURL = ffmpeg
        process.arguments = [
            "-nostdin", "-hide_banner", "-loglevel", "error",
            "-i", input.path,
            "-c", "copy", "-movflags", "+faststart",
            output.path,
        ]
        process.standardError = errHandle
        process.standardOutput = FileHandle.nullDevice

        try await withCheckedThrowingContinuation { (cont: CheckedContinuation<Void, Error>) in
            process.terminationHandler = { p in
                if p.terminationStatus == 0 {
                    cont.resume()
                } else {
                    let err = (try? String(contentsOf: errURL, encoding: .utf8)) ?? ""
                    cont.resume(throwing: TabloError(message: "ffmpeg failed: \(err.prefix(300))"))
                }
            }
            do {
                try process.run()
            } catch {
                // Never started — the termination handler won't fire.
                process.terminationHandler = nil
                cont.resume(throwing: error)
            }
        }
        try? FileManager.default.removeItem(at: input)
        return output
    }
}
