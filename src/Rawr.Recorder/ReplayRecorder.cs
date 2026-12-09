using Rawr.Core.Diagnostics;
using Rawr.Core.Localization;
using ObsKit.NET;
using ObsKit.NET.Encoders;
using ObsKit.NET.Native.Types;
using ObsKit.NET.Outputs;
using ObsKit.NET.Sources;

namespace Rawr.Recorder;

public enum RecorderFailure
{
    RuntimeMissing,

    StartFailed,

    NoPath,
}

public sealed class RecorderException(string message, RecorderFailure reason) : Exception(message)
{
    public RecorderFailure Reason { get; } = reason;
}

public sealed record AudioDevice(string Id, string Name, bool IsDefault);

public sealed record GameTarget(string Executable, string Title, string WindowClass);

public sealed record GameFrame(byte[] Bgra, int Width, int Height, int Stride);

public readonly record struct FrameCounters(long Composed, long Lagged, long Output, long Skipped);

public sealed partial class ReplayRecorder : IDisposable
{
    public const int MixTrack = 1;

    public const int PcTrack = 2;
    public const int MicrophoneTrack = 3;
    public const int DiscordTrack = 4;

    private static readonly ObsBoundsType ScaleInner = (ObsBoundsType)2;

    private const long WindowPriorityExe = 2;

    private readonly List<IDisposable> _session = [];
    private ObsContext? _obs;
    private RecorderOptions? _videoOptions;
    private ReplayBuffer? _replay;
    private readonly List<ObsKit.NET.Scenes.SceneItem> _screenItems = [];
    private GameCapture? _game;
    private WindowCapture? _window;
    private ObsKit.NET.Scenes.SceneItem? _windowItem;
    private bool _windowMode;
    private string? _windowGame;
    private ImageSource? _focusImage;
    private ObsKit.NET.Scenes.SceneItem? _focusItem;
    private readonly object _frameLock = new();
    private byte[]? _lastFrame;
    private int _lastFrameWidth;
    private int _lastFrameHeight;
    private int _lastFrameStride;
    private volatile bool _outOfFocus;
    private volatile GameTarget? _target;
    private volatile bool _hookInjected;

    public bool GameHookInjected => _hookInjected;
    private bool _disposed;
    private readonly object _sessionLock = new();

    private const long WindowMethodWgc = 2;

    private readonly HashSet<string> _windowCaptureGames = new(StringComparer.OrdinalIgnoreCase) { "RobloxPlayerBeta.exe" };

    public event Action<string>? ModuleLoading;

    public event Action<string>? GameHooked;

    public event Action? GameUnhooked;

    public bool IsGameHooked => _game?.IsHooked == true || _windowMode;

    public bool IsRunning => _replay?.IsActive == true;

    public long ReplayFrames
    {
        get
        {
            lock (_sessionLock)
            {
                try
                {
                    return _replay is { IsActive: true } replay ? replay.TotalFrames : -1;
                }
                catch (Exception)
                {
                    return -1;
                }
            }
        }
    }

    private long? _backlogBase;

    public void ResetEncoderBacklog()
    {
        lock (_sessionLock) _backlogBase = null;
    }

    public double? ReadEncoderBacklogSeconds()
    {
        lock (_sessionLock)
        {
            if (_replay is not { IsActive: true } replay || Options is not { Fps: > 0 } options) return null;
            try
            {
                long frames = replay.TotalFrames;
                if (frames <= 0) return null;
                var stats = Obs.GetPerformanceStats();
                var behind = (long)stats.TotalComposedFrames - (long)stats.LaggedFrames - frames;
                _backlogBase ??= behind;
                return Math.Max(0, behind - _backlogBase.Value) / (double)options.Fps;
            }
            catch (Exception ex)
            {
                Log.Warn($"Could not read the encoder backlog: {ex.Message}");
                return null;
            }
        }
    }

    public FrameCounters? ReadFrameCounters()
    {
        lock (_sessionLock)
        {
            if (_replay is not { IsActive: true }) return null;
            try
            {
                var stats = Obs.GetPerformanceStats();
                return new FrameCounters(
                    (long)stats.TotalComposedFrames, (long)stats.LaggedFrames, (long)stats.TotalOutputFrames, (long)stats.SkippedFrames);
            }
            catch (Exception ex)
            {
                Log.Warn($"Could not read OBS performance counters: {ex.Message}");
                return null;
            }
        }
    }

    public bool IsEngineLoaded => _obs is not null;

    public string? ObsVersion { get; private set; }

    public string EncoderDescription { get; private set; } = string.Empty;

    public RecorderOptions? Options { get; private set; }

    public void Start(RecorderOptions options)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        StopSession();
        EnsureEngine(options);

        if (_videoOptions is not null && !_videoOptions.SameVideo(options))
        {
            ObsNative.WaitForDestroyQueue();
            _obs!.SetVideo(v => v.BaseResolution(options.BaseWidth, options.BaseHeight)
                .OutputResolution(options.Width, options.Height)
                .Fps(options.Fps, 1));
            _videoOptions = options;
        }

        Directory.CreateDirectory(options.OutputDirectory);
        Options = options;
        BuildSession(options);
    }

    public void Stop() => StopSession();

    public void FocusGame(GameTarget target)
    {
        _target = target;
        ApplyTarget();
    }

    public void FocusScreen()
    {
        _target = null;
        ApplyTarget();
    }

    public (uint Width, uint Height) CanvasSize => Options is { } o ? (o.BaseWidth, o.BaseHeight) : (1920u, 1080u);

    public GameFrame? LastGameFrame
    {
        get
        {
            lock (_frameLock)
            {
                return _lastFrame is null ? null : new GameFrame((byte[])_lastFrame.Clone(), _lastFrameWidth, _lastFrameHeight, _lastFrameStride);
            }
        }
    }

    public void ShowOutOfFocus(string? imagePath)
    {
        if (_focusImage is null || _focusItem is null) return;
        if (imagePath is null || _target is null)
        {
            if (!_outOfFocus) return;
            _outOfFocus = false;
            _focusItem.SetVisible(false);
            Log.Info("Game back in focus");
            return;
        }

        _focusImage.SetFile(imagePath);
        _focusItem.SetVisible(true);
        _outOfFocus = true;
        Log.Info("Game out of focus: showing its last frame");
    }

    private void AddScreens(ObsKit.NET.Scenes.Scene scene, RecorderOptions options)
    {
        if (options.Window is { } target)
        {
            var capture = Own(new WindowCapture("Window", string.Empty, true));
            var spec = ObsKit.NET.Platform.WindowSpec.Build(target.Title, target.WindowClass, target.Executable);
            capture.Update(settings => settings.Set("window", spec).Set("method", WindowMethodWgc)
                .Set("priority", WindowPriorityExe).Set("client_area", true));
            _screenItems.Add(scene.AddSource(capture, item => item.SetBounds(ScaleInner, options.BaseWidth, options.BaseHeight)));
            Log.Info($"Recording the window of {target.Executable} ({target.Title})");
            return;
        }

        if (options.Screens.Count == 0)
        {
            var primary = Own(MonitorCapture.FromPrimary("Screen"));
            var primaryItem = scene.AddSource(primary, item => item.SetBounds(ScaleInner, options.BaseWidth, options.BaseHeight));
            _screenItems.Add(primaryItem);
            PreferBorderlessCapture(primary, primaryItem);
            return;
        }

        IReadOnlyList<ObsKit.NET.Platform.MonitorInfo> monitors;
        try
        {
            monitors = MonitorCapture.AvailableMonitors;
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not list monitors: {ex.Message}");
            monitors = [];
        }

        for (var i = 0; i < options.Screens.Count; i++)
        {
            var placement = options.Screens[i];
            var info = monitors.FirstOrDefault(m => string.Equals(m.DeviceName, placement.DeviceName, StringComparison.OrdinalIgnoreCase));
            var name = i == 0 ? "Screen" : $"Screen {i + 1}";
            var capture = info is null
                ? Own(MonitorCapture.FromPrimary(name))
                : Own(MonitorCapture.FromMonitor(info, true));
            if (info is null) Log.Warn($"Screen {placement.DeviceName} not found; recording the main screen instead");
            var screenItem = scene.AddSource(capture, item =>
            {
                item.SetBounds(ScaleInner, placement.Width, placement.Height);
                item.SetPosition(placement.X, placement.Y);
            });
            _screenItems.Add(screenItem);
            PreferBorderlessCapture(capture, screenItem);
        }

        Log.Info($"Recording {options.Screens.Count} screen(s): " +
                 string.Join(" + ", options.Screens.Select(p => $"{p.DeviceName} {p.Width}x{p.Height} at {p.X},{p.Y}")));
    }

    private void SetScreensVisible(bool visible)
    {
        lock (_sessionLock)
        {
            if (_scene is null) return;
            foreach (var item in _screenItems) item.SetVisible(visible);
            if (visible) CheckBorderlessCapture();
        }
    }

    private void ClearLastFrame()
    {
        lock (_frameLock) _lastFrame = null;
    }

    private void OnSnapshot(in ObsKit.NET.Video.RawVideoFrame frame)
    {
        try
        {
            _snapshotTaken = true;
            if (_outOfFocus || _target is null || !IsGameHooked) return;
            var pixels = frame.GetPackedPlane();
            var stride = (int)frame.GetLinesize(0);
            var width = (int)frame.Width;
            var height = (int)frame.Height;
            if (!HasPicture(pixels, width, height, stride)) return;

            lock (_frameLock)
            {
                if (_lastFrame is null || _lastFrame.Length != pixels.Length) _lastFrame = new byte[pixels.Length];
                pixels.CopyTo(_lastFrame);
                (_lastFrameWidth, _lastFrameHeight, _lastFrameStride) = (width, height, stride);
            }
        }
        catch (Exception ex)
        {
            Log.Error("Game snapshot handler failed", ex);
        }
    }

    internal static bool HasPicture(ReadOnlySpan<byte> bgra, int width, int height, int stride)
    {
        long sum = 0;
        var samples = 0;
        for (var y = 0; y < height; y += 8)
        {
            var row = y * stride;
            for (var x = 0; x < width; x += 8)
            {
                var i = row + x * 4;
                if (i + 2 >= bgra.Length) break;
                sum += Math.Max(bgra[i], Math.Max(bgra[i + 1], bgra[i + 2]));
                samples++;
            }
        }

        return samples > 0 && sum / samples >= 6;
    }

    public void UseWindowCapture()
    {
        if (_target is null || _window is null || _windowMode || _game?.IsHooked == true) return;
        Log.Info($"Game capture couldn't hook {_target.Executable}; recording its window instead");
        _windowCaptureGames.Add(_target.Executable);
        ApplyTarget();
    }

    private void ApplyTarget()
    {
        if (_game is null) return;
        ClearLastFrame();
        _hookInjected = false;
        if (_target is null) ShowOutOfFocus(null);
        var spec = _target is null ? string.Empty : ObsKit.NET.Platform.WindowSpec.Build(_target.Title, _target.WindowClass, _target.Executable);
        var useWindow = _target is not null && _window is not null && _windowCaptureGames.Contains(_target.Executable);

        _game.SetCaptureMode(GameCapture.CaptureMode.SpecificWindow);
        _game.Update(settings => settings.Set("window", useWindow ? string.Empty : spec).Set("priority", WindowPriorityExe));

        var wasWindowMode = _windowMode;
        var previousWindowGame = _windowGame;
        _windowMode = useWindow;
        _windowGame = useWindow ? _target!.Executable : null;
        if (_window is not null)
        {
            _window.Update(settings => settings.Set("window", useWindow ? spec : string.Empty).Set("priority", WindowPriorityExe));
        }

        ApplyGameMonitor();

        if (useWindow) SetScreensVisible(false);
        else if (wasWindowMode) SetScreensVisible(_game.IsHooked != true);

        Log.Info(_target is null
            ? "Auto game focus: whole screen"
            : $"Auto game focus: targeting {_target.Executable} with {(useWindow ? "window capture" : "game capture")}");

        if (useWindow && (!wasWindowMode || !string.Equals(previousWindowGame, _windowGame, StringComparison.OrdinalIgnoreCase)))
        {
            GameHooked?.Invoke(_target!.Executable);
        }
        else if (!useWindow && wasWindowMode) GameUnhooked?.Invoke();
    }

    public Task<string> SaveAsync(CancellationToken ct = default) => BeginSave(ct);

    public IReadOnlyList<AudioDevice> ListDesktopDevices() =>
        _obs is null ? [] : AudioOutputCapture.ListDevices().Select(d => new AudioDevice(d.DeviceId, d.Name, d.IsDefault)).ToList();

    public IReadOnlyList<AudioDevice> ListMicrophones() =>
        _obs is null ? [] : AudioInputCapture.ListDevices().Select(d => new AudioDevice(d.DeviceId, d.Name, d.IsDefault)).ToList();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            StopSession();
            _obs?.Dispose();
            _obs = null;
        }
        catch (Exception ex)
        {
            Log.Error("Error while shutting down the recorder", ex);
        }
    }

    private void EnsureEngine(RecorderOptions options)
    {
        if (_obs is not null) return;

        var runtime = options.RuntimeDirectory;
        if (!File.Exists(Path.Combine(runtime, "obs.dll")))
        {
            throw new RecorderException(Loc.F("rec.runtimeMissing", runtime), RecorderFailure.RuntimeMissing);
        }

        var previousDirectory = Environment.CurrentDirectory;
        var hookAnchor = Path.Combine(runtime, "core", "win-capture");
        try
        {
            if (Directory.Exists(hookAnchor)) Environment.CurrentDirectory = hookAnchor;
            ObsNative.StartAudioWorkQueues();

            _obs = Obs.Initialize(config => config
                .WithDataPath(Path.Combine(runtime, "data", "libobs"))
                .WithModulePath(Path.Combine(runtime, "core", "%module%"), Path.Combine(runtime, "core", "%module%", "data"))
                .WithModuleConfigPath(Path.Combine(Core.AppPaths.Local, "obs-plugins"))
                .ExcludeModule("frontend-tools")
                .ExcludeModule("obs-websocket")
                .WithLogging((level, message) =>
                {
                    try
                    {
                        Log.Info($"obs [{level}] {message}");
                        if (message.Contains("[game-capture: 'Game", StringComparison.Ordinal)
                            && message.Contains("existing hook found", StringComparison.Ordinal))
                        {
                            _hookInjected = true;
                        }
                        const string loading = "Loading module: ";
                        if (message.StartsWith(loading, StringComparison.Ordinal)) ModuleLoading?.Invoke(message[loading.Length..].Trim());
                    }
                    catch (Exception)
                    {
                    }
                })
                .WithVideo(v => v.BaseResolution(options.BaseWidth, options.BaseHeight)
                    .OutputResolution(options.Width, options.Height)
                    .Fps(options.Fps, 1))
                .WithAudio(a => a.WithSampleRate(48000)));
        }
        finally
        {
            Environment.CurrentDirectory = previousDirectory;
        }
        _videoOptions = options;
        ObsNative.InstallUiTaskHandler();
        if (!ObsNative.DisableAudioMonitoring()) Log.Warn("Could not turn off audio monitoring");
        ProcessPriority.Raise();
        ObsVersion = Obs.Version;
        Log.Info($"libobs {ObsVersion} initialized");
    }

    private void BuildSession(RecorderOptions options)
    {
        try
        {
            var scene = Own(Obs.Scenes.Create("Rawr"));
            _scene = scene;
            AddScreens(scene, options);

            GameCapture? game = null;
            if (options.AutoGameFocus)
            {
                var window = Own(new WindowCapture("Game window", string.Empty, true));
                window.Update(settings => settings.Set("method", WindowMethodWgc).Set("priority", WindowPriorityExe).Set("client_area", true));
                if (options.GameAudioOnly)
                {
                    window.SetCaptureAudio(true);
                    window.SetAudioTracks(MixTrack, PcTrack);
                    window.Volume = (float)Math.Clamp(options.DesktopVolume, 0, 3);
                }

                _windowItem = scene.AddSource(window, item =>
                {
                    item.SetBounds(ScaleInner, options.BaseWidth, options.BaseHeight);
                    item.SetVisible(false);
                });
                _window = window;

                game = Own(new GameCapture("Game", GameCapture.CaptureMode.SpecificWindow));
                if (options.GameAudioOnly) game.SetCaptureAudio(true);
                game.Hooked += g =>
                {
                    try
                    {
                        Log.Info($"Game capture hooked {g.HookedExecutable}");
                        SetScreensVisible(false);
                        GameHooked?.Invoke(g.HookedExecutable ?? string.Empty);
                    }
                    catch (Exception ex)
                    {
                        Log.Error("Game hook handler failed", ex);
                    }
                };
                game.Unhooked += _ =>
                {
                    try
                    {
                        Log.Info("Game capture unhooked");
                        if (_windowMode) return;
                        SetScreensVisible(true);
                        GameUnhooked?.Invoke();
                    }
                    catch (Exception ex)
                    {
                        Log.Error("Game unhook handler failed", ex);
                    }
                };
                scene.AddSource(game, item => item.SetBounds(ScaleInner, options.BaseWidth, options.BaseHeight));
                _game = game;

                var focusImage = Own(new ImageSource("Out of focus", string.Empty));
                _focusItem = scene.AddSource(focusImage, item =>
                {
                    item.SetBounds(ScaleInner, options.BaseWidth, options.BaseHeight);
                    item.SetVisible(false);
                });
                _focusImage = focusImage;

                var snapshotWidth = 640u;
                var snapshotHeight = Math.Max(2u, snapshotWidth * options.BaseHeight / options.BaseWidth / 2 * 2);
                StartSnapshots(snapshotWidth, snapshotHeight);
                ApplyTarget();
            }

            ApplyOverlays(options.Overlays);
            Obs.SetOutputSource(scene);

            if (options.GameAudioOnly && game is not null)
            {
                game.SetAudioTracks(MixTrack, PcTrack);
                game.Volume = (float)Math.Clamp(options.DesktopVolume, 0, 3);
            }
            else if (options.CaptureDesktopAudio)
            {
                var desktop = Own(AudioOutputCapture.FromDevice(options.DesktopAudioDevice, "Desktop Audio"));
                desktop.SetAudioTracks(MixTrack, PcTrack);
                desktop.Volume = (float)Math.Clamp(options.DesktopVolume, 0, 3);
                Obs.SetOutputSource(1, desktop);
            }

            if (options.CaptureDiscord)
            {
                var discord = Own(ApplicationAudioCapture.FromExecutable(options.DiscordExecutable, "Discord"));
                if (options.GameAudioOnly) discord.SetAudioTracks(MixTrack, DiscordTrack);
                else discord.SetAudioTracks(DiscordTrack);
                discord.Volume = (float)Math.Clamp(options.DiscordVolume, 0, 3);
                Obs.SetOutputSource(3, discord);
            }

            if (options.CaptureMicrophone)
            {
                var mic = Own(AudioInputCapture.FromDevice(options.MicrophoneDevice, "Microphone"));
                mic.SetAudioTracks(MixTrack, MicrophoneTrack);
                mic.Volume = (float)Math.Clamp(options.MicrophoneVolume, 0, 3);
                Obs.SetOutputSource(2, mic);
            }

            var video = CreateVideoEncoder(options);
            video.Update(settings =>
            {
                settings.Set("keyint_sec", (long)options.KeyframeSeconds);
                if (options.Encoder is RecorderEncoder.AmdH264 or RecorderEncoder.AmdHevc) settings.Set("bf", 0L);
            });

            string Title(int index) => index < options.TrackTitles.Length ? options.TrackTitles[index] : $"Track {index + 1}";
            _audioEncoders.Clear();
            _audioEncoders.Add(AudioEncoder.CreateAac(Title(0), options.AudioBitrateKbps, mixerIdx: MixTrack - 1));
            _audioEncoders.Add(AudioEncoder.CreateAac(Title(1), options.AudioBitrateKbps, mixerIdx: PcTrack - 1));
            _audioEncoders.Add(AudioEncoder.CreateAac(Title(2), options.AudioBitrateKbps, mixerIdx: MicrophoneTrack - 1));
            if (options.CaptureDiscord) _audioEncoders.Add(AudioEncoder.CreateAac(Title(3), options.AudioBitrateKbps, mixerIdx: DiscordTrack - 1));
            _videoEncoder = video;

            _replay = new ReplayBuffer("Rawr Replay", Math.Max(1, options.BufferSeconds), options.BufferMaxMegabytes)
                .SetDirectory(options.OutputDirectory)
                .SetFilenameFormat(options.FilenameFormat)
                .WithVideoEncoder(video, takeOwnership: true);
            for (var i = 0; i < _audioEncoders.Count; i++) _replay.WithAudioEncoder(_audioEncoders[i], takeOwnership: true, track: i);

            _replay.Saved += OnReplaySaved;
            _backlogBase = null;
            if (!_replay.Start())
            {
                throw new RecorderException(Loc.F("rec.startFailed", _replay.LastError ?? Loc.T("rec.unknownError")), RecorderFailure.StartFailed);
            }

            RestartPreview();
            CheckBorderlessCapture();
            Log.Info($"Replay buffer started: {options.BaseWidth}x{options.BaseHeight} -> {options.Width}x{options.Height}@{options.Fps}, " +
                     $"{options.BufferSeconds}s, {EncoderDescription}");
        }
        catch
        {
            StopSession();
            throw;
        }
    }

    private void StopSession()
    {
        StopTimelapseForSession();
        StopLongRecordingForSession();
        StopSnapshots();
        StopPreview();
        lock (_sessionLock)
        {
            var replay = _replay;
            _replay = null;
            _videoEncoder = null;
            _audioEncoders.Clear();
            _scene = null;
            try
            {
                if (replay is not null)
                {
                    replay.Saved -= OnReplaySaved;
                    if (replay.IsActive) replay.Stop(true, 10_000);
                    replay.Dispose();
                }
            }
            catch (Exception ex)
            {
                Log.Error("Error while stopping the replay buffer", ex);
            }
        }

        Interlocked.Exchange(ref _pendingSave, null)?.TrySetException(new TimeoutException("The recorder stopped before the clip was written."));
        RemoveGameMonitor();
        StopPreview();
        ClearOverlays();
        _scene = null;
        _focusImage = null;
        _focusItem = null;
        _outOfFocus = false;
        ClearLastFrame();
        _replay = null;
        _game = null;
        _window = null;
        _windowItem = null;
        _windowMode = false;
        _windowGame = null;
        _screenItems.Clear();
        lock (_sessionLock) _borderless.Clear();
        if (_obs is not null)
        {
            for (uint channel = 0; channel <= 3; channel++) Obs.ClearOutputSource(channel);
        }

        lock (_sessionLock)
        {
            ReleaseSessionObjects();
        }
    }

    private void ReleaseSessionObjects()
    {
        for (var i = _session.Count - 1; i >= 0; i--)
        {
            try
            {
                switch (_session[i])
                {
                    case ObsKit.NET.Scenes.Scene scene:
                        scene.Remove();
                        break;
                    case ObsKit.NET.Sources.Source source:
                        source.Remove();
                        break;
                }

                _session[i].Dispose();
            }
            catch (Exception ex)
            {
                Log.Error("Error while releasing an OBS object", ex);
            }
        }

        _session.Clear();
    }

    private VideoEncoder CreateVideoEncoder(RecorderOptions options)
    {
        var q = options.Quality;
        (VideoEncoder encoder, string description) = options.Encoder switch
        {
            RecorderEncoder.AmdH264 => (VideoEncoder.CreateAmfH264("Video", preset: "speed", rateControl: RateControl.CQP, cqLevel: q), "AMD AMF · H.264"),
            RecorderEncoder.AmdHevc => (VideoEncoder.CreateAmfHevc("Video", preset: "speed", rateControl: RateControl.CQP, cqLevel: q), "AMD AMF · HEVC"),
            RecorderEncoder.NvencH264 => (VideoEncoder.CreateNvencH264("Video", rateControl: RateControl.CQP, cqLevel: q), "NVIDIA NVENC · H.264"),
            RecorderEncoder.QsvH264 => (VideoEncoder.CreateQsvH264("Video", rateControl: RateControl.CQP, cqLevel: q), "Intel Quick Sync · H.264"),
            _ => (VideoEncoder.CreateX264("Video", rateControl: RateControl.CRF, cqLevel: q), "CPU · x264"),
        };
        EncoderDescription = description;
        return encoder;
    }

    private T Own<T>(T disposable)
        where T : IDisposable
    {
        _session.Add(disposable);
        return disposable;
    }
}
