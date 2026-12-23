import SwiftUI

struct ClipsView: View {
    @Environment(ClipLibrary.self) private var library
    @Environment(MacRecorder.self) private var recorder
    @State private var playing: Clip?
    @State private var problem: String?

    var body: some View {
        ScrollView {
            LazyVGrid(columns: [GridItem(.adaptive(minimum: 220), spacing: 16)], spacing: 16) {
                ForEach(library.clips) { clip in
                    Button { playing = clip } label: { ClipCard(clip: clip) }
                        .buttonStyle(.plain)
                        .contextMenu { actions(for: clip) }
                        .accessibilityIdentifier("clip")
                }
            }
            .padding(20)
        }
        .overlay {
            if library.clips.isEmpty {
                ContentUnavailableView(
                    "No clips yet", systemImage: "scissors",
                    description: Text("Play something and press \(recorder.settings.hotkey.title)."))
            }
        }
        .sheet(item: $playing) { ClipPlayer(clip: $0) }
        .alert(problem ?? "", isPresented: Binding { problem != nil } set: { if !$0 { problem = nil } }) {}
    }

    @ViewBuilder private func actions(for clip: Clip) -> some View {
        Button("Copy") { copy(clip) }
        Button("Show in Finder") { NSWorkspace.shared.activateFileViewerSelecting([clip.url]) }
        ShareLink(item: clip.url)
        Divider()
        Button("Move to Trash", role: .destructive) { trash(clip) }
    }

    /// Copies the file itself, ready to paste in a chat.
    private func copy(_ clip: Clip) {
        NSPasteboard.general.clearContents()
        NSPasteboard.general.writeObjects([clip.url as NSURL])
    }

    private func trash(_ clip: Clip) {
        do {
            try library.moveToTrash(clip)
        } catch {
            problem = "Couldn't move the clip to the Trash. \(error.localizedDescription)"
        }
    }
}

private struct ClipCard: View {
    @Environment(ClipLibrary.self) private var library
    let clip: Clip
    @State private var preview: ClipLibrary.Preview?

    var body: some View {
        VStack(alignment: .leading, spacing: 6) {
            Theme.raised
                .aspectRatio(16 / 9, contentMode: .fit)
                .overlay {
                    if let preview { Image(nsImage: preview.image).resizable().scaledToFill() }
                }
                .overlay(alignment: .bottomTrailing) {
                    if let preview {
                        Text(Duration.seconds(preview.seconds), format: .time(pattern: .minuteSecond))
                            .font(.caption.bold().monospacedDigit())
                            .padding(.horizontal, 6)
                            .padding(.vertical, 2)
                            .background(.black.opacity(0.7), in: .rect(cornerRadius: 6))
                            .padding(8)
                    }
                }
                .clipShape(.rect(cornerRadius: 12))
            Text(clip.name).font(.subheadline.bold()).lineLimit(1).truncationMode(.middle)
            HStack {
                Text(clip.date, format: .dateTime.day().month().hour().minute())
                Spacer()
                Text(clip.bytes, format: .byteCount(style: .file))
            }
            .font(.caption)
            .foregroundStyle(Theme.muted)
        }
        .foregroundStyle(Theme.text)
        .contentShape(.rect)
        .accessibilityElement(children: .combine)
        .task(id: clip) { preview = await library.preview(of: clip) }
    }
}
