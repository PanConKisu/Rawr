# Rawr for iPhone

Records the screen while you play and keeps only the last seconds. When something good happens, clip it without leaving the game.

- **Clip from the Dynamic Island**: hold the island and tap **Clip**. The same button is on the Lock Screen.
- **Save Clip control** for Control Center and the Action button, and "Save a clip in Rawr" for Siri and Shortcuts.
- **Clip length** from 15 seconds to 2 minutes, in 720p or 1080p.
- **Game sound**, plus your microphone if you turn it on in the recording sheet, mixed into one track.
- Clips go to the app, the Files app and, if you allow it, Photos.

It needs iOS 18 or later. Phones without a Dynamic Island have the button on the Lock Screen and in Control Center.

## Limits set by iOS

- Only you can start recording other apps, so every session starts with the button in Rawr and then **Start Broadcast**. It can also be started from Control Center, by holding Screen Recording and choosing Rawr.
- The button in the island appears when you hold it. A quick tap opens the app.
- The island goes away after 8 hours. Opening Rawr brings it back.
- If a recording ends while Rawr is closed, the island stays until you tap Clip or open Rawr.
- Apps with protected video, like Netflix, are recorded in black.

## Installing it

### With a Mac

```sh
brew install xcodegen
cd src/Rawr.iOS
xcodegen
open Rawr.xcodeproj
```

Choose your team for the `Rawr`, `RawrBroadcast` and `RawrWidgets` targets, connect the iPhone and press Run. If Xcode says that the identifier is taken, change `RAWR_BUNDLE_ID` in `project.yml` and run `xcodegen` again. With a free Apple account the app stops opening after 7 days and has to be installed again.

### Without a Mac

The **iPhone** workflow builds `Rawr.ipa` on every change (Actions → iPhone → Artifacts → Rawr-iPhone). It isn't signed with an Apple account, so it has to be installed with a tool that signs it with yours. The app's extensions and its App Group have to be kept: the recorder is one of those extensions.

## How it works

| Folder | What it is |
| --- | --- |
| `App` | The app: record button, clips and settings |
| `Broadcast` | The extension that receives the screen from iOS, in its own process |
| `Widgets` | The Dynamic Island, the Lock Screen and the Control Center button |
| `Shared` | Used by the app and the widgets: the Clip button's action and saving |
| `Core` | The recorder itself, as a Swift package that also runs on a Mac for the tests |

1. The extension encodes the picture, the game and the microphone separately, in one-second pieces, and deletes the ones that are too old. Memory use stays low, because iOS closes the extension if it passes 50 MB.
2. The Clip button leaves a request in the folder both processes share. The extension waits until the current second is encoded and copies the pieces of the clip out of the buffer.
3. The app joins them into an MP4. The picture is copied without encoding it again, so it's quick and loses no quality.

The screen comes from ReplayKit, which Apple deprecated in iOS 27 in favor of ScreenCaptureKit. It still works there and it is the only option on earlier versions. `ReplayRecorder` doesn't know where its samples come from, so the source can change without touching the rest.

## Tests

```sh
swift test --package-path Core
```

They record a fake screen with the real encoders and check the clips that come out: length, size, rotation and whether the sound matches the picture. `UITests` does the same through the Dynamic Island in the simulator. Neither can use the real screen recording, which only exists on an iPhone.
