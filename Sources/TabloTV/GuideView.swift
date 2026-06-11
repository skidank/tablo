import SwiftUI

struct GuideView: View {
    @EnvironmentObject private var model: AppModel

    @State private var windowStart = GuideView.floorToHalfHour(Date())
    @State private var selectedPath: String?

    private let windowSeconds: TimeInterval = 2 * 3600
    private let pageSeconds: TimeInterval = 3600
    private let labelWidth: CGFloat = 96

    static func floorToHalfHour(_ d: Date) -> Date {
        Date(timeIntervalSince1970: (d.timeIntervalSince1970 / 1800).rounded(.down) * 1800)
    }

    /// Reload once we're into the final 4 hours of the loaded 24h window,
    /// so an app left open doesn't end up with a permanently stale guide.
    private func reloadIfStale() {
        guard let gs = model.guideStart else { return }
        let staleAfter = TimeInterval(AppModel.guideWindowSeconds) - 4 * 3600
        if Date() > gs.addingTimeInterval(staleAfter) {
            model.loadGuide()
        }
    }

    private var windowEnd: Date { windowStart.addingTimeInterval(windowSeconds) }
    private var earliest: Date { model.guideStart ?? .distantPast }
    private var latest: Date {
        (model.guideStart ?? .distantFuture)
            .addingTimeInterval(TimeInterval(AppModel.guideWindowSeconds) - windowSeconds)
    }

    var body: some View {
        VStack(spacing: 0) {
            header
            Divider()
            // Render rows as soon as the channel list is known; program
            // cells fill in as guide data arrives per channel.
            if model.channels.isEmpty {
                if model.isGuideLoading || model.isLoading {
                    ProgressView("Loading guide…")
                        .frame(maxWidth: .infinity, maxHeight: .infinity)
                } else {
                    ContentUnavailableView {
                        Label("No guide data", systemImage: "calendar")
                    } actions: {
                        Button("Load Guide") { model.loadGuide() }
                    }
                    .frame(maxWidth: .infinity, maxHeight: .infinity)
                }
            } else {
                grid
            }
        }
        .navigationTitle("Guide")
        // Re-fires when the channel list arrives from the main refresh, so a
        // guide load that ran too early (or failed) gets another chance.
        .task(id: model.channels.count) {
            if model.guideAirings.isEmpty {
                model.loadGuide()
            }
        }
        // Keep the data fresh while the app stays open: reload once we're
        // into the final hours of the loaded 24h window.
        .task {
            while !Task.isCancelled {
                reloadIfStale()
                try? await Task.sleep(for: .seconds(600))
            }
        }
        .onChange(of: model.guideStart) {
            // A new load started: snap the visible window to the present.
            windowStart = max(earliest, min(latest, Self.floorToHalfHour(Date())))
        }
    }

    // MARK: - Header

    private var header: some View {
        HStack(spacing: 12) {
            HStack(spacing: 4) {
                Button {
                    windowStart = max(earliest, windowStart.addingTimeInterval(-pageSeconds))
                } label: {
                    Image(systemName: "chevron.left")
                }
                .disabled(windowStart <= earliest)

                Button("Now") {
                    reloadIfStale()
                    windowStart = max(earliest, min(latest, Self.floorToHalfHour(Date())))
                }

                Button {
                    windowStart = min(latest, windowStart.addingTimeInterval(pageSeconds))
                } label: {
                    Image(systemName: "chevron.right")
                }
                .disabled(windowStart >= latest)
            }

            Text("\(windowStart, format: .dateTime.weekday().hour().minute()) – \(windowEnd, format: .dateTime.hour().minute())")
                .font(.headline)

            Spacer()

            if model.isGuideLoading {
                ProgressView().controlSize(.small)
            }
        }
        .padding(.horizontal, 12)
        .padding(.vertical, 8)
    }

    // MARK: - Grid

    private var grid: some View {
        TimelineView(.periodic(from: .now, by: 60)) { context in
            VStack(spacing: 0) {
                rulerRow
                Divider()
                ScrollView(.vertical) {
                    LazyVStack(spacing: 2) {
                        ForEach(model.channels) { ch in
                            GuideRowView(
                                channel: ch,
                                airings: model.guideAirings[ch.objectId] ?? [],
                                windowStart: windowStart,
                                windowEnd: windowEnd,
                                now: context.date,
                                labelWidth: labelWidth,
                                selectedPath: $selectedPath
                            )
                        }
                    }
                    .padding(.vertical, 2)
                    .overlay(alignment: .topLeading) {
                        nowLine(now: context.date)
                    }
                }
            }
        }
    }

    private var rulerRow: some View {
        HStack(spacing: 2) {
            Color.clear.frame(width: labelWidth, height: 18)
            GeometryReader { geo in
                ForEach(0..<Int(windowSeconds / 1800), id: \.self) { i in
                    let slot = windowStart.addingTimeInterval(Double(i) * 1800)
                    Text(slot, format: .dateTime.hour().minute())
                        .font(.caption2)
                        .foregroundStyle(.secondary)
                        .offset(x: CGFloat(i) / CGFloat(windowSeconds / 1800) * geo.size.width + 2)
                }
            }
            .frame(height: 18)
        }
        .padding(.horizontal, 2)
    }

    @ViewBuilder
    private func nowLine(now: Date) -> some View {
        if now >= windowStart && now < windowEnd {
            GeometryReader { geo in
                let gridWidth = geo.size.width - labelWidth - 4
                let x = labelWidth + 4 + now.timeIntervalSince(windowStart) / windowSeconds * gridWidth
                Rectangle()
                    .fill(.red)
                    .frame(width: 1.5)
                    .offset(x: x)
            }
            .allowsHitTesting(false)
        }
    }
}

// MARK: - Channel row

struct GuideRowView: View {
    @EnvironmentObject private var model: AppModel
    @Environment(\.openWindow) private var openWindow

    let channel: GuideChannel
    let airings: [GuideAiring]
    let windowStart: Date
    let windowEnd: Date
    let now: Date
    let labelWidth: CGFloat
    @Binding var selectedPath: String?

    @State private var isHoveringLabel = false

    private var visible: [GuideAiring] {
        airings.filter { airing in
            guard let s = airing.start, let e = airing.end else { return false }
            return e > windowStart && s < windowEnd
        }
    }

    var body: some View {
        HStack(spacing: 2) {
            // The channel label tunes directly — works even before this
            // row's guide data has arrived.
            Button {
                model.nowPlaying = WatchTarget(
                    path: channel.path,
                    title: "\(channel.channel.displayNumber) \(channel.channel.displayName)",
                    isLive: true
                )
                openWindow(id: "player")
            } label: {
                HStack(spacing: 4) {
                    VStack(alignment: .leading, spacing: 1) {
                        Text(channel.channel.displayNumber)
                            .font(.caption.bold().monospacedDigit())
                        Text(channel.channel.displayName)
                            .font(.caption2)
                            .foregroundStyle(.secondary)
                            .lineLimit(1)
                    }
                    Spacer(minLength: 0)
                    if isHoveringLabel {
                        Image(systemName: "play.fill")
                            .font(.caption2)
                            .foregroundStyle(.secondary)
                            .padding(.trailing, 4)
                    }
                }
                .padding(.leading, 8)
                .frame(width: labelWidth, alignment: .leading)
                .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .onHover { isHoveringLabel = $0 }
            .help("Watch \(channel.channel.displayName)")

            GeometryReader { geo in
                let total = windowEnd.timeIntervalSince(windowStart)
                ZStack(alignment: .topLeading) {
                    if airings.isEmpty && model.isGuideLoading {
                        RoundedRectangle(cornerRadius: 5)
                            .fill(.quaternary.opacity(0.5))
                            .frame(width: geo.size.width, height: geo.size.height)
                            .overlay(ProgressView().controlSize(.small))
                    }
                    ForEach(visible) { airing in
                        if let s = airing.start, let e = airing.end {
                            let clampedStart = max(s, windowStart)
                            let clampedEnd = min(e, windowEnd)
                            let rawX = clampedStart.timeIntervalSince(windowStart) / total * geo.size.width
                            let rawW = clampedEnd.timeIntervalSince(clampedStart) / total * geo.size.width - 2
                            // Keep minimum-width sliver cells inside the row.
                            let w = min(max(rawW, 12), geo.size.width)
                            let x = min(max(rawX, 0), geo.size.width - w)
                            GuideCell(
                                airing: airing,
                                channel: channel,
                                startsEarlier: s < windowStart,
                                endsLater: e > windowEnd,
                                isOnNow: s <= now && now < e,
                                selectedPath: $selectedPath
                            )
                            .frame(width: w, height: geo.size.height)
                            .offset(x: x)
                        }
                    }
                }
            }
        }
        .frame(height: 44)
        .padding(.horizontal, 2)
    }
}

// MARK: - Program cell

struct GuideCell: View {
    let airing: GuideAiring
    let channel: GuideChannel
    let startsEarlier: Bool
    let endsLater: Bool
    let isOnNow: Bool
    @Binding var selectedPath: String?

    var body: some View {
        Button {
            selectedPath = airing.path
        } label: {
            HStack(spacing: 3) {
                if startsEarlier {
                    Image(systemName: "chevron.left")
                        .font(.system(size: 8))
                        .foregroundStyle(.secondary)
                }
                VStack(alignment: .leading, spacing: 1) {
                    HStack(spacing: 4) {
                        Text(airing.showTitle)
                            .font(.caption.weight(isOnNow ? .semibold : .regular))
                            .lineLimit(1)
                        if airing.isScheduled {
                            Circle().fill(.red).frame(width: 6, height: 6)
                        } else if airing.isConflicted {
                            Circle().fill(.orange).frame(width: 6, height: 6)
                        }
                    }
                    if let sub = airing.episodeTitle {
                        Text(sub)
                            .font(.caption2)
                            .foregroundStyle(.secondary)
                            .lineLimit(1)
                    }
                }
                Spacer(minLength: 0)
                if endsLater {
                    Image(systemName: "chevron.right")
                        .font(.system(size: 8))
                        .foregroundStyle(.secondary)
                }
            }
            .padding(.horizontal, 6)
            .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .leading)
            .background(
                RoundedRectangle(cornerRadius: 5)
                    .fill(isOnNow ? AnyShapeStyle(Color.accentColor.opacity(0.25)) : AnyShapeStyle(.quaternary))
            )
        }
        .buttonStyle(.plain)
        .clipped()
        .popover(isPresented: Binding(
            get: { selectedPath == airing.path },
            // Only clear our own selection: when the user clicks cell B while
            // A's popover is open, A's dismissal must not cancel B.
            set: { if !$0 && selectedPath == airing.path { selectedPath = nil } }
        )) {
            AiringDetailPopover(airing: airing, channel: channel)
        }
    }
}

// MARK: - Detail popover

struct AiringDetailPopover: View {
    @EnvironmentObject private var model: AppModel
    @Environment(\.openWindow) private var openWindow

    let airing: GuideAiring
    let channel: GuideChannel
    @State private var summary: String?
    @State private var showRule: String?
    @State private var showRuleLoaded = false

    /// Live copy from the model, so the Record button reflects toggles.
    private var current: GuideAiring {
        model.guideAirings[channel.objectId]?.first { $0.path == airing.path } ?? airing
    }

    private var isOnNow: Bool {
        guard let s = airing.start, let e = airing.end else { return false }
        let now = Date()
        return s <= now && now < e
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            Text(airing.showTitle)
                .font(.headline)
            if let sub = airing.episodeTitle {
                Text(sub)
                    .font(.subheadline)
            }
            HStack(spacing: 6) {
                if let s = airing.start, let e = airing.end {
                    Text("\(s, format: .dateTime.weekday().hour().minute()) – \(e, format: .dateTime.hour().minute())")
                }
                Text("\(channel.channel.displayNumber) \(channel.channel.displayName)")
            }
            .font(.caption)
            .foregroundStyle(.secondary)

            if let summary {
                Text(summary)
                    .font(.caption)
                    .fixedSize(horizontal: false, vertical: true)
            }

            HStack {
                if isOnNow {
                    Button {
                        model.nowPlaying = WatchTarget(
                            path: channel.path,
                            title: "\(channel.channel.displayNumber) \(channel.channel.displayName)",
                            isLive: true
                        )
                        openWindow(id: "player")
                    } label: {
                        Label("Watch", systemImage: "play.fill")
                    }
                    .keyboardShortcut(.defaultAction)
                }
                Button {
                    Task { await model.toggleSchedule(current, channelId: channel.objectId) }
                } label: {
                    if current.isScheduled || current.isConflicted {
                        Label(current.isConflicted ? "Cancel Recording (Conflict)" : "Cancel Recording",
                              systemImage: "record.circle.fill")
                    } else {
                        Label("Record", systemImage: "record.circle")
                    }
                }

                if let showPath = airing.showPath, showRuleLoaded {
                    Menu {
                        Button("Record All Episodes") { setRule("all", showPath) }
                        Button("Record New Episodes Only") { setRule("new", showPath) }
                        if showRule == "all" || showRule == "new" {
                            Divider()
                            Button("Cancel Series Pass", role: .destructive) {
                                setRule("none", showPath)
                            }
                        }
                    } label: {
                        switch showRule {
                        case "all":
                            Label("Pass: All", systemImage: "rectangle.stack.fill.badge.plus")
                        case "new":
                            Label("Pass: New", systemImage: "rectangle.stack.fill.badge.plus")
                        default:
                            Label("Series", systemImage: "rectangle.stack.badge.plus")
                        }
                    }
                    .fixedSize()
                }
            }
            .padding(.top, 2)
        }
        .padding(14)
        .frame(width: 300, alignment: .leading)
        .task {
            summary = try? await model.client.airingSummary(path: airing.path)
            if let showPath = airing.showPath {
                showRule = try? await model.client.showRule(path: showPath)
                showRuleLoaded = true
            }
        }
    }

    private func setRule(_ rule: String, _ showPath: String) {
        Task {
            if let newRule = await model.setShowRule(rule, showPath: showPath) {
                showRule = newRule
            }
        }
    }
}
