import Foundation
import SwiftUI
import AppKit

@MainActor
final class AppModel: ObservableObject {
    @Published var serverInfo: ServerInfo?
    @Published private(set) var hardDrives: [HardDrive] = []
    private var storageTask: Task<Void, Never>?
    @Published var channels: [GuideChannel] = []
    @Published var recordings: [RecordingEpisode] = []
    @Published var isLoading = false
    @Published var errorMessage: String?
    @Published var nowPlaying: WatchTarget?

    /// Positions saved this session, so re-playing resumes correctly without
    /// a full refresh. Cleared on refresh (the Tablo is then authoritative).
    @Published private(set) var localPositions: [String: Int] = [:]

    // Guide grid: channel object_id -> airings for the loaded window.
    @Published var guideAirings: [Int: [GuideAiring]] = [:]
    @Published var guideStart: Date?
    @Published var isGuideLoading = false
    /// Bumped on every load; in-flight loads from an older generation
    /// (e.g. for a previous host) discard their writes.
    private var guideGeneration = 0

    static let guideWindowSeconds = 24 * 3600

    // Everything queued to record, soonest first.
    @Published var upcoming: [GuideAiring] = []
    @Published var isUpcomingLoading = false
    // Shown inline in the Scheduled view, never as a modal alert — this
    // load runs in the background (e.g. while downloads keep the device busy).
    @Published var upcomingError: String?
    private var upcomingTask: Task<Void, Never>?

    // Downloads, keyed by recording path. One at a time, FIFO.
    @Published var downloads: [String: DownloadState] = [:]
    private var downloadQueue: [RecordingEpisode] = []
    private var currentDownloadPath: String?
    private var currentDownloadTask: Task<Void, Never>?

    static var downloadsDirectory: URL {
        if let path = UserDefaults.standard.string(forKey: "downloadDirectory"), !path.isEmpty {
            return URL(fileURLWithPath: (path as NSString).expandingTildeInPath, isDirectory: true)
        }
        return FileManager.default
            .homeDirectoryForCurrentUser
            .appendingPathComponent("Movies/Tablo")
    }

    // Seeded from the persisted setting so early callers (e.g. the Guide,
    // which loads at launch) don't race the first refresh for a valid host.
    private(set) var host: String = UserDefaults.standard.string(forKey: "tabloHost") ?? ""
    private var refreshTask: Task<Void, Never>?

    var client: TabloClient { TabloClient(host: host) }

    /// Cancels any in-flight refresh so a stale (old-host or slow) load can
    /// never overwrite newer data. `debounce` is used while the user types.
    /// Returns the refresh task so tests can await it.
    @discardableResult
    func refresh(host: String, debounce: Bool = false) -> Task<Void, Never> {
        refreshTask?.cancel()
        let task = Task {
            if debounce {
                try? await Task.sleep(for: .milliseconds(600))
                if Task.isCancelled { return }
            }
            await performRefresh(host: host)
        }
        refreshTask = task
        return task
    }

    private func performRefresh(host: String) async {
        let hostChanged = host != self.host
        self.host = host
        if hostChanged {
            // The guide still holds the previous device's data; drop it and
            // reload for the new host (waits on this refresh's channels).
            guideAirings = [:]
            guideStart = nil
            // Likewise the footer's storage reading, which belongs to the old
            // device and must not linger if the new host fails to load.
            hardDrives = []
            loadGuide(force: true)
        }
        errorMessage = nil
        // No address yet (first launch): nothing to load, and not an error —
        // ContentView opens Settings so the user can enter one.
        if host.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            serverInfo = nil
            channels = []
            recordings = []
            localPositions = [:]
            // An in-flight schedule load for the old host must not land after this.
            upcomingTask?.cancel()
            upcoming = []
            upcomingError = nil
            isUpcomingLoading = false
            isLoading = false
            return
        }
        isLoading = true
        do {
            let client = TabloClient(host: host)
            async let info = client.serverInfo()
            async let chans = client.channels()
            async let recs = client.recordings()
            let (i, c, r) = try await (info, chans, recs)
            if Task.isCancelled { return }
            serverInfo = i
            channels = c
            recordings = r
            localPositions = [:]
            Task { await loadUpcoming() }
            loadStorage()
        } catch is CancellationError {
            return
        } catch {
            if Task.isCancelled { return }
            errorMessage = error.localizedDescription
        }
        isLoading = false
    }

    /// Loads 24h of guide data for every channel, a few channels at a time
    /// to avoid hammering the device. Runs in a model-owned task so a view
    /// disappearing (or republishing `channels`) can't cancel it mid-load.
    /// `force` supersedes an in-flight load (used when the host changes).
    func loadGuide(force: Bool = false) {
        if isGuideLoading && !force { return }
        guideGeneration += 1
        let generation = guideGeneration
        isGuideLoading = true
        Task {
            await performGuideLoad(generation: generation)
            if generation == guideGeneration { isGuideLoading = false }
        }
    }

    private func performGuideLoad(generation: Int) async {
        let client = client
        let start = Date(timeIntervalSince1970: (Date().timeIntervalSince1970 / 1800).rounded(.down) * 1800)
        guideStart = start

        // Wait for any in-flight refresh so we load against the channel list
        // it's about to publish (e.g. after a rescan) rather than a stale
        // snapshot — and to avoid duplicating its requests at launch.
        if let refresh = refreshTask {
            await refresh.value
            guard generation == guideGeneration else { return }
        }
        var chans = channels
        if chans.isEmpty {
            chans = (try? await client.channels()) ?? []
            guard generation == guideGeneration else { return }
            if channels.isEmpty { channels = chans }
        }

        // Publish each batch as it lands so the grid fills in progressively.
        var loadedAny = false
        var index = 0
        let concurrency = 6
        while index < chans.count {
            let slice = chans[index..<min(index + concurrency, chans.count)]
            index += concurrency
            await withTaskGroup(of: (Int, [GuideAiring])?.self) { group in
                for ch in slice {
                    group.addTask {
                        guard let airings = try? await client.guideAirings(
                            channelId: ch.objectId,
                            start: start,
                            durationSeconds: Self.guideWindowSeconds
                        ) else { return nil }
                        return (ch.objectId, airings)
                    }
                }
                for await pair in group {
                    guard generation == guideGeneration else { continue }
                    if let (id, airings) = pair {
                        guideAirings[id] = airings
                        loadedAny = true
                    }
                }
            }
            guard generation == guideGeneration else { return }
        }

        // Drop guide data for channels that no longer exist (e.g. rescan).
        let known = Set(chans.map(\.objectId))
        guideAirings = guideAirings.filter { known.contains($0.key) }

        if !loadedAny && !chans.isEmpty {
            errorMessage = "Couldn't load guide data from the Tablo."
        }
    }

    func toggleSchedule(_ airing: GuideAiring, channelId: Int) async {
        // A conflicted airing is still scheduled — toggling it must cancel.
        let on = !(airing.isScheduled || airing.isConflicted)
        do {
            let newSchedule = try await client.setScheduled(on, airingPath: airing.path)
            if var list = guideAirings[channelId],
               let idx = list.firstIndex(where: { $0.path == airing.path }) {
                list[idx].schedule = newSchedule ?? ScheduleInfo(state: on ? "scheduled" : "none")
                guideAirings[channelId] = list
            }
            if on {
                await loadUpcoming()
            } else {
                // Kill any in-flight load so it can't resurrect this airing.
                upcomingTask?.cancel()
                upcoming.removeAll { $0.path == airing.path }
            }
        } catch {
            errorMessage = error.localizedDescription
        }
    }

    /// Cancel-and-replace, like refresh: a stale in-flight load must never
    /// overwrite the list after the user cancels a recording from it.
    func loadUpcoming() async {
        upcomingTask?.cancel()
        // No address yet: an empty list, not a "not a valid address" error.
        if host.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            upcoming = []
            upcomingError = nil
            isUpcomingLoading = false
            return
        }
        let task = Task {
            isUpcomingLoading = true
            defer { if !Task.isCancelled { isUpcomingLoading = false } }
            do {
                let list = try await client.scheduledAirings()
                guard !Task.isCancelled else { return }
                upcoming = list
                upcomingError = nil
            } catch {
                guard !Task.isCancelled else { return }
                upcomingError = error.localizedDescription
            }
        }
        upcomingTask = task
        await task.value
    }

    /// Cancel from the Scheduled list; also clears the dot in the guide.
    func cancelScheduled(_ airing: GuideAiring) async {
        do {
            _ = try await client.setScheduled(false, airingPath: airing.path)
            // Kill any in-flight load so it can't resurrect this airing.
            upcomingTask?.cancel()
            upcoming.removeAll { $0.path == airing.path }
            if let chId = airing.airingDetails?.channel?.objectId,
               var list = guideAirings[chId],
               let idx = list.firstIndex(where: { $0.path == airing.path }) {
                list[idx].schedule = ScheduleInfo(state: "none")
                guideAirings[chId] = list
            }
        } catch {
            errorMessage = error.localizedDescription
        }
    }

    /// Set a series-pass rule and refresh everything it affects.
    /// Returns the rule now in effect, or nil on failure.
    func setShowRule(_ rule: String, showPath: String) async -> String? {
        do {
            let newRule = try await client.setShowRule(rule, path: showPath)
            await loadUpcoming()
            // Scheduled-state dots across the whole grid may have changed.
            loadGuide(force: true)
            return newRule ?? rule
        } catch {
            errorMessage = error.localizedDescription
            return nil
        }
    }

    func delete(_ recording: RecordingEpisode) async {
        do {
            try await client.deleteRecording(path: recording.path)
            recordings.removeAll { $0.id == recording.id }
            // Deleting is the only way space is freed from in here, and there's
            // no periodic refresh — without this the gauge would sit unchanged
            // through a whole cleanup session. The device reclaims space a
            // little after the DELETE returns, so the figure can lag by a beat.
            loadStorage()
        } catch {
            errorMessage = error.localizedDescription
        }
    }

    func resumePosition(for recording: RecordingEpisode) -> Int {
        localPositions[recording.path] ?? recording.userInfo?.position ?? 0
    }

    /// Best-effort sync back to the Tablo; failures are ignored.
    func savePosition(_ seconds: Int, forPath path: String) {
        localPositions[path] = seconds
        let client = client
        Task { try? await client.setPosition(seconds, path: path) }
    }

    func markWatched(path: String) {
        localPositions[path] = 0
        let client = client
        Task { try? await client.markWatched(path: path) }
    }

    // MARK: - Downloads

    func download(_ recording: RecordingEpisode) {
        if let state = downloads[recording.path],
           state.phase == .queued || state.phase == .downloading || state.phase == .remuxing {
            return
        }
        downloads[recording.path] = DownloadState(phase: .queued)
        downloadQueue.append(recording)
        processDownloadQueueIfIdle()
    }

    func cancelDownload(_ recording: RecordingEpisode) {
        if currentDownloadPath == recording.path {
            currentDownloadTask?.cancel()
        } else {
            downloadQueue.removeAll { $0.path == recording.path }
            downloads[recording.path] = nil
        }
    }

    private func processDownloadQueueIfIdle() {
        guard currentDownloadPath == nil, !downloadQueue.isEmpty else { return }
        let recording = downloadQueue.removeFirst()
        currentDownloadPath = recording.path
        currentDownloadTask = Task {
            await performDownload(recording)
            currentDownloadPath = nil
            currentDownloadTask = nil
            processDownloadQueueIfIdle()
        }
    }

    private func performDownload(_ recording: RecordingEpisode) async {
        let directory = Self.downloadsDirectory
        do {
            try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        } catch {
            // e.g. the chosen folder is on an unplugged external drive.
            downloads[recording.path] = DownloadState(
                phase: .failed,
                message: "Downloads folder \(directory.path) is unavailable — choose another in Settings (⌘,)."
            )
            return
        }
        downloads[recording.path] = DownloadState(phase: .downloading)
        let downloader = TabloDownloader(client: client)
        let path = recording.path
        do {
            var url = try await downloader.download(recording: recording, to: directory) { progress in
                Task { @MainActor in
                    self.downloads[path]?.progress = progress
                }
            }
            if let ffmpeg = TabloDownloader.findFFmpeg() {
                downloads[path]?.phase = .remuxing
                if let mp4 = try? await TabloDownloader.remux(url, ffmpeg: ffmpeg) {
                    url = mp4
                }
                // Remux failure keeps the playable .ts — not worth failing over.
            }
            // Done: reveal the file in Finder and clear the row state (it
            // wouldn't survive an app restart anyway).
            NSWorkspace.shared.activateFileViewerSelecting([url])
            downloads[path] = nil
        } catch {
            // Cancellation surfaces as CancellationError from
            // Task.checkCancellation but as URLError(.cancelled) from
            // URLSession — treat both as "reset to downloadable".
            if Task.isCancelled || error is CancellationError
                || (error as? URLError)?.code == .cancelled {
                downloads[path] = nil
            } else {
                downloads[path] = DownloadState(phase: .failed, message: error.localizedDescription)
            }
        }
    }

    /// Recordings grouped by show, groups ordered by most recent recording.
    var recordingsByShow: [(show: String, episodes: [RecordingEpisode])] {
        let groups = Dictionary(grouping: recordings, by: \.showTitle)
        return groups
            .map { (show: $0.key, episodes: $0.value) }
            .sorted {
                ($0.episodes.first?.airingDetails?.datetime ?? "") >
                ($1.episodes.first?.airingDetails?.datetime ?? "")
            }
    }

    // MARK: - Storage

    /// Totals across every connected drive, or nil until the device has
    /// reported usable storage.
    var storageSummary: StorageSummary? {
        let drives = hardDrives.filter { $0.connected != false }
        let size = drives.reduce(Int64(0)) { $0 + ($1.size ?? 0) }
        guard size > 0 else { return nil }
        let free = drives.reduce(Int64(0)) { $0 + ($1.free ?? 0) }
        return StorageSummary(
            free: free,
            size: size,
            tightestFree: drives.compactMap(\.free).min() ?? free
        )
    }

    /// Runs off the refresh's critical path (like `loadUpcoming`) so a slow
    /// `/server/harddrives` can't hold `isLoading` — and the whole window's
    /// Refresh button — for the full 30s request timeout.
    ///
    /// Writes only on success: a transient failure leaves the last good reading
    /// on screen rather than blanking the gauge. The host is re-checked after
    /// the await so a slow reply for a previous device can't land on a new one.
    func loadStorage() {
        storageTask?.cancel()
        let client = client
        let host = self.host
        storageTask = Task {
            guard let drives = try? await client.hardDrives() else { return }
            if Task.isCancelled || host != self.host { return }
            hardDrives = drives
        }
    }
}

enum StorageLevel {
    case ok, low, critical
}

/// Aggregate storage across every connected drive.
struct StorageSummary {
    let free: Int64
    let size: Int64
    /// Headroom on the *tightest* drive, which is what the warning tracks: a
    /// nearly-full internal flash beside a roomy USB disk still stops
    /// recordings, and summing the two would hide that entirely.
    let tightestFree: Int64

    var used: Int64 { max(0, size - free) }
    var usedFraction: Double { size > 0 ? Double(used) / Double(size) : 0 }

    // The device stops recording and eventually wedges its streaming server as
    // a drive approaches full, so these key off absolute headroom rather than a
    // percentage — a 4 GB sliver of a 2 TB disk is just as fatal as of a 128 GB one.
    var level: StorageLevel {
        if tightestFree < 5_000_000_000 { return .critical }
        if tightestFree < 15_000_000_000 { return .low }
        return .ok
    }
}
