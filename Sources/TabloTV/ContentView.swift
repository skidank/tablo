import SwiftUI
import AppKit

enum SidebarItem: String, Hashable, CaseIterable {
    case guide = "Guide"
    case upcoming = "Scheduled"
    case recordings = "Recordings"

    var icon: String {
        switch self {
        case .guide: return "calendar.day.timeline.left"
        case .upcoming: return "calendar.badge.clock"
        case .recordings: return "play.rectangle.on.rectangle"
        }
    }
}

struct ContentView: View {
    @EnvironmentObject private var model: AppModel
    @AppStorage("tabloHost") private var host = ""
    @Environment(\.openSettings) private var openSettings
    @State private var selection: SidebarItem? = .guide

    var body: some View {
        NavigationSplitView {
            List(SidebarItem.allCases, id: \.self, selection: $selection) { item in
                Label(item.rawValue, systemImage: item.icon)
            }
            .navigationSplitViewColumnWidth(min: 160, ideal: 180)
            .safeAreaInset(edge: .bottom) {
                serverFooter
            }
        } detail: {
            switch selection ?? .guide {
            case .guide: GuideView()
            case .upcoming: UpcomingView()
            case .recordings: RecordingsView()
            }
        }
        .toolbar {
            ToolbarItem(placement: .primaryAction) {
                Button {
                    model.refresh(host: host)
                    model.loadGuide(force: true)
                } label: {
                    Label("Refresh", systemImage: "arrow.clockwise")
                }
                .help("Refresh channels, recordings, and guide data")
                .disabled(model.isLoading)
            }
        }
        .task {
            NSApp.setActivationPolicy(.regular)
            NSApp.activate(ignoringOtherApps: true)
            model.refresh(host: host)
            // There's no default address, so first launch goes straight to
            // Settings to ask for one.
            if host.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                openSettings()
            }
        }
        .onChange(of: host) {
            model.refresh(host: host, debounce: true)
        }
        .alert("Tablo Error", isPresented: Binding(
            get: { model.errorMessage != nil },
            set: { if !$0 { model.errorMessage = nil } }
        )) {
            Button("OK", role: .cancel) {}
        } message: {
            Text(model.errorMessage ?? "")
        }
    }

    private var serverFooter: some View {
        VStack(alignment: .leading, spacing: 8) {
            VStack(alignment: .leading, spacing: 2) {
                if let info = model.serverInfo {
                    Text(info.model?.name ?? info.name)
                        .font(.caption.bold())
                    Text("\(host) · fw \(info.version)")
                        .font(.caption2)
                        .foregroundStyle(.secondary)
                } else if model.isLoading {
                    ProgressView().controlSize(.small)
                } else {
                    Text("Not connected")
                        .font(.caption)
                        .foregroundStyle(.secondary)
                }
            }
            if let storage = model.storageSummary {
                storageGauge(storage)
            }
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .padding(8)
    }

    private func storageGauge(_ storage: StorageSummary) -> some View {
        let tint = storageTint(storage.level)
        return VStack(alignment: .leading, spacing: 3) {
            ProgressView(value: storage.usedFraction)
                .tint(tint)
            HStack(spacing: 3) {
                // Never signal severity by hue alone — red and orange are the
                // worst pair to tell apart with the common color deficiencies.
                if storage.level != .ok {
                    Image(systemName: "exclamationmark.triangle.fill")
                }
                Text("\(Self.bytes(storage.free)) free of \(Self.bytes(storage.size))")
            }
            .font(.caption2)
            .foregroundStyle(tint ?? Color.secondary)
        }
        .help(storageHelp(storage))
        .accessibilityElement(children: .combine)
        .accessibilityLabel("Storage")
    }

    /// nil keeps the default accent.
    private func storageTint(_ level: StorageLevel) -> Color? {
        switch level {
        case .ok: return nil
        case .low: return .orange
        case .critical: return .red
        }
    }

    private func storageHelp(_ storage: StorageSummary) -> String {
        var text = "\(Self.bytes(storage.used)) used of \(Self.bytes(storage.size))."
        if storage.level != .ok {
            text += " Low space — the Tablo stops recording and can stop streaming entirely once a drive fills."
        }
        // Verified on the device: free + usage == size exactly, so this figure
        // is raw disk headroom. Per Tablo's docs auto-delete separately reserves
        // room for upcoming recordings, which this number does not account for.
        return text + " This is raw free space and doesn't account for room the Tablo reserves for upcoming recordings."
    }

    private static func bytes(_ count: Int64) -> String {
        count.formatted(.byteCount(style: .file))
    }
}

// MARK: - Recordings

struct RecordingsView: View {
    @EnvironmentObject private var model: AppModel
    @State private var pendingDelete: RecordingEpisode?

    var body: some View {
        List {
            ForEach(model.recordingsByShow, id: \.show) { group in
                Section(group.show) {
                    ForEach(group.episodes) { rec in
                        RecordingRow(recording: rec)
                            .contextMenu {
                                switch model.downloads[rec.path]?.phase {
                                case .queued, .downloading:
                                    Button("Cancel Download") { model.cancelDownload(rec) }
                                case .failed:
                                    Button("Retry Download") {
                                        model.downloads[rec.path] = nil
                                        model.download(rec)
                                    }
                                case .remuxing:
                                    EmptyView()  // brief, uncancellable local step
                                case nil:
                                    if rec.videoDetails?.state == "finished" {
                                        Button("Download") { model.download(rec) }
                                    }
                                }
                                Divider()
                                Button("Delete Recording…", role: .destructive) {
                                    pendingDelete = rec
                                }
                            }
                    }
                }
            }
        }
        .overlay {
            if model.recordings.isEmpty && !model.isLoading {
                ContentUnavailableView("No recordings", systemImage: "play.rectangle.on.rectangle")
            }
        }
        .navigationTitle("Recordings")
        .confirmationDialog(
            "Delete \"\(pendingDelete?.showTitle ?? "")\(pendingDelete?.episodeLabel.map { " – " + $0 } ?? "")\" from the Tablo? This cannot be undone.",
            isPresented: Binding(
                get: { pendingDelete != nil },
                set: { if !$0 { pendingDelete = nil } }
            ),
            titleVisibility: .visible
        ) {
            Button("Delete", role: .destructive) {
                if let rec = pendingDelete {
                    Task { await model.delete(rec) }
                }
                pendingDelete = nil
            }
            Button("Cancel", role: .cancel) { pendingDelete = nil }
        }
    }
}

struct RecordingRow: View {
    @EnvironmentObject private var model: AppModel
    @Environment(\.openWindow) private var openWindow
    let recording: RecordingEpisode

    var body: some View {
        HStack(spacing: 12) {
            thumbnail
            VStack(alignment: .leading, spacing: 3) {
                Text(recording.episodeLabel ?? recording.showTitle)
                    .font(.headline)
                    .lineLimit(1)
                if let desc = recording.summary, !desc.isEmpty {
                    Text(desc)
                        .font(.caption)
                        .foregroundStyle(.secondary)
                        .lineLimit(2)
                }
                HStack(spacing: 8) {
                    if recording.videoDetails?.state == "recording" {
                        Label("Recording", systemImage: "record.circle")
                            .foregroundStyle(.red)
                            .help("Recording now — download becomes available when it finishes.")
                    }
                    if let date = recording.airDate {
                        Text(date, format: .dateTime.month().day().year().hour().minute())
                    }
                    if let dur = recording.videoDetails?.duration {
                        Text("\(dur / 60) min")
                    }
                    if let ch = recording.airingDetails?.channel?.channel {
                        Text("\(ch.displayNumber) \(ch.displayName)")
                    }
                    if recording.userInfo?.watched == true {
                        Label("Watched", systemImage: "checkmark.circle.fill")
                            .labelStyle(.iconOnly)
                            .foregroundStyle(.green)
                    }
                }
                .font(.caption)
                .foregroundStyle(.secondary)
            }
            Spacer()
            downloadControl
            Button {
                model.nowPlaying = WatchTarget(
                    path: recording.path,
                    title: "\(recording.showTitle)\(recording.episodeLabel.map { " – " + $0 } ?? "")",
                    resumePosition: model.resumePosition(for: recording)
                )
                openWindow(id: "player")
            } label: {
                Label("Play", systemImage: "play.fill")
            }
        }
        .padding(.vertical, 4)
    }

    @ViewBuilder
    private var downloadControl: some View {
        if let state = model.downloads[recording.path] {
            switch state.phase {
            case .queued:
                HStack(spacing: 5) {
                    Text("Queued")
                        .font(.caption)
                        .foregroundStyle(.secondary)
                    cancelButton
                }
            case .downloading:
                HStack(spacing: 5) {
                    ProgressView(value: state.progress)
                        .frame(width: 60)
                    Text("\(Int(state.progress * 100))%")
                        .font(.caption.monospacedDigit())
                        .foregroundStyle(.secondary)
                    cancelButton
                }
            case .remuxing:
                HStack(spacing: 5) {
                    ProgressView().controlSize(.small)
                    Text("Remuxing")
                        .font(.caption)
                        .foregroundStyle(.secondary)
                }
            case .failed:
                Image(systemName: "exclamationmark.circle.fill")
                    .foregroundStyle(.red)
                    .help(state.message ?? "Download failed")
            }
        } else if recording.videoDetails?.state == "finished" {
            Button {
                model.download(recording)
            } label: {
                Image(systemName: "arrow.down.circle")
            }
            .buttonStyle(.plain)
            .help("Download to \((AppModel.downloadsDirectory.path as NSString).abbreviatingWithTildeInPath)")
        }
    }

    private var cancelButton: some View {
        Button {
            model.cancelDownload(recording)
        } label: {
            Image(systemName: "xmark.circle.fill")
                .foregroundStyle(.secondary)
        }
        .buttonStyle(.plain)
        .help("Cancel download")
    }

    @ViewBuilder
    private var thumbnail: some View {
        if let imageId = recording.snapshotImage?.imageId {
            AsyncImage(url: model.client.imageURL(id: imageId)) { image in
                image.resizable().aspectRatio(contentMode: .fill)
            } placeholder: {
                Rectangle().fill(.quaternary)
            }
            .frame(width: 120, height: 68)
            .clipShape(RoundedRectangle(cornerRadius: 6))
        } else {
            RoundedRectangle(cornerRadius: 6)
                .fill(.quaternary)
                .frame(width: 120, height: 68)
                .overlay(Image(systemName: "tv").foregroundStyle(.secondary))
        }
    }
}
