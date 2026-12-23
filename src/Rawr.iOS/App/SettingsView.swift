import RawrCore
import SwiftUI

struct SettingsView: View {
    @Environment(RecorderModel.self) private var recorder
    @State private var photosDenied = false

    var body: some View {
        @Bindable var recorder = recorder

        NavigationStack {
            Form {
                Section {
                    Picker("Quality", selection: $recorder.settings.quality) {
                        Text("Standard (720p)").tag(ClipQuality.standard)
                        Text("High (1080p)").tag(ClipQuality.high)
                    }
                } footer: {
                    Text("Standard uses about half the space and battery.")
                }

                Section {
                    Picker("Rotate clips", selection: $recorder.settings.rotation) {
                        Text("Automatically").tag(ClipRotation.automatic)
                        Text("Never").tag(ClipRotation.none)
                        Text("To the right").tag(ClipRotation.clockwise)
                        Text("To the left").tag(ClipRotation.counterclockwise)
                    }
                } footer: {
                    Text("If clips of a landscape game come out sideways, choose a side here.")
                }

                Section {
                    Toggle("Add clips to Photos", isOn: $recorder.settings.savesToPhotos)
                } footer: {
                    if photosDenied, recorder.settings.savesToPhotos {
                        Text("Rawr isn't allowed to add to Photos. You can change that in the Settings app.")
                    } else {
                        Text("Every clip is also in Files › On My iPhone › Rawr.")
                    }
                }
            }
            .navigationTitle("Settings")
            .scrollContentBackground(.hidden)
            .background(Theme.background)
            .tint(Theme.accent)
        }
        .onAppear { photosDenied = ClipSaver.photosAccess == .denied }
        .onChange(of: recorder.settings.savesToPhotos) { _, isOn in
            guard isOn else { return }
            Task { photosDenied = await !ClipSaver.requestPhotosAccess() }
        }
    }
}
