import Foundation

struct TabloError: LocalizedError {
    let message: String
    var errorDescription: String? { message }
}

struct TabloClient {
    let host: String

    /// Tolerates junk the user might paste into Settings: whitespace, a
    /// scheme prefix, a trailing slash/path, or an explicit port.
    private func baseURL() throws -> URL {
        var h = host.trimmingCharacters(in: .whitespacesAndNewlines)
        if let scheme = h.range(of: "://") { h = String(h[scheme.upperBound...]) }
        if let slash = h.firstIndex(of: "/") { h = String(h[..<slash]) }
        if let colon = h.firstIndex(of: ":") { h = String(h[..<colon]) }
        var comps = URLComponents()
        comps.scheme = "http"
        comps.host = h
        comps.port = 8885
        guard !h.isEmpty, let url = comps.url else {
            throw TabloError(message: "“\(host)” is not a valid Tablo address. Enter the device's IP, e.g. 192.168.50.27.")
        }
        return url
    }

    private static let decoder: JSONDecoder = {
        let d = JSONDecoder()
        d.keyDecodingStrategy = .convertFromSnakeCase
        return d
    }()

    func imageURL(id: Int) -> URL? {
        (try? baseURL())?.appendingPathComponent("images/\(id)")
    }

    func serverInfo() async throws -> ServerInfo {
        try await get("/server/info")
    }

    func channels() async throws -> [GuideChannel] {
        let paths: [String] = try await get("/guide/channels")
        let byPath: [String: GuideChannel] = try await batch(paths)
        return byPath.values.sorted {
            ($0.channel.major, $0.channel.minor) < ($1.channel.major, $1.channel.minor)
        }
    }

    /// Storage totals. Lossy per-element so one odd drive entry (e.g. a USB
    /// disk mid-format) can't blank the whole reading.
    func hardDrives() async throws -> [HardDrive] {
        let lossy: [Lossy<HardDrive>] = try await get("/server/harddrives")
        return lossy.compactMap(\.value)
    }

    func recordings() async throws -> [RecordingEpisode] {
        let paths: [String] = try await get("/recordings/airings")
        let byPath: [String: RecordingEpisode] = try await batch(paths)
        return byPath.values.sorted {
            ($0.airingDetails?.datetime ?? "") > ($1.airingDetails?.datetime ?? "")
        }
    }

    /// Grid data: all airings on one channel within a time window. Lossy
    /// per-element decode so one odd airing can't blank the whole channel.
    func guideAirings(channelId: Int, start: Date, durationSeconds: Int) async throws -> [GuideAiring] {
        let lossy: [Lossy<GuideAiring>] = try await get(
            "/views/livetv/channels/\(channelId)?start=\(TabloDates.queryString(start))&duration=\(durationSeconds)"
        )
        var airings = lossy.compactMap(\.value)

        // Sports events come back from this view with no airing_details at
        // all (no start time/duration), which would drop them from the grid.
        // The full object via /batch has the times — merge those in.
        let missingPaths = airings.filter { $0.airingDetails?.datetime == nil }.map(\.path)
        if !missingPaths.isEmpty,
           let full: [String: GuideAiring] = try? await batch(missingPaths) {
            for i in airings.indices where airings[i].airingDetails?.datetime == nil {
                guard let fullAiring = full[airings[i].path] else { continue }
                airings[i].airingDetails = fullAiring.airingDetails
                if airings[i].event == nil { airings[i].event = fullAiring.event }
            }
        }
        return airings
    }

    /// Episode/event description, fetched lazily for the guide popover.
    func airingSummary(path: String) async throws -> String? {
        let detail: GuideAiringDetail = try await get(path)
        return detail.summary
    }

    /// Schedule or cancel a recording of a guide airing. Returns the new
    /// schedule state. Same call the official Kodi addon makes.
    func setScheduled(_ on: Bool, airingPath: String) async throws -> ScheduleInfo? {
        let data = try await raw("PATCH", airingPath, body: try JSONEncoder().encode(["scheduled": on]))
        return (try? Self.decoder.decode(GuideAiring.self, from: data))?.schedule
    }

    /// Everything queued to record (including conflicts), soonest first.
    func scheduledAirings() async throws -> [GuideAiring] {
        let scheduled: [String] = try await get("/guide/airings?state=scheduled")
        let conflicted: [String] = (try? await get("/guide/airings?state=conflicted")) ?? []
        let byPath: [String: GuideAiring] = try await batch(Array(Set(scheduled + conflicted)))
        return byPath.values.sorted {
            ($0.airingDetails?.datetime ?? "") < ($1.airingDetails?.datetime ?? "")
        }
    }

    /// Current series-pass rule for a show: "all", "new", or "none".
    func showRule(path: String) async throws -> String? {
        let info: ShowScheduleInfo = try await get(path)
        return info.scheduleRule
    }

    /// Set a series-pass rule ("all" / "new" / "none"). Verified against the
    /// device: PATCH {show path} {"schedule": rule}.
    func setShowRule(_ rule: String, path: String) async throws -> String? {
        let data = try await raw("PATCH", path, body: try JSONEncoder().encode(["schedule": rule]))
        return (try? Self.decoder.decode(ShowScheduleInfo.self, from: data))?.scheduleRule
    }

    func watch(path: String) async throws -> WatchSession {
        let data = try await raw("POST", path + "/watch", body: nil)
        return try Self.decoder.decode(WatchSession.self, from: data)
    }

    func deleteRecording(path: String) async throws {
        _ = try await raw("DELETE", path, body: nil)
    }

    // Verified against the device and the official Kodi addon: user_info
    // updates are a PATCH to the recording path with top-level keys.
    func setPosition(_ seconds: Int, path: String) async throws {
        _ = try await raw("PATCH", path, body: try JSONEncoder().encode(["position": seconds]))
    }

    func markWatched(path: String) async throws {
        _ = try await raw("PATCH", path, body: try JSONEncoder().encode(["watched": true]))
    }

    /// First variant URI in an HLS master playlist, resolved absolute. The
    /// Tablo's masters carry exactly one variant; both the player's session
    /// keepalive and the downloader need it.
    static func firstVariant(inMasterAt url: URL) async throws -> URL? {
        let (data, _) = try await URLSession.shared.data(from: url)
        guard let text = String(data: data, encoding: .utf8) else { return nil }
        for rawLine in text.split(whereSeparator: \.isNewline) {
            let line = rawLine.trimmingCharacters(in: .whitespaces)
            if !line.isEmpty, !line.hasPrefix("#") {
                return URL(string: line, relativeTo: url)?.absoluteURL
            }
        }
        return nil
    }

    /// Parse an `#EXT-X-BYTERANGE:` line's value: `length[@offset]`. The offset is
    /// optional — per the HLS spec a missing one continues after the previous
    /// range of the same resource. Shared by the downloader and the live proxy.
    ///
    /// Values outside `isValidByteRange` are rejected: they come from the
    /// network, and offset/length arithmetic downstream would otherwise trap on
    /// overflow and crash the app.
    static func parseByteRange(_ line: String) -> (length: Int, offset: Int?)? {
        let spec = line.dropFirst("#EXT-X-BYTERANGE:".count)
        let parts = spec.split(separator: "@")
        guard let length = parts.first.flatMap({ Int($0) }) else { return nil }
        var offset: Int?
        if parts.count > 1 {
            guard let o = Int(parts[1]) else { return nil }
            offset = o
        }
        guard isValidByteRange(offset: offset ?? 0, length: length) else { return nil }
        return (length, offset)
    }

    /// Far above anything a Tablo serves (segments are ~1 MB, files a few GB),
    /// yet small enough that sums of offsets and lengths can never overflow `Int`.
    static let maxByteRangeOffset = 1 << 44   // 16 TiB
    static let maxByteRangeLength = 1 << 32   // 4 GiB

    static func isValidByteRange(offset: Int, length: Int) -> Bool {
        (0...maxByteRangeOffset).contains(offset) && (1...maxByteRangeLength).contains(length)
    }

    // MARK: - Plumbing

    private func get<T: Decodable>(_ path: String) async throws -> T {
        let data = try await raw("GET", path, body: nil)
        return try Self.decoder.decode(T.self, from: data)
    }

    private func batch<T: Decodable>(_ paths: [String], chunkSize: Int = 50) async throws -> [String: T] {
        var result: [String: T] = [:]
        var remaining = paths
        while !remaining.isEmpty {
            let chunk = Array(remaining.prefix(chunkSize))
            remaining.removeFirst(chunk.count)
            let body = try JSONEncoder().encode(chunk)
            let data = try await raw("POST", "/batch", body: body)
            let decoded = try Self.decoder.decode([String: Lossy<T>].self, from: data)
            for (k, v) in decoded {
                if let value = v.value { result[k] = value }
            }
        }
        return result
    }

    private func raw(_ method: String, _ path: String, body: Data?) async throws -> Data {
        let base = try baseURL()
        guard let url = URL(string: base.absoluteString + path) else {
            throw TabloError(message: "Bad URL for \(path)")
        }
        // Generous timeout: the device gets slow to respond while it's
        // serving large download chunks.
        var req = URLRequest(url: url, timeoutInterval: 30)
        req.httpMethod = method
        req.httpBody = body
        let (data, response) = try await URLSession.shared.data(for: req)
        if let http = response as? HTTPURLResponse, !(200..<300).contains(http.statusCode) {
            let detail = String(data: data, encoding: .utf8) ?? ""
            throw TabloError(message: "Tablo returned \(http.statusCode) for \(path). \(detail)")
        }
        return data
    }
}
