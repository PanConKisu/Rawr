import XCTest

/// Records a fake screen in the simulator and saves a clip from the Dynamic Island, like a player would.
@MainActor
final class IslandClipTests: XCTestCase {
    private let springboard = XCUIApplication(bundleIdentifier: "com.apple.springboard")

    override func setUp() async throws {
        continueAfterFailure = false
    }

    func testClipsFromTheDynamicIsland() throws {
        let app = XCUIApplication()
        app.launchArguments = ["--debug-recording", "-selectedTab", "home"]
        app.launch()

        let stop = app.buttons["stop-recording"]
        XCTAssertTrue(stop.waitForExistence(timeout: 20))
        app.segmentedControls.buttons["15 s"].tap()
        Thread.sleep(forTimeInterval: 8)
        capture("1 Recording")

        XCUIDevice.shared.press(.home)
        Thread.sleep(forTimeInterval: 6)
        capture("2 Island")

        let island = springboard.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.03))
        island.press(forDuration: 1.2)
        let clip = springboard.buttons.matching(NSPredicate(format: "label CONTAINS 'Clip last'")).firstMatch
        XCTAssertTrue(clip.waitForExistence(timeout: 10), springboard.debugDescription)
        capture("3 Expanded")

        clip.tap()
        let saved = springboard.buttons.matching(NSPredicate(format: "label CONTAINS 'Clip saved'")).firstMatch
        XCTAssertTrue(saved.waitForExistence(timeout: 15), springboard.debugDescription)
        capture("4 Saved")

        app.activate()
        app.tabBars.buttons["Clips"].tap()
        let card = app.scrollViews.buttons.firstMatch
        XCTAssertTrue(card.waitForExistence(timeout: 10))
        Thread.sleep(forTimeInterval: 1)
        capture("5 Clips")

        app.tabBars.buttons["Settings"].tap()
        Thread.sleep(forTimeInterval: 2)
        let allow = springboard.alerts.buttons.element(boundBy: 1)
        if allow.exists { allow.tap() }
        capture("6 Settings")
    }

    func testStartScreen() throws {
        let app = XCUIApplication()
        app.launchArguments = ["-selectedTab", "home"]
        app.launch()
        XCTAssertTrue(app.staticTexts["Start recording"].waitForExistence(timeout: 20))
        capture("0 Start")
    }

    private func capture(_ name: String) {
        let attachment = XCTAttachment(screenshot: XCUIScreen.main.screenshot())
        attachment.name = name
        attachment.lifetime = .keepAlways
        add(attachment)
    }
}
