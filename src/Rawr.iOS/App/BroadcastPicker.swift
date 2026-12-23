import ReplayKit
import SwiftUI

/// iOS only starts recording other apps from its own button, so this puts that button, invisible, over Rawr's.
struct BroadcastPicker: UIViewRepresentable {
    let onOpen: () -> Void

    func makeUIView(context: Context) -> PickerView {
        PickerView(onOpen: onOpen)
    }

    func updateUIView(_ view: PickerView, context: Context) {
        view.onOpen = onOpen
    }

    final class PickerView: UIView {
        var onOpen: () -> Void
        private let picker = RPSystemBroadcastPickerView()
        private var button: UIButton? { picker.subviews.lazy.compactMap { $0 as? UIButton }.first }

        init(onOpen: @escaping () -> Void) {
            self.onOpen = onOpen
            super.init(frame: .zero)
            // The extension's identifier changes with the app's when a sideloading tool signs it.
            picker.preferredExtension = Bundle.main.bundleIdentifier.map { "\($0).Broadcast" }
            picker.showsMicrophoneButton = true
            addSubview(picker)

            button?.setImage(nil, for: .normal)
            button?.accessibilityLabel = "Start recording"
            button?.accessibilityIdentifier = "start-recording"
            button?.addAction(UIAction { [weak self] _ in self?.onOpen() }, for: .touchUpInside)
        }

        @available(*, unavailable)
        required init?(coder: NSCoder) { fatalError("init(coder:) is not used") }

        override func layoutSubviews() {
            super.layoutSubviews()
            picker.frame = bounds
            button?.frame = picker.bounds
        }
    }
}
