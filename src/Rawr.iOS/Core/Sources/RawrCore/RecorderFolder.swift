import Foundation

/// The folder the app and the broadcast extension share. They run as separate processes,
/// so requests, clips and status all travel through here.
public struct RecorderFolder: Sendable {
    public let root: URL

    public init(root: URL) {
        self.root = root
    }

    /// The App Group container, or nil when the app was signed without it.
    public static let shared: RecorderFolder? = {
        // Sideloading tools rename the group to fit the signer's account and list the new name here.
        let renamed = Bundle.main.object(forInfoDictionaryKey: "ALTAppGroups") as? [String] ?? []
        let original = Bundle.main.object(forInfoDictionaryKey: "RawrAppGroup") as? String
        return (renamed + [original].compactMap { $0 }).lazy
            .compactMap { FileManager.default.containerURL(forSecurityApplicationGroupIdentifier: $0) }
            .first
            .map { RecorderFolder(root: $0.appending(path: "Recorder")) }
    }()

    var buffer: URL { root.appending(path: "Buffer") }
    var requests: URL { root.appending(path: "Requests") }
    var saves: URL { root.appending(path: "Saves") }
    private var settingsFile: URL { root.appending(path: "settings.json") }
    private var statusFile: URL { root.appending(path: "status.json") }

    public func readSettings() -> RecorderSettings { read(settingsFile) ?? RecorderSettings() }
    public func write(_ settings: RecorderSettings) throws { try write(settings, to: settingsFile) }

    public func readStatus() -> RecorderStatus? { read(statusFile) }
    func write(_ status: RecorderStatus) throws { try write(status, to: statusFile) }

    public func submit(_ request: ClipRequest) throws {
        try write(request, to: requests.appending(path: "\(request.id).json"))
    }

    public func withdraw(_ request: ClipRequest) {
        try? FileManager.default.removeItem(at: requests.appending(path: "\(request.id).json"))
    }

    /// Returns the waiting requests and clears them.
    func takeRequests() -> [ClipRequest] {
        contents(of: requests).compactMap { file in
            defer { try? FileManager.default.removeItem(at: file) }
            return read(file)
        }
    }

    /// Clips the recorder has handed over and the app has not turned into a video yet.
    public func finishedSaves() -> [URL] {
        contents(of: saves).filter { FileManager.default.fileExists(atPath: Self.manifestFile(in: $0).path) }
    }

    public func finishedSave(for request: ClipRequest) -> URL? {
        let folder = saves.appending(path: request.id)
        return FileManager.default.fileExists(atPath: Self.manifestFile(in: folder).path) ? folder : nil
    }

    static func readManifest(in save: URL) throws -> ClipManifest {
        try JSONDecoder().decode(ClipManifest.self, from: Data(contentsOf: manifestFile(in: save)))
    }

    /// Copies a clip's segments out of the buffer. The manifest goes last: its presence means the copy is complete.
    func hand(over manifest: ClipManifest) throws {
        let folder = saves.appending(path: manifest.request.id)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        for run in manifest.tracks.values.joined() {
            for file in [run.initialization] + run.segments.map(\.file) {
                try FileManager.default.copyItem(at: buffer.appending(path: file), to: folder.appending(path: file))
            }
        }
        try write(manifest, to: Self.manifestFile(in: folder))
    }

    /// Empties the buffer left by an earlier recording and makes sure the folders exist.
    func prepareForRecording() throws {
        for folder in [buffer, requests] { try? FileManager.default.removeItem(at: folder) }
        for folder in [buffer, requests, saves] {
            try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        }
        var excluded = root
        var values = URLResourceValues()
        values.isExcludedFromBackup = true
        try? excluded.setResourceValues(values)
    }

    func clearBuffer() {
        try? FileManager.default.removeItem(at: buffer)
    }

    private static func manifestFile(in save: URL) -> URL { save.appending(path: "clip.json") }

    private func contents(of folder: URL) -> [URL] {
        (try? FileManager.default.contentsOfDirectory(at: folder, includingPropertiesForKeys: nil)) ?? []
    }

    private func read<Value: Decodable>(_ file: URL) -> Value? {
        (try? Data(contentsOf: file)).flatMap { try? JSONDecoder().decode(Value.self, from: $0) }
    }

    private func write(_ value: some Encodable, to file: URL) throws {
        try FileManager.default.createDirectory(at: file.deletingLastPathComponent(), withIntermediateDirectories: true)
        try JSONEncoder().encode(value).write(to: file, options: .atomic)
    }
}
