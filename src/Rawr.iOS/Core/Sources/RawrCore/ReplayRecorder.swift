import AVFoundation
import os

/// Keeps the last seconds of the screen on disk and copies them out when a clip is requested.
/// It does not know where the samples come from, so the capture API can change without touching this.
///
/// Every property is only used on `queue`.
public final class ReplayRecorder: @unchecked Sendable {
    private struct Track {
        var writer: SegmentWriter?
        var buffer = RollingBuffer()
        var runCount = 0
        /// Earlier runs have a picture of another size, which can't be in the same clip.
        var firstRun = 0
        var lastTime = -Double.infinity
        var lastEnd = -Double.infinity
        var failures = 0
        var retryAt = -Double.infinity
    }

    private struct PendingClip {
        var request: ClipRequest
        var end: Double
        var deadline: Double
    }

    /// How long a clip waits for the encoders to catch up with the moment it was requested.
    private static let clipPatience = 3.0
    /// Kept on top of the clip length, so a waiting clip never loses its first seconds.
    private static let spareSeconds = 6.0
    private static let audioGap = 0.25
    private static let stillFrameInterval = 0.5
    private static let maximumFailures = 6

    private let folder: RecorderFolder
    private let queue = DispatchQueue(label: "net.gamesgg.rawr.recorder", qos: .userInitiated)
    private let log = Logger(subsystem: "net.gamesgg.rawr", category: "Recorder")
    private let onFailure: @Sendable (Error) -> Void

    private var settings = RecorderSettings()
    private var tracks: [TrackKind: Track] = [:]
    private var orientations = OrientationTimeline()
    private var pending: [PendingClip] = []
    private var state = RecorderStatus.State.stopped
    private var startedAt = Date()
    private var timer: DispatchSourceTimer?
    private var lastStatus = -Double.infinity

    /// The latest frame, repeated while the screen is still: iOS only sends frames when something changes.
    private var lastFrame: CMSampleBuffer?
    private var lastFrameArrival = 0.0

    /// - Parameter onFailure: called when recording can't continue.
    public init(folder: RecorderFolder, onFailure: @escaping @Sendable (Error) -> Void) {
        self.folder = folder
        self.onFailure = onFailure
    }

    public func start() throws {
        try queue.sync {
            try folder.prepareForRecording()
            settings = folder.readSettings()
            tracks = [:]
            orientations = OrientationTimeline()
            pending = []
            startedAt = Date()
            state = .recording

            let timer = DispatchSource.makeTimerSource(queue: queue)
            timer.schedule(deadline: .now() + 0.25, repeating: 0.25)
            timer.setEventHandler { [weak self] in self?.tick() }
            timer.resume()
            self.timer = timer
            publishStatus()
        }
    }

    /// Returns once the sample has been handed to the encoder, so samples never pile up in memory.
    /// - Parameter orientation: EXIF orientation of the screen, for video.
    public func append(_ sample: CMSampleBuffer, to kind: TrackKind, orientation: UInt32? = nil) {
        queue.sync {
            guard state == .recording, CMSampleBufferDataIsReady(sample) else { return }
            if kind == .video {
                guard CMSampleBufferGetImageBuffer(sample) != nil else { return }
                lastFrame = sample
                lastFrameArrival = Self.uptime
                if let orientation {
                    orientations.record(orientation, at: CMSampleBufferGetPresentationTimeStamp(sample).seconds)
                }
            }
            encode(sample, kind)
        }
    }

    public func pause() {
        queue.sync {
            guard state == .recording else { return }
            finishWriters()
            lastFrame = nil
            state = .paused
            publishStatus()
        }
    }

    public func resume() {
        queue.sync {
            guard state == .paused else { return }
            state = .recording
            publishStatus()
        }
    }

    public func stop() {
        queue.sync {
            guard state != .stopped else { return }
            pending.forEach(deliver)
            pending = []
            finishWriters()
            timer?.cancel()
            timer = nil
            lastFrame = nil
            state = .stopped
            publishStatus()
            tracks = [:]
            folder.clearBuffer()
        }
    }

    public func reloadSettings() {
        queue.async { [self] in
            let quality = settings.quality
            settings = folder.readSettings()
            // The new quality needs a new encoder. The next frame starts it.
            guard settings.quality != quality else { return }
            finishWriter(.video)
            let nextRun = tracks[.video]?.runCount ?? 0
            tracks[.video]?.firstRun = nextRun
        }
    }

    public func saveRequestedClips() {
        queue.async { [self] in
            guard state != .stopped else { return }
            for request in folder.takeRequests() {
                pending.append(PendingClip(request: request, end: recorderTime, deadline: Self.uptime + Self.clipPatience))
            }
            deliverReadyClips()
        }
    }

    // MARK: - Encoding

    private func encode(_ sample: CMSampleBuffer, _ kind: TrackKind) {
        let time = CMSampleBufferGetPresentationTimeStamp(sample)
        guard time.isNumeric, let format = CMSampleBufferGetFormatDescription(sample) else { return }

        var track = tracks[kind] ?? Track()
        guard time.seconds > track.lastTime, time.seconds >= track.retryAt else { return }

        if let writer = track.writer {
            // Audio stops while nothing plays. A new encoder keeps what comes next in sync with the picture.
            let gap = kind != .video && time.seconds - track.lastEnd > Self.audioGap
            if gap || !writer.format.isCompatible(with: format) {
                writer.finish()
                track.writer = nil
                if kind == .video { track.firstRun = track.runCount }
            }
        }

        do {
            if track.writer == nil {
                track.writer = try makeWriter(kind, format, at: time, run: track.runCount)
                track.runCount += 1
            }
            try track.writer?.append(sample)
            track.lastTime = time.seconds
            let duration = CMSampleBufferGetDuration(sample)
            track.lastEnd = time.seconds + (duration.isNumeric ? duration.seconds : 0)
        } catch {
            log.error("\(kind.rawValue, privacy: .public) encoder failed: \(error, privacy: .public)")
            track.writer = nil
            track.failures += 1
            track.retryAt = time.seconds + 0.5
            if kind == .video, track.failures >= Self.maximumFailures {
                track.failures = 0
                fail(error)
            }
        }
        tracks[kind] = track
    }

    private func makeWriter(_ kind: TrackKind, _ format: CMFormatDescription, at time: CMTime, run: Int) throws -> SegmentWriter {
        let encoding = kind == .video ? settings.quality.videoSettings(for: format) : AudioSettings.aac(for: format)
        return try SegmentWriter(id: run, format: format, settings: encoding, startTime: time) { [weak self] data, type in
            self?.queue.async { self?.store(data, type, kind, run: run, runStart: time.seconds) }
        }
    }

    private func finishWriter(_ kind: TrackKind) {
        tracks[kind]?.writer?.finish()
        tracks[kind]?.writer = nil
    }

    private func finishWriters() {
        TrackKind.allCases.forEach(finishWriter)
    }

    private func store(_ data: Data, _ type: AVAssetSegmentType, _ kind: TrackKind, run: Int, runStart: Double) {
        guard state != .stopped, var track = tracks[kind] else { return }
        defer { tracks[kind] = track }

        do {
            if type == .initialization {
                guard let timescale = FragmentedMP4.timescale(of: data), timescale > 0 else {
                    throw RecorderError.unsupportedFormat
                }
                let file = "\(kind.rawValue)-\(run)-init.mp4"
                try data.write(to: folder.buffer.appending(path: file))
                track.buffer.begin(BufferedRun(
                    id: run, initialization: file, timescale: timescale,
                    sampleDuration: FragmentedMP4.defaultSampleDuration(of: data), start: runStart))
                return
            }

            // A finished encoder can deliver its last piece after the next one has started.
            guard let current = track.buffer.runs.first(where: { $0.id == run }),
                  let timing = FragmentedMP4.timing(of: data, defaultSampleDuration: current.sampleDuration) else { return }

            let file = "\(kind.rawValue)-\(run)-\(timing.decodeTime).m4s"
            try data.write(to: folder.buffer.appending(path: file))
            track.buffer.append(file: file, decodeTime: timing.decodeTime, duration: timing.duration, toRun: run)
            track.failures = 0
        } catch {
            log.error("Could not store \(kind.rawValue, privacy: .public): \(error, privacy: .public)")
            fail(error)
            return
        }

        if kind == .video { queue.async { [weak self] in self?.pruneAndDeliver() } }
    }

    private func pruneAndDeliver() {
        deliverReadyClips()
        guard let end = tracks[.video]?.buffer.end else { return }
        let oldest = end - Double(settings.clipSeconds) - Self.spareSeconds
        orientations.prune(before: oldest)
        for kind in tracks.keys {
            for file in tracks[kind]?.buffer.prune(before: oldest) ?? [] {
                try? FileManager.default.removeItem(at: folder.buffer.appending(path: file))
            }
        }
    }

    /// Off the queue, because the answer to a failure is usually `stop()`.
    private func fail(_ error: Error) {
        DispatchQueue.global().async { [onFailure] in onFailure(error) }
    }

    // MARK: - Clips

    private func deliverReadyClips() {
        let now = Self.uptime
        let ready = pending.filter { clip in clip.deadline <= now || isCovered(until: clip.end) }
        pending.removeAll { clip in ready.contains { $0.request.id == clip.request.id } }
        ready.forEach(deliver)
    }

    private func isCovered(until end: Double) -> Bool {
        guard tracks[.video] != nil else { return false }
        return tracks.values.allSatisfy { track in
            track.writer == nil || (track.buffer.end ?? -.infinity) >= end
        }
    }

    private func deliver(_ clip: PendingClip) {
        let start = clip.end - Double(clip.request.seconds)
        var selected: [TrackKind: [BufferedRun]] = [:]
        for (kind, track) in tracks {
            let runs = track.buffer.select(from: start, to: clip.end).filter { $0.id >= track.firstRun }
            if !runs.isEmpty { selected[kind] = runs }
        }
        do {
            try folder.hand(over: ClipManifest(
                request: clip.request, end: clip.end,
                orientation: orientations.dominant(from: start, to: clip.end), tracks: selected))
        } catch {
            log.error("Could not hand over a clip: \(error, privacy: .public)")
        }
    }

    // MARK: - Housekeeping

    private static var uptime: Double { ProcessInfo.processInfo.systemUptime }

    /// The current moment on the clock the samples use.
    private var recorderTime: Double {
        guard let last = tracks[.video]?.lastTime, last.isFinite else { return 0 }
        return state == .paused ? last : last + max(0, Self.uptime - lastFrameArrival)
    }

    private func tick() {
        repeatStillFrame()
        closeQuietAudio()
        deliverReadyClips()
        if Self.uptime - lastStatus >= 1 { publishStatus() }
    }

    private func repeatStillFrame() {
        guard state == .recording, let lastFrame, Self.uptime - lastFrameArrival >= Self.stillFrameInterval else { return }
        var timing = CMSampleTimingInfo(
            duration: .invalid,
            presentationTimeStamp: CMTime(seconds: recorderTime, preferredTimescale: 1_000_000_000),
            decodeTimeStamp: .invalid)
        var copy: CMSampleBuffer?
        CMSampleBufferCreateCopyWithNewTiming(
            allocator: nil, sampleBuffer: lastFrame, sampleTimingEntryCount: 1, sampleTimingArray: &timing,
            sampleBufferOut: &copy)
        guard let copy else { return }
        let arrival = Self.uptime
        encode(copy, .video)
        lastFrameArrival = arrival
    }

    /// Without this the last second of sound before a silence would stay inside the encoder.
    private func closeQuietAudio() {
        let now = recorderTime
        for kind in [TrackKind.gameAudio, .microphone] {
            guard let track = tracks[kind], track.writer != nil, now - track.lastEnd > 1 else { continue }
            finishWriter(kind)
        }
    }

    private func publishStatus() {
        lastStatus = Self.uptime
        let buffer = tracks[.video]?.buffer
        let seconds = (buffer?.end ?? 0) - (buffer?.start ?? 0)
        do {
            try folder.write(RecorderStatus(state: state, startedAt: startedAt, updatedAt: Date(), bufferedSeconds: seconds))
        } catch {
            log.error("Could not write the status: \(error, privacy: .public)")
        }
        RecorderSignal.statusChanged.post()
    }
}
