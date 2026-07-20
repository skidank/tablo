import SwiftUI
import AVKit

/// Layer-hosting video view. SwiftUI's `VideoPlayer` crashes at
/// metadata-instantiation time in SwiftPM-built executables, and
/// `AVPlayerView` can't be used either: hiding its built-in controls
/// (`controlsStyle = .none`, required for the custom bar) forfeits its PiP
/// button, and its player layer is private — so host an `AVPlayerLayer`
/// directly and feed it to `AVPictureInPictureController`.
final class PlayerLayerHostView: NSView {
    let playerLayer = AVPlayerLayer()

    init() {
        super.init(frame: .zero)
        playerLayer.videoGravity = .resizeAspect
        playerLayer.backgroundColor = NSColor.black.cgColor
        // Layer-hosting: assign the layer before setting wantsLayer.
        layer = playerLayer
        wantsLayer = true
    }

    required init?(coder: NSCoder) { nil }
}

struct PlayerView: NSViewRepresentable {
    let player: AVPlayer
    /// Reports the PiP controller once the layer exists (nil when the
    /// machine doesn't support PiP).
    let onPictureInPictureController: (AVPictureInPictureController) -> Void

    func makeNSView(context: Context) -> PlayerLayerHostView {
        let view = PlayerLayerHostView()
        view.playerLayer.player = player
        if AVPictureInPictureController.isPictureInPictureSupported(),
           let controller = AVPictureInPictureController(playerLayer: view.playerLayer) {
            DispatchQueue.main.async { onPictureInPictureController(controller) }
        }
        return view
    }

    func updateNSView(_ view: PlayerLayerHostView, context: Context) {
        view.playerLayer.player = player
    }
}

/// Reports the hosting `NSWindow` — `NSApp.keyWindow` is unreliable inside
/// SwiftUI button actions, so the fullscreen toggle needs the real window.
struct WindowAccessor: NSViewRepresentable {
    @Binding var window: NSWindow?

    func makeNSView(context: Context) -> NSView {
        let view = NSView()
        DispatchQueue.main.async { window = view.window }
        return view
    }

    func updateNSView(_ view: NSView, context: Context) {
        DispatchQueue.main.async { window = view.window }
    }
}

/// AirPlay device picker (the built-in bar had one, so ours keeps it).
struct RoutePickerView: NSViewRepresentable {
    let player: AVPlayer

    func makeNSView(context: Context) -> AVRoutePickerView {
        let view = AVRoutePickerView()
        view.player = player
        view.isRoutePickerButtonBordered = false
        return view
    }

    func updateNSView(_ view: AVRoutePickerView, context: Context) {
        view.player = player
    }
}

/// Single shared player window; retunes whenever `model.nowPlaying` changes.
struct PlayerScreen: View {
    @EnvironmentObject private var model: AppModel
    @AppStorage("tabloHost") private var host = "192.168.50.27"
    @AppStorage("playerVolume") private var volume = 1.0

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
    @State private var playStateObserver: NSKeyValueObservation?
    @State private var uiTimeObserver: Any?
    @State private var syncTimeObserver: Any?
    @State private var keepaliveTask: Task<Void, Never>?
    /// Master playlist of the current watch session, kept for the paused
    /// keepalive.
    @State private var keepaliveURL: URL?
    /// For live streams, the in-process localhost proxy that windows the
    /// Tablo's growing playlist so reloads stay cheap over a VPN. Nil for
    /// recordings, which play straight from the device.
    @State private var liveProxy: LivePlaylistProxy?
    @State private var hostWindow: NSWindow?
    @State private var pipController: AVPictureInPictureController?

    // Media selection (captions / alternate audio), loaded per item.
    @State private var legibleGroup: AVMediaSelectionGroup?
    @State private var audibleGroup: AVMediaSelectionGroup?
    @State private var selectedLegible: AVMediaSelectionOption?
    @State private var selectedAudible: AVMediaSelectionOption?

    // Transport state. `seekStart`/`seekEnd` bound the seekable range in
    // player-item time; for live, `seekEnd` tracks the wall-clock-extrapolated
    // edge (see `liveEdge`), never the possibly stale observed range alone.
    @State private var isPlaying = false
    @State private var controlsVisible = true
    /// Non-nil while the user drags the scrubber; holds the tentative
    /// position (seconds past `seekStart`).
    @State private var scrubValue: Double?
    @State private var volumeScrubbing = false
    @State private var hoveringBar = false
    @State private var lastActivity = Date.distantPast
    @State private var currentSeconds: Double = 0
    @State private var seekStart: Double = 0
    @State private var seekEnd: Double = 0
    /// Last observed live edge, anchored to wall clock: the edge advances one
    /// second per second even while paused, when AVPlayer stops refreshing
    /// the playlist and time observers stop firing.
    @State private var liveEdge: (seconds: Double, at: Date)?
    /// While set, a go-live is pending: seeks issued while paused clamp to the
    /// stale seekable range, so the time observer re-seeks as fresh playlist
    /// data extends the range, until the edge is reached or this deadline
    /// passes.
    @State private var goLiveUntil: Date?

    private let maxRestarts = 3

    /// Seconds behind the live edge; derived, single source of truth.
    private var behindLive: Double { max(0, seekEnd - currentSeconds) }

    var body: some View {
        Group {
            if let player {
                PlayerView(player: player) { pipController = $0 }
                    .onTapGesture { togglePlayPause() }
                    .overlay(alignment: .bottom) {
                        controlsBar(for: player)
                            .opacity(controlsVisible ? 1 : 0)
                            .allowsHitTesting(controlsVisible)
                            .animation(.easeInOut(duration: 0.2), value: controlsVisible)
                    }
                    .onContinuousHover { phase in
                        if case .active = phase { showControls() }
                    }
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
        .background(WindowAccessor(window: $hostWindow))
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

    // MARK: - Controls bar

    private func controlsBar(for player: AVPlayer) -> some View {
        HStack(spacing: 14) {
            Button(action: togglePlayPause) {
                Image(systemName: isPlaying ? "pause.fill" : "play.fill")
                    .frame(width: 16)
            }
            .keyboardShortcut(.space, modifiers: [])
            .help(isPlaying ? "Pause" : "Play")

            Button {
                skip(by: -30)
            } label: {
                Image(systemName: "gobackward.30")
            }
            .keyboardShortcut(.leftArrow, modifiers: [])
            .help("Back 30 seconds")

            Button {
                skip(by: 30)
            } label: {
                Image(systemName: "goforward.30")
            }
            .keyboardShortcut(.rightArrow, modifiers: [])
            .help("Forward 30 seconds")

            Slider(value: scrubberValue, in: 0...max(1, seekEnd - seekStart)) { editing in
                if editing {
                    if scrubValue == nil {
                        scrubValue = max(0, currentSeconds - seekStart)
                    }
                } else {
                    if let value = scrubValue {
                        seek(to: seekStart + value)
                    }
                    scrubValue = nil
                }
                showControls()
            }
            .controlSize(.small)
            .frame(minWidth: 140)

            Text(timeLabel)
                .font(.caption.monospacedDigit())
                .foregroundStyle(.secondary)

            if playingTarget?.isLive == true {
                liveBadge
            }

            if hasMediaSelection {
                mediaSelectionMenu(for: player)
            }

            HStack(spacing: 5) {
                Image(systemName: "speaker.wave.2.fill")
                    .imageScale(.small)
                    .foregroundStyle(.secondary)
                Slider(value: $volume, in: 0...1) { editing in
                    volumeScrubbing = editing
                    showControls()
                }
                .controlSize(.mini)
                .frame(width: 64)
            }

            if let pipController {
                Button {
                    if pipController.isPictureInPictureActive {
                        pipController.stopPictureInPicture()
                    } else {
                        pipController.startPictureInPicture()
                    }
                    showControls()
                } label: {
                    Image(systemName: "pip.enter")
                }
                .help("Picture in Picture")
            }

            RoutePickerView(player: player)
                .frame(width: 22, height: 22)

            Button(action: toggleFullScreen) {
                Image(systemName: "arrow.up.left.and.arrow.down.right")
            }
            .help("Toggle full screen")
        }
        .buttonStyle(.plain)
        .imageScale(.large)
        .padding(.horizontal, 14)
        .padding(.vertical, 10)
        .background(.ultraThinMaterial, in: RoundedRectangle(cornerRadius: 12))
        .padding(.horizontal, 16)
        .padding(.bottom, 12)
        // The transparent outer padding must swallow clicks — otherwise a
        // near-miss on a control falls through to the video's play/pause tap.
        .contentShape(Rectangle())
        .onTapGesture { showControls() }
        .onHover { hoveringBar = $0 }
        .onChange(of: volume) {
            player.volume = Float(volume)
        }
        .task { await heartbeat() }
    }

    /// Scrubber position: the drag value while scrubbing, else playback.
    private var scrubberValue: Binding<Double> {
        Binding(
            get: { scrubValue ?? max(0, currentSeconds - seekStart) },
            set: { scrubValue = $0 }
        )
    }

    @ViewBuilder
    private var liveBadge: some View {
        let atEdge = behindLive <= 5
        Button(action: seekToLiveEdge) {
            HStack(spacing: 4) {
                Circle()
                    .fill(atEdge ? Color.red : Color.secondary)
                    .frame(width: 6, height: 6)
                Text("LIVE")
            }
            .font(.caption.weight(.semibold))
            .foregroundStyle(atEdge ? .primary : .secondary)
        }
        .disabled(atEdge)
        .help(atEdge ? "At the live edge" : "Jump to the live edge")
    }

    private var hasMediaSelection: Bool {
        legibleGroup?.options.isEmpty == false || (audibleGroup?.options.count ?? 0) > 1
    }

    /// Captions and alternate-audio selection — replaces the media-selection
    /// menu the AVKit controls provided (OTA broadcasts carry embedded
    /// CEA-608 captions).
    private func mediaSelectionMenu(for player: AVPlayer) -> some View {
        Menu {
            if let group = legibleGroup, !group.options.isEmpty {
                Picker("Subtitles", selection: selectionBinding(for: group, state: $selectedLegible, player: player)) {
                    Text("Off").tag(nil as AVMediaSelectionOption?)
                    ForEach(group.options, id: \.self) { option in
                        Text(option.displayName).tag(Optional(option))
                    }
                }
                .pickerStyle(.inline)
            }
            if let group = audibleGroup, group.options.count > 1 {
                Picker("Audio", selection: selectionBinding(for: group, state: $selectedAudible, player: player)) {
                    ForEach(group.options, id: \.self) { option in
                        Text(option.displayName).tag(Optional(option))
                    }
                }
                .pickerStyle(.inline)
            }
        } label: {
            Image(systemName: "captions.bubble")
        }
        .menuIndicator(.hidden)
        .fixedSize()
        .help("Subtitles & audio")
    }

    private func selectionBinding(
        for group: AVMediaSelectionGroup,
        state: Binding<AVMediaSelectionOption?>,
        player: AVPlayer
    ) -> Binding<AVMediaSelectionOption?> {
        Binding(
            get: { state.wrappedValue },
            set: { option in
                state.wrappedValue = option
                player.currentItem?.select(option, in: group)
                showControls()
            }
        )
    }

    /// Live: how far behind the edge (empty at the edge — the badge covers
    /// it). Recordings: elapsed / total.
    private var timeLabel: String {
        let bufferLength = max(0, seekEnd - seekStart)
        let position = scrubValue ?? max(0, currentSeconds - seekStart)
        if playingTarget?.isLive == true {
            let behind = max(0, bufferLength - position)
            return behind > 5 ? "−" + format(behind) : ""
        }
        return format(position) + " / " + format(max(position, bufferLength))
    }

    private func format(_ seconds: Double) -> String {
        let s = Int(seconds.rounded())
        if s >= 3600 {
            return String(format: "%d:%02d:%02d", s / 3600, (s % 3600) / 60, s % 60)
        }
        return String(format: "%d:%02d", s / 60, s % 60)
    }

    /// 1s heartbeat while a player exists — a `.task` so SwiftUI re-renders
    /// can't reset it (a `Timer.publish` stored property is re-created on
    /// every scene re-init, which under frequent model churn never fires).
    private func heartbeat() async {
        while !Task.isCancelled {
            try? await Task.sleep(for: .seconds(1))
            if Task.isCancelled { break }
            tick(Date())
        }
    }

    private func tick(_ now: Date) {
        // The live edge advances while paused even though no time observer
        // fires; keep the scrubber range and behind-live label honest.
        if playingTarget?.isLive == true, let edge = extrapolatedEdge(at: now) {
            seekEnd = max(seekEnd, edge)
        }
        // Auto-hide after 3s of inactivity — but never while paused, never
        // out from under the pointer, and never mid-scrub/mid-drag (drags
        // deliver no hover events, so a slow volume drag must not time out).
        if controlsVisible, isPlaying, !hoveringBar, scrubValue == nil, !volumeScrubbing,
           now.timeIntervalSince(lastActivity) > 3 {
            controlsVisible = false
            if hostWindow?.isKeyWindow == true {
                NSCursor.setHiddenUntilMouseMoves(true)
            }
        }
    }

    private func extrapolatedEdge(at now: Date = Date()) -> Double? {
        liveEdge.map { $0.seconds + now.timeIntervalSince($0.at) }
    }

    // MARK: - Transport actions

    private func togglePlayPause() {
        guard let player else { return }
        if player.timeControlStatus == .paused {
            // A finished recording won't resume from its end frame — play()
            // just snaps back to rate 0. Restart it, as AVKit's controls did.
            if playingTarget?.isLive != true,
               let duration = player.currentItem?.duration.seconds,
               duration.isFinite,
               player.currentTime().seconds >= duration - 1 {
                seek(to: seekStart)
            }
            player.play()
        } else {
            player.pause()
        }
        showControls()
    }

    private func skip(by seconds: Double) {
        seek(to: currentSeconds + seconds)
        showControls()
    }

    /// The single seek path: clamps to the known seekable range, cancels any
    /// pending go-live, and updates the UI optimistically so the scrubber
    /// doesn't snap back before the next time-observer tick.
    private func seek(to seconds: Double) {
        guard let player else { return }
        goLiveUntil = nil
        let clamped = min(max(seconds, seekStart), seekEnd)
        player.seek(to: CMTime(seconds: clamped, preferredTimescale: 600))
        currentSeconds = clamped
    }

    private func seekToLiveEdge() {
        guard let player else { return }
        // Resume first: while paused AVPlayer's seekable range is frozen at
        // the pause-time edge and any seek clamps to it. Playing makes it
        // refresh the playlist; the time observer finishes the jump as fresh
        // data extends the range (goLiveUntil bounds the pursuit).
        player.play()
        seek(to: seekEnd)
        goLiveUntil = Date().addingTimeInterval(10)
        showControls()
    }

    private func toggleFullScreen() {
        guard let window = hostWindow ?? NSApp.keyWindow else { return }
        window.collectionBehavior.insert(.fullScreenPrimary)
        window.toggleFullScreen(nil)
    }

    /// Reveal the controls; the heartbeat fades them after 3s of inactivity.
    /// Cheap enough to call per hover event — writes are throttled so a
    /// moving mouse doesn't invalidate the view 120×/s.
    private func showControls() {
        if !controlsVisible {
            controlsVisible = true
        }
        let now = Date()
        if now.timeIntervalSince(lastActivity) > 0.25 {
            lastActivity = now
        }
    }

    // MARK: - Playback lifecycle

    private func start(target: WatchTarget, resumeAt: Double?) async {
        do {
            let session = try await TabloClient(host: host).watch(path: target.path)
            guard !Task.isCancelled, model.nowPlaying == target else { return }
            guard let master = session.playlistURL else {
                throw TabloError(message: "Tablo returned an invalid playlist URL.")
            }

            // Live plays through a localhost proxy that windows the Tablo's
            // ever-growing playlist (see LivePlaylistProxy) so reloads stay
            // cheap over a VPN; recordings are finite and play direct. The
            // keepalive still polls the Tablo playlist itself, not the proxy.
            let url: URL
            if target.isLive {
                let proxy = LivePlaylistProxy(master: master)
                url = try await proxy.start()
                guard !Task.isCancelled, model.nowPlaying == target else {
                    proxy.stop()
                    return
                }
                liveProxy = proxy
            } else {
                url = master
            }

            let item = AVPlayerItem(url: url)
            // Over a high-latency link (e.g. a VPN back home) AVPlayer's
            // default live buffer is small enough that ordinary jitter drains
            // it to a stall between the Tablo's 1-second segments. Ask for a
            // larger forward cushion so transient dips ride through; the
            // default automaticallyWaitsToMinimizeStalling (true) still refills
            // before resuming rather than starting dry. This is a hint, capped
            // by what the tuner has produced ahead of the play head, so it adds
            // no latency at the live edge — it only helps once we're behind it.
            item.preferredForwardBufferDuration = 30
            let newPlayer = AVPlayer(playerItem: item)
            newPlayer.volume = Float(volume)

            // Live streams always start at the edge: a saved offset has no
            // reliable meaning across watch sessions (the tuner's buffer may
            // have been reset or reused since). Within a session, pause/rewind
            // is fine — the Tablo serves a growing playlist and the whole
            // buffer stays fetchable.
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
                liveProxy?.stop()
                liveProxy = nil
                return
            }
            // Keepalive polls the Tablo playlist directly (not the localhost
            // proxy), so a paused session stays alive at the source.
            keepaliveURL = master
            attachObservers(to: newPlayer, item: item, target: target)
            playingTarget = target
            newPlayer.play()
            player = newPlayer
            loadMediaSelection(for: item, target: target)
            showControls()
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

    private func loadMediaSelection(for item: AVPlayerItem, target: WatchTarget) {
        Task { @MainActor in
            let asset = item.asset
            let legible = try? await asset.loadMediaSelectionGroup(for: .legible)
            let audible = try? await asset.loadMediaSelectionGroup(for: .audible)
            guard playingTarget == target, player?.currentItem === item else { return }
            legibleGroup = legible
            audibleGroup = audible
            if let legible {
                selectedLegible = item.currentMediaSelection.selectedMediaOption(in: legible)
            }
            if let audible {
                selectedAudible = item.currentMediaSelection.selectedMediaOption(in: audible)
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

        // Play/pause drives the bar icon, pins the controls while paused, and
        // scopes the keepalive to pauses — during playback AVPlayer's own
        // fetches keep the watch session alive.
        playStateObserver = newPlayer.observe(\.timeControlStatus, options: [.initial, .new]) { observedPlayer, _ in
            let playing = observedPlayer.timeControlStatus != .paused
            Task { @MainActor in
                isPlaying = playing
                if playing {
                    keepaliveTask?.cancel()
                    keepaliveTask = nil
                } else {
                    controlsVisible = true
                    startKeepalive()
                }
            }
        }

        // Drive the scrubber and labels; for live, maintain the wall-clock
        // edge anchor and finish pending go-live jumps.
        let startedAt = Date()
        uiTimeObserver = newPlayer.addPeriodicTimeObserver(
            forInterval: CMTime(seconds: 0.5, preferredTimescale: 600),
            queue: .main
        ) { time in
            let ranges = item.seekableTimeRanges.map(\.timeRangeValue)
            var observedEnd: Double?
            if let first = ranges.first, let last = ranges.last,
               first.start.seconds.isFinite, last.end.seconds.isFinite {
                seekStart = first.start.seconds
                observedEnd = last.end.seconds
            }
            if time.seconds.isFinite {
                currentSeconds = time.seconds
            }

            if target.isLive {
                if let observedEnd {
                    // Re-anchor only when the playlist actually refreshed
                    // (the end grew): a seek while paused re-fires this
                    // observer with frozen ranges, and that stale end must
                    // not clobber the extrapolated edge.
                    if observedEnd > (liveEdge?.seconds ?? 0) {
                        liveEdge = (observedEnd, Date())
                    }
                    seekEnd = max(observedEnd, extrapolatedEdge() ?? observedEnd)
                }
                if let deadline = goLiveUntil {
                    if Date() > deadline || behindLive <= 5 {
                        goLiveUntil = nil
                    } else if let observedEnd, observedEnd - currentSeconds > 5 {
                        newPlayer.seek(to: CMTime(seconds: observedEnd, preferredTimescale: 600))
                        currentSeconds = observedEnd
                    }
                }
            } else if let observedEnd {
                seekEnd = observedEnd
            }

            // A stream that has played for a while is healthy again: forget
            // earlier auto-restarts so the by-design >30-min-pause teardowns
            // can't slowly exhaust maxRestarts over a long session.
            if restartAttempts > 0, isPlaying, Date().timeIntervalSince(startedAt) > 30 {
                restartAttempts = 0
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
            syncTimeObserver = newPlayer.addPeriodicTimeObserver(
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

    /// Keep the watch session alive across a pause. The Tablo expires
    /// sessions after ~3 minutes without stream HTTP activity (the watch
    /// response's `keepalive: 165` is the interval hint) and has no keepalive
    /// endpoint — but any playlist fetch resets the clock, and the tuner
    /// keeps buffering even when no segments are downloaded (both verified
    /// against the device). AVPlayer stops fetching while paused, so poll the
    /// playlist ourselves; while playing, its own fetches suffice and the
    /// play-state observer cancels this task.
    private func startKeepalive() {
        guard keepaliveTask == nil, let master = keepaliveURL else { return }
        keepaliveTask = Task {
            // The session returns the master playlist; poll the variant it
            // points to (the fetch pattern of a real player).
            let url = (try? await TabloClient.firstVariant(inMasterAt: master)) ?? master
            while !Task.isCancelled {
                try? await Task.sleep(for: .seconds(60))
                if Task.isCancelled { break }
                _ = try? await URLSession.shared.data(from: url)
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
        keepaliveTask?.cancel()
        keepaliveTask = nil
        keepaliveURL = nil
        liveProxy?.stop()
        liveProxy = nil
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
        playStateObserver?.invalidate()
        playStateObserver = nil
        if let pipController {
            if pipController.isPictureInPictureActive {
                pipController.stopPictureInPicture()
            }
            self.pipController = nil
        }
        if let player {
            if let uiTimeObserver {
                player.removeTimeObserver(uiTimeObserver)
                self.uiTimeObserver = nil
            }
            if let syncTimeObserver {
                player.removeTimeObserver(syncTimeObserver)
                self.syncTimeObserver = nil
            }
            // Final position sync for the stream we were actually playing —
            // unless it finished: markWatched has just reset the position to
            // 0, and saving the end frame here would make the next open
            // resume at the very end and instantly re-finish.
            if let target = playingTarget, !target.isLive {
                let current = player.currentTime().seconds
                if current.isFinite {
                    let seconds = Int(current)
                    let duration = player.currentItem?.duration.seconds ?? .infinity
                    let finished = duration.isFinite && current >= duration - 5
                    if seconds > 0 && !finished {
                        model.savePosition(seconds, forPath: target.path)
                    }
                }
            }
            player.pause()
            player.replaceCurrentItem(with: nil)
        }
        player = nil
        playingTarget = nil
        legibleGroup = nil
        audibleGroup = nil
        selectedLegible = nil
        selectedAudible = nil
        isPlaying = false
        controlsVisible = true
        scrubValue = nil
        volumeScrubbing = false
        currentSeconds = 0
        seekStart = 0
        seekEnd = 0
        liveEdge = nil
        goLiveUntil = nil
    }
}
