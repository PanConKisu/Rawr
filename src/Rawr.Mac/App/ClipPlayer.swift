import AVKit
import SwiftUI

struct ClipPlayer: View {
    @Environment(ClipLibrary.self) private var library
    @Environment(\.dismiss) private var dismiss
    let clip: Clip
    @State private var player = PlayerModel()

    var body: some View {
        VStack(spacing: 0) {
            HStack {
                Text(clip.name).font(.headline).lineLimit(1).truncationMode(.middle)
                Spacer()
                if player.isSaving { ProgressView().controlSize(.small) }
                Button("Trim…") { Task { await trim() } }.disabled(player.isBusy)
                Button("Show in Finder") { NSWorkspace.shared.activateFileViewerSelecting([clip.url]) }
                Button("Done") { dismiss() }.keyboardShortcut(.cancelAction).disabled(player.isBusy)
            }
            .padding(14)
            PlayerView(view: player.view)
        }
        .frame(minWidth: 860, minHeight: 540)
        .background(Theme.background)
        .foregroundStyle(Theme.text)
        .onAppear { player.play(clip.url) }
        .onDisappear { player.view.player?.pause() }
        .alert(player.problem ?? "", isPresented: Binding { player.problem != nil } set: { if !$0 { player.problem = nil } }) {}
    }

    private func trim() async {
        guard await player.trim(clip.url) else { return }
        library.reload()
        dismiss()
    }
}

@MainActor
@Observable
private final class PlayerModel {
    private(set) var isTrimming = false
    private(set) var isSaving = false
    var problem: String?
    var isBusy: Bool { isTrimming || isSaving }

    @ObservationIgnored let view: AVPlayerView = {
        let view = AVPlayerView()
        // The only styles that can show the trimming handles are inline and floating.
        view.controlsStyle = .inline
        view.videoGravity = .resizeAspect
        return view
    }()

    func play(_ file: URL) {
        view.player = AVPlayer(url: file)
        view.player?.play()
    }

    /// Lets the user choose a part and saves it as a new clip. Returns whether there is one.
    func trim(_ clip: URL) async -> Bool {
        guard view.canBeginTrimming, let item = view.player?.currentItem else { return false }
        isTrimming = true
        let answer = await withCheckedContinuation { continuation in
            view.beginTrimming { continuation.resume(returning: $0) }
        }
        isTrimming = false
        guard answer == .okButton else { return false }

        view.player?.pause()
        isSaving = true
        defer { isSaving = false }
        // The player keeps the chosen start and end in these two.
        let start = item.reversePlaybackEndTime.isNumeric ? item.reversePlaybackEndTime : .zero
        let end = item.forwardPlaybackEndTime.isNumeric ? item.forwardPlaybackEndTime : item.duration
        do {
            guard let export = AVAssetExportSession(asset: item.asset, presetName: AVAssetExportPresetHighestQuality) else {
                throw CocoaError(.fileWriteUnknown)
            }
            export.timeRange = CMTimeRange(start: start, end: end)
            try await export.export(to: ClipStore.shared.fileForEdit(of: clip), as: .mp4)
            return true
        } catch {
            problem = "Couldn't save the trimmed clip. \(error.localizedDescription)"
            return false
        }
    }
}

private struct PlayerView: NSViewRepresentable {
    let view: AVPlayerView

    func makeNSView(context: Context) -> AVPlayerView { view }
    func updateNSView(_ view: AVPlayerView, context: Context) {}
}
