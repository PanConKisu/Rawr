import AppKit
import AVFoundation
import Observation
import os
import RawrCore
import ScreenCaptureKit

/// Runs the capture and the recorder, and saves the clips.
@MainActor
@Observable
final class MacRecorder {
    enum State: Equatable {
        case stopped
        case starting
        case recording
        case needsPermission
        case failed(String)

        var title: String {
            switch self {
            case .stopped: "Not recording"
            case .starting: "Starting…"
            case .recording: "Recording"
            case .needsPermission: "Rawr can't see the screen"
            case .failed: "Recording failed"
            }
        }

        var isActive: Bool { self == .starting || self == .recording }
    }

    private struct Screen: Equatable {
        var id: CGDirectDisplayID
        var size: CGSize
    }

    private static let maximumFailures = 5

    private(set) var state = State.stopped
    /// Another app already uses the hotkey.
    private(set) var hotkeyIsTaken = false

    var settings: MacSettings {
        didSet {
            guard settings != oldValue else { return }
            settings.store()
            if settings.hotkey != oldValue.hotkey { registerHotkey() }
            if settings.needsNewCapture(comparedTo: oldValue) {
                restart()
            } else if settings.clipSeconds != oldValue.clipSeconds, let recorder {
                try? writeRecorderSettings()
                recorder.reloadSettings()
            }
        }
    }

    @ObservationIgnored var onClipSaved: @MainActor () -> Void = {}

    @ObservationIgnored private let folder: RecorderFolder
    @ObservationIgnored private let notices = NoticePanel()
    @ObservationIgnored private let log = Logger(subsystem: "net.gamesgg.rawr", category: "Mac")
    @ObservationIgnored private var recorder: ReplayRecorder?
    @ObservationIgnored private var capture: ScreenCapture?
    @ObservationIgnored private var screen: Screen?
    /// Stays on when recording fails, so waking the Mac up tries again.
    @ObservationIgnored private var wantsRecording = false
    @ObservationIgnored private var failures = 0
    @ObservationIgnored private var recordingSince: Date?
    @ObservationIgnored private var work: Task<Void, Never>?

    init() {
        settings = MacSettings.load()
        folder = RecorderFolder(root: AppFolders.recorder)
    }

    func launch() {
        HotkeyCenter.shared.action = { [weak self] in self?.saveClip() }
        registerHotkey()
        watchScreens()
        // Clips that were cut off when Rawr last closed.
        let unfinished = folder.finishedSaves()
        Task {
            for save in unfinished { _ = try? await ClipStore.shared.export(save, source: nil) }
            if !unfinished.isEmpty { onClipSaved() }
        }
        start()
    }

    func start() {
        wantsRecording = true
        failures = 0
        enqueue { await self.begin() }
    }

    func stop() {
        wantsRecording = false
        enqueue {
            await self.end()
            self.state = .stopped
        }
    }

    // MARK: - Clips

    func saveClip() {
        guard state == .recording, let recorder else {
            show(Notice(symbol: "star.slash", title: "Rawr isn't recording", detail: "Start it from the menu bar."))
            return
        }
        let front = NSWorkspace.shared.frontmostApplication
        let source = front == NSRunningApplication.current ? "Desktop" : front?.localizedName
        let request = ClipRequest(seconds: settings.clipSeconds)
        play("Pop")
        Task {
            do {
                try folder.submit(request)
                recorder.saveRequestedClips()
                _ = try await ClipStore.shared.export(finishedSave(for: request), source: source)
                onClipSaved()
                play("Glass")
                show(Notice(symbol: "star.fill", title: "Got that in 4K!",
                            detail: "(Well... in reality... in \(settings.quality.resolution))"))
            } catch {
                log.error("Could not save a clip: \(error, privacy: .public)")
                show(Notice(symbol: "exclamationmark.triangle.fill", title: "The clip wasn't saved",
                            detail: error.localizedDescription))
            }
        }
    }

    private func finishedSave(for request: ClipRequest) async throws -> URL {
        for _ in 0..<60 {
            if let save = folder.finishedSave(for: request) { return save }
            try await Task.sleep(for: .milliseconds(100))
        }
        folder.withdraw(request)
        throw NoAnswer()
    }

    private struct NoAnswer: LocalizedError {
        var errorDescription: String? { "The recorder didn't answer." }
    }

    // MARK: - Recording

    /// Starting and stopping take a moment, so they wait for each other.
    private func enqueue(_ operation: @escaping @MainActor () async -> Void) {
        let previous = work
        work = Task {
            await previous?.value
            await operation()
        }
    }

    private func restart() {
        guard wantsRecording else { return }
        enqueue {
            await self.end()
            await self.begin()
        }
    }

    private func begin() async {
        guard wantsRecording, recorder == nil else { return }
        guard isAllowedToRecord() else {
            state = .needsPermission
            return
        }
        state = .starting
        let screen = screenToRecord()
        let microphone = await canRecordMicrophone()
        do {
            try writeRecorderSettings()
            let recorder = ReplayRecorder(folder: folder) { [weak self] error in
                Task { @MainActor in self?.interrupted(by: error) }
            }
            self.recorder = recorder
            try recorder.start()
            #if DEBUG
            if DebugOptions.usesFakeScreen {
                startFakeScreen(recorder)
                state = .recording
                return
            }
            #endif
            let capture = ScreenCapture(recorder: recorder) { [weak self] error in
                Task { @MainActor in self?.interrupted(by: error) }
            }
            self.capture = capture
            try await capture.start(.init(
                display: screen.id, quality: settings.quality, framesPerSecond: settings.framesPerSecond,
                microphone: microphone))
            self.screen = screen
            recordingSince = Date()
            state = .recording
            show(Notice(symbol: "star.fill", title: "Recording!",
                        detail: "\(settings.hotkey.title) saves the last \(ClipLength.name(settings.clipSeconds))."))
        } catch {
            log.error("Could not start recording: \(error, privacy: .public)")
            await end()
            retry(after: error)
        }
    }

    private func end() async {
        let capture = self.capture
        let recorder = self.recorder
        self.capture = nil
        self.recorder = nil
        await capture?.stop()
        recorder?.stop()
        #if DEBUG
        fakeScreen?.stop()
        fakeScreen = nil
        #endif
    }

    private func interrupted(by error: Error) {
        guard recorder != nil else { return }
        // The user ended it from the screen recording icon in the menu bar.
        if (error as? SCStreamError)?.code == .userStopped {
            stop()
            return
        }
        log.error("Recording was interrupted: \(error, privacy: .public)")
        enqueue {
            await self.end()
            self.retry(after: error)
        }
    }

    private func retry(after error: Error) {
        guard wantsRecording else { return }
        if let recordingSince, Date().timeIntervalSince(recordingSince) > 30 { failures = 0 }
        recordingSince = nil
        failures += 1
        guard failures < Self.maximumFailures else {
            state = .failed(error.localizedDescription)
            return
        }
        state = .starting
        Task {
            try? await Task.sleep(for: .seconds(2))
            enqueue { await self.begin() }
        }
    }

    private func writeRecorderSettings() throws {
        var shared = RecorderSettings()
        shared.clipSeconds = settings.clipSeconds
        shared.quality = settings.quality
        try folder.write(shared)
    }

    private func isAllowedToRecord() -> Bool {
        #if DEBUG
        if DebugOptions.usesFakeScreen { return true }
        #endif
        // Asks only the first time. After that it can only be changed in System Settings.
        return CGPreflightScreenCaptureAccess() || CGRequestScreenCaptureAccess()
    }

    /// A Mac without a microphone still records everything else.
    private func canRecordMicrophone() async -> Bool {
        #if DEBUG
        if DebugOptions.usesFakeScreen { return false }
        #endif
        guard settings.microphone, AVCaptureDevice.default(for: .audio) != nil else { return false }
        return await AVCaptureDevice.requestAccess(for: .audio)
    }

    // MARK: - Screens

    private func screenToRecord() -> Screen {
        let connected = NSScreen.screens.compactMap(\.displayID)
        let id = settings.display.flatMap { connected.contains($0) ? $0 : nil } ?? CGMainDisplayID()
        return Screen(id: id, size: CGDisplayBounds(id).size)
    }

    private func watchScreens() {
        Task { [weak self] in
            for await _ in NSWorkspace.shared.notificationCenter.notifications(named: NSWorkspace.screensDidWakeNotification) {
                self?.failures = 0
                self?.restart()
            }
        }
        Task { [weak self] in
            for await _ in NotificationCenter.default.notifications(named: NSApplication.didChangeScreenParametersNotification) {
                self?.screensChanged()
            }
        }
    }

    private func screensChanged() {
        guard state == .recording, let screen, screen != screenToRecord() else { return }
        restart()
    }

    // MARK: - Feedback

    private func registerHotkey() {
        hotkeyIsTaken = !HotkeyCenter.shared.register(settings.hotkey)
    }

    private func play(_ sound: NSSound.Name) {
        if settings.playsSounds { NSSound(named: sound)?.play() }
    }

    private func show(_ notice: Notice) {
        if settings.showsNotices { notices.show(notice) }
    }

    #if DEBUG
    @ObservationIgnored private var fakeScreen: SyntheticScreen?

    private func startFakeScreen(_ recorder: ReplayRecorder) {
        let screen = SyntheticScreen(recorder: recorder, size: CGSize(width: 1280, height: 720))
        screen.start()
        fakeScreen = screen
    }
    #endif
}

extension NSScreen {
    var displayID: CGDirectDisplayID? {
        deviceDescription[NSDeviceDescriptionKey("NSScreenNumber")] as? CGDirectDisplayID
    }
}
