import os
import RawrCore
import ReplayKit

/// Receives the whole screen from iOS while the user plays. It runs in its own process, limited to 50 MB of memory.
final class SampleHandler: RPBroadcastSampleHandler, @unchecked Sendable {
    private var recorder: ReplayRecorder?
    private var observers: [SignalObserver] = []
    private let hasFailed = OSAllocatedUnfairLock(initialState: false)

    override func broadcastStarted(withSetupInfo setupInfo: [String: NSObject]?) {
        guard let folder = RecorderFolder.shared else { return fail(RecorderError.missingAppGroup) }

        let recorder = ReplayRecorder(folder: folder) { [weak self] in self?.fail($0) }
        do {
            try recorder.start()
        } catch {
            return fail(error)
        }
        self.recorder = recorder
        observers = [
            SignalObserver(.saveClip) { recorder.saveRequestedClips() },
            SignalObserver(.settingsChanged) { recorder.reloadSettings() },
            SignalObserver(.stop) { [weak self] in self?.fail(RecorderError.stoppedFromApp) }
        ]
    }

    override func broadcastPaused() {
        recorder?.pause()
    }

    override func broadcastResumed() {
        recorder?.resume()
    }

    override func broadcastFinished() {
        observers = []
        recorder?.stop()
    }

    override func processSampleBuffer(_ sampleBuffer: CMSampleBuffer, with sampleBufferType: RPSampleBufferType) {
        switch sampleBufferType {
        case .video:
            let orientation = CMGetAttachment(
                sampleBuffer, key: RPVideoSampleOrientationKey as CFString, attachmentModeOut: nil) as? NSNumber
            recorder?.append(sampleBuffer, to: .video, orientation: orientation?.uint32Value)
        case .audioApp:
            recorder?.append(sampleBuffer, to: .gameAudio)
        case .audioMic:
            recorder?.append(sampleBuffer, to: .microphone)
        @unknown default:
            break
        }
    }

    /// iOS shows the error to the user. It is also the only way an extension can end its own recording.
    private func fail(_ error: Error) {
        // The user can press Stop at the moment the encoder fails, and a recording can only be ended once.
        let isFirst = hasFailed.withLock { failed in
            defer { failed = true }
            return !failed
        }
        guard isFirst else { return }

        recorder?.stop()
        let description = error.localizedDescription
        finishBroadcastWithError(NSError(
            domain: "net.gamesgg.rawr", code: 1, userInfo: [NSLocalizedDescriptionKey: description]))
    }
}
