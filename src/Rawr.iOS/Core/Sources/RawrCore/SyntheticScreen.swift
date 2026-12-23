#if DEBUG
import AVFoundation

/// A fake phone screen for tests and the simulator, which has no screen recording.
/// Once a second the picture flashes white and the sound beeps, so a clip can be checked for sync.
public final class SyntheticScreen: @unchecked Sendable {
    public static let flashSeconds = 0.15
    static let framesPerSecond = 30
    static let sampleRate = 44_100.0
    private static let audioFrames = 1024

    private let size: CGSize
    private let recorder: ReplayRecorder
    private let orientation: UInt32
    private let queue = DispatchQueue(label: "net.gamesgg.rawr.synthetic")
    private var timer: DispatchSourceTimer?
    private var origin = 0.0
    private var frame = 0
    private var audioFrame = 0

    /// Turned off to act like a game that stops playing sound, or a screen that stops moving.
    private var sendsAudio = true
    private var sendsVideo = true

    public init(recorder: ReplayRecorder, size: CGSize = CGSize(width: 590, height: 1278), orientation: UInt32 = 1) {
        self.recorder = recorder
        self.size = size
        self.orientation = orientation
    }

    public func start() {
        queue.sync {
            origin = ProcessInfo.processInfo.systemUptime
            let timer = DispatchSource.makeTimerSource(queue: queue)
            timer.schedule(deadline: .now(), repeating: 1.0 / Double(Self.framesPerSecond), leeway: .milliseconds(1))
            timer.setEventHandler { [weak self] in self?.send() }
            timer.resume()
            self.timer = timer
        }
    }

    public func stop() {
        queue.sync {
            timer?.cancel()
            timer = nil
        }
    }

    public func set(audio: Bool? = nil, video: Bool? = nil) {
        queue.sync {
            sendsAudio = audio ?? sendsAudio
            sendsVideo = video ?? sendsVideo
        }
    }

    private func send() {
        let elapsed = ProcessInfo.processInfo.systemUptime - origin
        while Double(frame) / Double(Self.framesPerSecond) <= elapsed {
            let time = origin + Double(frame) / Double(Self.framesPerSecond)
            if sendsVideo, let sample = picture(at: time) {
                recorder.append(sample, to: .video, orientation: orientation)
            }
            frame += 1
        }
        while Double(audioFrame) / Self.sampleRate <= elapsed {
            let time = origin + Double(audioFrame) / Self.sampleRate
            if sendsAudio, let sample = sound(at: time) { recorder.append(sample, to: .gameAudio) }
            audioFrame += Self.audioFrames
        }
    }

    private func isFlash(_ time: Double) -> Bool {
        (time - origin).truncatingRemainder(dividingBy: 1) < Self.flashSeconds
    }

    private func picture(at time: Double) -> CMSampleBuffer? {
        var buffer: CVPixelBuffer?
        CVPixelBufferCreate(nil, Int(size.width), Int(size.height), kCVPixelFormatType_32BGRA,
                            [kCVPixelBufferIOSurfacePropertiesKey: [String: Any]()] as CFDictionary, &buffer)
        guard let buffer else { return nil }

        CVPixelBufferLockBaseAddress(buffer, [])
        if let context = CGContext(
            data: CVPixelBufferGetBaseAddress(buffer), width: Int(size.width), height: Int(size.height),
            bitsPerComponent: 8, bytesPerRow: CVPixelBufferGetBytesPerRow(buffer), space: CGColorSpaceCreateDeviceRGB(),
            bitmapInfo: CGImageAlphaInfo.premultipliedFirst.rawValue | CGBitmapInfo.byteOrder32Little.rawValue) {
            let bright = isFlash(time)
            context.setFillColor(CGColor(red: bright ? 1 : 0.08, green: bright ? 1 : 0.09, blue: bright ? 1 : 0.12, alpha: 1))
            context.fill(CGRect(origin: .zero, size: size))
            context.setFillColor(CGColor(red: 1, green: 0.49, blue: 0.71, alpha: 1))
            let progress = (time - origin).truncatingRemainder(dividingBy: 3) / 3
            context.fill(CGRect(x: 0, y: progress * size.height, width: size.width, height: 24))
        }
        CVPixelBufferUnlockBaseAddress(buffer, [])

        var format: CMVideoFormatDescription?
        CMVideoFormatDescriptionCreateForImageBuffer(allocator: nil, imageBuffer: buffer, formatDescriptionOut: &format)
        guard let format else { return nil }
        var timing = CMSampleTimingInfo(
            duration: .invalid, presentationTimeStamp: CMTime(seconds: time, preferredTimescale: 1_000_000_000),
            decodeTimeStamp: .invalid)
        var sample: CMSampleBuffer?
        CMSampleBufferCreateReadyWithImageBuffer(
            allocator: nil, imageBuffer: buffer, formatDescription: format, sampleTiming: &timing, sampleBufferOut: &sample)
        return sample
    }

    private func sound(at time: Double) -> CMSampleBuffer? {
        // Big-endian stereo, because that is what iOS delivers for app audio.
        var layout = AudioStreamBasicDescription(
            mSampleRate: Self.sampleRate, mFormatID: kAudioFormatLinearPCM,
            mFormatFlags: kAudioFormatFlagIsSignedInteger | kAudioFormatFlagIsPacked | kAudioFormatFlagIsBigEndian,
            mBytesPerPacket: 4, mFramesPerPacket: 1, mBytesPerFrame: 4, mChannelsPerFrame: 2, mBitsPerChannel: 16,
            mReserved: 0)
        var format: CMAudioFormatDescription?
        CMAudioFormatDescriptionCreate(
            allocator: nil, asbd: &layout, layoutSize: 0, layout: nil, magicCookieSize: 0, magicCookie: nil,
            extensions: nil, formatDescriptionOut: &format)

        var samples = [Int16](repeating: 0, count: Self.audioFrames * 2)
        for index in 0..<Self.audioFrames {
            let moment = time + Double(index) / Self.sampleRate
            guard isFlash(moment) else { continue }
            let value = Int16(sin((moment - origin) * 880 * 2 * .pi) * 12_000).bigEndian
            samples[index * 2] = value
            samples[index * 2 + 1] = value
        }

        let length = samples.count * MemoryLayout<Int16>.size
        var block: CMBlockBuffer?
        CMBlockBufferCreateWithMemoryBlock(
            allocator: nil, memoryBlock: nil, blockLength: length, blockAllocator: nil, customBlockSource: nil,
            offsetToData: 0, dataLength: length, flags: kCMBlockBufferAssureMemoryNowFlag, blockBufferOut: &block)
        guard let format, let block else { return nil }
        CMBlockBufferReplaceDataBytes(with: samples, blockBuffer: block, offsetIntoDestination: 0, dataLength: length)

        var sample: CMSampleBuffer?
        CMAudioSampleBufferCreateReadyWithPacketDescriptions(
            allocator: nil, dataBuffer: block, formatDescription: format, sampleCount: Self.audioFrames,
            presentationTimeStamp: CMTime(seconds: time, preferredTimescale: 1_000_000_000),
            packetDescriptions: nil, sampleBufferOut: &sample)
        return sample
    }
}
#endif
