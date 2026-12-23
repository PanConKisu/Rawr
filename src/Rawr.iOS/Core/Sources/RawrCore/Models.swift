import Foundation

/// What the user chose in the app. The broadcast extension reads it too.
public struct RecorderSettings: Codable, Equatable, Sendable {
    public static let clipLengths = [15, 30, 60, 90, 120]

    public var clipSeconds = 30
    public var quality = ClipQuality.high
    public var rotation = ClipRotation.automatic
    public var savesToPhotos = true

    public init() {}

    public init(from decoder: Decoder) throws {
        let values = try decoder.container(keyedBy: CodingKeys.self)
        let defaults = RecorderSettings()
        clipSeconds = try values.decodeIfPresent(Int.self, forKey: .clipSeconds) ?? defaults.clipSeconds
        quality = try values.decodeIfPresent(ClipQuality.self, forKey: .quality) ?? defaults.quality
        rotation = try values.decodeIfPresent(ClipRotation.self, forKey: .rotation) ?? defaults.rotation
        savesToPhotos = try values.decodeIfPresent(Bool.self, forKey: .savesToPhotos) ?? defaults.savesToPhotos
    }
}

public enum ClipQuality: String, Codable, CaseIterable, Sendable {
    case standard
    case high
    /// For the larger screens of Macs.
    case ultra

    /// Longest side of the video, in pixels.
    var longestSide: Int {
        switch self {
        case .standard: 1280
        case .high: 1920
        case .ultra: 2560
        }
    }

    var bitsPerSecond: Int {
        switch self {
        case .standard: 6_000_000
        case .high: 12_000_000
        case .ultra: 24_000_000
        }
    }

    /// The size of the video for a screen of this size, in pixels. Small screens are never enlarged.
    public func size(fitting screen: CGSize) -> CGSize {
        let scale = min(1, Double(longestSide) / max(screen.width, screen.height, 1))
        // H.264 needs even sizes.
        let even = { (side: Double) in max(2, (side * scale / 2).rounded() * 2) }
        return CGSize(width: even(screen.width), height: even(screen.height))
    }
}

/// How to turn the picture. The screen is always captured upright, so a landscape game needs a quarter turn.
public enum ClipRotation: String, Codable, CaseIterable, Sendable {
    case automatic
    case none
    case clockwise
    case counterclockwise
}

public struct RecorderStatus: Codable, Equatable, Sendable {
    public enum State: String, Codable, Sendable {
        case recording
        case paused
        case stopped
    }

    public var state: State
    public var startedAt: Date
    public var updatedAt: Date
    public var bufferedSeconds: Double

    public init(state: State, startedAt: Date, updatedAt: Date, bufferedSeconds: Double) {
        self.state = state
        self.startedAt = startedAt
        self.updatedAt = updatedAt
        self.bufferedSeconds = bufferedSeconds
    }

    /// iOS can kill the extension without warning, so a status that stopped updating counts as stopped.
    public func isLive(at now: Date = Date()) -> Bool {
        state != .stopped && now.timeIntervalSince(updatedAt) < 5
    }
}

public enum TrackKind: String, Codable, CaseIterable, Sendable {
    case video
    case gameAudio
    case microphone
}

/// Written by the app to ask the recorder for a clip.
public struct ClipRequest: Codable, Equatable, Sendable {
    public var id: String
    public var seconds: Int
    public var createdAt: Date

    public init(id: String = UUID().uuidString, seconds: Int, createdAt: Date = Date()) {
        self.id = id
        self.seconds = seconds
        self.createdAt = createdAt
    }
}

/// The recorder's answer to a request: which copied segments make up the clip.
public struct ClipManifest: Codable, Sendable {
    public var request: ClipRequest
    /// Recorder time, in seconds, where the clip ends.
    public var end: Double
    /// EXIF orientation of the captured screen for most of the clip.
    public var orientation: UInt32
    public var tracks: [TrackKind: [BufferedRun]]

    public init(request: ClipRequest, end: Double, orientation: UInt32, tracks: [TrackKind: [BufferedRun]]) {
        self.request = request
        self.end = end
        self.orientation = orientation
        self.tracks = tracks
    }
}
