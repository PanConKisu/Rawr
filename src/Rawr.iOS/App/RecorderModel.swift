import Observation
import RawrCore
import UIKit

@MainActor
@Observable
final class RecorderModel {
    private(set) var status: RecorderStatus?
    private(set) var isLive = false
    /// Missing when the app was signed without its App Group. Nothing can be recorded then.
    let isInstalledCorrectly = RecorderFolder.shared != nil

    var settings: RecorderSettings {
        didSet {
            guard settings != oldValue else { return }
            try? RecorderFolder.shared?.write(settings)
            RecorderSignal.settingsChanged.post()
            let seconds = settings.clipSeconds
            Task { await RecordingActivity.update { $0.clipSeconds = seconds } }
        }
    }

    @ObservationIgnored private var statusObserver: SignalObserver?
    @ObservationIgnored private var startWatch: Task<Void, Never>?
    @ObservationIgnored private var liveCheck: Task<Void, Never>?

    init() {
        settings = RecorderFolder.shared?.readSettings() ?? RecorderSettings()
        statusObserver = SignalObserver(.statusChanged) { [weak self] in
            Task { @MainActor in self?.readStatus() }
        }
        #if DEBUG
        if ProcessInfo.processInfo.arguments.contains("--debug-recording") { startSyntheticRecording() }
        #endif
    }

    func appBecameActive() async {
        readStatus()
        if isLive {
            RecordingActivity.begin(clipSeconds: settings.clipSeconds, startedAt: status?.startedAt)
        } else if startWatch == nil {
            // Only the app can remove the island, so a recording that ended while it was closed is cleaned up here.
            await RecordingActivity.end()
        }
    }

    /// Called when the user opens the system's recording sheet.
    func startRequested() {
        // The island can only be added while Rawr is on screen, so it can't wait until the recording really starts.
        RecordingActivity.begin(clipSeconds: settings.clipSeconds)

        startWatch?.cancel()
        startWatch = Task {
            let application = UIApplication.shared
            let background = application.beginBackgroundTask(withName: "Waiting for the recording")
            defer { application.endBackgroundTask(background) }

            for _ in 0..<40 {
                try? await Task.sleep(for: .milliseconds(500))
                if Task.isCancelled { return }
                readStatus()
                if isLive { break }
            }
            startWatch = nil
            if isLive {
                let start = status?.startedAt
                await RecordingActivity.update { $0.startedAt = start }
            } else {
                await RecordingActivity.end()
            }
        }
    }

    func stop() {
        RecorderSignal.stop.post()
        #if DEBUG
        syntheticScreen?.stop()
        syntheticRecorder?.stop()
        #endif
    }

    private func readStatus() {
        let wasLive = isLive
        status = RecorderFolder.shared?.readStatus()
        isLive = status?.isLive() ?? false

        if wasLive, !isLive {
            Task { await RecordingActivity.end() }
        }
        liveCheck?.cancel()
        guard isLive else { return }
        // The recorder reports every second. Silence means that iOS closed it.
        liveCheck = Task {
            try? await Task.sleep(for: .seconds(6))
            if !Task.isCancelled { readStatus() }
        }
    }

    #if DEBUG
    /// The simulator can't record its screen, so this drives everything else with a fake one.
    @ObservationIgnored private var syntheticRecorder: ReplayRecorder?
    @ObservationIgnored private var syntheticScreen: SyntheticScreen?
    @ObservationIgnored private var syntheticObservers: [SignalObserver] = []

    private func startSyntheticRecording() {
        guard let folder = RecorderFolder.shared else { return }
        let recorder = ReplayRecorder(folder: folder) { print("Recorder failed: \($0)") }
        do {
            try recorder.start()
        } catch {
            print("Recorder did not start: \(error)")
            return
        }
        let screen = SyntheticScreen(recorder: recorder)
        screen.start()
        syntheticObservers = [
            SignalObserver(.saveClip) { recorder.saveRequestedClips() },
            SignalObserver(.settingsChanged) { recorder.reloadSettings() }
        ]
        syntheticRecorder = recorder
        syntheticScreen = screen
        // Keeps the fake recording running while the test is on the Home Screen.
        UIApplication.shared.beginBackgroundTask(withName: "Synthetic recording")
    }
    #endif
}
