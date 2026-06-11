import SwiftUI
import AppKit

enum SidebarItem: String, Hashable, CaseIterable {
    case live = "Live TV"
    case recordings = "Recordings"

    var icon: String {
        switch self {
        case .live: return "antenna.radiowaves.left.and.right"
        case .recordings: return "play.rectangle.on.rectangle"
        }
    }
}

struct ContentView: View {
    @EnvironmentObject private var model: AppModel
    @AppStorage("tabloHost") private var host = "192.168.50.27"
    @State private var selection: SidebarItem? = .recordings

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
            switch selection ?? .recordings {
            case .live: LiveTVView()
            case .recordings: RecordingsView()
            }
        }
        .toolbar {
            ToolbarItem(placement: .primaryAction) {
                Button {
                    model.refresh(host: host)
                } label: {
                    Label("Refresh", systemImage: "arrow.clockwise")
                }
                .disabled(model.isLoading)
            }
        }
        .task {
            NSApp.setActivationPolicy(.regular)
            NSApp.activate(ignoringOtherApps: true)
            model.refresh(host: host)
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
        .frame(maxWidth: .infinity, alignment: .leading)
        .padding(8)
    }
}

// MARK: - Live TV

struct LiveTVView: View {
    @EnvironmentObject private var model: AppModel
    @Environment(\.openWindow) private var openWindow

    var body: some View {
        List(model.channels) { ch in
            HStack(spacing: 12) {
                Text(ch.channel.displayNumber)
                    .font(.title3.monospacedDigit())
                    .frame(width: 60, alignment: .trailing)
                VStack(alignment: .leading) {
                    Text(ch.channel.displayName)
                        .font(.headline)
                    HStack(spacing: 6) {
                        if let network = ch.channel.network {
                            Text(network)
                        }
                        if let res = ch.channel.resolution {
                            Text(res.replacingOccurrences(of: "hd_", with: "") + (res.hasPrefix("hd") ? "p HD" : ""))
                        }
                    }
                    .font(.caption)
                    .foregroundStyle(.secondary)
                }
                Spacer()
                Button {
                    model.nowPlaying = WatchTarget(
                        path: ch.path,
                        title: "\(ch.channel.displayNumber) \(ch.channel.displayName)",
                        isLive: true
                    )
                    openWindow(id: "player")
                } label: {
                    Label("Watch", systemImage: "play.fill")
                }
            }
            .padding(.vertical, 4)
        }
        .overlay {
            if model.channels.isEmpty && !model.isLoading {
                ContentUnavailableView("No channels", systemImage: "antenna.radiowaves.left.and.right.slash")
            }
        }
        .navigationTitle("Live TV")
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
