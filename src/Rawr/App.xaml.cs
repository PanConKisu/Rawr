using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Rawr.Core.Clips;
using Rawr.Core.Diagnostics;
using Rawr.Core.Localization;
using Rawr.Core.Settings;
using Rawr.Core.Streak;
using Rawr.Core.Tools;
using Rawr.Services;
using Rawr.Utils;
using Rawr.Themes;
using Rawr.ViewModels;

namespace Rawr;

public partial class App : Application
{
    private SingleInstance? _singleInstance;
    private HotkeyManager? _hotkeys;
    private HotkeyManager? _timelapseHotkeys;
    private HotkeyManager? _longHotkeys;
    private HotkeyManager? _screenshotHotkeys;
    private HoldWatcher? _hold;
    private HoldWatcher? _timelapseHold;
    private TrayIcon? _tray;
    private GameDetector? _games;
    private ShellWindow? _shell;
    private SettingsWindow? _settingsWindow;
    private DetectedGame? _detectedGame;
    private StreamDeckKey? _streamDeck;
    private DateTimeOffset _gameSince;
    private (string ExePath, string Name)? _gameName;
    private Core.Discord.DiscordPresence? _discord;
    private RecorderState _lastRecorderState = RecorderState.Off;

    public static App Instance => (App)Current;

    public AppSettings Settings { get; private set; } = new();

    public ClipsService Clips { get; private set; } = null!;

    public RecorderService? Recorder { get; private set; }

    public ErrorReporter? Reporter { get; private set; }

    public UpdateService Updates { get; } = new();

    public SceneService Scene { get; private set; } = null!;

    public SoundService? Sounds { get; private set; }

    private bool _startupSoundPlayed;

    public OverlayService Overlay { get; } = new();

    public DetectedGame? CurrentGame => Recorder?.GameActive == true ? _detectedGame : null;

    public DetectedGame? DetectedGame => Recorder?.GameActive == true ? null : _detectedGame;

    public bool GameOutOfFocus => CurrentGame is not null && _games?.IsGameOutOfFocus == true;

    public event Action? RecorderStatusChanged;

    public event Action<string>? ClipSaved;

    public event Action? StreakChanged;

    public event Action? AudioSettingsChanged;

    internal void DebugShowTrayMenu(System.Drawing.Point at) => _tray?.ShowMenu(at);

    public string HotkeyText => HotkeyGesture.TryParse(Settings.Recorder.Hotkey, out var gesture) ? gesture.ToString() : Settings.Recorder.Hotkey;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            Reporter?.Report("Crash", args.ExceptionObject as Exception, fatal: true);
            Log.Error("Unhandled exception", args.ExceptionObject as Exception);
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Error("Unobserved task exception", args.Exception);
            args.SetObserved();
        };

        var args = e.Args;
        var debugRun = args.Any(a => a.StartsWith("--debug-", StringComparison.Ordinal));
        var settingsPath = debugRun ? Arg(args, "--debug-settings") : null;
        IReadOnlyList<string> migrated = debugRun ? [] : LegacyMigration.MoveAppData();
        Settings = AppSettings.Load(settingsPath);
        Reporter = new ErrorReporter(() => !debugRun && Settings.SendErrorReports);
        StartUiWatchdog();
#if DEBUG
        if (args.Contains("--debug-report-test"))
        {
            var probe = new ErrorReporter(() => true);
            try
            {
                File.ReadAllText(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Rawr", "my clip with a secret name.mp4"));
            }
            catch (Exception ex)
            {
                probe.Report($"Could not open clip on {Environment.MachineName}", ex, fatal: true);
            }
        }

        if (args.Contains("--debug-ui-stalls"))
        {
            var last = Stopwatch.StartNew();
            var heartbeat = new DispatcherTimer(TimeSpan.FromMilliseconds(50), DispatcherPriority.Input, (_, _) =>
            {
                if (last.ElapsedMilliseconds > 250) Log.Info($"DEBUG UI stalled for {last.ElapsedMilliseconds} ms");
                last.Restart();
            }, Dispatcher);
            heartbeat.Start();
        }

        if (args.Contains("--debug-medal-scan"))
        {
            _ = Task.Run(() =>
            {
                var scan = Core.Import.MedalImport.Scan(Core.Import.MedalImport.FindDatabases());
                Log.Info($"DEBUG medal: {scan.Clips.Count} clips, {scan.Clips.Count(c => c.Title is not null)} titled, " +
                         $"{scan.Clips.Count(c => c.Favorite)} favorites, folders: {string.Join(", ", scan.Folders)}");
                foreach (var group in scan.Clips.GroupBy(c => c.Game ?? "(screen)").OrderByDescending(g => g.Count()))
                {
                    Log.Info($"DEBUG medal game {group.Key}: {group.Count()}");
                }

                foreach (var clip in scan.Clips.Where(c => c.Title is not null).Take(5))
                {
                    Log.Info($"DEBUG medal titled: {clip.Created:yyyy-MM-dd HH:mm} {clip.Game} \"{clip.Title}\" {Path.GetFileName(clip.Path)}");
                }
            });
        }

        if (Arg(args, "--debug-update-prepare") is { } fakeInstall)
        {
            _ = Task.Run(async () =>
            {
                var info = await Updates.CheckAsync();
                if (info is null)
                {
                    Log.Info("DEBUG update: none available");
                    return;
                }

                var work = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(fakeInstall))!, "update-work");
                var source = await UpdateService.PrepareAsync(info, fakeInstall, work, null);
                var files = source is not null && Directory.Exists(source) ? Directory.GetFiles(source, "*", SearchOption.AllDirectories).Length : 0;
                Log.Info($"DEBUG update {info.Tag}: source={source} files={files}");
            });
        }
#endif
        if (!debugRun)
        {
            foreach (var note in migrated) Log.Info(note);
            LegacyMigration.MigrateClipsFolder(Settings);
            Autostart.RemoveLegacy(Settings.StartWithWindows);
            Autostart.Apply(Settings.StartWithWindows);
        }
        OrganizeClips();
        if (settingsPath is not null)
        {
            ClipLibrary.ThumbnailDirectory = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(settingsPath))!, "thumbs");
        }

        Loc.Instance.SetLanguage(Settings.Language ?? AppLanguage.English);
        ApplyDebugAppearance(args);
        ThemeManager.Apply(Settings.Theme, Settings.Accent);
        ThemeManager.Changed += UpdateAppIcon;
        UpdateAppIcon();
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((sender, _) =>
        {
            if (sender is Window window && _windowIcon is not null) window.Icon = _windowIcon;
        }));
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        if (!debugRun)
        {
            _singleInstance = SingleInstance.TryAcquire(args);
            if (_singleInstance is null)
            {
                Shutdown();
                return;
            }

            _singleInstance.ArgumentsReceived += forwarded => Dispatcher.InvokeAsync(() => HandleArguments(forwarded));
            _singleInstance.StartListening();
            Reporter.BeginSession();
        }

        if (!debugRun) _streamDeck = new StreamDeckKey();
        else if (Arg(args, "--debug-streamdeck-key") is { } keyFolder) _streamDeck = new StreamDeckKey(keyFolder);
        Clips = new ClipsService(Settings);
        Scene = new SceneService(Dispatcher, Path.GetDirectoryName(Path.GetFullPath(Settings.FilePath ?? AppSettings.DefaultPath))!);
        Overlay.Enabled = Settings.ShowOverlay;
        Overlay.VisibleInCaptures = Settings.ShowOverlayInCaptures;
        Log.Info($"Rawr started ({string.Join(' ', args)})");

        var withRecorder = !debugRun || args.Contains("--debug-recorder");
        var file = FileArgument(args);
        var showSplash = file is null && !args.Contains("--tray") && (!debugRun || args.Contains("--debug-splash"));
        if (showSplash)
        {
            _ = StartWithSplashAsync(args, withRecorder);
            return;
        }

        _ = Clips.RefreshAsync();
        if (withRecorder) StartBackgroundServices();
        HandleArguments(args);
#if DEBUG
        if (Arg(args, "--debug-help-screenshot") is { } helpShot) _ = RecorderHelpWindow.DebugScreenshotAsync(helpShot, args.Contains("--debug-help-expand"));
#endif
    }

    private long? _lastRestartNotice;

    private bool ShouldNotifyRestart()
    {
        var now = Environment.TickCount64;
        if (_lastRestartNotice is { } last && now - last < 30 * 60_000) return false;
        _lastRestartNotice = now;
        return true;
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        if (_singleInstance is not null) Reporter?.EndSession();
        base.OnSessionEnding(e);
    }

    private System.Threading.Timer? _watchdogCheck;
    private DispatcherTimer? _watchdogBeat;

    private void StartUiWatchdog()
    {
        var watchdog = new UiWatchdog(Log.Warn, () => $"recorder {Recorder?.State.ToString() ?? "off"}");
        _watchdogBeat = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Normal,
            (_, _) => watchdog.Beat(Environment.TickCount64), Dispatcher);
        _watchdogBeat.Start();
        _watchdogCheck = new System.Threading.Timer(_ => watchdog.Check(Environment.TickCount64), null, 1000, 1000);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_singleInstance is not null) Reporter?.EndSession();
        _games?.Dispose();
        _discord?.Dispose();
        _streamDeck?.Clear();
        _tray?.Dispose();
        _hotkeys?.Dispose();
        _timelapseHotkeys?.Dispose();
        _longHotkeys?.Dispose();
        _screenshotHotkeys?.Dispose();
        Recorder?.FinishTimelapseOnExit();
        Recorder?.Dispose();
        Scene?.SaveNow();
        Settings.Save();
        _singleInstance?.Dispose();
        base.OnExit(e);
    }

    private async Task StartWithSplashAsync(string[] args, bool withRecorder)
    {
        var started = Stopwatch.StartNew();
        var splash = new SplashWindow(Settings.UserName);
        splash.Show();

        splash.Report(Loc.T("loading.settings"), 0.08);
        await Task.Delay(120);
        splash.Report(Loc.T("loading.ffmpeg"), 0.16);
        await Task.Run(ToolLocator.FindFfmpeg);
        splash.Report(Loc.T("loading.clips"), 0.24);
        await Clips.RefreshAsync();

        if (withRecorder)
        {
            var modules = 0;
            void OnProgress(string step) => splash.Report(step, 0.3 + 0.6 * Math.Min(1, ++modules / 9.0));
            StartBackgroundServices(beforeStart: recorder => recorder.Progress += OnProgress);
            if (Recorder is { } recorder)
            {
                for (var i = 0; i < 120 && recorder.State is RecorderState.Starting or RecorderState.Off && Settings.Recorder.Enabled; i++)
                {
                    await Task.Delay(100);
                }

                recorder.Progress -= OnProgress;
            }
        }

        splash.Report(Loc.T("loading.ready"), 1);
        var minimum = TimeSpan.FromMilliseconds(1600) - started.Elapsed;
        if (minimum > TimeSpan.Zero) await Task.Delay(minimum);

#if DEBUG
        if (Arg(args, "--debug-splash-screenshot") is { } shot)
        {
            await Task.Delay(300);
            Rawr.EditorView.CaptureWindow(splash, shot);
        }

        if (args.Contains("--debug-splash")) splash.AnswerForDebug(Arg(args, "--debug-splash-name") ?? string.Empty);
#endif

        await splash.Answered;
        if (splash.EnteredName is { } name)
        {
            Settings.UserName = name;
            Settings.Save();
        }

        HandleArguments(args);
        await splash.FadeOutAsync();
    }

    public void ShowEditor(string? file = null)
    {
        EnsureShell(ShellPage.Home).ShowEditor(file);
    }

    public void ShowShell(ShellPage page = ShellPage.Home)
    {
        var shell = EnsureShell(page);
        if (shell.Page != page || shell.IsEditorOpen) shell.Navigate(page);
    }

    private ShellWindow EnsureShell(ShellPage page)
    {
        if (_shell is null)
        {
            _shell = new ShellWindow(page);
            _shell.Closed += (_, _) =>
            {
                _shell = null;
                OnWindowClosed();
            };
            _shell.Show();
        }

        if (_shell.WindowState == WindowState.Minimized) _shell.WindowState = WindowState.Normal;
        _shell.Activate();
        return _shell;
    }

    public SettingsWindow? OpenSettingsWindow => _settingsWindow;

    public void ShowSettings()
    {
        if (_settingsWindow is null)
        {
            _settingsWindow = new SettingsWindow();
            var owner = _shell is { IsVisible: true } ? _shell : null;
            if (owner is { IsVisible: true }) _settingsWindow.Owner = owner;
            _settingsWindow.Closed += (_, _) => _settingsWindow = null;
            _settingsWindow.Show();
        }

        _settingsWindow.Activate();
    }

    public async Task ApplySettingsAsync()
    {
        Settings.Save();
        Autostart.Apply(Settings.StartWithWindows);
        RegisterHotkey();
        PrepareCustomSounds();
        Overlay.Enabled = Settings.ShowOverlay;
        Overlay.VisibleInCaptures = Settings.ShowOverlayInCaptures;
        RefreshStatus();
        await Clips.RefreshAsync();
        UpdateGameDetector();
        if (Recorder is not null) await Recorder.ApplyAsync(Settings.Recorder);
        AudioSettingsChanged?.Invoke();
    }

    public async void ShowCaptureSource()
    {
        var dialog = new CaptureSourceWindow(Settings.Recorder);
        if (_shell is { IsVisible: true }) dialog.Owner = _shell;
        if (dialog.ShowDialog() != true) return;
        dialog.ApplyTo(Settings.Recorder);
        await ApplySettingsAsync();
    }

    public void SuspendHotkey()
    {
        _hotkeys?.Unregister();
        _timelapseHotkeys?.Unregister();
        _longHotkeys?.Unregister();
        _screenshotHotkeys?.Unregister();
    }

    public void ResumeHotkey() => RegisterHotkey();

    public string TimelapseHotkeyText =>
        HotkeyGesture.TryParse(Settings.Recorder.TimelapseHotkey, out var gesture) ? gesture.ToString() : Settings.Recorder.TimelapseHotkey;

    public void ToggleTimelapse()
    {
        if (Recorder is null) return;
        Log.Info(Recorder.IsTimelapseActive ? "Timelapse stop requested" : "Timelapse start requested");
        _ = Recorder.ToggleTimelapseAsync();
    }

    private void OnTimelapseHotkey()
    {
        if (Recorder is null) return;
        var hold = Settings.Recorder.TimelapseHoldSeconds;
        if (Recorder.IsTimelapseActive || hold <= 0 || _timelapseHold is null
            || !HotkeyGesture.TryParse(Settings.Recorder.TimelapseHotkey, out var gesture))
        {
            ToggleTimelapse();
            return;
        }

        _timelapseHold.Watch(gesture.Key, TimeSpan.FromSeconds(Math.Min(hold, 10)), () => { }, ToggleTimelapse);
    }

    public async Task TakeScreenshotAsync()
    {
        var settings = Settings.Recorder;
        var source = CurrentClipSource();
        var stem = ClipNames.Stem(source.Kind == ClipSourceKind.Screen ? "Desktop" : source.Name, DateTime.Now);
        try
        {
            var path = await ScreenshotService.CaptureAsync(ClipFolders.Screenshots(settings.ResolvedClipsFolder), stem);
            Log.Info($"Screenshot saved to {path}");
            ClipSourceStore.Write(path, source);
            Clips.ScheduleRefresh();
            if (settings.PlaySounds) Sounds?.Play(ClipSound.Saved, settings.SavedSoundPreset, settings.SavedSoundPath, settings.SoundVolume);
            if (Overlay.Enabled) Overlay.ShowScreenshotSaved();
            else _tray?.Notify(Loc.T("screenshot.saved.title"), Loc.F("screenshot.saved.body", Path.GetFileName(path)), () => RevealFile(path));
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Log.Warn($"Could not take a screenshot: {ex.Message}");
            _tray?.Notify("Rawr", Loc.F("screenshot.failed", ex.Message));
        }
    }

    private static void RevealFile(string path)
    {
        if (File.Exists(path)) Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
    }

    public void OpenClipsFolder()
    {
        var folder = Settings.Recorder.ResolvedClipsFolder;
        Directory.CreateDirectory(folder);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
    }

    public string LongHotkeyText => HotkeyGesture.TryParse(Settings.Recorder.LongRecordingHotkey, out var gesture)
        ? gesture.ToString()
        : Settings.Recorder.LongRecordingHotkey;

    private bool LongUsesClipHotkey =>
        HotkeyGesture.TryParse(Settings.Recorder.LongRecordingHotkey, out var hold)
        && HotkeyGesture.TryParse(Settings.Recorder.Hotkey, out var clip)
        && hold.ToString() == clip.ToString();

    private TimeSpan HoldTime => TimeSpan.FromSeconds(Math.Clamp(Settings.Recorder.LongRecordingHoldSeconds, 0.5, 10));

    private void OnClipHotkey()
    {
        if (Settings.Recorder.LongRecordingEnabled && LongUsesClipHotkey && _hold is not null
            && HotkeyGesture.TryParse(Settings.Recorder.Hotkey, out var gesture))
        {
            _hold.Watch(gesture.Key, HoldTime, SaveClipNow, ToggleLongRecording);
            return;
        }

        SaveClipNow();
    }

    private void OnLongHotkey()
    {
        if (_hold is null || !HotkeyGesture.TryParse(Settings.Recorder.LongRecordingHotkey, out var gesture)) return;
        _hold.Watch(gesture.Key, HoldTime, () => { }, ToggleLongRecording);
    }

    public void ToggleLongRecording()
    {
        if (Recorder is not null) _ = Recorder.ToggleLongRecordingAsync();
    }

    public void SaveClipNow()
    {
        if (Recorder is not null) _ = Recorder.SaveClipAsync();
    }

    public void ToggleRecording()
    {
        if (Recorder is null) return;
        Settings.Recorder.Enabled = Recorder.State is RecorderState.Off or RecorderState.Error;
        Settings.Save();
        UpdateGameDetector();
        _ = Recorder.ApplyAsync(Settings.Recorder, forceRestart: true);
    }

    public void RecordActivity()
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        if (Settings.Streak.LastActive == today) return;

        var spent = StreakTracker.RecordActivity(Settings.Streak, today);
        if (spent > 0) Log.Info($"Streak kept with {spent} siesta(s)");
        Settings.Save();
        StreakChanged?.Invoke();
    }

    public void ExitApp() => Shutdown();

#if DEBUG
    internal void DebugFakeGame(string name)
    {
        _detectedGame = new DetectedGame(0, $@"C:\Games\{name}.exe", name, string.Empty);
        RefreshStatus();
    }

    internal void DebugFocusProcess(int pid)
    {
        GameDetector.DebugAnyForeground = Environment.GetCommandLineArgs().Contains("--debug-any-foreground");
        if (GameDetector.FromProcess(pid) is not { } game || Recorder is null) return;
        Log.Info($"DEBUG focusing {game.ExeName} ({game.Title} / {game.WindowClass})");
        _games?.Follow(game);
    }
#endif

    private void StartBackgroundServices(Action<RecorderService>? beforeStart = null)
    {
        _discord = new Core.Discord.DiscordPresence(System.Reflection.Assembly.GetEntryAssembly()?
            .GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
            .OfType<System.Reflection.AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "DiscordClientId")?.Value);
        Sounds = new SoundService();
        PrepareCustomSounds();
        PlayStartupSound();
        Recorder = new RecorderService(Dispatcher);
        Scene.Recorder = Recorder;
        Recorder.OverlayProvider = Scene.BuildSpecs;
        beforeStart?.Invoke(Recorder);
        Recorder.StateChanged += OnRecorderStateChanged;
        Recorder.SaveStarted += OnSaveStarted;
        Recorder.SavingChanged += UpdateAppIcon;
        Recorder.OverloadedChanged += OnOverloadedChanged;
        Recorder.EarlierPartSaved += OnEarlierPartSaved;
        Recorder.ClipSaved += OnClipSaved;
        Recorder.SaveFailed += message => _tray?.Notify(Loc.T("clip.failed.title"), message);
        Recorder.Recovered += () =>
        {
            Overlay.ShowWarning(Loc.T("rec.recovered.title"), Loc.T("rec.recovered.card"));
            if (ShouldNotifyRestart()) _tray?.Notify(Loc.T("rec.recovered.title"), Loc.T("rec.recovered.body"));
        };
        Recorder.QualityChanged += change =>
        {
            if (change == QualityChange.Lowered && Recorder?.LoweredSummary is { } summary)
            {
                _tray?.Notify(Loc.T("adaptive.lowered.title"), Loc.F("adaptive.lowered.body", summary));
            }

            RefreshStatus();
        };
        Recorder.EncoderBehind += action =>
        {
            if (Recorder is { } recorder)
            {
                var lowered = action == BacklogAction.Lower;
                Overlay.ShowWarning(Loc.T("rec.behind.title"), Loc.T(lowered ? "rec.behind.card.lowered" : "rec.behind.card.warning"));
                _tray?.Notify(Loc.T("rec.behind.title"), Loc.F(lowered ? "rec.behind.lowered" : "rec.behind.warning", recorder.RecordingSummary));
            }

            RefreshStatus();
        };
        Recorder.NoCompatibleEncoder += details => MemeDialog.Present(
            MemeKind.NoCodecs, Loc.T("meme.noEncoder.title"), Loc.T("meme.noEncoder.recorder"), details, _shell);
        Recorder.GameHooked += hookedExe =>
        {
            Overlay.ShowGame(_detectedGame?.Icon);
            if (_games?.IsGameOutOfFocus == true) _ = Recorder.SetGameOutOfFocusAsync(true);
            RefreshStatus();
        };
        Recorder.GameUnhooked += () =>
        {
            if (Recorder?.State == RecorderState.Recording && _detectedGame is null) Overlay.ShowScreen();
            RefreshStatus();
        };

        _games = new GameDetector();
        _games.GameStarted += game =>
        {
            _detectedGame = game;
            _gameSince = DateTimeOffset.UtcNow;
            if (Recorder is not null) _ = Recorder.FocusGameAsync(game);
            RefreshStatus();
        };
        _games.GameEnded += ended =>
        {
            _detectedGame = null;
            if (Recorder is not null) _ = Recorder.FocusScreenAsync();
            RefreshStatus();
        };
        _games.GameScreenChanged += monitor =>
        {
            if (Recorder is not null) _ = Recorder.SetGameMonitorAsync(monitor);
        };
        _games.GameFocusChanged += outOfFocus =>
        {
            if (Recorder is not null) _ = Recorder.SetGameOutOfFocusAsync(outOfFocus);
            RefreshStatus();
        };

        _hotkeys = new HotkeyManager();
        _hotkeys.Pressed += OnClipHotkey;
        _longHotkeys = new HotkeyManager();
        _longHotkeys.Pressed += OnLongHotkey;
        _hold = new HoldWatcher(Dispatcher);
        Recorder.LongRecordingStarted += () =>
        {
            var settings = Settings.Recorder;
            if (settings.PlaySounds) Sounds?.Play(ClipSound.Start, settings.StartSoundPreset, settings.StartSoundPath, settings.SoundVolume);
            if (Overlay.Enabled) Overlay.ShowLongRecordingStarted(LongHotkeyText, settings.LongRecordingHoldSeconds);
            else _tray?.Notify(Loc.T("long.started.title"), Loc.F("long.started.sub", LongHotkeyText, settings.LongRecordingHoldSeconds));
            RefreshStatus();
        };
        Recorder.LongRecordingSaved += (path, length, startedAt) =>
        {
            var source = CurrentClipSource();
            path = NameClip(path, source, startedAt);
            ClipSourceStore.Write(path, source);
            var settings = Settings.Recorder;
            if (settings.PlaySounds) Sounds?.Play(ClipSound.Saved, settings.SavedSoundPreset, settings.SavedSoundPath, settings.SoundVolume);
            if (Overlay.Enabled) Overlay.ShowLongRecordingSaved(length);
            _tray?.Notify(Loc.T("long.saved.title"), Loc.F("long.saved.body", Path.GetFileName(path), Utils.TimeFormat.Spoken(length)),
                () => ShowEditor(path));
            RecordActivity();
            Clips.ScheduleRefresh();
            RefreshStatus();
        };
        Recorder.LongRecordingFailed += message =>
        {
            _tray?.Notify(Loc.T("long.failed.title"), message);
            RefreshStatus();
        };
        _timelapseHotkeys = new HotkeyManager();
        _timelapseHotkeys.Pressed += OnTimelapseHotkey;
        _timelapseHold = new HoldWatcher(Dispatcher);
        _screenshotHotkeys = new HotkeyManager();
        _screenshotHotkeys.Pressed += () => _ = TakeScreenshotAsync();
        Recorder.TimelapseStarted += () =>
        {
            if (Overlay.Enabled) Overlay.ShowTimelapseStarted(TimelapseHotkeyText);
            else _tray?.Notify(Loc.T("timelapse.started.title"), Loc.F("timelapse.started.sub", TimelapseHotkeyText));
            RefreshStatus();
        };
        Recorder.TimelapseSaved += (path, real, result) =>
        {
            var source = CurrentClipSource();
            path = FileClip(path, source);
            ClipSourceStore.Write(path, source);
            if (Overlay.Enabled) Overlay.ShowTimelapseSaved(real, result);
            _tray?.Notify(Loc.T("timelapse.saved.title"),
                Loc.F("timelapse.saved.body", Path.GetFileName(path), Utils.TimeFormat.Spoken(real), Utils.TimeFormat.Spoken(result)),
                () => ShowEditor(path));
            RecordActivity();
            Clips.ScheduleRefresh();
            RefreshStatus();
        };
        Recorder.TimelapseFailed += message =>
        {
            _tray?.Notify(Loc.T("timelapse.failed.title"), message);
            RefreshStatus();
        };
        RegisterHotkey();

        _tray = new TrayIcon(AppIcon.TrayIcon(IconColor()));
        _tray.SaveRequested += SaveClipNow;
        _tray.TimelapseRequested += ToggleTimelapse;
        _tray.LongRecordingRequested += ToggleLongRecording;
        _tray.OpenHomeRequested += () => ShowShell(ShellPage.Home);
        _tray.OpenGalleryRequested += () => ShowShell(ShellPage.Clips);
        _tray.OpenEditorRequested += () => ShowEditor();
        _tray.OpenFolderRequested += OpenClipsFolder;
        _tray.SettingsRequested += ShowSettings;
        _tray.ToggleRecordingRequested += ToggleRecording;
        _tray.ExitRequested += ExitApp;
        Loc.Instance.LanguageChanged += RefreshStatus;
        RefreshStatus();

        UpdateGameDetector();
        _ = Recorder.ApplyAsync(Settings.Recorder);
        StartUpdateChecks();
        _ = Task.Delay(TimeSpan.FromSeconds(20)).ContinueWith(_ => Reporter?.SendPendingAsync(), TaskScheduler.Default);
        var previous = Settings.LastVersion;
        var debugRun = Environment.GetCommandLineArgs().Any(a => a.StartsWith("--debug-", StringComparison.Ordinal));
        if (!debugRun && previous != UpdateService.CurrentVersionText)
        {
            Settings.LastVersion = UpdateService.CurrentVersionText;
            Settings.Save();
        }

        if (Environment.GetCommandLineArgs().Contains("--updated") || (!debugRun && previous is not null && previous != UpdateService.CurrentVersionText))
        {
            _justUpdated = true;
            _tray?.Notify(Loc.T("update.done.title"), Loc.F("update.done.body", UpdateService.CurrentVersionText));
        }
    }

    private DispatcherTimer? _updateTimer;
    private bool _installingUpdate;
    private bool _justUpdated;

    private void StartUpdateChecks()
    {
        if (!UpdateService.IsConfigured) return;
        var debugRun = Environment.GetCommandLineArgs().Any(a => a.StartsWith("--debug-", StringComparison.Ordinal));
        Updates.AvailableChanged += OnUpdateAvailable;
        _updateTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(45) };
        _updateTimer.Tick += async (_, _) =>
        {
            _updateTimer.Interval = TimeSpan.FromHours(6);
            if (Settings.CheckForUpdates) await Updates.CheckAsync();
            if (!debugRun && (Settings.CheckForUpdates || _justUpdated))
            {
                await UpdateService.UpdateStreamDeckPluginAsync(StreamDeckPlugin.DefaultFolder, UpdateService.CurrentVersion, UpdateService.StreamDeckPackageUrl);
            }
        };
        _updateTimer.Start();
    }

    private void OnUpdateAvailable()
    {
        RecorderStatusChanged?.Invoke();
        if (Updates.Available is not { } update || update.Version.ToString(3) == Settings.SkippedVersion) return;
        _tray?.Notify(Loc.F("update.available.title", update.Version.ToString(3)), Loc.T("update.available.body"), () => _ = InstallUpdateAsync());
    }

    public UpdateInfo? OfferedUpdate => Updates.Available is { } update && update.Version.ToString(3) != Settings.SkippedVersion ? update : null;

    public double? UpdateProgress { get; private set; }

    public async Task InstallUpdateAsync()
    {
        if (_installingUpdate || Updates.Available is not { } update) return;
        var owner = Windows.OfType<Window>().FirstOrDefault(w => w.IsActive && w.IsVisible)
                    ?? (_shell is { IsVisible: true } ? _shell : null);
        var answer = UpdatePromptWindow.Ask(update.Version.ToString(3), UpdateService.CurrentVersionText, owner);
        if (answer == UpdateChoice.Skip)
        {
            Settings.SkippedVersion = update.Version.ToString(3);
            Settings.Save();
            RecorderStatusChanged?.Invoke();
            return;
        }

        if (answer != UpdateChoice.Install) return;
        _installingUpdate = true;
        try
        {
            UpdateProgress = 0;
            RecorderStatusChanged?.Invoke();
            var progress = new Progress<double>(p =>
            {
                UpdateProgress = p;
                RecorderStatusChanged?.Invoke();
            });
            if (await Updates.InstallAsync(update, progress)) ExitApp();
        }
        catch (Exception ex)
        {
            Log.Error("Could not install the update", ex);
            _tray?.Notify(Loc.T("update.failed.title"), Loc.T("update.failed.body"));
            UpdateService.OpenPage(update.PageUrl);
        }
        finally
        {
            _installingUpdate = false;
            UpdateProgress = null;
            RecorderStatusChanged?.Invoke();
        }
    }

    private void UpdateGameDetector()
    {
        if (_games is null) return;
        var wanted = Settings.Recorder.Enabled && Settings.Recorder.AutoGameFocus;
        if (wanted && !_games.IsRunning) _games.Start();
        else if (!wanted && _games.IsRunning) _games.Stop();
    }

    private void PlayStartupSound()
    {
        if (_startupSoundPlayed || Sounds is null) return;
        _startupSoundPlayed = true;
        if (Environment.GetCommandLineArgs().Any(a => a.StartsWith("--debug-", StringComparison.Ordinal))) return;
        var settings = Settings.Recorder;
        if (settings.PlayStartupSound) Sounds.Play(ClipSound.Startup, settings.StartupSoundPreset, settings.StartupSoundPath, settings.SoundVolume);
    }

    private void PrepareCustomSounds()
    {
        if (Sounds is null) return;
        _ = Sounds.PrepareAsync(Settings.Recorder.StartSoundPath);
        _ = Sounds.PrepareAsync(Settings.Recorder.SavedSoundPath);
        _ = Sounds.PrepareAsync(Settings.Recorder.StartupSoundPath);
    }

    private void RegisterHotkey()
    {
        if (_hotkeys is null) return;
        if (!HotkeyGesture.TryParse(Settings.Recorder.Hotkey, out var gesture) || !_hotkeys.Register(gesture))
        {
            _tray?.Notify("Rawr", Loc.F("hotkey.failed", Settings.Recorder.Hotkey));
            Log.Warn($"Could not register hotkey '{Settings.Recorder.Hotkey}'");
        }

        if (_timelapseHotkeys is not null
            && (!HotkeyGesture.TryParse(Settings.Recorder.TimelapseHotkey, out var lapse) || !_timelapseHotkeys.Register(lapse)))
        {
            _tray?.Notify("Rawr", Loc.F("hotkey.timelapse.failed", Settings.Recorder.TimelapseHotkey));
            Log.Warn($"Could not register timelapse hotkey '{Settings.Recorder.TimelapseHotkey}'");
        }

        _screenshotHotkeys?.Unregister();
        if (_screenshotHotkeys is not null && !string.IsNullOrWhiteSpace(Settings.Recorder.ScreenshotHotkey)
            && (!HotkeyGesture.TryParse(Settings.Recorder.ScreenshotHotkey, out var shot) || !_screenshotHotkeys.Register(shot)))
        {
            _tray?.Notify("Rawr", Loc.F("hotkey.screenshot.failed", Settings.Recorder.ScreenshotHotkey));
            Log.Warn($"Could not register screenshot hotkey '{Settings.Recorder.ScreenshotHotkey}'");
        }

        _longHotkeys?.Unregister();
        if (_longHotkeys is not null && Settings.Recorder.LongRecordingEnabled && !LongUsesClipHotkey
            && (!HotkeyGesture.TryParse(Settings.Recorder.LongRecordingHotkey, out var hold) || !_longHotkeys.Register(hold)))
        {
            _tray?.Notify("Rawr", Loc.F("hotkey.long.failed", Settings.Recorder.LongRecordingHotkey));
            Log.Warn($"Could not register long recording hotkey '{Settings.Recorder.LongRecordingHotkey}'");
        }
    }

    private void OnRecorderStateChanged()
    {
        var state = Recorder?.State ?? RecorderState.Off;
        if (state == RecorderState.Recording && _lastRecorderState != RecorderState.Recording && Recorder?.RestartingOnItsOwn != true) Overlay.ShowReady();
        _lastRecorderState = state;
        RefreshStatus();
    }

    private void OnSaveStarted(int secondsAfter)
    {
        var settings = Settings.Recorder;
        if (settings.PlaySounds) Sounds?.Play(ClipSound.Start, settings.StartSoundPreset, settings.StartSoundPath, settings.SoundVolume);
        if (Overlay.Enabled)
        {
            if (secondsAfter > 3) Overlay.ShowCountdown(secondsAfter);
        }
        else if (secondsAfter > 0)
        {
            _tray?.Notify("Rawr", Loc.F("clip.saving", secondsAfter));
        }
    }

    private ClipSource CurrentClipSource()
    {
        if (CurrentGame is { } game) return new ClipSource(ClipSourceKind.Game, OpenWindows.AppName(game.ExePath), game.ExePath);
        var recorder = Settings.Recorder;
        if (recorder.UsesWindow)
        {
            return new ClipSource(ClipSourceKind.Window, OpenWindows.AppName(recorder.WindowExecutable!), recorder.WindowExecutable);
        }

        var screens = RecorderService.ChosenScreens(recorder).Select(s => Utils.ScreenNumber.Of(s.DeviceName));
        return new ClipSource(ClipSourceKind.Screen, string.Join(" + ", screens));
    }

    private void OnEarlierPartSaved(string path)
    {
        ClipSourceStore.Write(path, CurrentClipSource());
        path = FileClip(path, CurrentClipSource());
        _tray?.Notify(Loc.T("rec.earlier.title"), Loc.F("rec.earlier.body", Path.GetFileName(path)), () => ShowEditor(path));
        Clips.ScheduleRefresh();
    }

    private void OnClipSaved(string path)
    {
        var source = CurrentClipSource();
        path = NameClip(path, source);
        ClipSourceStore.Write(path, source);
        var settings = Settings.Recorder;
        if (settings.PlaySounds) Sounds?.Play(ClipSound.Saved, settings.SavedSoundPreset, settings.SavedSoundPath, settings.SoundVolume);

        if (Overlay.Enabled)
        {
            Overlay.ShowSaved(Recorder?.RecordingHeight ?? 1080);
        }
        else
        {
            var size = File.Exists(path) ? EditorViewModel.FormatSize(new FileInfo(path).Length) : string.Empty;
            _tray?.Notify(Loc.T("clip.saved.title"), Loc.F("clip.saved.body", Path.GetFileName(path), size), () => ShowEditor(path));
        }

        RecordActivity();
        Clips.ScheduleRefresh();
        ClipSaved?.Invoke(path);
        if (settings.OpenEditorAfterSave) ShowEditor(path);
    }

    private void OrganizeClips()
    {
        var moved = ClipFolders.Organize(Settings.Recorder.ResolvedClipsFolder, ["edited", "editado"]);
        if (moved.Count == 0) return;
        for (var i = 0; i < Settings.Favorites.Count; i++)
        {
            if (moved.TryGetValue(Settings.Favorites[i], out var to)) Settings.Favorites[i] = to;
        }

        Settings.Save();
    }

    private string FileClip(string path, ClipSource source) =>
        File.Exists(path) ? ClipFolders.MoveInto(path, ClipFolders.ForSource(Settings.Recorder.ResolvedClipsFolder, source)) : path;

    private string NameClip(string path, ClipSource source, DateTime? time = null)
    {
        path = FileClip(path, source);
        var folder = Path.GetDirectoryName(path);
        if (folder is null || !File.Exists(path)) return path;
        var stem = ClipNames.Stem(source.Kind == ClipSourceKind.Screen ? "Desktop" : source.Name, time ?? DateTime.Now);
        var target = ClipNames.Unique(folder, stem, Path.GetExtension(path), current: path);
        if (string.Equals(target, path, StringComparison.OrdinalIgnoreCase)) return path;
        try
        {
            File.Move(path, target);
            return target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Could not rename {Path.GetFileName(path)}: {ex.Message}");
            return path;
        }
    }

    private void RefreshStatus()
    {
        if (Recorder is not null)
        {
            var seconds = Settings.Recorder.SecondsBefore + Settings.Recorder.SecondsAfter;
            _tray?.Update(Recorder.State, HotkeyText, seconds, Recorder.Error, Recorder.IsTimelapseRunning, TimelapseHotkeyText,
                Recorder.IsLongRecording, Settings.Recorder.LongRecordingEnabled ? LongHotkeyText : null);
        }

        UpdateAppIcon();
        UpdateDiscordPresence();
        UpdateStreamDeckKey();

        RecorderStatusChanged?.Invoke();
    }

    private void UpdateStreamDeckKey()
    {
        if (_streamDeck is null || Recorder is null) return;
        var theme = $"{Settings.Theme}-{Settings.Accent}";
        System.Windows.Media.ImageSource? Logo() => TryFindResource("AppLogo") as System.Windows.Media.ImageSource;
        if (_detectedGame is { } game)
        {
            _streamDeck.Update(Recorder.State, KeySource.Game, game.ExePath, theme, () => game.Icon ?? OpenWindows.IconOf(game.ExePath), Logo);
        }
        else if (Settings.Recorder is { UsesWindow: true, WindowExecutable: { } window })
        {
            _streamDeck.Update(Recorder.State, KeySource.Window, window, theme, () => OpenWindows.IconOf(window), Logo);
        }
        else
        {
            _streamDeck.Update(Recorder.State, KeySource.Screen, null, theme, () => null, Logo);
        }
    }

    public bool DiscordPresenceAvailable => _discord?.IsConfigured == true;

    private void UpdateDiscordPresence()
    {
        if (_discord is null) return;
        if (!Settings.ShowDiscordPresence || Recorder?.State != RecorderState.Recording || _detectedGame is not { } game)
        {
            _discord.Show(null);
            return;
        }

        if (_gameName is not { } cached || !string.Equals(cached.ExePath, game.ExePath, StringComparison.OrdinalIgnoreCase))
        {
            cached = (game.ExePath, OpenWindows.AppName(game.ExePath));
            _gameName = cached;
        }

        if (_gameSince == default) _gameSince = DateTimeOffset.UtcNow;
        var icons = DiscordIcons;
        _discord.Show(new Core.Discord.PresenceInfo(
            $"{cached.Name} with Rawr",
            "Recording",
            _gameSince)
        {
            GameName = cached.Name,
            GameIcon = icons?.Find(game.ExePath),
            AppIcon = icons?.AppIcon,
        });
    }

    private Core.Discord.DiscordGameIcons? _discordIcons;
    private static System.Net.Http.HttpClient? _discordHttp;

    private Core.Discord.DiscordGameIcons? DiscordIcons
    {
        get
        {
            if (_discordIcons is not null || _discord is not { IsConfigured: true } discord) return _discordIcons;
            _discordHttp ??= new System.Net.Http.HttpClient { Timeout = TimeSpan.FromMinutes(2) };
            _discordHttp.DefaultRequestHeaders.UserAgent.TryParseAdd($"Rawr/{UpdateService.CurrentVersionText}");
            _discordIcons = new Core.Discord.DiscordGameIcons(
                Path.Combine(Core.AppPaths.Local, "discord-games.json"), discord.ClientId,
                (url, ct) => _discordHttp.GetStreamAsync(url, ct));
            _ = LoadDiscordIconsAsync(_discordIcons);
            return _discordIcons;
        }
    }

    private async Task LoadDiscordIconsAsync(Core.Discord.DiscordGameIcons icons)
    {
        await Task.Run(() => icons.LoadAsync());
        UpdateDiscordPresence();
    }

    private System.Windows.Media.ImageSource? _windowIcon;
    private System.Windows.Media.Color? _iconColor;

    public System.Windows.Media.Color IconColor() => Settings.IconColor == IconColorMode.Status
        ? AppIcon.ColorOf(AppIcon.StateOf(Recorder))
        : AppIcon.AccentOf(Settings.Accent);

    private DispatcherTimer? _blink;
    private bool _warningShown;

    public void UpdateAppIcon()
    {
        var overloaded = Recorder is { Overloaded: true };
        var warning = overloaded && _warningShown;
        var color = overloaded ? AppIcon.Overload : IconColor();
        var key = warning ? System.Windows.Media.Colors.Transparent : color;
        if (_iconColor == key) return;
        _iconColor = key;
        _windowIcon = warning ? AppIcon.Warning() : AppIcon.Tinted(color, 64);
        foreach (Window window in Windows) window.Icon = _windowIcon;
        _tray?.SetIcon(warning ? AppIcon.TrayWarningIcon() : AppIcon.TrayIcon(color));
    }

    private void OnOverloadedChanged()
    {
        _blink ??= new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) =>
        {
            _warningShown = !_warningShown;
            UpdateAppIcon();
        }, Dispatcher);

        _warningShown = false;
        if (Recorder is { Overloaded: true }) _blink.Start();
        else _blink.Stop();
        UpdateAppIcon();
    }

    public const string SaveClipArgument = "--save-clip";

    private void HandleArguments(string[] args)
    {
        if (args.Contains(SaveClipArgument))
        {
            Log.Info($"Save clip requested from outside Rawr (recorder {Recorder?.State.ToString() ?? "not started"})");
            SaveClipNow();
            return;
        }

        var file = FileArgument(args);
        if (file is not null) ShowEditor(file);
        else if (!args.Contains("--tray")) ShowShell(ShellPage.Home);
    }

    private static string? FileArgument(string[] args) =>
        args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal) && File.Exists(a)
                                 && Rawr.EditorView.SupportedExtensions.Contains(Path.GetExtension(a)));

    private static string? Arg(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    private void ApplyDebugAppearance(string[] args)
    {
        if (Arg(args, "--debug-theme") is { } theme && Enum.TryParse<AppTheme>(theme, true, out var t)) Settings.Theme = t;
        if (Arg(args, "--debug-accent") is { } accent && Enum.TryParse<AccentColor>(accent, true, out var a)) Settings.Accent = a;
        if (Arg(args, "--debug-language") is { } language && Enum.TryParse<AppLanguage>(language, true, out var l)) Loc.Instance.SetLanguage(l);
    }

    private void OnWindowClosed()
    {
        if (_shell is not null) return;
        if (_tray is null)
        {
            Shutdown();
            return;
        }

        if (!Settings.TrayHintShown && Recorder?.State == RecorderState.Recording)
        {
            Settings.TrayHintShown = true;
            Settings.Save();
            _tray.Notify(Loc.T("tray.stillRunning.title"), Loc.F("tray.stillRunning.body", HotkeyText));
        }
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error("Unhandled UI exception", e.Exception);
        MessageBox.Show(Loc.F("app.crash", e.Exception.Message, Log.LogFile), "Rawr",
            MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
