import Foundation
import SwiftUI

@MainActor
final class AppModel: ObservableObject {
    @Published var serverInfo: ServerInfo?
    @Published var channels: [GuideChannel] = []
    @Published var recordings: [RecordingEpisode] = []
    @Published var isLoading = false
    @Published var errorMessage: String?
    @Published var nowPlaying: WatchTarget?

    /// Positions saved this session, so re-playing resumes correctly without
    /// a full refresh. Cleared on refresh (the Tablo is then authoritative).
    @Published private(set) var localPositions: [String: Int] = [:]

    private(set) var host: String = ""
    private var refreshTask: Task<Void, Never>?

    var client: TabloClient { TabloClient(host: host) }

    /// Cancels any in-flight refresh so a stale (old-host or slow) load can
    /// never overwrite newer data. `debounce` is used while the user types.
    func refresh(host: String, debounce: Bool = false) {
        refreshTask?.cancel()
        refreshTask = Task {
            if debounce {
                try? await Task.sleep(for: .milliseconds(600))
                if Task.isCancelled { return }
            }
            await performRefresh(host: host)
        }
    }

    private func performRefresh(host: String) async {
        self.host = host
        isLoading = true
        errorMessage = nil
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
        } catch is CancellationError {
            return
        } catch {
            if Task.isCancelled { return }
            errorMessage = error.localizedDescription
        }
        isLoading = false
    }

    func delete(_ recording: RecordingEpisode) async {
        do {
            try await client.deleteRecording(path: recording.path)
            recordings.removeAll { $0.id == recording.id }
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
}
