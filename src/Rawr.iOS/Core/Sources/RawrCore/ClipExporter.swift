import AVFoundation

/// Turns a clip handed over by the recorder into a normal MP4.
/// The picture is copied as it is, without encoding it again. Only the sound is mixed into one track.
public enum ClipExporter {
    public enum Failure: LocalizedError {
        case nothingRecorded
        case couldNotWrite

        public var errorDescription: String? {
            switch self {
            case .nothingRecorded: "There was nothing recorded yet."
            case .couldNotWrite: "The clip could not be written."
            }
        }
    }

    private static let timescale: CMTimeScale = 90_000

    /// Removes the handed-over folder once the clip is safely written.
    public static func export(_ save: URL, to output: URL, rotation: ClipRotation = .automatic) async throws {
        let manifest = try RecorderFolder.readManifest(in: save)
        guard let start = manifest.tracks[.video]?.first?.segments.first?.start, manifest.end > start else {
            try? FileManager.default.removeItem(at: save)
            throw Failure.nothingRecorded
        }

        let clip = CMTimeRange(start: .zero, duration: time(manifest.end - start))
        let composition = AVMutableComposition()
        for kind in TrackKind.allCases {
            try await add(manifest.tracks[kind] ?? [], kind, to: composition, from: save, clipStart: start, clip)
        }

        let unfinished = output.deletingLastPathComponent().appending(path: ".\(output.lastPathComponent)")
        try? FileManager.default.removeItem(at: unfinished)
        do {
            try await write(composition, to: unfinished, turn: Turn(rotation, orientation: manifest.orientation))
            try FileManager.default.moveItem(at: unfinished, to: output)
        } catch {
            try? FileManager.default.removeItem(at: unfinished)
            throw error
        }
        try? FileManager.default.removeItem(at: save)
    }

    // MARK: - Reading

    private static func add(_ runs: [BufferedRun], _ kind: TrackKind, to composition: AVMutableComposition,
                            from folder: URL, clipStart: Double, _ clip: CMTimeRange) async throws {
        let mediaType: AVMediaType = kind == .video ? .video : .audio
        guard !runs.isEmpty, let target = composition.addMutableTrack(
            withMediaType: mediaType, preferredTrackID: kCMPersistentTrackID_Invalid) else { return }

        var written = CMTime.zero
        for run in runs {
            guard let first = run.segments.first else { continue }
            let file = folder.appending(path: "\(kind.rawValue)-\(run.id).mp4")
            try FragmentedMP4.join(run, in: folder, to: file)

            let asset = AVURLAsset(url: file, options: [AVURLAssetPreferPreciseDurationAndTimingKey: true])
            guard let source = try await asset.loadTracks(withMediaType: mediaType).first else { continue }
            let available = try await source.load(.timeRange)

            // Sound rarely starts on the same instant as the picture, so the part before the clip is skipped.
            let position = time(first.start - clipStart)
            let destination = CMTimeRange(start: position, duration: available.duration)
                .intersection(CMTimeRange(start: written, end: clip.end))
            guard destination.duration > .zero else { continue }

            let sourceStart = available.start + (destination.start - position)
            try target.insertTimeRange(
                CMTimeRange(start: sourceStart, duration: destination.duration), of: source, at: destination.start)
            written = destination.end
        }

        if written == .zero { composition.removeTrack(target) }
    }

    private static func time(_ seconds: Double) -> CMTime {
        CMTime(seconds: seconds, preferredTimescale: timescale)
    }

    // MARK: - Writing

    private static func write(_ composition: AVComposition, to file: URL, turn: Turn) async throws {
        guard let picture = try await composition.loadTracks(withMediaType: .video).first,
              let format = try await picture.load(.formatDescriptions).first else { throw Failure.nothingRecorded }
        let size = try await picture.load(.naturalSize)
        let sounds = try await composition.loadTracks(withMediaType: .audio)

        let reader = try AVAssetReader(asset: composition)
        let writer = try AVAssetWriter(outputURL: file, fileType: .mp4)
        writer.shouldOptimizeForNetworkUse = true

        let pictureOutput = AVAssetReaderTrackOutput(track: picture, outputSettings: nil)
        let pictureInput = AVAssetWriterInput(mediaType: .video, outputSettings: nil, sourceFormatHint: format)
        pictureInput.transform = turn.transform(for: size)
        var copies = [Copy(pictureOutput, pictureInput)]

        if !sounds.isEmpty {
            let mix = AVAssetReaderAudioMixOutput(audioTracks: sounds, audioSettings: [
                AVFormatIDKey: kAudioFormatLinearPCM,
                AVSampleRateKey: AudioSettings.sampleRate,
                AVNumberOfChannelsKey: 2,
                AVLinearPCMBitDepthKey: 16,
                AVLinearPCMIsFloatKey: false,
                AVLinearPCMIsBigEndianKey: false,
                AVLinearPCMIsNonInterleaved: false
            ])
            let soundInput = AVAssetWriterInput(mediaType: .audio, outputSettings: [
                AVFormatIDKey: kAudioFormatMPEG4AAC,
                AVSampleRateKey: AudioSettings.sampleRate,
                AVNumberOfChannelsKey: 2,
                AVEncoderBitRateKey: 160_000
            ])
            copies.append(Copy(mix, soundInput))
        }

        for copy in copies {
            copy.output.alwaysCopiesSampleData = false
            guard reader.canAdd(copy.output), writer.canAdd(copy.input) else { throw Failure.couldNotWrite }
            reader.add(copy.output)
            writer.add(copy.input)
        }
        guard reader.startReading() else { throw reader.error ?? Failure.couldNotWrite }
        guard writer.startWriting() else { throw writer.error ?? Failure.couldNotWrite }
        writer.startSession(atSourceTime: .zero)

        await withTaskGroup(of: Void.self) { group in
            for copy in copies { group.addTask { await copy.run() } }
        }

        guard reader.status == .completed else {
            writer.cancelWriting()
            throw reader.error ?? writer.error ?? Failure.couldNotWrite
        }
        await writer.finishWriting()
        guard writer.status == .completed else { throw writer.error ?? Failure.couldNotWrite }
    }

    /// Moves samples from one reader output to one writer input. Only touched by its own queue once it runs.
    private final class Copy: @unchecked Sendable {
        let output: AVAssetReaderOutput
        let input: AVAssetWriterInput
        private let queue = DispatchQueue(label: "net.gamesgg.rawr.export")
        private var finished = false

        init(_ output: AVAssetReaderOutput, _ input: AVAssetWriterInput) {
            self.output = output
            self.input = input
        }

        func run() async {
            await withCheckedContinuation { continuation in
                input.requestMediaDataWhenReady(on: queue) { [self] in
                    while !finished, input.isReadyForMoreMediaData {
                        if let sample = output.copyNextSampleBuffer(), input.append(sample) { continue }
                        finished = true
                        input.markAsFinished()
                        continuation.resume()
                    }
                }
            }
        }
    }
}

/// The quarter turns needed to show the clip upright.
enum Turn {
    case none
    case clockwise
    case half
    case counterclockwise

    init(_ rotation: ClipRotation, orientation: UInt32) {
        switch rotation {
        case .none: self = .none
        case .clockwise: self = .clockwise
        case .counterclockwise: self = .counterclockwise
        case .automatic:
            // EXIF values: how the stored picture has to be turned to look right.
            switch orientation {
            case 3: self = .half
            case 6: self = .clockwise
            case 8: self = .counterclockwise
            default: self = .none
            }
        }
    }

    func transform(for size: CGSize) -> CGAffineTransform {
        switch self {
        case .none: .identity
        case .clockwise: CGAffineTransform(a: 0, b: 1, c: -1, d: 0, tx: size.height, ty: 0)
        case .half: CGAffineTransform(a: -1, b: 0, c: 0, d: -1, tx: size.width, ty: size.height)
        case .counterclockwise: CGAffineTransform(a: 0, b: -1, c: 1, d: 0, tx: 0, ty: size.width)
        }
    }
}
