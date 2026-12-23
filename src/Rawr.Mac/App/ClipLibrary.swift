import AppKit
import AVFoundation
import Observation

struct Clip: Identifiable, Hashable {
    let url: URL
    let date: Date
    let bytes: Int64

    var id: URL { url }
    var name: String { url.deletingPathExtension().lastPathComponent }
}

@MainActor
@Observable
final class ClipLibrary {
    final class Preview {
        let image: NSImage
        let seconds: Double

        init(image: NSImage, seconds: Double) {
            self.image = image
            self.seconds = seconds
        }
    }

    private(set) var clips: [Clip] = []
    @ObservationIgnored private let previews = NSCache<NSURL, Preview>()

    func reload() {
        let keys: Set<URLResourceKey> = [.creationDateKey, .fileSizeKey]
        let files = (try? FileManager.default.contentsOfDirectory(
            at: AppFolders.clips, includingPropertiesForKeys: Array(keys), options: .skipsHiddenFiles)) ?? []
        clips = files
            .filter { $0.pathExtension == "mp4" }
            .map { file in
                let values = try? file.resourceValues(forKeys: keys)
                return Clip(url: file, date: values?.creationDate ?? .distantPast, bytes: Int64(values?.fileSize ?? 0))
            }
            .sorted { $0.date > $1.date }
    }

    func moveToTrash(_ clip: Clip) throws {
        try FileManager.default.trashItem(at: clip.url, resultingItemURL: nil)
        clips.removeAll { $0 == clip }
    }

    func preview(of clip: Clip) async -> Preview? {
        if let cached = previews.object(forKey: clip.url as NSURL) { return cached }
        let asset = AVURLAsset(url: clip.url)
        let generator = AVAssetImageGenerator(asset: asset)
        generator.appliesPreferredTrackTransform = true
        generator.maximumSize = CGSize(width: 640, height: 640)
        guard let frame = try? await generator.image(at: .zero).image,
              let duration = try? await asset.load(.duration) else { return nil }
        let preview = Preview(image: NSImage(cgImage: frame, size: .zero), seconds: duration.seconds)
        previews.setObject(preview, forKey: clip.url as NSURL)
        return preview
    }
}
