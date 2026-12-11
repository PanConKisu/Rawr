#if DEBUG
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using Rawr.Core.Diagnostics;
using Rawr.Services;

namespace Rawr;

public partial class EditorView
{
    private async Task RunDebugHooksAsync()
    {
        var args = Environment.GetCommandLineArgs();
        if (!args.Any(a => a.StartsWith("--debug-", StringComparison.Ordinal))) return;

        string? Get(string name)
        {
            var i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }

        static bool TryNumber(string? s, out double value) =>
            double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

        try
        {
            await Task.Delay(1200);

            if (args.Contains("--debug-wait-recorder") && App.Instance.Recorder is { } recorder)
            {
                for (var i = 0; i < 300 && recorder.State is RecorderState.Starting or RecorderState.Off; i++) await Task.Delay(100);
                Log.Info($"DEBUG recorder state: {recorder.State} {recorder.Error} ({recorder.EncoderDescription})");

                if (TryNumber(Get("--debug-timelapse"), out var lapseSeconds))
                {
                    var finished = new TaskCompletionSource<string?>();
                    recorder.TimelapseSaved += (path, real, result) => finished.TrySetResult($"{path} ({real.TotalSeconds:0.0}s -> {result.TotalSeconds:0.00}s)");
                    recorder.TimelapseFailed += message => finished.TrySetResult("failed: " + message);
                    await recorder.StartTimelapseAsync();
                    Log.Info($"DEBUG timelapse running: {recorder.IsTimelapseRunning}");
                    await Task.Delay(TimeSpan.FromSeconds(lapseSeconds));
                    await recorder.StopTimelapseAsync();
                    Log.Info($"DEBUG timelapse: {await finished.Task.WaitAsync(TimeSpan.FromSeconds(60))}");
                }

                if (TryNumber(Get("--debug-fake-load"), out var loadSeconds))
                {
                    var lowered = new TaskCompletionSource();
                    recorder.QualityChanged += change =>
                    {
                        if (change == Core.Settings.QualityChange.Lowered) lowered.TrySetResult();
                    };
                    recorder.DebugFakeLoad = true;
                    var done = await Task.WhenAny(lowered.Task, Task.Delay(TimeSpan.FromSeconds(loadSeconds)));
                    recorder.DebugFakeLoad = false;
                    Log.Info($"DEBUG fake load lowered: {done == lowered.Task}, now {recorder.LoweredSummary ?? "full quality"}, " +
                             $"state {recorder.State}, height {recorder.RecordingHeight}");
                }

                if (args.Contains("--debug-fake-stall"))
                {
                    var recovered = new TaskCompletionSource();
                    recorder.Recovered += () => recovered.TrySetResult();
                    recorder.DebugFreezeFrames = true;
                    var done = await Task.WhenAny(recovered.Task, Task.Delay(TimeSpan.FromSeconds(45)));
                    recorder.DebugFreezeFrames = false;
                    Log.Info($"DEBUG stall recovered: {done == recovered.Task}, state {recorder.State}");
                }

                if (args.Contains("--debug-restart-recorder"))
                {
                    if (Enum.TryParse<Core.Settings.RecordingResolution>(Get("--debug-restart-resolution"), out var resolution))
                    {
                        App.Instance.Settings.Recorder.Resolution = resolution;
                    }

                    await recorder.ApplyAsync(App.Instance.Settings.Recorder, forceRestart: true);
                    for (var i = 0; i < 300 && recorder.State is not RecorderState.Recording; i++) await Task.Delay(100);
                    Log.Info($"DEBUG recorder restarted: {recorder.State} {recorder.Error}");
                }
            }

            if (TryNumber(Get("--debug-long-recording"), out var longSeconds) && App.Instance.Recorder is { } longRecorder)
            {
                var saved = new TaskCompletionSource<string>();
                longRecorder.LongRecordingSaved += (path, _, _) => saved.TrySetResult(path);
                await longRecorder.StartLongRecordingAsync();
                Log.Info($"DEBUG long recording running: {longRecorder.IsLongRecording}");
                await Task.Delay(TimeSpan.FromSeconds(longSeconds));
                if (args.Contains("--debug-long-restart")) await longRecorder.ApplyAsync(App.Instance.Settings.Recorder, forceRestart: true);
                else await longRecorder.StopLongRecordingAsync();
                var file = await saved.Task.WaitAsync(TimeSpan.FromSeconds(30));
                await Task.Delay(500);
                Log.Info($"DEBUG long recording saved: {file}, running now: {longRecorder.IsLongRecording}, state {longRecorder.State}");
            }

            if (TryNumber(Get("--debug-wait"), out var wait)) await Task.Delay(TimeSpan.FromMilliseconds(wait));

            if (Get("--debug-open-next") is { } next)
            {
                Log.Info("DEBUG opening the next clip");
                await OpenFileAsync(next);
                await Task.Delay(4000);
                Log.Info($"DEBUG next clip loading={_vm.IsLoadingClip}");
            }

            if (args.Contains("--debug-save-clip") && App.Instance.Recorder is { } saver)
            {
                var saved = new TaskCompletionSource<string?>();
                void OnSaved(string path) => saved.TrySetResult(path);
                void OnFailed(string message) => saved.TrySetResult(null);
                App.Instance.ClipSaved += OnSaved;
                saver.SaveFailed += OnFailed;
                await saver.SaveClipAsync();
                var clip = await saved.Task.WaitAsync(TimeSpan.FromSeconds(60));
                App.Instance.ClipSaved -= OnSaved;
                saver.SaveFailed -= OnFailed;
                Log.Info($"DEBUG saved clip: {clip ?? "(failed)"}");
                if (clip is not null) await OpenFileAsync(clip);
                await Task.Delay(1500);
            }

            for (var i = 0; i < args.Length - 1; i++)
            {
                if (args[i] != "--debug-track") continue;
                var spec = args[i + 1].Split(':');
                if (spec.Length != 2 || !int.TryParse(spec[0], out var n) || n < 1 || n > _vm.Tracks.Count) continue;
                var track = _vm.Tracks[n - 1];
                if (spec[1] == "off") track.Enabled = false;
                else if (TryNumber(spec[1], out var volume)) track.Volume = volume;
            }

            if (TryNumber(Get("--debug-out"), out var outPoint)) _vm.OutPoint = Math.Min(outPoint, _vm.Duration);
            if (TryNumber(Get("--debug-in"), out var inPoint)) _vm.InPoint = Math.Max(0, inPoint);

            for (var i = 0; i < args.Length - 1; i++)
            {
                var value = args[i + 1];
                switch (args[i])
                {
                    case "--debug-split" when TryNumber(value, out var at):
                        _vm.Edits.Split(at);
                        break;
                    case "--debug-remove" when TryNumber(value, out var at):
                        _vm.Edits.ToggleRemoved(_vm.Edits.IndexAt(at));
                        break;
                    case "--debug-speed" when value.Split(':') is [var t, var sp] && TryNumber(t, out var at) && TryNumber(sp, out var speed):
                        _vm.Edits.SetSpeed(_vm.Edits.IndexAt(at), speed);
                        break;
                    case "--debug-zoom" when value.Split(':') is [var a, var b] && TryNumber(a, out var from) && TryNumber(b, out var to):
                        _vm.SetView(from, to);
                        break;
                }
            }
            if (TryNumber(Get("--debug-seek"), out var seek)) SeekTo(seek, exact: true);
            Log.Info($"DEBUG playhead at {_vm.Position:0.00} (selection {_vm.InPoint:0.00}-{_vm.OutPoint:0.00})");
            if (args.Contains("--debug-play")) TogglePlay();

            Log.Info($"DEBUG unsaved changes: {HasUnsavedChanges}");
            if (args.Contains("--debug-fullscreen"))
            {
                EnterFullscreen();
                await Task.Delay(800);
            }

            if (Get("--debug-screenshot") is { } shot)
            {
                await Task.Delay(500);
                CaptureWindow(HostWindow!, shot);
            }

            if (args.Contains("--debug-delete-source") && _media is { } doomed)
            {
                if (_player is not null) await _player.UnloadAsync(TimeSpan.FromSeconds(3));
                File.Delete(doomed.FilePath);
                Log.Info($"DEBUG deleted {doomed.FilePath}");
            }

            if (args.Contains("--debug-play-sounds"))
            {
                var sounds = App.Instance.Sounds ?? new SoundService();
                var soundSettings = App.Instance.Settings.Recorder;
                foreach (var path in new[] { soundSettings.StartSoundPath, soundSettings.SavedSoundPath })
                {
                    Log.Info($"DEBUG prepare {path}: {await sounds.PrepareAsync(path) ?? "ok"}");
                }

                sounds.Play(ClipSound.Start, soundSettings.StartSoundPreset, soundSettings.StartSoundPath, 0.3);
                await Task.Delay(1800);
                sounds.Play(ClipSound.Saved, soundSettings.SavedSoundPreset, soundSettings.SavedSoundPath, 0.3);
                await Task.Delay(1500);
            }

            switch (Get("--debug-meme"))
            {
                case "codecs":
                    ShowNoEncoder("debug: forced");
                    break;
                case "data" when _media is not null:
                    ShowClipGone(_media);
                    break;
            }

            switch (Get("--debug-export"))
            {
                case "copy":
                    await RunExportAsync(overwrite: false);
                    break;
                case "overwrite":
                    await RunExportAsync(overwrite: true);
                    break;
            }

            if (Get("--debug-screenshot-after") is { } after)
            {
                await Task.Delay(800);
                CaptureWindow(HostWindow!, after);
            }

            if (Get("--debug-meme-screenshot") is { } memeShot)
            {
                await Task.Delay(1300);
                var meme = Application.Current.Windows.OfType<MemeDialog>().LastOrDefault();
                if (meme is not null) CaptureWindow(meme, memeShot);
                else Log.Info("DEBUG no meme dialog to capture");
            }

            if (Get("--debug-settings-screenshot") is { } settingsShot)
            {
                App.Instance.ShowSettings();
                if (args.Contains("--debug-settings-tall") && App.Instance.OpenSettingsWindow is { } tall)
                {
                    tall.Top = 0;
                    tall.Height = 2100;
                }

                await Task.Delay(1500);
                if (Get("--debug-settings-search") is { } query && App.Instance.OpenSettingsWindow is { } searched) searched.SearchBox.Text = query;
                if (TryNumber(Get("--debug-settings-scroll"), out var offset)) App.Instance.OpenSettingsWindow?.Scroller.ScrollToVerticalOffset(offset);
                if (args.Contains("--debug-settings-bottom")) App.Instance.OpenSettingsWindow?.Scroller.ScrollToEnd();
                await Task.Delay(300);
                if (App.Instance.OpenSettingsWindow is { } settingsWindow) CaptureWindow(settingsWindow, settingsShot);
            }

            if (Get("--debug-about-screenshot") is { } aboutShot)
            {
                var about = new AboutWindow { Owner = Window.GetWindow(this) };
                about.Show();
                await Task.Delay(1200);
                CaptureWindow(about, aboutShot);
                about.Close();
            }

            Log.Info($"DEBUG status: {_vm.StatusText ?? "(none)"} | overlay={_vm.Overlay} {_vm.OverlayTitle} {_vm.OverlayMessage} {_vm.OverlayDetails}");
        }
        catch (Exception ex)
        {
            Log.Error("Debug hooks failed", ex);
        }

        if (args.Contains("--debug-exit")) Application.Current.Shutdown();
        else if (args.Contains("--debug-close-editor")) HostWindow?.Close();
    }

    internal static void CaptureWindow(Window window, string path)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        GetWindowRect(hwnd, out var rect);
        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;

        var screenDc = GetDC(IntPtr.Zero);
        var memDc = CreateCompatibleDC(screenDc);
        var bitmap = CreateCompatibleBitmap(screenDc, width, height);
        var previous = SelectObject(memDc, bitmap);
        try
        {
            PrintWindow(hwnd, memDc, 2);
            SelectObject(memDc, previous);
            var source = Imaging.CreateBitmapSourceFromHBitmap(bitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(source));
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            using var stream = File.Create(path);
            encoder.Save(stream);
            Log.Info($"DEBUG screenshot saved to {path}");
        }
        finally
        {
            DeleteObject(bitmap);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int width, int height);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);
}
#endif
