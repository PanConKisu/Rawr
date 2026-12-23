import ActivityKit
import AppIntents
import SwiftUI
import WidgetKit

struct RecordingLiveActivity: Widget {
    var body: some WidgetConfiguration {
        ActivityConfiguration(for: RecordingAttributes.self) { context in
            VStack(spacing: 12) {
                HStack {
                    Summary(state: context.state)
                    Spacer()
                    Elapsed(state: context.state)
                }
                ClipButton(state: context.state)
            }
            .padding(16)
            .activityBackgroundTint(Theme.background)
            .activitySystemActionForegroundColor(Theme.text)
        } dynamicIsland: { context in
            DynamicIsland {
                DynamicIslandExpandedRegion(.leading) {
                    Summary(state: context.state).padding(.leading, 4)
                }
                DynamicIslandExpandedRegion(.trailing) {
                    Elapsed(state: context.state).padding(.trailing, 4)
                }
                DynamicIslandExpandedRegion(.bottom) {
                    ClipButton(state: context.state).padding(.top, 8)
                }
            } compactLeading: {
                RawrStar()
            } compactTrailing: {
                PhaseIcon(state: context.state)
            } minimal: {
                PhaseIcon(state: context.state)
            }
            .keylineTint(Theme.accent)
        }
    }
}

private struct Summary: View {
    let state: RecordingAttributes.ContentState

    var body: some View {
        HStack(spacing: 8) {
            RawrStar()
            Text("Rawr").font(.headline).foregroundStyle(Theme.text)
        }
    }
}

private struct Elapsed: View {
    let state: RecordingAttributes.ContentState

    var body: some View {
        if let start = state.startedAt {
            HStack(spacing: 6) {
                Circle().fill(Theme.danger).frame(width: 8, height: 8)
                Text(start, style: .timer)
                    .monospacedDigit()
                    .multilineTextAlignment(.trailing)
                    .frame(maxWidth: 64)
            }
            .font(.subheadline)
            .foregroundStyle(Theme.muted)
            .accessibilityElement(children: .combine)
            .accessibilityLabel("Recording")
        }
    }
}

private struct ClipButton: View {
    let state: RecordingAttributes.ContentState

    var body: some View {
        Button(intent: SaveClipIntent()) {
            Label(title, systemImage: state.phase.symbol)
                .font(.headline)
                .contentTransition(.opacity)
                .frame(maxWidth: .infinity, minHeight: 44)
                .foregroundStyle(state.phase == .ready ? Theme.onAccent : Theme.text)
                .background(state.phase == .ready ? Theme.accent : Theme.raised, in: .capsule)
        }
        .buttonStyle(.plain)
        .disabled(state.phase == .saving || state.phase == .notRecording)
    }

    private var title: String {
        switch state.phase {
        case .ready: "Clip last \(ClipLength.name(state.clipSeconds))"
        case .saving: "Saving…"
        case .saved: "Clip saved"
        case .failed: "Couldn't save. Try again"
        case .notRecording: "Rawr isn't recording"
        }
    }
}

private struct PhaseIcon: View {
    let state: RecordingAttributes.ContentState

    var body: some View {
        Image(systemName: state.phase == .ready ? "record.circle" : state.phase.symbol)
            .foregroundStyle(state.phase.color)
            .accessibilityLabel("Rawr")
    }
}

private extension RecordingAttributes.Phase {
    var symbol: String {
        switch self {
        case .ready: "scissors"
        case .saving: "hourglass"
        case .saved: "checkmark"
        case .failed: "exclamationmark.triangle.fill"
        case .notRecording: "stop.fill"
        }
    }

    var color: Color {
        switch self {
        case .ready: Theme.danger
        case .saving: Theme.muted
        case .saved: Theme.success
        case .failed, .notRecording: Theme.warning
        }
    }
}
