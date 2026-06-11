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

    func recordings() async throws -> [RecordingEpisode] {
        let paths: [String] = try await get("/recordings/airings")
        let byPath: [String: RecordingEpisode] = try await batch(paths)
        return byPath.values.sorted {
            ($0.airingDetails?.datetime ?? "") > ($1.airingDetails?.datetime ?? "")
        }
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
        var req = URLRequest(url: url, timeoutInterval: 15)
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
