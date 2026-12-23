import AppIntents
import SwiftUI

@main
struct RawrApp: App {
    @Environment(\.scenePhase) private var scenePhase
    @State private var recorder = RecorderModel()
    @State private var clips = ClipLibrary()
    @AppStorage("selectedTab") private var tab = "home"

    var body: some Scene {
        WindowGroup {
            TabView(selection: $tab) {
                Tab("Record", systemImage: "record.circle", value: "home") { HomeView() }
                Tab("Clips", systemImage: "film.stack", value: "clips") { ClipsView() }
                Tab("Settings", systemImage: "gearshape", value: "settings") { SettingsView() }
            }
            .tint(Theme.accent)
            .preferredColorScheme(.dark)
            .environment(recorder)
            .environment(clips)
            .onChange(of: scenePhase, initial: true) { _, phase in
                guard phase == .active else { return }
                Task {
                    await recorder.appBecameActive()
                    await clips.refresh()
                }
            }
        }
    }
}

struct RawrShortcuts: AppShortcutsProvider {
    static var appShortcuts: [AppShortcut] {
        AppShortcut(
            intent: SaveClipIntent(),
            phrases: ["Save a clip in \(.applicationName)", "Clip that with \(.applicationName)"],
            shortTitle: "Save Clip",
            systemImageName: "scissors")
    }
}
