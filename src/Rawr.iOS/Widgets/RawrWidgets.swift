import AppIntents
import SwiftUI
import WidgetKit

@main
struct RawrWidgets: WidgetBundle {
    var body: some Widget {
        RecordingLiveActivity()
        SaveClipControl()
    }
}

/// A Clip button for Control Center, the Lock Screen and the Action button.
struct SaveClipControl: ControlWidget {
    var body: some ControlWidgetConfiguration {
        StaticControlConfiguration(kind: "net.gamesgg.rawr.saveclip") {
            ControlWidgetButton(action: SaveClipIntent()) {
                Label("Save Clip", systemImage: "scissors")
            }
        }
        .displayName("Save Clip")
        .description("Saves the last seconds of your recording.")
    }
}
