# Rawr for Mac

Keeps the last seconds of the screen while you play and saves them when you press a hotkey, like Rawr on Windows.

- **Global hotkey** (`⌃⌘C` by default) that saves the last 15 seconds to 10 minutes, from any app.
- **Screen, Mac sound and microphone**, in 720p, 1080p or 1440p at 30 or 60 fps, encoded by the Mac's video hardware.
- Lives in the **menu bar**. The star is filled while it records.
- **Clips** with thumbnails: play, trim to a new clip, copy, share, show in Finder or move to the Trash. They are in `Movies/Rawr` and named after the app that was in front, like `rawr-Roblox-202612222254.mp4`.
- Small **notices** and sounds. Everything Rawr shows or plays stays out of the clips, its window included.
- Can open when the Mac starts.

It needs macOS 15 or later and runs on Apple silicon and Intel.

Not here yet, compared with Windows: recording only the game's window, separate audio tracks, the full editor, scenes, timelapses, a storage limit, updates and Spanish.

## Installing it

The **Mac** workflow builds the app on every change (Actions → Mac → Artifacts → Rawr-Mac). Move `Rawr.app` to Applications and open it. It isn't signed with an Apple developer account, so macOS blocks it the first time: allow it in **System Settings › Privacy & Security › Open Anyway**.

Rawr then asks to record the screen. Allow it in **Privacy & Security › Screen & System Audio Recording** and restart Rawr. macOS asks for this again after every update, because without a developer account it can't tell that the new version is the same app. From time to time it also asks whether Rawr may "bypass the system private window picker": that is how macOS describes any app that records the whole screen, so choose **Allow**.

To build it yourself:

```sh
brew install xcodegen
cd src/Rawr.Mac
xcodegen
open RawrMac.xcodeproj
```

## How it works

The screen, the sound and the microphone come from ScreenCaptureKit, and AVFoundation encodes them. OBS uses the same capture on a Mac, so there is no need to include it.

The recorder is the one from [Rawr for iPhone](../Rawr.iOS/README.md) (`src/Rawr.iOS/Core`). It keeps the encoded picture and sound on disk in one-second pieces, deletes the ones that are too old and joins the rest into an MP4 when you ask for a clip, without encoding the picture again.

## Tests

`UITests` starts the app, presses the hotkey while Finder is in front and checks that the clip appears. It does this with a generated picture, and once more with the real screen of the machine that runs it. The recorder has its own tests in `src/Rawr.iOS/Core`.
