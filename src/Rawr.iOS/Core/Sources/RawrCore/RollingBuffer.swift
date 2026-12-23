import Foundation

public struct BufferedSegment: Codable, Equatable, Sendable {
    public var file: String
    /// Recorder time in seconds.
    public var start: Double
    public var duration: Double
    /// Decode time written inside the segment, in the run's timescale.
    public var decodeTime: UInt64

    public var end: Double { start + duration }

    public init(file: String, start: Double, duration: Double, decodeTime: UInt64) {
        self.file = file
        self.start = start
        self.duration = duration
        self.decodeTime = decodeTime
    }
}

/// Segments that came out of the same encoder and share one initialization file.
public struct BufferedRun: Codable, Equatable, Sendable {
    public var id: Int
    public var initialization: String
    public var timescale: UInt32
    /// Duration of a sample, in ticks, for segments that do not say.
    public var sampleDuration: UInt32
    /// Recorder time in seconds of the first sample.
    public var start: Double
    public var segments: [BufferedSegment] = []
    private var firstDecodeTime: UInt64?

    public init(id: Int, initialization: String, timescale: UInt32, sampleDuration: UInt32 = 0, start: Double) {
        self.id = id
        self.initialization = initialization
        self.timescale = timescale
        self.sampleDuration = sampleDuration
        self.start = start
    }

    /// Places a segment on the recorder's clock, counting from the first one of the run.
    public mutating func append(file: String, decodeTime: UInt64, duration: UInt64) {
        let origin = firstDecodeTime ?? decodeTime
        firstDecodeTime = origin
        segments.append(BufferedSegment(
            file: file, start: start + (Double(decodeTime) - Double(origin)) / Double(timescale),
            duration: Double(duration) / Double(timescale), decodeTime: decodeTime))
    }
}

/// Keeps track of the most recent segments of one track and which files are too old to keep.
public struct RollingBuffer: Sendable {
    public private(set) var runs: [BufferedRun] = []

    public init() {}

    public var start: Double? { runs.lazy.compactMap(\.segments.first).first?.start }
    public var end: Double? { runs.lazy.compactMap(\.segments.last?.end).max() }

    public mutating func begin(_ run: BufferedRun) {
        runs.append(run)
    }

    public mutating func append(file: String, decodeTime: UInt64, duration: UInt64, toRun id: Int) {
        guard let index = runs.firstIndex(where: { $0.id == id }) else { return }
        runs[index].append(file: file, decodeTime: decodeTime, duration: duration)
    }

    /// Forgets everything that ended before `time` and returns the files to delete.
    /// The newest run stays even when empty, because its encoder may still be writing.
    public mutating func prune(before time: Double) -> [String] {
        var files: [String] = []
        for index in runs.indices {
            let old = runs[index].segments.prefix { $0.end <= time }
            files += old.map(\.file)
            runs[index].segments.removeFirst(old.count)
        }

        let newest = runs.last?.id
        runs.removeAll { run in
            guard run.segments.isEmpty, run.id != newest else { return false }
            files.append(run.initialization)
            return true
        }
        return files
    }

    /// Whole segments that overlap the given time range.
    public func select(from start: Double, to end: Double) -> [BufferedRun] {
        runs.compactMap { run in
            var selected = run
            selected.segments = run.segments.filter { $0.end > start && $0.start < end }
            return selected.segments.isEmpty ? nil : selected
        }
    }
}

/// Remembers when the phone was turned, to rotate each clip the way it was mostly held.
public struct OrientationTimeline: Sendable {
    private var changes: [(time: Double, orientation: UInt32)] = []

    public init() {}

    public mutating func record(_ orientation: UInt32, at time: Double) {
        guard changes.last?.orientation != orientation else { return }
        changes.append((time, orientation))
    }

    public mutating func prune(before time: Double) {
        guard let current = changes.lastIndex(where: { $0.time <= time }) else { return }
        changes.removeFirst(current)
    }

    public func dominant(from start: Double, to end: Double) -> UInt32 {
        var seconds: [UInt32: Double] = [:]
        for (index, change) in changes.enumerated() {
            let next = index + 1 < changes.count ? changes[index + 1].time : .infinity
            let overlap = min(next, end) - max(change.time, start)
            if overlap > 0 { seconds[change.orientation, default: 0] += overlap }
        }
        return seconds.max { $0.value < $1.value }?.key ?? changes.last?.orientation ?? 1
    }
}
