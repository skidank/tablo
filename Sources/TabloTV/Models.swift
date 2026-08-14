import Foundation

struct ServerInfo: Decodable {
    struct Model: Decodable {
        let tuners: Int?
        let name: String?
    }
    let serverId: String
    let name: String
    let version: String
    let localAddress: String?
    let model: Model?
}

/// One entry from `GET /server/harddrives`. Always a list: a legacy Tablo can
/// pair its internal flash with attached USB/SATA storage. Sizes are bytes.
/// Only the fields the UI reads are decoded — an unread field arriving in an
/// unexpected shape would drop the whole (usually only) drive via `Lossy`,
/// silently hiding the gauge.
struct HardDrive: Decodable {
    let connected: Bool?
    let size: Int64?
    let free: Int64?
}

struct ChannelInfo: Decodable {
    let callSign: String?
    let name: String?
    let major: Int
    let minor: Int
    let network: String?
    let resolution: String?

    var displayNumber: String { "\(major).\(minor)" }
    var displayName: String { callSign ?? name ?? displayNumber }
}

struct GuideChannel: Decodable, Identifiable {
    let objectId: Int
    let path: String
    let channel: ChannelInfo

    var id: Int { objectId }
}

struct SnapshotImage: Decodable {
    let imageId: Int
}

struct AiringDetails: Decodable {
    struct ChannelRef: Decodable {
        let objectId: Int?
        let path: String?
        let channel: ChannelInfo?
    }
    let datetime: String?
    let duration: Int?
    let showTitle: String?
    let channel: ChannelRef?
}

struct VideoDetails: Decodable {
    let state: String?
    let duration: Int?
    let size: Int?
    let width: Int?
    let height: Int?
}

struct RecordingUserInfo: Decodable {
    let position: Int?
    let watched: Bool?
    let `protected`: Bool?
}

struct EpisodeInfo: Decodable {
    let title: String?
    let description: String?
    let number: Int?
    let seasonNumber: Int?
    let origAirDate: String?
}

/// Sports recordings carry an `event` object instead of `episode`.
struct EventInfo: Decodable {
    let title: String?
    let description: String?
}

/// Movie recordings carry `movie_airing` instead of `episode`.
struct MovieAiring: Decodable {
    let releaseYear: Int?
    let filmRating: String?
}

struct RecordingEpisode: Decodable, Identifiable {
    let objectId: Int
    let path: String
    let snapshotImage: SnapshotImage?
    let airingDetails: AiringDetails?
    let videoDetails: VideoDetails?
    let userInfo: RecordingUserInfo?
    let episode: EpisodeInfo?
    let event: EventInfo?
    let movieAiring: MovieAiring?

    var id: Int { objectId }

    var showTitle: String {
        airingDetails?.showTitle ?? event?.title ?? "Untitled"
    }

    var episodeLabel: String? {
        if let ep = episode {
            var parts: [String] = []
            if let s = ep.seasonNumber, let n = ep.number, s > 0 || n > 0 {
                parts.append(String(format: "S%02dE%02d", s, n))
            }
            if let t = ep.title, !t.isEmpty {
                parts.append(t)
            }
            return parts.isEmpty ? nil : parts.joined(separator: " · ")
        }
        if let ev = event, let t = ev.title, !t.isEmpty {
            return t
        }
        if let movie = movieAiring, let year = movie.releaseYear {
            return "(\(year))"
        }
        return nil
    }

    var summary: String? {
        episode?.description ?? event?.description
    }

    var airDate: Date? {
        guard let dt = airingDetails?.datetime else { return nil }
        return TabloDates.parse(dt)
    }
}

// MARK: - Guide

struct ScheduleInfo: Decodable {
    let state: String?
}

struct ShowRef: Decodable {
    let title: String?
    let path: String?
}

/// One airing as returned by `/views/livetv/channels/{id}?start=...&duration=...`
/// (the same endpoint the official Kodi addon's grid uses).
struct GuideAiring: Decodable, Identifiable {
    let path: String
    let title: String?
    let seasonNumber: Int?
    let episodeNumber: Int?
    // var: sports events arrive from the live-tv view without airing_details;
    // these get merged in from the full /batch object.
    var airingDetails: AiringDetails?
    let qualifiers: [String]?
    var schedule: ScheduleInfo?
    let series: ShowRef?
    let movie: ShowRef?
    let sport: ShowRef?
    var event: EventInfo?
    // Present on full /batch objects (used by the Scheduled list).
    var episode: EpisodeInfo?

    var id: String { path }

    var showTitle: String {
        airingDetails?.showTitle ?? series?.title ?? movie?.title ?? sport?.title
            ?? event?.title ?? "Untitled"
    }

    var episodeTitle: String? {
        guard let t = title ?? episode?.title ?? event?.title,
              !t.isEmpty, t != showTitle else { return nil }
        return t
    }

    /// Path of the parent show (series/sport), used for series passes.
    var showPath: String? {
        series?.path ?? sport?.path
    }

    var start: Date? {
        airingDetails?.datetime.flatMap(TabloDates.parse)
    }

    var end: Date? {
        guard let s = start, let d = airingDetails?.duration else { return nil }
        return s.addingTimeInterval(TimeInterval(d))
    }

    var isScheduled: Bool { schedule?.state == "scheduled" }
    var isConflicted: Bool { schedule?.state == "conflict" }
}

/// Full airing object fetched lazily for the detail popover.
struct GuideAiringDetail: Decodable {
    let episode: EpisodeInfo?
    let event: EventInfo?

    var summary: String? { episode?.description ?? event?.description }
}

/// Show object subset for series passes: rule is "all", "new", or "none".
struct ShowScheduleInfo: Decodable {
    let scheduleRule: String?
}

struct WatchSession: Decodable {
    let token: String?
    let expires: String?
    let keepalive: Int?
    let playlistUrl: String

    var playlistURL: URL? { URL(string: playlistUrl) }
}

enum TabloDates {
    // The Tablo emits ISO-8601 both with and without seconds ("2026-06-10T16:00Z").
    private static let formats = ["yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm'Z'"]
    private static let formatters: [DateFormatter] = formats.map { fmt in
        let f = DateFormatter()
        f.dateFormat = fmt
        f.locale = Locale(identifier: "en_US_POSIX")
        f.timeZone = TimeZone(identifier: "UTC")
        return f
    }

    static func parse(_ s: String) -> Date? {
        for f in formatters {
            if let d = f.date(from: s) { return d }
        }
        return nil
    }

    /// Format for `start=` query parameters, e.g. "2026-06-11T03:30Z".
    static func queryString(_ date: Date) -> String {
        formatters[1].string(from: date)
    }
}

/// Wrapper that swallows per-item decode failures so one odd recording
/// (e.g. a manual recording with a different shape) doesn't sink the whole batch.
struct Lossy<T: Decodable>: Decodable {
    let value: T?
    init(from decoder: Decoder) {
        value = try? T(from: decoder)
    }
}
