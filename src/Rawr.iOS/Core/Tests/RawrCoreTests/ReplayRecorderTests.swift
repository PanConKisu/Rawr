import AVFoundation
import Testing
@testable import RawrCore

/// Records a fake screen with the real encoders, in real time, and looks at the clips that come out.
@Suite(.serialized)
struct ReplayRecorderTests {
    @Test func savesTheLastSecondsInSync() async throws {
        try await warmUp()
        let session = try Session(clipSeconds: 5)
        defer { session.end() }
        try await session.record(9)
        let clip = try await session.clip()

        #expect((5...6.2).contains(clip.duration))
        #expect(clip.size == CGSize(width: 590, height: 1278))
        #expect(clip.flashes.count >= 4)
        #expect(clip.beeps.count >= 4)
        #expect(clip.longestFreeze < 0.5)
        for beep in clip.beeps {
            let nearest = clip.flashes.map { abs($0 - beep) }.min() ?? .infinity
            #expect(nearest < 0.06, "The beep at \(beep) has no flash: \(clip.flashes)")
        }
    }

    @Test func dropsOldFootage() async throws {
        let session = try Session(clipSeconds: 2)
        defer { session.end() }
        try await session.record(14)

        let files = try FileManager.default.contentsOfDirectory(atPath: session.folder.buffer.path)
        // Two seconds plus the spare ones, for the picture and the sound.
        #expect(files.count <= 24, "\(files.sorted())")
        #expect(files.contains { $0.hasPrefix("video") })
        #expect(files.contains { $0.hasPrefix("gameAudio") })
    }

    @Test func savesTwoClipsThatOverlap() async throws {
        let session = try Session(clipSeconds: 3)
        defer { session.end() }
        try await session.record(5)
        async let first = session.clip()
        try await Task.sleep(for: .seconds(1))
        let second = try await session.clip()
        let earlier = try await first
        #expect(earlier.duration >= 3)
        #expect(second.duration >= 3)
    }

    @Test func keepsRecordingWhenTheGameGoesSilent() async throws {
        let session = try Session(clipSeconds: 8)
        defer { session.end() }
        // Switched halfway between two beeps, so none of them is cut.
        try await session.record(3.5)
        session.screen.set(audio: false)
        try await session.record(3)
        session.screen.set(audio: true)
        try await session.record(3)
        let clip = try await session.clip()

        #expect(clip.duration >= 8)
        #expect(!clip.beeps.isEmpty)
        for beep in clip.beeps {
            let nearest = clip.flashes.map { abs($0 - beep) }.min() ?? .infinity
            #expect(nearest < 0.06, "The beep at \(beep) has no flash: \(clip.flashes)")
        }
        #expect(clip.beeps.count < clip.flashes.count)
    }

    @Test func fillsInWhenTheScreenIsStill() async throws {
        let session = try Session(clipSeconds: 5)
        defer { session.end() }
        try await session.record(3)
        session.screen.set(video: false)
        try await session.record(4)
        let clip = try await session.clip()
        #expect(clip.duration >= 5)
    }

    @Test func turnsLandscapeGames() async throws {
        let session = try Session(clipSeconds: 2, orientation: 6)
        defer { session.end() }
        try await session.record(4)
        #expect(try await session.clip().size == CGSize(width: 1278, height: 590))
    }

    @Test func scalesTallScreensDown() async throws {
        let session = try Session(clipSeconds: 2, size: CGSize(width: 1206, height: 2622))
        defer { session.end() }
        try await session.record(4)
        let size = try await session.clip().size
        #expect(size == CGSize(width: 884, height: 1920))
    }

    @Test func neverMixesTwoSizes() async throws {
        let session = try Session(clipSeconds: 6, size: CGSize(width: 1206, height: 2622))
        defer { session.end() }
        try await session.record(4)
        try session.change(quality: .standard)
        try await session.record(4)
        let clip = try await session.clip()
        #expect(clip.size == CGSize(width: 588, height: 1280))
        #expect((3...5.5).contains(clip.duration))
    }

    @Test func saysWhenNothingWasRecorded() async throws {
        let session = try Session(clipSeconds: 5, startsScreen: false)
        defer { session.end() }
        await #expect(throws: ClipExporter.Failure.self) { try await session.clip() }
    }

    @Test func clearsTheBufferOnStop() async throws {
        let session = try Session(clipSeconds: 5)
        try await session.record(2)
        session.end()
        #expect(!FileManager.default.fileExists(atPath: session.folder.buffer.path))
        #expect(session.folder.readStatus()?.isLive() == false)
    }

    /// The first encoder that a virtual Mac starts can drop frames until it gets going.
    private func warmUp() async throws {
        let session = try Session(clipSeconds: 5)
        defer { session.end() }
        try await session.record(6)
        let clip = try await session.clip()
        print("The first recording froze for \(clip.longestFreeze) s")
    }
}

private final class Session: Sendable {
    let folder: RecorderFolder
    let recorder: ReplayRecorder
    let screen: SyntheticScreen
    private let clipSeconds: Int

    init(clipSeconds: Int, size: CGSize = CGSize(width: 590, height: 1278), orientation: UInt32 = 1,
         startsScreen: Bool = true) throws {
        self.clipSeconds = clipSeconds
        folder = RecorderFolder(root: FileManager.default.temporaryDirectory.appending(path: "rawr-\(UUID().uuidString)"))
        var settings = RecorderSettings()
        settings.clipSeconds = clipSeconds
        try folder.write(settings)
        recorder = ReplayRecorder(folder: folder) { Issue.record($0) }
        try recorder.start()
        screen = SyntheticScreen(recorder: recorder, size: size, orientation: orientation)
        if startsScreen { screen.start() }
    }

    func record(_ seconds: Double) async throws {
        try await Task.sleep(for: .seconds(seconds))
    }

    func change(quality: ClipQuality) throws {
        var settings = folder.readSettings()
        settings.quality = quality
        try folder.write(settings)
        recorder.reloadSettings()
    }

    func end() {
        screen.stop()
        recorder.stop()
    }

    func clip() async throws -> Clip {
        let request = ClipRequest(seconds: clipSeconds)
        try folder.submit(request)
        recorder.saveRequestedClips()

        var save: URL?
        for _ in 0..<60 where save == nil {
            try await Task.sleep(for: .milliseconds(100))
            save = folder.finishedSave(for: request)
        }
        let output = folder.root.appending(path: "\(request.id).mp4")
        try await ClipExporter.export(#require(save, "The recorder never answered"), to: output)
        #expect(folder.finishedSave(for: request) == nil)
        return try await Clip(output)
    }
}

private struct Clip {
    let duration: Double
    let size: CGSize
    /// Seconds where the picture turns white.
    let flashes: [Double]
    /// The longest time without a new frame.
    let longestFreeze: Double
    /// Seconds where the sound starts.
    let beeps: [Double]

    init(_ file: URL) async throws {
        let asset = AVURLAsset(url: file)
        duration = try await asset.load(.duration).seconds
        let video = try #require(try await asset.loadTracks(withMediaType: .video).first)
        let (natural, transform) = try await video.load(.naturalSize, .preferredTransform)
        let box = CGRect(origin: .zero, size: natural).applying(transform)
        #expect(box.origin == .zero)
        size = box.size
        let picture = try Self.flashes(asset, video)
        flashes = picture.starts
        longestFreeze = picture.longestFreeze
        beeps = try await asset.loadTracks(withMediaType: .audio).first.map { try Self.beeps(asset, $0) } ?? []
        #expect(try await asset.loadTracks(withMediaType: .audio).count <= 1)
    }

    private static func flashes(_ asset: AVAsset, _ track: AVAssetTrack) throws -> (starts: [Double], longestFreeze: Double) {
        var starts: [Double] = []
        var longestFreeze = 0.0
        var lastFrame = 0.0
        var wasBright = true
        try read(asset, track, [kCVPixelBufferPixelFormatTypeKey as String: kCVPixelFormatType_32BGRA]) { sample in
            guard let image = CMSampleBufferGetImageBuffer(sample) else { return }
            CVPixelBufferLockBaseAddress(image, .readOnly)
            defer { CVPixelBufferUnlockBaseAddress(image, .readOnly) }
            guard let base = CVPixelBufferGetBaseAddress(image) else { return }
            let row = base.advanced(by: CVPixelBufferGetBytesPerRow(image) * 40).assumingMemoryBound(to: UInt8.self)
            // Blue stays dark in the background and in the moving bar.
            let bright = row[40] > 220
            let time = CMSampleBufferGetPresentationTimeStamp(sample).seconds
            if bright, !wasBright { starts.append(time) }
            wasBright = bright
            longestFreeze = max(longestFreeze, time - lastFrame)
            lastFrame = time
        }
        return (starts, longestFreeze)
    }

    private static func beeps(_ asset: AVAsset, _ track: AVAssetTrack) throws -> [Double] {
        var starts: [Double] = []
        var lastLoud = 0.0
        let settings: [String: Any] = [
            AVFormatIDKey: kAudioFormatLinearPCM, AVSampleRateKey: 48_000, AVNumberOfChannelsKey: 1,
            AVLinearPCMBitDepthKey: 16, AVLinearPCMIsFloatKey: false, AVLinearPCMIsBigEndianKey: false,
            AVLinearPCMIsNonInterleaved: false
        ]
        try read(asset, track, settings) { sample in
            guard let block = CMSampleBufferGetDataBuffer(sample) else { return }
            var samples = [Int16](repeating: 0, count: CMBlockBufferGetDataLength(block) / 2)
            CMBlockBufferCopyDataBytes(block, atOffset: 0, dataLength: samples.count * 2, destination: &samples)
            let start = CMSampleBufferGetPresentationTimeStamp(sample).seconds
            for (index, value) in samples.enumerated() where abs(Int(value)) > 3_000 {
                let time = start + Double(index) / 48_000
                if time - lastLoud > 0.3 { starts.append(time) }
                lastLoud = time
            }
        }
        return starts
    }

    private static func read(_ asset: AVAsset, _ track: AVAssetTrack, _ settings: [String: Any],
                             _ body: (CMSampleBuffer) -> Void) throws {
        let reader = try AVAssetReader(asset: asset)
        let output = AVAssetReaderTrackOutput(track: track, outputSettings: settings)
        reader.add(output)
        #expect(reader.startReading())
        while let sample = output.copyNextSampleBuffer() { body(sample) }
        #expect(reader.status == .completed, "\(String(describing: reader.error))")
    }
}
