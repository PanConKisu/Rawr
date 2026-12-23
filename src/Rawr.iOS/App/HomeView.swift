import RawrCore
import SwiftUI

struct HomeView: View {
    @Environment(RecorderModel.self) private var recorder
    @State private var asksForPhotos = ClipSaver.photosAccess == .notAsked

    var body: some View {
        @Bindable var recorder = recorder

        ScrollView {
            VStack(spacing: 28) {
                HStack(spacing: 10) {
                    RawrStar().font(.title)
                    Text("Rawr").font(.largeTitle.bold())
                    Spacer()
                }

                if recorder.isInstalledCorrectly {
                    RecordButton()
                } else {
                    InstallProblem()
                }

                VStack(alignment: .leading, spacing: 12) {
                    Text("Clip length").font(.headline)
                    LengthPicker(seconds: $recorder.settings.clipSeconds)
                }
                .frame(maxWidth: .infinity, alignment: .leading)

                if asksForPhotos, recorder.settings.savesToPhotos {
                    PhotosPrompt {
                        _ = await ClipSaver.requestPhotosAccess()
                        asksForPhotos = false
                    }
                }

                HowToClip()
            }
            .padding(20)
        }
        .background(Theme.background)
        .foregroundStyle(Theme.text)
    }
}

private struct RecordButton: View {
    @Environment(RecorderModel.self) private var recorder

    var body: some View {
        VStack(spacing: 20) {
            if recorder.isLive {
                Button { recorder.stop() } label: { circle }
                    .accessibilityLabel("Stop recording")
                    .accessibilityIdentifier("stop-recording")
            } else {
                circle.overlay { BroadcastPicker { recorder.startRequested() } }
            }

            VStack(spacing: 6) {
                Text(title).font(.title2.bold())
                detail.font(.subheadline).foregroundStyle(Theme.muted).multilineTextAlignment(.center)
            }
        }
        .frame(maxWidth: .infinity)
        .padding(.vertical, 12)
    }

    private var circle: some View {
        ZStack {
            Circle().fill(Theme.surface)
            Circle().strokeBorder(recorder.isLive ? Theme.danger : Theme.accent, lineWidth: 6)
            if recorder.isLive {
                RoundedRectangle(cornerRadius: 12).fill(Theme.danger).frame(width: 56, height: 56)
            } else {
                Circle().fill(Theme.accent).padding(18)
            }
        }
        .frame(width: 168, height: 168)
        .contentShape(.circle)
    }

    private var title: String {
        guard recorder.isLive else { return "Start recording" }
        return recorder.status?.state == .paused ? "Paused" : "Recording"
    }

    @ViewBuilder private var detail: some View {
        if recorder.isLive, let status = recorder.status {
            let ready = min(Int(status.bufferedSeconds), recorder.settings.clipSeconds)
            Text("\(ClipLength.name(ready)) of \(ClipLength.name(recorder.settings.clipSeconds)) ready to clip")
                .monospacedDigit()
        } else {
            Text("Rawr keeps the last \(ClipLength.name(recorder.settings.clipSeconds)) of your screen while you play.")
        }
    }
}

private struct LengthPicker: View {
    @Binding var seconds: Int

    var body: some View {
        Picker("Clip length", selection: $seconds) {
            ForEach(RecorderSettings.clipLengths, id: \.self) { length in
                Text(length < 60 ? "\(length) s" : length % 60 == 0 ? "\(length / 60) min" : "1½ min").tag(length)
            }
        }
        .pickerStyle(.segmented)
    }
}

private struct InstallProblem: View {
    var body: some View {
        Label {
            Text("Rawr was installed without its App Group, so it can't record. Reinstall it and keep the app's extensions and App Group when you sign it.")
        } icon: {
            Image(systemName: "exclamationmark.triangle.fill").foregroundStyle(Theme.warning)
        }
        .font(.subheadline)
        .padding(16)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(Theme.surface, in: .rect(cornerRadius: 16))
    }
}

private struct PhotosPrompt: View {
    let allow: () async -> Void

    var body: some View {
        HStack(spacing: 14) {
            Image(systemName: "photo.badge.plus").foregroundStyle(Theme.accent).frame(width: 28)
            Text("Add your clips to Photos too?").font(.subheadline)
            Spacer()
            Button("Allow") { Task { await allow() } }
                .font(.subheadline.bold())
                .buttonStyle(.bordered)
                .tint(Theme.accent)
        }
        .padding(16)
        .background(Theme.surface, in: .rect(cornerRadius: 16))
    }
}

private struct HowToClip: View {
    var body: some View {
        VStack(alignment: .leading, spacing: 16) {
            Text("How to clip").font(.headline)
            row("hand.tap", "Dynamic Island", "Hold the island, then tap Clip.")
            row("button.horizontal.top.press", "Action button",
                "In Settings › Action Button, choose Controls, then Save Clip.")
            row("switch.2", "Control Center", "Add the Save Clip control from Rawr.")
        }
        .padding(16)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(Theme.surface, in: .rect(cornerRadius: 16))
    }

    private func row(_ symbol: String, _ title: String, _ text: String) -> some View {
        HStack(alignment: .top, spacing: 14) {
            Image(systemName: symbol).foregroundStyle(Theme.accent).frame(width: 28)
            VStack(alignment: .leading, spacing: 2) {
                Text(title).font(.subheadline.bold())
                Text(text).font(.subheadline).foregroundStyle(Theme.muted)
            }
        }
        .accessibilityElement(children: .combine)
    }
}
