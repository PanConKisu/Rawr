import AVFoundation
import UniformTypeIdentifiers

/// Encodes one track and hands it back in one-second pieces, without keeping a file open.
/// Every track gets its own writer, so a silent game can never hold up the picture.
final class SegmentWriter: NSObject, AVAssetWriterDelegate, @unchecked Sendable {
    typealias Output = (Data, AVAssetSegmentType) -> Void

    static let segmentSeconds = 1.0

    let id: Int
    let format: CMFormatDescription
    let startTime: CMTime

    private let writer: AVAssetWriter
    private let input: AVAssetWriterInput
    private let output: Output

    init(id: Int, format: CMFormatDescription, settings: [String: Any], startTime: CMTime,
         output: @escaping Output) throws {
        self.id = id
        self.format = format
        self.startTime = startTime
        self.output = output

        writer = AVAssetWriter(contentType: .mpeg4Movie)
        writer.outputFileTypeProfile = .mpeg4AppleHLS
        writer.preferredOutputSegmentInterval = CMTime(seconds: SegmentWriter.segmentSeconds, preferredTimescale: 600)
        writer.initialSegmentStartTime = startTime
        input = AVAssetWriterInput(
            mediaType: format.mediaType == .video ? .video : .audio, outputSettings: settings, sourceFormatHint: format)
        input.expectsMediaDataInRealTime = true
        super.init()

        writer.delegate = self
        guard writer.canAdd(input) else { throw RecorderError.unsupportedFormat }
        writer.add(input)
        guard writer.startWriting() else { throw writer.error ?? RecorderError.unsupportedFormat }
        writer.startSession(atSourceTime: startTime)
    }

    /// Drops the sample when the encoder is behind. Waiting would stall the capture instead.
    func append(_ sample: CMSampleBuffer) throws {
        if writer.status == .writing, !input.isReadyForMoreMediaData { return }
        guard writer.status == .writing, input.append(sample) else {
            throw writer.error ?? RecorderError.encoderStopped
        }
    }

    /// The last piece arrives through `output` before the writer goes away.
    func finish() {
        guard writer.status == .writing else { return }
        input.markAsFinished()
        writer.finishWriting { withExtendedLifetime(self) {} }
    }

    func assetWriter(_ writer: AVAssetWriter, didOutputSegmentData segmentData: Data,
                     segmentType: AVAssetSegmentType, segmentReport: AVAssetSegmentReport?) {
        output(segmentData, segmentType)
    }
}

public enum RecorderError: LocalizedError {
    case missingAppGroup
    case unsupportedFormat
    case encoderStopped
    case stoppedFromApp

    public var errorDescription: String? {
        switch self {
        case .missingAppGroup:
            "Rawr was installed without its App Group, so the recorder can't reach the app. Reinstall Rawr."
        case .unsupportedFormat: "This iPhone's screen could not be encoded."
        case .encoderStopped: "The video encoder stopped."
        case .stoppedFromApp: "You stopped recording from Rawr."
        }
    }
}

extension ClipQuality {
    func videoSettings(for format: CMFormatDescription) -> [String: Any] {
        let source = CMVideoFormatDescriptionGetDimensions(format)
        let longest = Double(max(source.width, source.height))
        let scale = min(1, Double(longestSide) / longest)
        // H.264 needs even sizes.
        let even = { (side: Int32) in max(2, Int((Double(side) * scale / 2).rounded()) * 2) }

        return [
            AVVideoCodecKey: AVVideoCodecType.h264,
            AVVideoWidthKey: even(source.width),
            AVVideoHeightKey: even(source.height),
            AVVideoCompressionPropertiesKey: [
                AVVideoAverageBitRateKey: bitsPerSecond,
                AVVideoExpectedSourceFrameRateKey: 60,
                AVVideoMaxKeyFrameIntervalDurationKey: SegmentWriter.segmentSeconds,
                AVVideoAllowFrameReorderingKey: false,
                AVVideoProfileLevelKey: AVVideoProfileLevelH264HighAutoLevel
            ] as [String: Any]
        ]
    }
}

enum AudioSettings {
    static let sampleRate = 48_000.0

    static func aac(for format: CMFormatDescription) -> [String: Any] {
        let source = CMAudioFormatDescriptionGetStreamBasicDescription(format)?.pointee
        let channels = min(2, max(1, Int(source?.mChannelsPerFrame ?? 2)))
        return [
            AVFormatIDKey: kAudioFormatMPEG4AAC,
            AVSampleRateKey: sampleRate,
            AVNumberOfChannelsKey: channels,
            AVEncoderBitRateKey: 64_000 * channels
        ]
    }
}

extension CMFormatDescription {
    /// Whether the encoder can keep going. Color tags may change between frames without a new encoder.
    func isCompatible(with other: CMFormatDescription) -> Bool {
        guard mediaType == other.mediaType, mediaSubType == other.mediaSubType else { return false }
        if mediaType == .video {
            let (mine, theirs) = (CMVideoFormatDescriptionGetDimensions(self), CMVideoFormatDescriptionGetDimensions(other))
            return mine.width == theirs.width && mine.height == theirs.height
        }
        guard let mine = CMAudioFormatDescriptionGetStreamBasicDescription(self)?.pointee,
              let theirs = CMAudioFormatDescriptionGetStreamBasicDescription(other)?.pointee else { return false }
        return mine.mSampleRate == theirs.mSampleRate && mine.mChannelsPerFrame == theirs.mChannelsPerFrame
            && mine.mFormatFlags == theirs.mFormatFlags && mine.mBitsPerChannel == theirs.mBitsPerChannel
    }
}
