import SwiftUI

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
        }
        .padding(20)
        .frame(width: 400)
        .onAppear { draft = host }
    }
}
