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
    private HoldWatcher? _hold;
    private TrayIcon? _tray;
    private GameDetector? _games;
    private ShellWindow? _shell;
    private SettingsWindow? _settingsWindow;
    private DetectedGame? _detectedGame;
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

    public Core.Accounts.IAccountService Accounts { get; private set; } = new Core.Accounts.OfflineAccountService();

    public string? SignedInAs { get; private set; }

    public event Action? AccountChanged;

    public void CompleteSignIn(string displayName, string username, bool remember)
    {
        SignedInAs = displayName;
        Settings.RememberedAccount = remember ? username : null;
        Settings.Save();
        AccountChanged?.Invoke();
    }

    public void SignOut()
    {
        SignedInAs = null;
        AccountChanged?.Invoke();
    }

    private const int PictureSize = 256;
    private System.Windows.Media.ImageSource? _profilePicture;
    private bool _profilePictureLoaded;

    private string ProfilePicturePath =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(Settings.FilePath ?? AppSettings.DefaultPath))!, "profile.png");

    public System.Windows.Media.ImageSource? ProfilePicture
    {
        get
        {
            if (_profilePictureLoaded) return _profilePicture;
            _profilePictureLoaded = true;
            try
            {
                _profilePicture = File.Exists(ProfilePicturePath) ? LoadPicture(ProfilePicturePath) : null;
            }
            catch (Exception ex) when (ex is IOException or NotSupportedException or FileFormatException or UnauthorizedAccessException)
            {
                Log.Warn($"Could not load the profile picture: {ex.Message}");
                _profilePicture = null;
            }

            return _profilePicture;
        }
    }

    public bool SetProfilePicture(string? sourcePath)
    {
        try
        {
            if (sourcePath is null)
            {
                if (File.Exists(ProfilePicturePath)) File.Delete(ProfilePicturePath);
            }
            else
            {
                var source = LoadPicture(sourcePath) as System.Windows.Media.Imaging.BitmapSource
                             ?? throw new NotSupportedException("not a bitmap");
                var side = Math.Min(source.PixelWidth, source.PixelHeight);
                var square = new System.Windows.Media.Imaging.CroppedBitmap(source,
                    new Int32Rect((source.PixelWidth - side) / 2, (source.PixelHeight - side) / 2, side, side));
                var scale = (double)PictureSize / side;
                var scaled = new System.Windows.Media.Imaging.TransformedBitmap(square, new System.Windows.Media.ScaleTransform(scale, scale));
                var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(scaled));
                Directory.CreateDirectory(Path.GetDirectoryName(ProfilePicturePath)!);
                using var file = File.Create(ProfilePicturePath);
                encoder.Save(file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                                       or FileFormatException or ArgumentException or InvalidOperationException)
        {
            Log.Warn($"Could not change the profile picture: {ex.Message}");
            return false;
        }

        _profilePictureLoaded = false;
        AccountChanged?.Invoke();
        return true;
    }

    private static System.Windows.Media.ImageSource LoadPicture(string path)
    {
        var image = new System.Windows.Media.Imaging.BitmapImage();
        image.BeginInit();
        image.UriSource = new Uri(Path.GetFullPath(path), UriKind.Absolute);
        image.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
        image.CreateOptions = System.Windows.Media.Imaging.BitmapCreateOptions.IgnoreImageCache;
        image.EndInit();
        image.Freeze();
        return image;
    }

    public void ShowAccount(Window? owner)
    {
        var login = new LoginWindow();
        if (owner is { IsVisible: true }) login.Owner = owner;
        login.ShowDialog();
    }

    public Core.Accounts.IUploadService Uploads { get; private set; } = new Core.Accounts.OfflineUploadService();

    public async Task UploadAsync(ClipItemViewModel item, Window? owner)
    {
        if (item.IsUploading) return;
        if (SignedInAs is null)
        {
            ShowAccount(owner);
            if (SignedInAs is null) return;
        }

        item.UploadProgress = 0;
        Core.Accounts.UploadResult result;
        try
        {
            var progress = new Progress<double>(p => item.UploadProgress = Math.Clamp(p, 0, 1));
            result = await Uploads.UploadAsync(item.FilePath, SignedInAs, progress);
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TimeoutException or IOException)
        {
            Log.Warn($"Upload of {item.Name} failed: {ex.Message}");
            result = Core.Accounts.UploadResult.Failure(Core.Accounts.UploadError.Network);
        }
        finally
        {
            item.UploadProgress = null;
        }

        if (result.Succeeded && result.Link is { } link)
        {
            try
            {
                Clipboard.SetText(link);
            }
            catch (System.Runtime.InteropServices.ExternalException ex)
            {
                Log.Warn($"Could not copy the upload link: {ex.Message}");
            }
        }

        var text = result.Error switch
        {
            null => Loc.F("upload.done", item.Name),
            Core.Accounts.UploadError.FileMissing => Loc.F("upload.missing", item.Name),
            Core.Accounts.UploadError.Network => Loc.F("upload.failed", item.Name),
            Core.Accounts.UploadError.NotSignedIn => Loc.T("upload.signIn"),
            _ => Loc.T("upload.unavailable"),
        };
        if (!Clips.Announce(text, !result.Succeeded)) _tray?.Notify("Rawr", text);
    }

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
#if DEBUG
        if (args.Contains("--debug-accept-login"))
        {
            Accounts = new Core.Accounts.PreviewAccountService();
            Uploads = new Core.Accounts.PreviewUploadService();
        }
#endif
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
    }

    private long? _lastRestartNotice;

    private bool ShouldNotifyRestart()
    {
        var now = Environment.TickCount64;
        if (_lastRestartNotice is { } last && now - last < 30 * 60_000) return false;
        _lastRestartNotice = now;
        return true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _games?.Dispose();
        _tray?.Dispose();
        _hotkeys?.Dispose();
        _timelapseHotkeys?.Dispose();
        _longHotkeys?.Dispose();
        Recorder?.FinishTimelapseOnExit();
        Recorder?.Dispose();
        Scene?.SaveNow();
        Settings.Save();
        if (_singleInstance is not null) Reporter?.EndSession();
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
    }

    public void ResumeHotkey() => RegisterHotkey();

    public string TimelapseHotkeyText =>
        HotkeyGesture.TryParse(Settings.Recorder.TimelapseHotkey, out var gesture) ? gesture.ToString() : Settings.Recorder.TimelapseHotkey;

    public void ToggleTimelapse()
    {
        if (Recorder is not null) _ = Recorder.ToggleTimelapseAsync();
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
        Recorder.ClipSaved += OnClipSaved;
        Recorder.SaveFailed += message => _tray?.Notify(Loc.T("clip.failed.title"), message);
        Recorder.Recovered += () =>
        {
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
            if ((action == BacklogAction.Lower || (action == BacklogAction.Restart && ShouldNotifyRestart())) && Recorder is { } recorder)
            {
                _tray?.Notify(Loc.T("rec.behind.title"), Loc.F(action == BacklogAction.Lower ? "rec.behind.lowered" : "rec.behind.restarted", recorder.RecordingSummary));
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
        _timelapseHotkeys.Pressed += ToggleTimelapse;
        Recorder.TimelapseStarted += () =>
        {
            if (Overlay.Enabled) Overlay.ShowTimelapseStarted(TimelapseHotkeyText);
            else _tray?.Notify(Loc.T("timelapse.started.title"), Loc.F("timelapse.started.sub", TimelapseHotkeyText));
            RefreshStatus();
        };
        Recorder.TimelapseSaved += (path, real, result) =>
        {
            ClipSourceStore.Write(path, CurrentClipSource());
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
            _tray?.Notify(Loc.T("update.done.title"), Loc.F("update.done.body", UpdateService.CurrentVersionText));
        }
    }

    private DispatcherTimer? _updateTimer;
    private bool _installingUpdate;

    private void StartUpdateChecks()
    {
        if (!UpdateService.IsConfigured) return;
        Updates.AvailableChanged += OnUpdateAvailable;
        _updateTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(45) };
        _updateTimer.Tick += async (_, _) =>
        {
            _updateTimer.Interval = TimeSpan.FromHours(6);
            if (Settings.CheckForUpdates) await Updates.CheckAsync();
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
        var text = Loc.F("update.confirm", update.Version.ToString(3), UpdateService.CurrentVersionText);
        var owner = Windows.OfType<Window>().FirstOrDefault(w => w.IsActive && w.IsVisible)
                    ?? (_shell is { IsVisible: true } ? _shell : null);
        var answer = owner is null
            ? MessageBox.Show(text, "Rawr", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Yes)
            : MessageBox.Show(owner, text, "Rawr", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Yes);
        if (answer == MessageBoxResult.No)
        {
            Settings.SkippedVersion = update.Version.ToString(3);
            Settings.Save();
            RecorderStatusChanged?.Invoke();
            return;
        }

        if (answer != MessageBoxResult.Yes) return;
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
        if (state == RecorderState.Recording && _lastRecorderState != RecorderState.Recording) Overlay.ShowReady();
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

    private static string NameClip(string path, ClipSource source, DateTime? time = null)
    {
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

        RecorderStatusChanged?.Invoke();
    }

    private System.Windows.Media.ImageSource? _windowIcon;
    private System.Windows.Media.Color? _iconColor;

    public System.Windows.Media.Color IconColor() => Settings.IconColor == IconColorMode.Status
        ? AppIcon.ColorOf(AppIcon.StateOf(Recorder))
        : AppIcon.AccentOf(Settings.Accent);

    public void UpdateAppIcon()
    {
        var color = IconColor();
        if (_iconColor == color) return;
        _iconColor = color;
        _windowIcon = AppIcon.Tinted(color, 64);
        foreach (Window window in Windows) window.Icon = _windowIcon;
        _tray?.SetIcon(AppIcon.TrayIcon(color));
    }

    private void HandleArguments(string[] args)
    {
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
