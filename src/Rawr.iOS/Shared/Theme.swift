import SwiftUI

/// The colors of Rawr's dark theme on the desktop, with the default pink accent.
enum Theme {
    static let background = Color(hex: 0x0E1014)
    static let surface = Color(hex: 0x15181F)
    static let raised = Color(hex: 0x1C2028)
    static let stroke = Color(hex: 0x272C37)
    static let text = Color(hex: 0xECEEF3)
    static let muted = Color(hex: 0x8B92A3)
    static let accent = Color(hex: 0xFF7EB6)
    static let onAccent = Color(hex: 0x2A0F1D)
    static let success = Color(hex: 0x4ADE9B)
    static let warning = Color(hex: 0xF5B74A)
    static let danger = Color(hex: 0xFF6B6B)
}

extension Color {
    init(hex: UInt32) {
        self.init(red: Double(hex >> 16 & 0xFF) / 255, green: Double(hex >> 8 & 0xFF) / 255, blue: Double(hex & 0xFF) / 255)
    }
}

/// Rawr's tilted star.
struct RawrStar: View {
    var body: some View {
        Image(systemName: "star.fill")
            .rotationEffect(.degrees(-10))
            .foregroundStyle(Theme.accent)
            .accessibilityHidden(true)
    }
}
