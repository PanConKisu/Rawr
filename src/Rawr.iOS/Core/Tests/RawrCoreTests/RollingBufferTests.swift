import Foundation
import Testing
@testable import RawrCore

struct RollingBufferTests {
    private func makeBuffer(runs: [(id: Int, start: Double, segments: Int)]) -> RollingBuffer {
        var buffer = RollingBuffer()
        for run in runs {
            buffer.begin(BufferedRun(id: run.id, initialization: "init-\(run.id)", timescale: 600, start: run.start))
            for index in 0..<run.segments {
                buffer.append(file: "\(run.id)-\(index)", decodeTime: UInt64(9_000 + index * 600), duration: 600, toRun: run.id)
            }
        }
        return buffer
    }

    @Test func placesSegmentsOnTheRecorderClock() {
        let buffer = makeBuffer(runs: [(0, 100, 3)])
        #expect(buffer.start == 100)
        #expect(buffer.end == 103)
        #expect(buffer.runs[0].segments.map(\.start) == [100, 101, 102])
    }

    @Test func pruneDropsOnlyWhatEnded() {
        var buffer = makeBuffer(runs: [(0, 100, 5)])
        #expect(buffer.prune(before: 102.5) == ["0-0", "0-1"])
        #expect(buffer.start == 102)
        #expect(buffer.prune(before: 102.5).isEmpty)
    }

    @Test func pruneKeepsTheClockAfterDroppingTheFirstSegments() {
        var buffer = makeBuffer(runs: [(0, 100, 5)])
        _ = buffer.prune(before: 105)
        buffer.append(file: "late", decodeTime: 9_000 + 5 * 600, duration: 600, toRun: 0)
        #expect(buffer.start == 105)
    }

    @Test func pruneRemovesFinishedRunsButNotTheNewest() {
        var buffer = makeBuffer(runs: [(0, 100, 2), (1, 110, 1)])
        #expect(Set(buffer.prune(before: 200)) == ["0-0", "0-1", "init-0", "1-0"])
        #expect(buffer.runs.map(\.id) == [1])
    }

    @Test func selectsWholeSegmentsAcrossRuns() {
        let buffer = makeBuffer(runs: [(0, 100, 4), (1, 104, 4)])
        let runs = buffer.select(from: 102.5, to: 105.5)
        #expect(runs.map(\.id) == [0, 1])
        #expect(runs.flatMap { $0.segments.map(\.file) } == ["0-2", "0-3", "1-0", "1-1"])
        #expect(buffer.select(from: 200, to: 230).isEmpty)
    }

    @Test func orientationIsTheOneHeldLongest() {
        var timeline = OrientationTimeline()
        timeline.record(1, at: 0)
        timeline.record(6, at: 10)
        timeline.record(6, at: 12)
        timeline.record(1, at: 38)
        #expect(timeline.dominant(from: 10, to: 40) == 6)
        #expect(timeline.dominant(from: 0, to: 12) == 1)
        timeline.prune(before: 20)
        #expect(timeline.dominant(from: 20, to: 40) == 6)
        #expect(OrientationTimeline().dominant(from: 0, to: 30) == 1)
    }

    @Test func statusGoesStaleWhenTheRecorderDies() {
        let now = Date()
        var status = RecorderStatus(state: .recording, startedAt: now, updatedAt: now, bufferedSeconds: 0)
        #expect(status.isLive(at: now + 2))
        #expect(!status.isLive(at: now + 10))
        status.state = .stopped
        #expect(!status.isLive(at: now))
    }

    @Test func sizesTheVideoForEveryScreen() {
        #expect(ClipQuality.high.size(fitting: CGSize(width: 3024, height: 1964)) == CGSize(width: 1920, height: 1246))
        #expect(ClipQuality.ultra.size(fitting: CGSize(width: 3440, height: 1440)) == CGSize(width: 2560, height: 1072))
        // Never enlarged, but always even.
        #expect(ClipQuality.ultra.size(fitting: CGSize(width: 1366, height: 767)) == CGSize(width: 1366, height: 768))
    }

    @Test func settingsSurviveMissingKeys() throws {
        let settings = try JSONDecoder().decode(RecorderSettings.self, from: Data(#"{"clipSeconds":60}"#.utf8))
        #expect(settings.clipSeconds == 60)
        #expect(settings.quality == .high)
        #expect(settings.savesToPhotos)
    }
}
