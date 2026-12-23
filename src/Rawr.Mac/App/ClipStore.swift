import Foundation
import RawrCore

enum AppFolders {
    static var clips: URL { root?.appending(path: "Clips") ?? URL.moviesDirectory.appending(path: "Rawr") }
    static var recorder: URL {
        root?.appending(path: "Recorder") ?? URL.applicationSupportDirectory.appending(path: "Rawr/Recorder")
    }

    /// Lets the tests keep their clips away from the user's.
    private static var root: URL? {
        #if DEBUG
        return DebugOptions.folder
        #else
        return nil
        #endif
    }
}

#if DEBUG
enum DebugOptions {
    /// A generated picture and beep instead of the real screen.
    static let usesFakeScreen = CommandLine.arguments.contains("--debug-screen")
    static let folder = ProcessInfo.processInfo.environment["RAWR_FOLDER"].map { URL(filePath: $0) }
}
#endif

/// Names the clips and writes them to the clips folder.
actor ClipStore {
    static let shared = ClipStore()

    /// Files that are still being written, so two quick clips never get the same name.
    private var reserved: Set<String> = []

    /// - Parameter source: the app that was in front.
    func export(_ save: URL, source: String?) async throws -> URL {
        try FileManager.default.createDirectory(at: AppFolders.clips, withIntermediateDirectories: true)
        let clip = unusedFile("rawr-\(Self.clean(source))-\(Self.minute())")
        reserved.insert(clip.path)
        defer { reserved.remove(clip.path) }
        try await ClipExporter.export(save, to: clip, rotation: .none)
        return clip
    }

    /// `rawr-Roblox-202612222254 (edited).mp4`, next to the original.
    func fileForEdit(of clip: URL) -> URL {
        unusedFile("\(clip.deletingPathExtension().lastPathComponent) (edited)")
    }

    private func unusedFile(_ name: String) -> URL {
        var file = AppFolders.clips.appending(path: "\(name).mp4")
        var copy = 2
        while reserved.contains(file.path) || FileManager.default.fileExists(atPath: file.path) {
            file = AppFolders.clips.appending(path: "\(name)-\(copy).mp4")
            copy += 1
        }
        return file
    }

    private static func clean(_ source: String?) -> String {
        let name = String((source ?? "").filter { $0.isLetter || $0.isNumber })
        return name.isEmpty ? "Clip" : name
    }

    private static func minute() -> String {
        let formatter = DateFormatter()
        formatter.locale = Locale(identifier: "en_US_POSIX")
        formatter.dateFormat = "yyyyMMddHHmm"
        return formatter.string(from: Date())
    }
}
