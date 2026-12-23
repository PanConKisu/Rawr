import XCTest

/// Drives the real app: records, presses the hotkey in another app and looks for the clip.
@MainActor
final class ClipTests: XCTestCase {
    private let app = XCUIApplication()

    override func setUp() async throws {
        continueAfterFailure = false
    }

    override func tearDown() async throws {
        capture("Last screen")
        app.terminate()
    }

    func testClipsWithTheHotkey() {
        launch(folder: "fake", "--debug-screen")
        saveClip()
        capture("Clips")

        clips.firstMatch.click()
        XCTAssertTrue(app.buttons["Trim…"].waitForExistence(timeout: 10))
        Thread.sleep(forTimeInterval: 2)
        capture("Player")
        app.buttons["Done"].click()

        app.buttons["Settings"].firstMatch.click()
        XCTAssertTrue(app.buttons["Show in Finder"].waitForExistence(timeout: 10))
        capture("Settings")
    }

    func testTrimsAClip() {
        launch(folder: "trim", "--debug-screen")
        saveClip()
        clips.firstMatch.click()
        XCTAssertTrue(app.buttons["Trim…"].waitForExistence(timeout: 10))
        Thread.sleep(forTimeInterval: 2)
        app.buttons["Trim…"].click()
        Thread.sleep(forTimeInterval: 1)
        capture("Trimming")
        // The Touch Bar has the same controls, so only the ones in the window are used.
        let window = app.sheets.firstMatch
        window.sliders["timeline selection end time"].click(
            forDuration: 0.5, thenDragTo: window.sliders["timeline current time"])
        capture("Trimmed")
        // The button stays off until something is cut.
        let trim = window.buttons["Trim"]
        XCTAssertTrue(trim.wait(for: \.isEnabled, toEqual: true, timeout: 5))
        trim.click()

        let edited = app.buttons.matching(NSPredicate(format: "identifier == 'clip' AND label CONTAINS '(edited)'"))
        XCTAssertTrue(edited.firstMatch.waitForExistence(timeout: 30))
    }

    /// Needs the Screen Recording permission, which the workflow gives to the app.
    func testRecordsTheRealScreen() {
        launch(folder: "real")
        saveClip()
        capture("Real screen")
    }

    private var clips: XCUIElementQuery { app.buttons.matching(identifier: "clip") }

    private func launch(folder: String, _ arguments: String...) {
        app.launchArguments = arguments
        app.launchEnvironment["RAWR_FOLDER"] = "/tmp/rawr-tests/\(folder)"
        app.launch()
    }

    private func saveClip() {
        let isRecording = NSPredicate(format: "value == 'Recording' OR label == 'Recording'")
        let state = app.staticTexts.matching(identifier: "recorder-state").matching(isRecording).firstMatch
        XCTAssertTrue(state.waitForExistence(timeout: 30), "It never started recording")
        Thread.sleep(forTimeInterval: 5)

        let finder = XCUIApplication(bundleIdentifier: "com.apple.finder")
        finder.activate()
        Thread.sleep(forTimeInterval: 1)
        finder.typeKey("c", modifierFlags: [.control, .command])
        app.activate()
        XCTAssertTrue(clips.firstMatch.waitForExistence(timeout: 20), "The hotkey saved no clip")
        Thread.sleep(forTimeInterval: 1)
    }

    private func capture(_ name: String) {
        let attachment = XCTAttachment(screenshot: XCUIScreen.main.screenshot())
        attachment.name = name
        attachment.lifetime = .keepAlways
        add(attachment)
    }
}
