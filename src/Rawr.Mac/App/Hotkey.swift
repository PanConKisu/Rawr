import AppKit
import Carbon.HIToolbox

struct Hotkey: Codable, Equatable {
    static let standard = Hotkey(keyCode: UInt32(kVK_ANSI_C), modifiers: [.control, .command], key: "C")

    private static let modifierKeys: [(flag: NSEvent.ModifierFlags, symbol: String, carbon: Int)] = [
        (.control, "⌃", controlKey), (.option, "⌥", optionKey), (.shift, "⇧", shiftKey), (.command, "⌘", cmdKey)
    ]

    private static let namedKeys: [Int: String] = [
        kVK_F1: "F1", kVK_F2: "F2", kVK_F3: "F3", kVK_F4: "F4", kVK_F5: "F5", kVK_F6: "F6", kVK_F7: "F7",
        kVK_F8: "F8", kVK_F9: "F9", kVK_F10: "F10", kVK_F11: "F11", kVK_F12: "F12", kVK_F13: "F13", kVK_F14: "F14",
        kVK_F15: "F15", kVK_F16: "F16", kVK_F17: "F17", kVK_F18: "F18", kVK_F19: "F19", kVK_F20: "F20",
        kVK_Space: "Space", kVK_Return: "↩", kVK_Tab: "⇥", kVK_Delete: "⌫", kVK_ForwardDelete: "⌦",
        kVK_LeftArrow: "←", kVK_RightArrow: "→", kVK_UpArrow: "↑", kVK_DownArrow: "↓",
        kVK_Home: "↖", kVK_End: "↘", kVK_PageUp: "⇞", kVK_PageDown: "⇟"
    ]

    var keyCode: UInt32
    private var modifiers: UInt
    private var key: String

    private init(keyCode: UInt32, modifiers: NSEvent.ModifierFlags, key: String) {
        self.keyCode = keyCode
        self.modifiers = modifiers.rawValue
        self.key = key
    }

    /// Nil for keys that are needed for typing, like a letter on its own.
    init?(_ event: NSEvent) {
        let modifiers = event.modifierFlags.intersection([.control, .option, .shift, .command])
        let name = Self.namedKeys[Int(event.keyCode)]
        let isFunctionKey = name?.hasPrefix("F") == true
        guard isFunctionKey || !modifiers.isDisjoint(with: [.control, .option, .command]),
              let key = name ?? event.characters(byApplyingModifiers: [])?.uppercased(), !key.isEmpty else { return nil }
        self.init(keyCode: UInt32(event.keyCode), modifiers: modifiers, key: key)
    }

    /// "⌃⌘C"
    var title: String { heldKeys.map(\.symbol).joined() + key }

    var carbonModifiers: UInt32 { heldKeys.reduce(0) { $0 | UInt32($1.carbon) } }

    private var heldKeys: [(flag: NSEvent.ModifierFlags, symbol: String, carbon: Int)] {
        let held = NSEvent.ModifierFlags(rawValue: modifiers)
        return Self.modifierKeys.filter { held.contains($0.flag) }
    }
}

/// Listens for the hotkey in every app. This way of doing it needs no permission from the user.
@MainActor
final class HotkeyCenter {
    static let shared = HotkeyCenter()

    var action: @MainActor () -> Void = {}

    private var hotkey: EventHotKeyRef?
    private var handler: EventHandlerRef?

    /// Returns false when macOS refuses the combination, usually because another app has it.
    func register(_ new: Hotkey) -> Bool {
        installHandler()
        unregister()
        let id = EventHotKeyID(signature: OSType(0x5241_5752), id: 1)
        return RegisterEventHotKey(new.keyCode, new.carbonModifiers, id, GetApplicationEventTarget(), 0, &hotkey) == noErr
    }

    /// Lets the user press the current hotkey while choosing a new one.
    func unregister() {
        if let hotkey { UnregisterEventHotKey(hotkey) }
        hotkey = nil
    }

    private func installHandler() {
        guard handler == nil else { return }
        var pressed = EventTypeSpec(eventClass: OSType(kEventClassKeyboard), eventKind: UInt32(kEventHotKeyPressed))
        InstallEventHandler(GetApplicationEventTarget(), { _, _, _ in
            MainActor.assumeIsolated { HotkeyCenter.shared.action() }
            return noErr
        }, 1, &pressed, nil, &handler)
    }
}
