import ActivityKit
import Foundation

/// What the Dynamic Island and the Lock Screen show.
struct RecordingAttributes: ActivityAttributes {
    enum Phase: String, Codable {
        case ready
        case saving
        case saved
        case failed
        case notRecording
    }

    struct ContentState: Codable, Hashable {
        var phase = Phase.ready
        var clipSeconds: Int
        var savedClips = 0
        /// Unknown until the recording really starts.
        var startedAt: Date?
    }
}

enum RecordingActivity {
    static var isShowing: Bool { !running.isEmpty }

    private static var running: [Activity<RecordingAttributes>] {
        Activity<RecordingAttributes>.activities.filter { $0.activityState == .active || $0.activityState == .stale }
    }

    static func begin(clipSeconds: Int, startedAt: Date? = nil) {
        guard !isShowing, ActivityAuthorizationInfo().areActivitiesEnabled else { return }
        let state = RecordingAttributes.ContentState(clipSeconds: clipSeconds, startedAt: startedAt)
        _ = try? Activity.request(attributes: RecordingAttributes(), content: ActivityContent(state: state, staleDate: nil))
    }

    static func update(_ change: (inout RecordingAttributes.ContentState) -> Void) async {
        for activity in running {
            var state = activity.content.state
            change(&state)
            guard state != activity.content.state else { continue }
            await activity.update(ActivityContent(state: state, staleDate: nil))
        }
    }

    static func end() async {
        for activity in running { await activity.end(nil, dismissalPolicy: .immediate) }
    }
}
