import SwiftUI

struct UpcomingView: View {
    @EnvironmentObject private var model: AppModel

    private var groupedByDay: [(day: String, airings: [GuideAiring])] {
        let fmt = Self.dayFormatter
        var order: [String] = []
        var groups: [String: [GuideAiring]] = [:]
        for airing in model.upcoming {
            let day = airing.start.map(fmt.string(from:)) ?? "Unknown date"
            if groups[day] == nil { order.append(day) }
            groups[day, default: []].append(airing)
        }
        return order.map { (day: $0, airings: groups[$0] ?? []) }
    }

    private static let dayFormatter: DateFormatter = {
        let f = DateFormatter()
        f.dateFormat = "EEEE, MMMM d"
        return f
    }()

    var body: some View {
        List {
            ForEach(groupedByDay, id: \.day) { group in
                Section(group.day) {
                    ForEach(group.airings) { airing in
                        UpcomingRow(airing: airing)
                    }
                }
            }
        }
        .overlay {
            if model.upcoming.isEmpty {
                if model.isUpcomingLoading {
                    ProgressView()
                } else if let error = model.upcomingError {
                    ContentUnavailableView {
                        Label("Couldn't load schedule", systemImage: "exclamationmark.triangle")
                    } description: {
                        Text(error)
                    } actions: {
                        Button("Retry") { Task { await model.loadUpcoming() } }
                    }
                } else {
                    ContentUnavailableView(
                        "Nothing scheduled",
                        systemImage: "calendar.badge.clock",
                        description: Text("Schedule recordings from the Guide.")
                    )
                }
            }
        }
        .navigationTitle("Scheduled")
        .task { await model.loadUpcoming() }
    }
}

struct UpcomingRow: View {
    @EnvironmentObject private var model: AppModel
    let airing: GuideAiring

    var body: some View {
        HStack(spacing: 12) {
            VStack(alignment: .trailing, spacing: 1) {
                if let start = airing.start {
                    Text(start, format: .dateTime.hour().minute())
                        .font(.callout.monospacedDigit())
                }
                if let duration = airing.airingDetails?.duration {
                    Text("\(duration / 60) min")
                        .font(.caption2)
                        .foregroundStyle(.secondary)
                }
            }
            .frame(width: 64, alignment: .trailing)

            VStack(alignment: .leading, spacing: 2) {
                Text(airing.showTitle)
                    .font(.headline)
                    .lineLimit(1)
                if let sub = airing.episodeTitle {
                    Text(sub)
                        .font(.caption)
                        .foregroundStyle(.secondary)
                        .lineLimit(1)
                }
                if let ch = airing.airingDetails?.channel?.channel {
                    Text("\(ch.displayNumber) \(ch.displayName)")
                        .font(.caption)
                        .foregroundStyle(.secondary)
                }
            }

            Spacer()

            if airing.isConflicted {
                Label("Conflict", systemImage: "exclamationmark.triangle.fill")
                    .font(.caption)
                    .foregroundStyle(.orange)
                    .help("Both tuners are busy at this time; this airing won't record.")
            }

            Button("Cancel") {
                Task { await model.cancelScheduled(airing) }
            }
        }
        .padding(.vertical, 3)
    }
}
