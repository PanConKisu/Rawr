import AppIntents
import RawrCore

/// The Clip button, wherever it is: the Dynamic Island, the Lock Screen, Control Center, the Action button or Siri.
/// iOS runs it inside the app, without opening it.
struct SaveClipIntent: LiveActivityIntent {
    static let title: LocalizedStringResource = "Save Clip"
    static let description = IntentDescription("Saves the last seconds of your Rawr recording.")

    func perform() async throws -> some IntentResult {
        await ClipSaver.saveFromButton()
        return .result()
    }
}
