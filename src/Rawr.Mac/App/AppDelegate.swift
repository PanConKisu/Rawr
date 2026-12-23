import AppKit
import Observation
import SwiftUI

enum Page: String, CaseIterable, Identifiable {
    case clips
    case settings

    var id: Self { self }
}

@MainActor
@Observable
final class Navigation {
    var page = Page.clips
}

@MainActor
final class AppDelegate: NSObject, NSApplicationDelegate, NSWindowDelegate {
    let recorder = MacRecorder()
    let library = ClipLibrary()
    private let navigation = Navigation()
    private var window: NSWindow?

    func applicationDidFinishLaunching(_ notification: Notification) {
        recorder.onClipSaved = { [library] in library.reload() }
        // Starting with the Mac should not put a window in the way.
        if wasOpenedAtLogin {
            NSApp.setActivationPolicy(.accessory)
        } else {
            show(.clips)
        }
        recorder.launch()
    }

    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool { false }

    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows: Bool) -> Bool {
        if !hasVisibleWindows { show(navigation.page) }
        return true
    }

    func show(_ page: Page) {
        navigation.page = page
        let window = self.window ?? makeWindow()
        self.window = window
        library.reload()
        NSApp.setActivationPolicy(.regular)
        window.makeKeyAndOrderFront(nil)
        NSApp.activate()
    }

    /// Without a window Rawr only lives in the menu bar.
    func windowWillClose(_ notification: Notification) {
        NSApp.setActivationPolicy(.accessory)
    }

    private func makeWindow() -> NSWindow {
        let content = MainView()
            .environment(recorder)
            .environment(library)
            .environment(navigation)
        let window = NSWindow(
            contentRect: NSRect(x: 0, y: 0, width: 980, height: 640),
            styleMask: [.titled, .closable, .miniaturizable, .resizable],
            backing: .buffered, defer: false)
        window.title = "Rawr"
        window.contentViewController = NSHostingController(rootView: content)
        window.setContentSize(NSSize(width: 980, height: 640))
        window.contentMinSize = NSSize(width: 720, height: 480)
        window.appearance = NSAppearance(named: .darkAqua)
        window.backgroundColor = NSColor(Theme.background)
        window.titlebarAppearsTransparent = true
        window.isReleasedWhenClosed = false
        window.delegate = self
        window.center()
        window.setFrameAutosaveName("Main")
        return window
    }

    private var wasOpenedAtLogin: Bool {
        let event = NSAppleEventManager.shared().currentAppleEvent
        return event?.eventID == kAEOpenApplication
            && event?.paramDescriptor(forKeyword: keyAEPropData)?.enumCodeValue == keyAELaunchedAsLogInItem
    }
}
