import SwiftUI

@main
struct RawrMacApp: App {
    @NSApplicationDelegateAdaptor private var delegate: AppDelegate

    var body: some Scene {
        MenuBarExtra {
            RecorderMenu(recorder: delegate.recorder, show: delegate.show)
        } label: {
            MenuBarIcon(recorder: delegate.recorder)
        }
        .commands {
            CommandGroup(replacing: .appSettings) {
                Button("Settings…") { delegate.show(.settings) }.keyboardShortcut(",")
            }
        }
    }
}

/// Filled while recording, so a glance at the menu bar is enough.
private struct MenuBarIcon: View {
    let recorder: MacRecorder

    var body: some View {
        Image(systemName: symbol).accessibilityLabel("Rawr")
    }

    private var symbol: String {
        switch recorder.state {
        case .recording: "star.fill"
        case .stopped, .starting: "star"
        case .needsPermission, .failed: "star.slash"
        }
    }
}

private struct RecorderMenu: View {
    let recorder: MacRecorder
    let show: @MainActor (Page) -> Void

    var body: some View {
        Text(recorder.state.title)
        Divider()
        Button("Save the Last \(ClipLength.name(recorder.settings.clipSeconds)) (\(recorder.settings.hotkey.title))") {
            recorder.saveClip()
        }
        .disabled(recorder.state != .recording)
        if recorder.state.isActive {
            Button("Stop Recording") { recorder.stop() }
        } else {
            Button("Start Recording") { recorder.start() }
        }
        Divider()
        Button("My Clips") { show(.clips) }
        Button("Settings…") { show(.settings) }
        Divider()
        Button("Quit Rawr") { NSApp.terminate(nil) }.keyboardShortcut("q")
    }
}
