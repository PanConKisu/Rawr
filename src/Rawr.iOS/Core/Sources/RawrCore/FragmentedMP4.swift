import Foundation

/// The little MP4 parsing needed to cut a clip out of a long stream of fragments:
/// read when a segment starts, and shift that time so the clip starts at zero.
public enum FragmentedMP4 {
    public struct Timing: Equatable, Sendable {
        public var decodeTime: UInt64
        public var duration: UInt64
    }

    struct Box {
        let type: String
        let start: Int
        let body: Int
        let end: Int

        var content: Range<Int> { body..<end }
    }

    /// Ticks per second of the only track in an initialization segment.
    public static func timescale(of initialization: Data) -> UInt32? {
        guard let header = find(["moov", "trak", "mdia", "mdhd"], in: initialization).first else { return nil }
        let offset = initialization.byte(at: header.body) == 1 ? 20 : 12
        guard header.body + offset + 4 <= header.end else { return nil }
        return initialization.uint32(at: header.body + offset)
    }

    /// Duration of a sample when the segment itself does not say.
    public static func defaultSampleDuration(of initialization: Data) -> UInt32 {
        guard let defaults = find(["moov", "mvex", "trex"], in: initialization).first,
              defaults.body + 16 <= defaults.end else { return 0 }
        return initialization.uint32(at: defaults.body + 12)
    }

    public static func timing(of segment: Data, defaultSampleDuration fallback: UInt32) -> Timing? {
        var first: UInt64?
        var total: UInt64 = 0

        for fragment in find(["moof", "traf"], in: segment) {
            let children = boxes(in: segment, fragment.content)
            if first == nil, let time = children.first(where: { $0.type == "tfdt" }) {
                first = decodeTime(in: segment, time)
            }

            var sampleDuration = fallback
            if let header = children.first(where: { $0.type == "tfhd" }) {
                sampleDuration = trackDefaultDuration(in: segment, header) ?? fallback
            }
            for run in children where run.type == "trun" {
                total += duration(in: segment, run, defaultDuration: sampleDuration)
            }
        }

        return first.map { Timing(decodeTime: $0, duration: total) }
    }

    /// Moves every fragment in the segment back in time.
    static func shift(_ segment: inout Data, back ticks: UInt64) {
        for time in find(["moof", "traf", "tfdt"], in: segment) {
            let value = decodeTime(in: segment, time)
            let shifted = value > ticks ? value - ticks : 0
            if segment.byte(at: time.body) == 1 {
                segment.write(shifted, at: time.body + 4)
            } else {
                segment.write(UInt32(truncatingIfNeeded: shifted), at: time.body + 4)
            }
        }
    }

    /// Joins consecutive segments of a run into one playable file that starts at zero.
    static func join(_ run: BufferedRun, in folder: URL, to output: URL) throws {
        guard let first = run.segments.first else { throw CocoaError(.fileReadCorruptFile) }

        try Data(contentsOf: folder.appending(path: run.initialization)).write(to: output)
        let file = try FileHandle(forWritingTo: output)
        defer { try? file.close() }
        try file.seekToEnd()

        for segment in run.segments {
            var data = try Data(contentsOf: folder.appending(path: segment.file))
            shift(&data, back: first.decodeTime)
            // Index boxes describe the original stream, so only the media itself is kept.
            for box in boxes(in: data, 0..<data.count) where box.type == "moof" || box.type == "mdat" {
                try file.write(contentsOf: data.subdata(in: data.startIndex + box.start..<data.startIndex + box.end))
            }
        }
    }

    static func boxes(in data: Data, _ range: Range<Int>) -> [Box] {
        var result: [Box] = []
        var offset = range.lowerBound

        while offset + 8 <= range.upperBound {
            var size = UInt64(data.uint32(at: offset))
            var header = 8
            if size == 1 {
                guard offset + 16 <= range.upperBound else { break }
                size = data.uint64(at: offset + 8)
                header = 16
            } else if size == 0 {
                size = UInt64(range.upperBound - offset)
            }
            guard size >= UInt64(header), size <= UInt64(range.upperBound - offset) else { break }

            let end = offset + Int(size)
            result.append(Box(type: data.fourCharacters(at: offset + 4), start: offset, body: offset + header, end: end))
            offset = end
        }
        return result
    }

    static func find(_ path: [String], in data: Data) -> [Box] {
        var ranges = [0..<data.count]
        var found: [Box] = []
        for type in path {
            found = ranges.flatMap { boxes(in: data, $0) }.filter { $0.type == type }
            ranges = found.map(\.content)
        }
        return found
    }

    private static func decodeTime(in data: Data, _ box: Box) -> UInt64 {
        data.byte(at: box.body) == 1
            ? data.uint64(at: box.body + 4)
            : UInt64(data.uint32(at: box.body + 4))
    }

    private static func trackDefaultDuration(in data: Data, _ box: Box) -> UInt32? {
        let flags = data.uint32(at: box.body) & 0xFFFFFF
        guard flags & 0x8 != 0 else { return nil }
        var offset = box.body + 8
        if flags & 0x1 != 0 { offset += 8 }
        if flags & 0x2 != 0 { offset += 4 }
        return offset + 4 <= box.end ? data.uint32(at: offset) : nil
    }

    private static func duration(in data: Data, _ box: Box, defaultDuration: UInt32) -> UInt64 {
        let flags = data.uint32(at: box.body) & 0xFFFFFF
        let count = Int(data.uint32(at: box.body + 4))
        guard flags & 0x100 != 0 else { return UInt64(count) * UInt64(defaultDuration) }

        var offset = box.body + 8
        if flags & 0x1 != 0 { offset += 4 }
        if flags & 0x4 != 0 { offset += 4 }
        let stride = 4 * [0x100, 0x200, 0x400, 0x800].filter { flags & $0 != 0 }.count

        var total: UInt64 = 0
        for index in 0..<count {
            let position = offset + index * stride
            guard position + 4 <= box.end else { break }
            total += UInt64(data.uint32(at: position))
        }
        return total
    }
}

private extension Data {
    func byte(at offset: Int) -> UInt8 { self[startIndex + offset] }

    func uint32(at offset: Int) -> UInt32 {
        (0..<4).reduce(0) { $0 << 8 | UInt32(byte(at: offset + $1)) }
    }

    func uint64(at offset: Int) -> UInt64 {
        UInt64(uint32(at: offset)) << 32 | UInt64(uint32(at: offset + 4))
    }

    func fourCharacters(at offset: Int) -> String {
        String(decoding: self[startIndex + offset..<startIndex + offset + 4], as: UTF8.self)
    }

    mutating func write<Value: FixedWidthInteger>(_ value: Value, at offset: Int) {
        Swift.withUnsafeBytes(of: value.bigEndian) { bytes in
            for (index, byte) in bytes.enumerated() { self[startIndex + offset + index] = byte }
        }
    }
}
