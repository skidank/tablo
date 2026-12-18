import Foundation
import Network

/// A tiny in-process HLS proxy on `127.0.0.1` that makes live playback usable
/// over a high-latency link (e.g. a VPN back home).
///
/// **The problem.** Over a VPN the LAN's assumptions break in two ways:
///  1. The Tablo serves live TV as a *growing* event playlist — every 1-second
///     segment since tune-in stays listed, so the media playlist is hundreds of
///     KB and grows forever, and AVPlayer re-downloads the whole thing on every
///     ~1s reload.
///  2. Far more importantly: each 1-second segment is a separate HTTP request,
///     and the device answers each with a fixed ~250ms latency (measured; not
///     fixable with keep-alive). Many tiny requests never fill the pipe — the
///     real per-segment throughput is ~5 Mbps, below the stream bitrate, so
///     playback falls behind and stalls. A single *large* read of the same
///     bytes gets ~30 Mbps, because the per-request latency is amortized.
///
/// **The fix.** This proxy sits between AVPlayer and the Tablo, entirely
/// in-process on loopback. It:
///  - fetches the Tablo playlist *incrementally* with HTTP `Range` (after the
///    first load only newly-appended bytes cross the VPN) and re-serves it from
///    localhost — verbatim, not windowed, so AVPlayer sees the same growing,
///    stable-timeline playlist as the device and the live-edge/scrub math holds;
///  - reads the segment data (`segw.ts`) ahead of the play head in *large
///    sequential batches* into a bounded local ring buffer, then serves
///    AVPlayer's many small byte-range requests instantly from that buffer.
///
/// So the VPN sees a few big efficient transfers instead of hundreds of small
/// latency-bound ones. A direct-fetch fallback (see `SegmentReader.data`) keeps
/// playback correct even when a request falls outside the buffer, so the
/// optimization can never make things *worse* than fetching straight from the
/// device. Recordings are finite, static playlists and play straight from the
/// Tablo without this.
final class LivePlaylistProxy: @unchecked Sendable {
    /// Serial queue owning the listener and all connection I/O.
    private let queue = DispatchQueue(label: "com.tablotv.live-playlist-proxy")
    private let masterURL: URL
    private let session: URLSession
    /// Set once in `start()` before the listener accepts connections.
    private var cache: PlaylistCache?
    private var reader: SegmentReader?
    private var readerLoop: Task<Void, Never>?
    private var listener: NWListener?

    /// Cap on an HTTP request head we'll buffer before giving up — bodyless GETs
    /// are tiny; anything larger is a stuck or hostile connection.
    private static let maxRequestHead = 32 * 1024

    init(master: URL) {
        self.masterURL = master
        let config = URLSessionConfiguration.ephemeral
        config.requestCachePolicy = .reloadIgnoringLocalCacheData
        config.timeoutIntervalForRequest = 20
        // One big read at a time is the whole point; allow a couple in flight.
        config.httpMaximumConnectionsPerHost = 4
        self.session = URLSession(configuration: config)
    }

    /// Resolve the Tablo variant, bind a loopback-only listener, and return the
    /// `http://127.0.0.1:<port>/live.m3u8` URL to hand to AVPlayer. Transactional:
    /// on any throw the listener is cancelled and no reader Task is left running.
    func start() async throws -> URL {
        guard let variant = try await TabloClient.firstVariant(inMasterAt: masterURL) else {
            throw TabloError(message: "Live stream has no variant playlist.")
        }
        let cache = PlaylistCache(variant: variant, session: session)
        let reader = SegmentReader(session: session)
        self.cache = cache
        self.reader = reader

        // Bind loopback only, so the proxy isn't reachable from the LAN/VPN.
        let parameters = NWParameters.tcp
        parameters.requiredLocalEndpoint = NWEndpoint.hostPort(host: "127.0.0.1", port: .any)
        let listener = try NWListener(using: parameters)
        self.listener = listener
        listener.newConnectionHandler = { [weak self] connection in
            self?.accept(connection)
        }

        do {
            let port: UInt16 = try await withCheckedThrowingContinuation { continuation in
                // The listener can emit .ready then later .failed; resume exactly
                // once. Handlers all fire on `queue`, but the flag needs to be a
                // Sendable reference to satisfy strict concurrency.
                let once = ResumeOnce()
                listener.stateUpdateHandler = { state in
                    switch state {
                    case .ready:
                        if let port = listener.port?.rawValue, once.claim() {
                            continuation.resume(returning: port)
                        }
                    case .failed(let error):
                        if once.claim() {
                            continuation.resume(throwing: error)
                        }
                    default:
                        break
                    }
                }
                listener.start(queue: queue)
            }
            guard let url = URL(string: "http://127.0.0.1:\(port)/live.m3u8") else {
                throw TabloError(message: "Could not form the local playlist URL.")
            }
            // Start read-ahead only now that we're bound and returning a URL, so
            // a throw above can never leak the reader Task.
            readerLoop = Task { await reader.run() }
            return url
        } catch {
            stop()
            throw error
        }
    }

    func stop() {
        readerLoop?.cancel()
        readerLoop = nil
        queue.async { [self] in
            listener?.cancel()
            listener = nil
        }
    }

    // MARK: - Connection handling

    private func accept(_ connection: NWConnection) {
        connection.start(queue: queue)
        receive(connection, buffer: Data())
    }

    /// Read until the end of the HTTP request head (`\r\n\r\n`); these are
    /// bodyless GETs, so that's the whole request. Bounded by `maxRequestHead`
    /// so a connection that never terminates its head can't grow unboundedly.
    private func receive(_ connection: NWConnection, buffer: Data) {
        connection.receive(minimumIncompleteLength: 1, maximumLength: 8 * 1024) { [weak self] data, _, isComplete, error in
            guard let self else { connection.cancel(); return }
            var buffer = buffer
            if let data { buffer.append(data) }
            if let terminator = buffer.range(of: Data("\r\n\r\n".utf8)) {
                let head = buffer.subdata(in: buffer.startIndex..<terminator.lowerBound)
                self.serve(connection, head: String(data: head, encoding: .utf8) ?? "")
            } else if error != nil || isComplete || buffer.count > Self.maxRequestHead {
                connection.cancel()
            } else {
                self.receive(connection, buffer: buffer)
            }
        }
    }

    private func serve(_ connection: NWConnection, head: String) {
        let requestLine = head.split(whereSeparator: \.isNewline).first ?? ""
        let path = requestLine.split(separator: " ").dropFirst().first.map(String.init) ?? ""
        let resource = path.split(separator: "?").first.map(String.init) ?? path

        Task { [weak self] in
            guard let self else { connection.cancel(); return }
            switch resource {
            case "/live.m3u8":
                guard let cache = self.cache else { return self.notFound(connection) }
                do {
                    let body = try await cache.playlist()
                    self.send(connection, status: "200 OK",
                              contentType: "application/vnd.apple.mpegurl", body: body)
                } catch {
                    self.send(connection, status: "502 Bad Gateway", contentType: "text/plain",
                              body: Data("upstream error".utf8))
                }
            case "/seg":
                // Each segment is a distinct URL carrying its source file (s) and
                // byte range (o, l), fetched with a plain GET. `s` must point at
                // the Tablo — never fetch an arbitrary host on a caller's behalf.
                guard let reader = self.reader,
                      let (source, offset, length) = Self.parseSeg(path),
                      source.host == self.masterURL.host else {
                    return self.notFound(connection)
                }
                do {
                    let body = try await reader.data(source: source, offset: offset, length: length)
                    self.send(connection, status: "200 OK", contentType: "video/mp2t", body: body)
                } catch {
                    self.send(connection, status: "502 Bad Gateway", contentType: "text/plain",
                              body: Data("upstream error".utf8))
                }
            default:
                self.notFound(connection)
            }
        }
    }

    /// Parse `s` (percent-encoded source URL), `o` (offset) and `l` (length)
    /// from a `/seg?s=…&o=…&l=…` request path.
    /// Out-of-bounds `o`/`l` are rejected (404): any local process can reach
    /// this port, and an unchecked huge value would overflow the reader's
    /// offset arithmetic and crash the app.
    static func parseSeg(_ path: String) -> (source: URL, offset: Int, length: Int)? {
        guard let query = path.split(separator: "?").dropFirst().first else { return nil }
        var sourceString: String?
        var offset: Int?
        var length: Int?
        for pair in query.split(separator: "&") {
            let kv = pair.split(separator: "=", maxSplits: 1)
            guard kv.count == 2 else { continue }
            switch kv[0] {
            case "s": sourceString = String(kv[1]).removingPercentEncoding
            case "o": offset = Int(kv[1])
            case "l": length = Int(kv[1])
            default: break
            }
        }
        guard let sourceString, let source = URL(string: sourceString),
              let offset, let length,
              TabloClient.isValidByteRange(offset: offset, length: length) else { return nil }
        return (source, offset, length)
    }

    private func notFound(_ connection: NWConnection) {
        send(connection, status: "404 Not Found", contentType: "text/plain", body: Data("not found".utf8))
    }

    /// Write an HTTP response. Header and body are sent as two frames so the
    /// (potentially multi-MB) body isn't copied into a combined buffer first.
    private func send(_ connection: NWConnection, status: String, contentType: String, body: Data) {
        var head = "HTTP/1.1 \(status)\r\n"
        head += "Content-Type: \(contentType)\r\n"
        head += "Content-Length: \(body.count)\r\n"
        head += "Cache-Control: no-cache, no-store\r\n"
        head += "Connection: close\r\n\r\n"
        connection.send(content: Data(head.utf8), isComplete: false, completion: .contentProcessed { _ in })
        connection.send(content: body.isEmpty ? nil : body, isComplete: true,
                        completion: .contentProcessed { _ in connection.cancel() })
    }
}

/// One-shot latch so a continuation resumes exactly once across listener state
/// callbacks.
private final class ResumeOnce: @unchecked Sendable {
    private let lock = NSLock()
    private var claimed = false
    func claim() -> Bool {
        lock.lock()
        defer { lock.unlock() }
        if claimed { return false }
        claimed = true
        return true
    }
}

/// Owns the running copy of the Tablo's growing live playlist and produces the
/// version AVPlayer sees. An actor so concurrent AVPlayer reloads serialize onto
/// one incremental fetch. The rewritten output is built up as new lines arrive
/// (never re-parsed from scratch), so a reload costs O(new bytes), not O(whole
/// session).
private actor PlaylistCache {
    private let variant: URL
    private let session: URLSession
    /// Total Tablo playlist bytes fetched so far — the offset the next `Range`
    /// request continues from. The live playlist only ever grows (append-only,
    /// `MEDIA-SEQUENCE` fixed at 1), so earlier bytes never change.
    private var bytesConsumed = 0
    /// Fetched bytes not yet ending on a newline — a partial trailing line held
    /// back until the rest arrives, so we never rewrite half a segment.
    private var pendingLine = Data()
    /// Rewriter carry-over: an `EXT-X-BYTERANGE` awaiting its URI line.
    private var pendingRange: (offset: Int, length: Int)?
    /// The rewritten playlist AVPlayer sees, extended in place as lines arrive.
    private var rewrittenBody = Data()

    init(variant: URL, session: URLSession) {
        self.variant = variant
        self.session = session
    }

    func playlist() async throws -> Data {
        try await refresh()
        return rewrittenBody
    }

    /// Pull just the bytes appended since last time and fold them into the
    /// rewritten output.
    private func refresh() async throws {
        var request = URLRequest(url: variant)
        request.cachePolicy = .reloadIgnoringLocalCacheData
        if bytesConsumed > 0 {
            request.setValue("bytes=\(bytesConsumed)-", forHTTPHeaderField: "Range")
        }
        let (data, response) = try await session.data(for: request)
        guard let http = response as? HTTPURLResponse else {
            throw TabloError(message: "No response for the live playlist.")
        }
        switch http.statusCode {
        case 200:
            // Full body (initial seed, or the server ignored Range) — start over.
            bytesConsumed = 0
            pendingLine = Data()
            pendingRange = nil
            rewrittenBody = Data()
            ingest(data)
        case 206:
            ingest(data)
        case 416:
            break            // nothing new since last poll
        default:
            throw TabloError(message: "Live playlist fetch failed (HTTP \(http.statusCode)).")
        }
    }

    /// Rewrite newly-arrived source bytes and append to `rewrittenBody`:
    ///  - Keep `EXT-X-MEDIA-SEQUENCE`/durations verbatim — no windowing / no
    ///    re-base — so AVPlayer sees the device's growing, stable timeline and
    ///    the live-edge/scrubber math holds. (Free: we serve from localhost.)
    ///  - Fold each `EXT-X-BYTERANGE` into a *distinct* URL (`seg?s=…&o=…&l=…`)
    ///    carrying its own source file, and drop the byte-range tag, so every
    ///    segment is an ordinary self-contained HLS segment. (Shared byte-range
    ///    URIs made AVPlayer treat them as one file and re-seek to offset 0; and
    ///    the Tablo splits a stream across several `segw.ts` files whose offsets
    ///    each restart at 0, so an offset is only meaningful paired with its file.)
    private func ingest(_ data: Data) {
        bytesConsumed += data.count
        pendingLine.append(data)
        // Process only through the last complete line; carry the partial tail.
        guard let lastNewline = pendingLine.lastIndex(of: UInt8(ascii: "\n")) else { return }
        let complete = pendingLine[pendingLine.startIndex...lastNewline]
        pendingLine = Data(pendingLine[pendingLine.index(after: lastNewline)...])
        guard let text = String(data: complete, encoding: .utf8) else { return }

        var appended = ""
        for rawLine in text.split(separator: "\n", omittingEmptySubsequences: false) {
            let line = rawLine.hasSuffix("\r") ? String(rawLine.dropLast()) : String(rawLine)
            if line.isEmpty { continue }
            if line.hasPrefix("#EXT-X-BYTERANGE:") {
                if let (length, offset) = TabloClient.parseByteRange(line), let offset {
                    pendingRange = (offset, length)
                }
            } else if line.hasPrefix("#") {
                appended += line + "\n"
            } else if let range = pendingRange,
                      let absolute = URL(string: line, relativeTo: variant)?.absoluteURL,
                      let encoded = absolute.absoluteString.addingPercentEncoding(withAllowedCharacters: .alphanumerics) {
                appended += "seg?s=\(encoded)&o=\(range.offset)&l=\(range.length)\n"
                pendingRange = nil
            } else {
                appended += line + "\n"      // no usable byte range — pass URI through
                pendingRange = nil
            }
        }
        rewrittenBody.append(Data(appended.utf8))
    }
}

/// Reads a `segw.ts` file ahead of the play head in large sequential batches
/// into a bounded ring buffer, and answers AVPlayer's small per-segment requests
/// from it. This turns the VPN's traffic from hundreds of tiny latency-bound
/// requests into a few big efficient ones.
///
/// Read-ahead follows the file the play head is actually in: each request names
/// its own source file, and when that differs from the one we're buffering (a
/// ~5-min `segw.ts` rotation, or a rewind/seek into another file) we re-anchor
/// onto it. Correctness never depends on the read-ahead — any range that isn't
/// buffered (rewind past the ring, reader momentarily behind) is fetched directly
/// from that file, exactly what playback did before this existed.
private actor SegmentReader {
    private let session: URLSession

    /// ~64 MB window of already-downloaded bytes; big reads amortize the
    /// device's per-request latency, and the buffer covers read-ahead plus a
    /// short rewind. Longer rewinds fall back to direct fetches.
    private static let ringSize = 64 * 1024 * 1024
    /// Cap on a single upstream read. 16 MB is well past the point where
    /// throughput saturates (~30 Mbps in testing).
    private static let chunk = 16 * 1024 * 1024
    /// A batch is fetched atomically, so the request waiting on it can't be
    /// served until the whole batch lands. Start small (fast first frame / seek)
    /// and ramp toward `chunk` so steady-state reads stay big and efficient.
    private static let initialChunk = 1 * 1024 * 1024
    /// Keep this far ahead of the play head when data is available.
    private static let readAhead = 24 * 1024 * 1024
    /// A request this far beyond what we've fetched is a forward seek / go-live,
    /// not normal read-ahead lag — re-anchor rather than grind through the gap.
    private static let seekJump = 8 * 1024 * 1024

    /// Allocated lazily on the first anchor (and uninitialized — we only ever
    /// read bytes we wrote), so a brief tune that never plays a segment doesn't
    /// commit 64 MB.
    private var ring: [UInt8] = []
    /// Valid buffered bytes are the absolute range `[validStart, downloaded)`.
    private var validStart = 0
    private var downloaded = 0
    /// End offset of the most recent request — where playback is reading now.
    private var playFrontier = 0
    /// Current per-batch size, ramped from `initialChunk` to `chunk`.
    private var batch = SegmentReader.initialChunk
    /// The segw.ts file the ring is currently reading ahead on. Offsets in the
    /// ring only mean anything relative to this file; nil until the first serve.
    private var currentSource: URL?

    init(session: URLSession) {
        self.session = session
    }

    /// Serve one segment (`[offset, offset+length)` within `source`). Read-ahead
    /// tracks the file of the current play head; everything else (deep rewinds,
    /// reader lag) is fetched directly so playback is always correct.
    func data(source: URL, offset: Int, length: Int) async throws -> Data {
        let end = offset + length - 1

        if currentSource != source {
            currentSource = source        // first request, or the play head moved to another file
            anchor(at: offset)
        } else if offset > downloaded + Self.seekJump {
            anchor(at: offset)            // forward seek / go-live within the same file
        }
        playFrontier = max(playFrontier, end + 1)

        // Rewind before the buffered window: fetch directly, leave read-ahead.
        if offset < validStart {
            return try await fetchRaw(source: source, start: offset, end: end)
        }

        // Wait briefly for the read-ahead loop to cover this range.
        let deadline = Date().addingTimeInterval(8)
        while currentSource == source, downloaded <= end, Date() < deadline {
            try? await Task.sleep(nanoseconds: 25 * NSEC_PER_MSEC)
        }
        if currentSource == source, offset >= validStart, end < downloaded {
            return read(start: offset, end: end)
        }
        return try await fetchRaw(source: source, start: offset, end: end)   // reader too slow
    }

    /// Background read-ahead: keep pulling large batches on the current file until
    /// we're `readAhead` bytes past the play head, then idle. At a file's end
    /// (or the live edge) reads come back empty and we wait for more.
    func run() async {
        while !Task.isCancelled {
            guard let source = currentSource,
                  downloaded < playFrontier + Self.readAhead else {
                try? await Task.sleep(nanoseconds: 80 * NSEC_PER_MSEC)
                continue
            }
            let want = min(batch, playFrontier + Self.readAhead - downloaded)
            let startOffset = downloaded
            do {
                let data = try await fetchRaw(source: source, start: startOffset,
                                              end: startOffset + want - 1)
                // A request may have re-anchored (file change / seek) during the
                // fetch; only commit if the target didn't move under us.
                guard currentSource == source, downloaded == startOffset else { continue }
                if data.isEmpty {
                    try? await Task.sleep(nanoseconds: 250 * NSEC_PER_MSEC)   // at the edge
                } else {
                    append(data)
                    batch = min(Self.chunk, batch * 2)
                }
            } catch {
                try? await Task.sleep(nanoseconds: 250 * NSEC_PER_MSEC)
            }
        }
    }

    // MARK: - Ring buffer

    private func anchor(at offset: Int) {
        if ring.isEmpty {
            ring = [UInt8](unsafeUninitializedCapacity: Self.ringSize) { _, count in
                count = Self.ringSize
            }
        }
        validStart = offset
        downloaded = offset
        playFrontier = offset
        batch = Self.initialChunk        // ramp again from small for a snappy seek
    }

    private func append(_ data: Data) {
        writeRing(data, at: downloaded)
        downloaded += data.count
        if downloaded - validStart > Self.ringSize {
            validStart = downloaded - Self.ringSize
        }
    }

    private func writeRing(_ data: Data, at absoluteOffset: Int) {
        let size = Self.ringSize
        ring.withUnsafeMutableBytes { dst in
            data.withUnsafeBytes { src in
                var read = 0
                var offset = absoluteOffset
                while read < src.count {
                    let index = offset % size
                    let n = min(src.count - read, size - index)
                    memcpy(dst.baseAddress! + index, src.baseAddress! + read, n)
                    read += n
                    offset += n
                }
            }
        }
    }

    private func read(start: Int, end: Int) -> Data {
        let size = Self.ringSize
        let length = end - start + 1
        var out = Data(count: length)
        out.withUnsafeMutableBytes { dst in
            ring.withUnsafeBytes { src in
                var written = 0
                var offset = start
                while written < length {
                    let index = offset % size
                    let n = min(length - written, size - index)
                    memcpy(dst.baseAddress! + written, src.baseAddress! + index, n)
                    written += n
                    offset += n
                }
            }
        }
        return out
    }

    // MARK: - Upstream fetches

    private func fetchRaw(source: URL, start: Int, end: Int) async throws -> Data {
        var request = URLRequest(url: source)
        request.cachePolicy = .reloadIgnoringLocalCacheData
        request.setValue("bytes=\(start)-\(end)", forHTTPHeaderField: "Range")
        let (data, response) = try await session.data(for: request)
        guard let http = response as? HTTPURLResponse else {
            throw TabloError(message: "No response for segment data.")
        }
        switch http.statusCode {
        case 200, 206:
            return data
        case 416:
            return Data()            // requested past the current end of the file
        default:
            throw TabloError(message: "Segment fetch failed (HTTP \(http.statusCode)).")
        }
    }
}
