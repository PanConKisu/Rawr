import AVFoundation
import Observation
import UIKit

struct Clip: Identifiable, Hashable {
    let url: URL
    let date: Date
    let bytes: Int64

    var id: URL { url }
}

@MainActor
@Observable
final class ClipLibrary {
    private(set) var clips: [Clip] = []
    @ObservationIgnored private let thumbnails = NSCache<NSURL, UIImage>()

    func refresh() async {
        reload()
        await ClipSaver.finishInterruptedClips()
        reload()
    }

    func reload() {
        let keys: Set<URLResourceKey> = [.creationDateKey, .fileSizeKey]
        let files = (try? FileManager.default.contentsOfDirectory(
            at: ClipSaver.clipsFolder, includingPropertiesForKeys: Array(keys), options: .skipsHiddenFiles)) ?? []
        clips = files
            .filter { $0.pathExtension == "mp4" }
            .map { file in
                let values = try? file.resourceValues(forKeys: keys)
                return Clip(url: file, date: values?.creationDate ?? .distantPast, bytes: Int64(values?.fileSize ?? 0))
            }
            .sorted { $0.date > $1.date }
    }

    func delete(_ clip: Clip) throws {
        try FileManager.default.removeItem(at: clip.url)
        clips.removeAll { $0 == clip }
    }

    func thumbnail(for clip: Clip) async -> UIImage? {
        if let cached = thumbnails.object(forKey: clip.url as NSURL) { return cached }
        let generator = AVAssetImageGenerator(asset: AVURLAsset(url: clip.url))
        generator.appliesPreferredTrackTransform = true
        generator.maximumSize = CGSize(width: 480, height: 480)
        guard let frame = try? await generator.image(at: .zero).image else { return nil }
        let image = UIImage(cgImage: frame)
        thumbnails.setObject(image, forKey: clip.url as NSURL)
        return image
    }
}
