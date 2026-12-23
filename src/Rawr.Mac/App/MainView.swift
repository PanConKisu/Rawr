import SwiftUI

struct MainView: View {
    @Environment(Navigation.self) private var navigation

    var body: some View {
        HStack(spacing: 0) {
            Sidebar()
                .frame(width: 210)
            Group {
                switch navigation.page {
                case .clips: ClipsView()
                case .settings: SettingsView()
                }
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity)
        }
        .background(Theme.background)
        .foregroundStyle(Theme.text)
        .tint(Theme.accent)
        .preferredColorScheme(.dark)
    }
}

private struct Sidebar: View {
    @Environment(Navigation.self) private var navigation

    var body: some View {
        VStack(alignment: .leading, spacing: 4) {
            HStack(spacing: 8) {
                RawrStar().font(.title2)
                Text("Rawr").font(.title2.bold())
            }
            .padding(.horizontal, 10)
            .padding(.bottom, 14)

            ForEach(Page.allCases) { page in
                Button { navigation.page = page } label: {
                    Label(page.title, systemImage: page.symbol)
                        .padding(.horizontal, 10)
                        .frame(maxWidth: .infinity, minHeight: 34, alignment: .leading)
                        .background(navigation.page == page ? Theme.raised : .clear, in: .rect(cornerRadius: 8))
                        .contentShape(.rect)
                }
                .buttonStyle(.plain)
                .accessibilityAddTraits(navigation.page == page ? .isSelected : [])
            }

            Spacer()
            RecorderStatusView()
        }
        .padding(14)
        .frame(maxHeight: .infinity)
        .background(Theme.surface)
    }
}

private extension Page {
    var title: String { self == .clips ? "My clips" : "Settings" }
    var symbol: String { self == .clips ? "film.stack" : "gearshape" }
}

private struct RecorderStatusView: View {
    @Environment(MacRecorder.self) private var recorder

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack(spacing: 8) {
                Circle().fill(color).frame(width: 9, height: 9)
                Text(recorder.state.title)
                    .font(.subheadline.bold())
                    .accessibilityIdentifier("recorder-state")
            }
            Text(detail).font(.caption).foregroundStyle(Theme.muted).fixedSize(horizontal: false, vertical: true)

            if recorder.state == .needsPermission {
                Button("Open System Settings") { Permission.openSettings() }
                Button("Restart Rawr") { Permission.relaunch() }
            } else if recorder.state.isActive {
                Button("Stop recording") { recorder.stop() }
            } else {
                Button("Start recording") { recorder.start() }
            }
        }
        .padding(12)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(Theme.raised, in: .rect(cornerRadius: 12))
    }

    private var color: Color {
        switch recorder.state {
        case .recording: Theme.success
        case .starting: Theme.warning
        case .stopped: Theme.muted
        case .needsPermission, .failed: Theme.danger
        }
    }

    private var detail: String {
        switch recorder.state {
        case .recording, .starting:
            "\(recorder.settings.hotkey.title) saves the last \(ClipLength.name(recorder.settings.clipSeconds))."
        case .stopped: "Nothing is being kept."
        case .needsPermission: "Allow Rawr in Privacy & Security › Screen & System Audio Recording, then restart it."
        case .failed(let reason): reason
        }
    }
}

private enum Permission {
    static func openSettings() {
        let page = "x-apple.systempreferences:com.apple.preference.security?Privacy_ScreenCapture"
        if let url = URL(string: page) { NSWorkspace.shared.open(url) }
    }

    /// macOS only applies the permission to a newly started app.
    @MainActor
    static func relaunch() {
        let configuration = NSWorkspace.OpenConfiguration()
        configuration.createsNewApplicationInstance = true
        NSWorkspace.shared.openApplication(at: Bundle.main.bundleURL, configuration: configuration) { _, error in
            guard error == nil else { return }
            Task { @MainActor in NSApp.terminate(nil) }
        }
    }
}
