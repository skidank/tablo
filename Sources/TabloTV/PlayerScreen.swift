import SwiftUI
import AVKit

/// AVKit's SwiftUI `VideoPlayer` crashes at metadata-instantiation time in
/// SwiftPM-built executables, so wrap AppKit's AVPlayerView instead.
struct PlayerView: NSViewRepresentable {
    let player: AVPlayer

    func makeNSView(context: Context) -> AVPlayerView {
        let view = AVPlayerView()
        view.player = player
        view.controlsStyle = .floating
        view.allowsPictureInPicturePlayback = true
        view.showsFullScreenToggleButton = true
        return view
    }

    func updateNSView(_ view: AVPlayerView, context: Context) {
        view.player = player
    }
}

/// Single shared player window; retunes whenever `model.nowPlaying` changes.
struct PlayerScreen: View {
    @EnvironmentObject private var model: AppModel
    @AppStorage("tabloHost") private var host = "192.168.50.27"

    @State private var player: AVPlayer?
    /// The target the current `player` was built for. Distinct from
    /// `model.nowPlaying`, which may already point at the next stream
    /// by the time teardown runs.
    @State private var playingTarget: WatchTarget?
    @State private var errorMessage: String?
    @State private var restartAttempts = 0

    @State private var failureObserver: NSObjectProtocol?
    @State private var endObserver: NSObjectProtocol?
    @State private var statusObserver: NSKeyValueObservation?
    @State private var timeObserverToken: Any?

    private let maxRestarts = 3

    var body: some View {
        Group {
            if let player {
                PlayerView(player: player)
            } else if let errorMessage {
                ContentUnavailableView {
                    Label("Playback failed", systemImage: "exclamationmark.triangle")
                } description: {
                    Text(errorMessage)
                } actions: {
                    Button("Retry") {
                        self.errorMessage = nil
                        restartAttempts = 0
                        if let target = model.nowPlaying {
                            Task { await start(target: target, resumeAt: nil) }
                        }
                    }
                }
            } else if model.nowPlaying != nil {
                VStack(spacing: 12) {
                    ProgressView()
                    Text("Starting stream…")
                        .foregroundStyle(.secondary)
                }
            } else {
                ContentUnavailableView("Nothing playing", systemImage: "tv")
            }
        }
        .frame(minWidth: 640, minHeight: 360)
        .navigationTitle(model.nowPlaying?.title ?? "Player")
        .task(id: model.nowPlaying) {
            teardown()
            errorMessage = nil
            restartAttempts = 0
            if let target = model.nowPlaying {
                await start(target: target, resumeAt: nil)
            }
        }
        .onDisappear {
            teardown()
            model.nowPlaying = nil
        }
    }

    private func start(target: WatchTarget, resumeAt: Double?) async {
        do {
            let session = try await TabloClient(host: host).watch(path: target.path)
            guard !Task.isCancelled, model.nowPlaying == target else { return }
            guard let url = session.playlistURL else {
                throw TabloError(message: "Tablo returned an invalid playlist URL.")
            }
            let item = AVPlayerItem(url: url)
            let newPlayer = AVPlayer(playerItem: item)

            // Never seek a live stream: offsets are meaningless across
            // watch sessions; live always starts at the edge.
            if !target.isLive {
                let resume = resumeAt ?? Double(target.resumePosition)
                if resume > 5 {
                    await newPlayer.seek(to: CMTime(seconds: resume, preferredTimescale: 600))
                }
            }
            // Re-check after every suspension point: the user may have
            // switched streams or closed the window while we were tuning.
            guard !Task.isCancelled, model.nowPlaying == target else {
                newPlayer.replaceCurrentItem(with: nil)
                return
            }
            attachObservers(to: newPlayer, item: item, target: target)
            playingTarget = target
            newPlayer.play()
            player = newPlayer
        } catch is CancellationError {
            return
        } catch let urlError as URLError where urlError.code == .cancelled {
            return
        } catch {
            if model.nowPlaying == target {
                errorMessage = error.localizedDescription
            }
        }
    }

    private func attachObservers(to newPlayer: AVPlayer, item: AVPlayerItem, target: WatchTarget) {
        // Mid-playback failure (e.g. expired watch session).
        failureObserver = NotificationCenter.default.addObserver(
            forName: .AVPlayerItemFailedToPlayToEndTime,
            object: item,
            queue: .main
        ) { _ in
            let position = newPlayer.currentTime().seconds
            Task { @MainActor in
                handleStreamFailure(target: target,
                                    position: position.isFinite ? position : nil,
                                    detail: nil)
            }
        }

        // Item that never starts (busy tuners, bad playlist) goes .failed
        // without ever posting FailedToPlayToEndTime.
        statusObserver = item.observe(\.status) { observedItem, _ in
            guard observedItem.status == .failed else { return }
            let detail = observedItem.error?.localizedDescription
            Task { @MainActor in
                handleStreamFailure(target: target, position: nil, detail: detail)
            }
        }

        if !target.isLive {
            endObserver = NotificationCenter.default.addObserver(
                forName: .AVPlayerItemDidPlayToEndTime,
                object: item,
                queue: .main
            ) { _ in
                Task { @MainActor in
                    model.markWatched(path: target.path)
                }
            }

            // Periodically sync the watch position back to the Tablo so
            // resume works in this app and the official ones.
            timeObserverToken = newPlayer.addPeriodicTimeObserver(
                forInterval: CMTime(seconds: 30, preferredTimescale: 600),
                queue: .main
            ) { time in
                let seconds = Int(time.seconds)
                guard seconds > 0 else { return }
                Task { @MainActor in
                    model.savePosition(seconds, forPath: target.path)
                }
            }
        }
    }

    private func handleStreamFailure(target: WatchTarget, position: Double?, detail: String?) {
        // Stale notification for a stream we already left — current player
        // is someone else's; don't touch it.
        guard model.nowPlaying == target, playingTarget == target, player != nil else { return }
        teardown()
        if restartAttempts < maxRestarts {
            restartAttempts += 1
            let resume = target.isLive ? nil : position
            Task { await start(target: target, resumeAt: resume) }
        } else {
            errorMessage = detail ?? "The stream keeps failing. The Tablo's tuners may be busy or the signal weak."
        }
    }

    private func teardown() {
        if let failureObserver {
            NotificationCenter.default.removeObserver(failureObserver)
            self.failureObserver = nil
        }
        if let endObserver {
            NotificationCenter.default.removeObserver(endObserver)
            self.endObserver = nil
        }
        statusObserver?.invalidate()
        statusObserver = nil
        if let player {
            if let timeObserverToken {
                player.removeTimeObserver(timeObserverToken)
                self.timeObserverToken = nil
            }
            // Final position sync for the stream we were actually playing.
            if let target = playingTarget, !target.isLive {
                let seconds = Int(player.currentTime().seconds)
                if seconds > 0 {
                    model.savePosition(seconds, forPath: target.path)
                }
            }
            player.pause()
            player.replaceCurrentItem(with: nil)
        }
        player = nil
        playingTarget = nil
    }
}
