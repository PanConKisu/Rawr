import AVKit
import SwiftUI

struct ClipsView: View {
    @Environment(ClipLibrary.self) private var library
    @State private var playing: Clip?
    @State private var deleting: Clip?
    @State private var message: String?

    var body: some View {
        NavigationStack {
            ScrollView {
                LazyVGrid(columns: [GridItem(.adaptive(minimum: 150), spacing: 14)], spacing: 14) {
                    ForEach(library.clips) { clip in
                        Button { playing = clip } label: { ClipCard(clip: clip) }
                            .buttonStyle(.plain)
                            .contextMenu { actions(for: clip) }
                    }
                }
                .padding(20)
            }
            .overlay {
                if library.clips.isEmpty {
                    ContentUnavailableView(
                        "No clips yet", systemImage: "scissors",
                        description: Text("Start recording, play something and tap Clip in the Dynamic Island."))
                }
            }
            .background(Theme.background)
            .navigationTitle("Clips")
            .refreshable { await library.refresh() }
            .task { await library.refresh() }
        }
        .sheet(item: $playing) { ClipPlayer(clip: $0) }
        .confirmationDialog("Delete this clip?", isPresented: isPresented($deleting), titleVisibility: .visible, presenting: deleting) { clip in
            Button("Delete", role: .destructive) { delete(clip) }
        } message: { _ in
            Text("Copies in Photos are kept.")
        }
        .alert(message ?? "", isPresented: isPresented($message)) {}
    }

    @ViewBuilder private func actions(for clip: Clip) -> some View {
        ShareLink(item: clip.url)
        Button("Save to Photos", systemImage: "photo.badge.plus") { Task { await saveToPhotos(clip) } }
        Button("Delete", systemImage: "trash", role: .destructive) { deleting = clip }
    }

    private func saveToPhotos(_ clip: Clip) async {
        guard await ClipSaver.requestPhotosAccess() else {
            message = "Rawr can't add to Photos. You can allow it in the Settings app."
            return
        }
        do {
            try await ClipSaver.addToPhotos(clip.url)
            message = "Saved to Photos."
        } catch {
            message = "Couldn't save to Photos. \(error.localizedDescription)"
        }
    }

    private func delete(_ clip: Clip) {
        do {
            try library.delete(clip)
        } catch {
            message = "Couldn't delete the clip. \(error.localizedDescription)"
        }
    }

    private func isPresented<Value>(_ value: Binding<Value?>) -> Binding<Bool> {
        Binding { value.wrappedValue != nil } set: { if !$0 { value.wrappedValue = nil } }
    }
}

private struct ClipCard: View {
    @Environment(ClipLibrary.self) private var library
    let clip: Clip
    @State private var thumbnail: UIImage?

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            Theme.raised
                .aspectRatio(1, contentMode: .fit)
                .overlay {
                    if let thumbnail { Image(uiImage: thumbnail).resizable().scaledToFill() }
                }
                .clipShape(.rect(cornerRadius: 14))
            Text(clip.date, format: .dateTime.day().month().hour().minute())
                .font(.subheadline.bold())
            Text(clip.bytes, format: .byteCount(style: .file))
                .font(.caption)
                .foregroundStyle(Theme.muted)
        }
        .foregroundStyle(Theme.text)
        .contentShape(.rect)
        .accessibilityElement(children: .combine)
        .task(id: clip) { thumbnail = await library.thumbnail(for: clip) }
    }
}

private struct ClipPlayer: View {
    @Environment(\.dismiss) private var dismiss
    @State private var player: AVPlayer
    private let clip: Clip

    init(clip: Clip) {
        self.clip = clip
        _player = State(initialValue: AVPlayer(url: clip.url))
    }

    var body: some View {
        NavigationStack {
            VideoPlayer(player: player)
                .ignoresSafeArea(edges: .bottom)
                .toolbar {
                    ToolbarItem(placement: .cancellationAction) { Button("Done") { dismiss() } }
                    ToolbarItem(placement: .primaryAction) { ShareLink(item: clip.url) }
                }
        }
        .onAppear {
            // Plays with sound even when the phone is on silent, like Photos does.
            try? AVAudioSession.sharedInstance().setCategory(.playback)
            player.play()
        }
        .onDisappear { player.pause() }
    }
}
