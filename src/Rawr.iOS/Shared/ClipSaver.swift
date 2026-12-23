import Foundation
import os
import Photos
import RawrCore

/// Asks the recorder for a clip and turns the answer into a video.
enum ClipSaver {
    enum Failure: LocalizedError {
        case notRecording
        case noAnswer

        var errorDescription: String? {
            switch self {
            case .notRecording: "Rawr isn't recording."
            case .noAnswer: "The recorder didn't answer."
            }
        }
    }

    static let clipsFolder = URL.documentsDirectory.appending(path: "Clips")

    private static let log = Logger(subsystem: "net.gamesgg.rawr", category: "Clips")
    private static let exporter = Exporter()

    /// Saves a clip and shows how it went in the Dynamic Island, the only place the user can see it while playing.
    static func saveFromButton() async {
        if let folder = RecorderFolder.shared, let status = folder.readStatus(), status.isLive() {
            // The recording may have been started from Control Center, without opening Rawr.
            RecordingActivity.begin(clipSeconds: folder.readSettings().clipSeconds, startedAt: status.startedAt)
            await RecordingActivity.update { $0.startedAt = status.startedAt }
        }

        await RecordingActivity.update { $0.phase = .saving }
        do {
            try await save()
            await RecordingActivity.update {
                $0.phase = .saved
                $0.savedClips += 1
            }
        } catch Failure.notRecording {
            await RecordingActivity.update { $0.phase = .notRecording }
            try? await Task.sleep(for: .seconds(4))
            await RecordingActivity.end()
            return
        } catch {
            log.error("Could not save a clip: \(error, privacy: .public)")
            await RecordingActivity.update { $0.phase = .failed }
        }
        try? await Task.sleep(for: .seconds(2))
        await RecordingActivity.update { $0.phase = .ready }
    }

    @discardableResult
    static func save() async throws -> URL {
        guard let folder = RecorderFolder.shared else { throw RecorderError.missingAppGroup }
        guard folder.readStatus()?.isLive() == true else { throw Failure.notRecording }

        let request = ClipRequest(seconds: folder.readSettings().clipSeconds)
        try folder.submit(request)
        RecorderSignal.saveClip.post()

        for _ in 0..<60 {
            if let save = folder.finishedSave(for: request) {
                guard let clip = try await exporter.export(save, folder.readSettings()) else { throw Failure.noAnswer }
                return clip
            }
            try await Task.sleep(for: .milliseconds(100))
        }
        folder.withdraw(request)
        throw Failure.noAnswer
    }

    /// Finishes clips that were interrupted, for example because iOS closed the app in the middle.
    static func finishInterruptedClips() async {
        guard let folder = RecorderFolder.shared else { return }
        for save in folder.finishedSaves() {
            do {
                _ = try await exporter.export(save, folder.readSettings())
            } catch {
                log.error("Could not finish a clip: \(error, privacy: .public)")
            }
        }
    }

    static func addToPhotos(_ clip: URL) async throws {
        try await PHPhotoLibrary.shared().performChanges {
            PHAssetCreationRequest.creationRequestForAssetFromVideo(atFileURL: clip)
        }
    }

    enum PhotosAccess {
        case notAsked
        case allowed
        case denied
    }

    static var photosAccess: PhotosAccess {
        switch PHPhotoLibrary.authorizationStatus(for: .addOnly) {
        case .notDetermined: .notAsked
        case .authorized, .limited: .allowed
        default: .denied
        }
    }

    static func requestPhotosAccess() async -> Bool {
        _ = await PHPhotoLibrary.requestAuthorization(for: .addOnly)
        return photosAccess == .allowed
    }

    /// Makes sure the button and the app never export the same clip twice.
    private actor Exporter {
        private var working: Set<URL> = []

        func export(_ save: URL, _ settings: RecorderSettings) async throws -> URL? {
            guard working.insert(save.standardizedFileURL).inserted else { return nil }
            defer { working.remove(save.standardizedFileURL) }

            try FileManager.default.createDirectory(at: clipsFolder, withIntermediateDirectories: true)
            let clip = nextFile()
            try await ClipExporter.export(save, to: clip, rotation: settings.rotation)

            if settings.savesToPhotos, photosAccess == .allowed {
                do {
                    try await addToPhotos(clip)
                } catch {
                    // The clip is safe in Rawr either way.
                    log.error("Could not add a clip to Photos: \(error, privacy: .public)")
                }
            }
            return clip
        }

        private var lastName = ""

        private func nextFile() -> URL {
            let formatter = DateFormatter()
            formatter.locale = Locale(identifier: "en_US_POSIX")
            formatter.dateFormat = "yyyyMMdd-HHmmss"
            let base = "rawr-\(formatter.string(from: Date()))"
            var name = base
            var copy = 2
            while name == lastName || FileManager.default.fileExists(atPath: clipsFolder.appending(path: "\(name).mp4").path) {
                name = "\(base)-\(copy)"
                copy += 1
            }
            lastName = name
            return clipsFolder.appending(path: "\(name).mp4")
        }
    }
}
