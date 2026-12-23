import AppKit
import SwiftUI

struct Notice {
    var symbol: String
    var title: String
    var detail: String
}

/// A small card in the top-left corner, also over full-screen games. It never takes the focus.
@MainActor
final class NoticePanel {
    private let panel: NSPanel
    private var hiding: Task<Void, Never>?

    init() {
        panel = NSPanel(contentRect: .zero, styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: true)
        panel.level = .statusBar
        panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .stationary, .ignoresCycle]
        panel.isOpaque = false
        panel.backgroundColor = .clear
        panel.hidesOnDeactivate = false
        panel.ignoresMouseEvents = true
        panel.sharingType = .none
        #if DEBUG
        // Shows up in the screenshots of the tests.
        if DebugOptions.folder != nil { panel.sharingType = .readOnly }
        #endif
        panel.isReleasedWhenClosed = false
    }

    func show(_ notice: Notice) {
        guard let area = NSScreen.main?.visibleFrame else { return }
        let card = NSHostingView(rootView: NoticeCard(notice: notice))
        let size = card.fittingSize
        panel.contentView = card
        panel.setFrame(
            NSRect(x: area.minX + 16, y: area.maxY - size.height - 16, width: size.width, height: size.height), display: true)
        panel.alphaValue = 1
        panel.orderFrontRegardless()

        hiding?.cancel()
        hiding = Task {
            try? await Task.sleep(for: .seconds(3))
            if Task.isCancelled { return }
            await NSAnimationContext.runAnimationGroup { context in
                context.duration = 0.25
                self.panel.animator().alphaValue = 0
            }
            if !Task.isCancelled { panel.orderOut(nil) }
        }
    }
}

private struct NoticeCard: View {
    let notice: Notice

    var body: some View {
        HStack(spacing: 12) {
            Image(systemName: notice.symbol)
                .font(.title3)
                .foregroundStyle(Theme.onAccent)
                .frame(width: 40, height: 40)
                .background(Theme.accent, in: .rect(cornerRadius: 11))
            VStack(alignment: .leading, spacing: 2) {
                Text(notice.title).font(.system(size: 14.5, weight: .semibold)).foregroundStyle(Theme.text)
                Text(notice.detail).font(.system(size: 12.5)).foregroundStyle(Theme.muted).lineLimit(2)
            }
        }
        .padding(EdgeInsets(top: 11, leading: 12, bottom: 11, trailing: 18))
        .frame(width: 320, alignment: .leading)
        .background(Theme.surface, in: .rect(cornerRadius: 14))
        .overlay { RoundedRectangle(cornerRadius: 14).strokeBorder(Theme.stroke) }
        .accessibilityElement(children: .combine)
    }
}
