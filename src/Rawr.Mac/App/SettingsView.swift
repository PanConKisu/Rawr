import RawrCore
import ServiceManagement
import SwiftUI

struct SettingsView: View {
    @Environment(MacRecorder.self) private var recorder

    var body: some View {
        @Bindable var recorder = recorder

        Form {
            Section("Clips") {
                Picker("Clip length", selection: $recorder.settings.clipSeconds) {
                    ForEach(MacSettings.clipLengths, id: \.self) { Text(ClipLength.name($0)).tag($0) }
                }
                LabeledContent("Hotkey") {
                    HotkeyField(hotkey: $recorder.settings.hotkey)
                }
                if recorder.hotkeyIsTaken {
                    Text("Another app already uses \(recorder.settings.hotkey.title). Choose a different one.")
                        .font(.caption)
                        .foregroundStyle(Theme.warning)
                }
                LabeledContent("Folder") {
                    Button("Show in Finder") { showFolder() }
                }
            }

            Section {
                ScreenPicker(display: $recorder.settings.display)
                Picker("Quality", selection: $recorder.settings.quality) {
                    ForEach(ClipQuality.allCases, id: \.self) { Text($0.resolution).tag($0) }
                }
                Picker("Frames per second", selection: $recorder.settings.framesPerSecond) {
                    ForEach([30, 60], id: \.self) { Text("\($0)").tag($0) }
                }
                Toggle("Record the microphone", isOn: $recorder.settings.microphone)
            } header: {
                Text("Recording")
            } footer: {
                Text("Changing these starts the recording again, so what came before can't be clipped anymore.")
                    .font(.caption)
                    .foregroundStyle(Theme.muted)
                    .frame(maxWidth: .infinity, alignment: .leading)
            }

            Section("Rawr") {
                Toggle("Play sounds", isOn: $recorder.settings.playsSounds)
                Toggle("Show notices on the screen", isOn: $recorder.settings.showsNotices)
                LoginToggle()
            }
        }
        .formStyle(.grouped)
        .scrollContentBackground(.hidden)
    }

    private func showFolder() {
        try? FileManager.default.createDirectory(at: AppFolders.clips, withIntermediateDirectories: true)
        NSWorkspace.shared.open(AppFolders.clips)
    }
}

private struct ScreenPicker: View {
    @Binding var display: CGDirectDisplayID?

    var body: some View {
        Picker("Screen", selection: $display) {
            Text("Main screen").tag(CGDirectDisplayID?.none)
            ForEach(NSScreen.screens, id: \.self) { screen in
                if let id = screen.displayID { Text(screen.localizedName).tag(Optional(id)) }
            }
        }
    }
}

private struct LoginToggle: View {
    @State private var isOn = SMAppService.mainApp.status == .enabled
    @State private var problem: String?

    var body: some View {
        Toggle("Open Rawr when the Mac starts", isOn: Binding { isOn } set: { change(to: $0) })
        if let problem {
            Text(problem).font(.caption).foregroundStyle(Theme.warning)
        }
    }

    private func change(to wanted: Bool) {
        do {
            if wanted { try SMAppService.mainApp.register() } else { try SMAppService.mainApp.unregister() }
            problem = nil
        } catch {
            problem = error.localizedDescription
        }
        isOn = SMAppService.mainApp.status == .enabled
    }
}

/// Click it and press the new combination. Escape keeps the old one.
private struct HotkeyField: View {
    @Binding var hotkey: Hotkey
    @State private var monitor: Any?

    var body: some View {
        Button(monitor == nil ? hotkey.title : "Press the keys…") { monitor == nil ? listen() : finish() }
            .accessibilityLabel("Hotkey, \(hotkey.title)")
            .onDisappear { if monitor != nil { finish() } }
    }

    private func listen() {
        HotkeyCenter.shared.unregister()
        monitor = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { event in
            if event.keyCode == 53 {
                finish()
            } else if let new = Hotkey(event) {
                finish(choosing: new)
            }
            return nil
        }
    }

    private func finish(choosing new: Hotkey? = nil) {
        if let monitor { NSEvent.removeMonitor(monitor) }
        monitor = nil
        if let new, new != hotkey {
            // Registers itself when the setting changes.
            hotkey = new
        } else {
            _ = HotkeyCenter.shared.register(hotkey)
        }
    }
}
