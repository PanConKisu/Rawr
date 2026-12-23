import AVFoundation
import RawrCore
import ScreenCaptureKit

/// Feeds the recorder with the Mac's screen, its sound and the microphone.
final class ScreenCapture: NSObject, SCStreamOutput, SCStreamDelegate, @unchecked Sendable {
    struct Options {
        var display: CGDirectDisplayID
        var quality: ClipQuality
        var framesPerSecond: Int
        var microphone: Bool
    }

    struct NoScreen: LocalizedError {
        var errorDescription: String? { "There is no screen to record." }
    }

    private let recorder: ReplayRecorder
    private let onStop: @Sendable (Error) -> Void
    private let queue = DispatchQueue(label: "net.gamesgg.rawr.capture", qos: .userInteractive)
    private var stream: SCStream?

    /// - Parameter onStop: called when macOS ends the capture, not after `stop()`.
    init(recorder: ReplayRecorder, onStop: @escaping @Sendable (Error) -> Void) {
        self.recorder = recorder
        self.onStop = onStop
    }

    func start(_ options: Options) async throws {
        let content = try await SCShareableContent.excludingDesktopWindows(false, onScreenWindowsOnly: false)
        guard let display = content.displays.first(where: { $0.displayID == options.display }) ?? content.displays.first
        else { throw NoScreen() }

        // Keeps Rawr's own notices out of the clips.
        let rawr = content.applications.filter { $0.processID == ProcessInfo.processInfo.processIdentifier }
        let filter = SCContentFilter(display: display, excludingApplications: rawr, exceptingWindows: [])
        let scale = CGFloat(filter.pointPixelScale)
        let size = options.quality.size(
            fitting: CGSize(width: filter.contentRect.width * scale, height: filter.contentRect.height * scale))

        let configuration = SCStreamConfiguration()
        configuration.width = Int(size.width)
        configuration.height = Int(size.height)
        configuration.minimumFrameInterval = CMTime(value: 1, timescale: CMTimeScale(options.framesPerSecond))
        configuration.pixelFormat = kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange
        configuration.colorSpaceName = CGColorSpace.sRGB
        // The recorder holds on to the latest frame, so the default of three could run out.
        configuration.queueDepth = 6
        configuration.capturesAudio = true
        configuration.excludesCurrentProcessAudio = true
        configuration.sampleRate = 48_000
        configuration.channelCount = 2
        configuration.captureMicrophone = options.microphone

        let stream = SCStream(filter: filter, configuration: configuration, delegate: self)
        try stream.addStreamOutput(self, type: .screen, sampleHandlerQueue: queue)
        try stream.addStreamOutput(self, type: .audio, sampleHandlerQueue: queue)
        if options.microphone { try stream.addStreamOutput(self, type: .microphone, sampleHandlerQueue: queue) }
        try await stream.startCapture()
        self.stream = stream
    }

    func stop() async {
        // Fails when macOS already ended the capture, which is fine here.
        try? await stream?.stopCapture()
        stream = nil
    }

    func stream(_ stream: SCStream, didOutputSampleBuffer sample: CMSampleBuffer, of type: SCStreamOutputType) {
        switch type {
        case .screen:
            if Self.isNewFrame(sample) { recorder.append(sample, to: .video) }
        case .audio:
            recorder.append(sample, to: .gameAudio)
        case .microphone:
            recorder.append(sample, to: .microphone)
        @unknown default:
            break
        }
    }

    func stream(_ stream: SCStream, didStopWithError error: Error) {
        onStop(error)
    }

    /// macOS also reports when nothing changed on the screen, without a picture.
    private static func isNewFrame(_ sample: CMSampleBuffer) -> Bool {
        let attachments = CMSampleBufferGetSampleAttachmentsArray(sample, createIfNecessary: false)
            as? [[SCStreamFrameInfo: Any]]
        guard let status = attachments?.first?[.status] as? Int else { return false }
        return status == SCFrameStatus.complete.rawValue
    }
}
