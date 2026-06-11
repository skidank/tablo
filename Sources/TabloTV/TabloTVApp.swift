import SwiftUI
import AppKit

/// What the player window should tune to.
struct WatchTarget: Codable, Hashable {
    let path: String
    let title: String
    var resumePosition: Int = 0
    var isLive: Bool = false
}

@main
struct TabloTVApp: App {
    @StateObject private var model = AppModel()

    var body: some Scene {
        WindowGroup {
            ContentView()
                .environmentObject(model)
        }
        .defaultSize(width: 1000, height: 700)

        Window("Player", id: "player") {
            PlayerScreen()
                .environmentObject(model)
        }
        .defaultSize(width: 1280, height: 720)

        Settings {
            SettingsView()
        }
    }
}

struct SettingsView: View {
    @AppStorage("tabloHost") private var host = "192.168.50.27"
    @AppStorage("downloadDirectory") private var downloadDirectory = ""
    @State private var draft = ""

    var body: some View {
        Form {
            TextField("Tablo IP address", text: $draft)
                .frame(width: 240)
                .onSubmit {
                    host = draft.trimmingCharacters(in: .whitespacesAndNewlines)
                }
            Text("Press Return to apply. The local API is queried on port 8885.")
                .font(.caption)
                .foregroundStyle(.secondary)

            Divider().padding(.vertical, 4)

            LabeledContent("Downloads folder") {
                HStack(spacing: 8) {
                    Text((AppModel.downloadsDirectory.path as NSString).abbreviatingWithTildeInPath)
                        .lineLimit(1)
                        .truncationMode(.middle)
                        .foregroundStyle(.secondary)
                    Button("Choose…") { chooseDownloadsFolder() }
                    if !downloadDirectory.isEmpty {
                        Button("Reset") { downloadDirectory = "" }
                            .help("Use the default folder (~/Movies/Tablo)")
                    }
                }
            }
        }
        .padding(20)
        .frame(width: 460)
        .onAppear { draft = host }
    }

    private func chooseDownloadsFolder() {
        let panel = NSOpenPanel()
        panel.canChooseDirectories = true
        panel.canChooseFiles = false
        panel.canCreateDirectories = true
        panel.directoryURL = AppModel.downloadsDirectory
        panel.prompt = "Use Folder"
        if panel.runModal() == .OK, let url = panel.url {
            downloadDirectory = url.path
        }
    }
}
