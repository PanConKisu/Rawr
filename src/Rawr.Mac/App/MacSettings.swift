import CoreGraphics
import Foundation
import RawrCore

struct MacSettings: Codable, Equatable {
    static let clipLengths = [15, 30, 60, 120, 300, 600]

    var clipSeconds = 60
    var quality = ClipQuality.high
    var framesPerSecond = 60
    var microphone = true
    /// The main screen when nothing was chosen.
    var display: CGDirectDisplayID?
    var hotkey = Hotkey.standard
    var playsSounds = true
    var showsNotices = true

    init() {}

    init(from decoder: Decoder) throws {
        let values = try decoder.container(keyedBy: CodingKeys.self)
        let defaults = MacSettings()
        clipSeconds = try values.decodeIfPresent(Int.self, forKey: .clipSeconds) ?? defaults.clipSeconds
        quality = try values.decodeIfPresent(ClipQuality.self, forKey: .quality) ?? defaults.quality
        framesPerSecond = try values.decodeIfPresent(Int.self, forKey: .framesPerSecond) ?? defaults.framesPerSecond
        microphone = try values.decodeIfPresent(Bool.self, forKey: .microphone) ?? defaults.microphone
        display = try values.decodeIfPresent(CGDirectDisplayID.self, forKey: .display)
        hotkey = try values.decodeIfPresent(Hotkey.self, forKey: .hotkey) ?? defaults.hotkey
        playsSounds = try values.decodeIfPresent(Bool.self, forKey: .playsSounds) ?? defaults.playsSounds
        showsNotices = try values.decodeIfPresent(Bool.self, forKey: .showsNotices) ?? defaults.showsNotices
    }

    func needsNewCapture(comparedTo other: MacSettings) -> Bool {
        quality != other.quality || framesPerSecond != other.framesPerSecond
            || microphone != other.microphone || display != other.display
    }

    private static let key = "settings"

    static func load() -> MacSettings {
        UserDefaults.standard.data(forKey: key).flatMap { try? JSONDecoder().decode(MacSettings.self, from: $0) } ?? MacSettings()
    }

    func store() {
        UserDefaults.standard.set(try? JSONEncoder().encode(self), forKey: Self.key)
    }
}

extension ClipQuality {
    var resolution: String {
        switch self {
        case .standard: "720p"
        case .high: "1080p"
        case .ultra: "1440p"
        }
    }
}
