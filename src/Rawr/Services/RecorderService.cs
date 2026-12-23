using System.IO;
using System.Windows.Threading;
using Rawr.Core.Clips;
using Rawr.Core.Diagnostics;
using Rawr.Core.Export;
using Rawr.Core.Localization;
using Rawr.Core.Settings;
using Rawr.Core.Tools;
using Rawr.Recorder;

namespace Rawr.Services;

public enum RecorderState
{
    Off,
    Starting,
    Recording,
    Error,
}

public sealed partial class RecorderService : IDisposable
{
    private readonly ReplayRecorder _recorder = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dispatcher _ui;
    private RecorderSettings _settings = new();
    private bool _saving;
    private bool _disposed;
    private readonly DispatcherTimer _watchdog;
    private long _lastFrames = -1;
    private int _stalledChecks;
    private readonly QualityGovernor _governor = new();
    private readonly SystemLoad _load = new();
    private readonly DispatcherTimer _loadMonitor;
    private FrameCounters? _lastCounters;

    public RecorderService(Dispatcher ui)
    {
        _ui = ui;
        _watchdog = new DispatcherTimer(TimeSpan.FromSeconds(5), DispatcherPriority.Background, async (_, _) => await CheckStalledAsync(), ui);
        _loadMonitor = new DispatcherTimer(DispatcherPriority.Background, ui) { Interval = TimeSpan.FromSeconds(2) };
        _loadMonitor.Tick += async (_, _) => await CheckLoadAsync();
        _loadMonitor.Tick += (_, _) => ExpireRescued();
        ClearRescueFolder();
        _loadMonitor.Start();
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;
        _recorder.ModuleLoading += module => _ui.BeginInvoke(() => Progress?.Invoke(Loc.F("loading.module", module)));
        _recorder.GameHooked += exe => _ui.BeginInvoke(() =>
        {
            GameActive = true;
            GameHooked?.Invoke(exe);
        });
        _recorder.TimelapseInterrupted += OnTimelapseInterrupted;
        _recorder.LongRecordingInterrupted += raw => _ui.BeginInvoke(() => FinishLongRecording(raw));
        _recorder.GameUnhooked += () => _ui.BeginInvoke(() =>
        {
            GameActive = false;
            GameUnhooked?.Invoke();
        });
    }

    public event Action? StateChanged;

    public event Action? Recovered;

    internal bool DebugFreezeFrames { get; set; }

    internal bool DebugFakeLoad { get; set; }

    private const int StalledChecks = 3;

    private readonly BacklogGuard _backlog = new();

    public event Action<BacklogAction>? EncoderBehind;

    private static readonly TimeSpan WakeGrace = TimeSpan.FromSeconds(60);

    private long _lastCheck;
    private long _quietUntil;

    private void OnPowerModeChanged(object? sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode == Microsoft.Win32.PowerModes.Resume) _ui.BeginInvoke(() => StartWakeGrace("the PC woke up"));
    }

    private void StartWakeGrace(string reason)
    {
        Log.Info($"Recorder checks paused for {WakeGrace.TotalSeconds:0} s: {reason}");
        _quietUntil = Environment.TickCount64 + (long)WakeGrace.TotalMilliseconds;
        _stalledChecks = 0;
        _lastFrames = -1;
        _recorder.ResetEncoderBacklog();
    }

    private async Task CheckStalledAsync()
    {
        var now = Environment.TickCount64;
        var gap = _lastCheck == 0 ? 0 : now - _lastCheck;
        _lastCheck = now;
        if (gap > 30_000) StartWakeGrace($"no check for {gap / 1000} s");
        if (now >= _overloadedUntil) SetOverloaded(false);
        if (now < _quietUntil) return;
        if (_disposed || State != RecorderState.Recording || _saving || !_gate.Wait(0)) return;
        long frames;
        double? backlog;
        try
        {
            frames = DebugFreezeFrames && _lastFrames >= 0 ? _lastFrames : _recorder.ReplayFrames;
            backlog = _recorder.ReadEncoderBacklogSeconds();
        }
        finally
        {
            _gate.Release();
        }

        if (frames < 0 || frames != _lastFrames)
        {
            _lastFrames = frames;
            _stalledChecks = 0;
            if (backlog is { } seconds) await CheckBacklogAsync(seconds);
            return;
        }

        if (++_stalledChecks < StalledChecks) return;
        Log.Warn($"Replay buffer stalled: no new frames for {StalledChecks * 5} s (at {frames}); restarting the recorder");
        await RestartAfterStallAsync();
    }

    private async Task CheckBacklogAsync(double seconds)
    {
        var growth = seconds - _lastBacklog;
        _lastBacklog = seconds;
        if (Overloaded && growth >= OverloadGrowth) HoldOverload();

        var canLower = _settings.RestartWhenBehind && !IsTimelapseRunning && !IsLongRecording;
        var action = _backlog.Observe(seconds, Environment.TickCount64, canLower);
        if (_backlog.Behind)
        {
            HoldOverload();
            _recorder.ResetEncoderBacklog();
            _lastBacklog = 0;
        }

        if (action == BacklogAction.None) return;

        Log.Warn($"Encoder backlog {seconds:0.0} s: {action} (level {_backlog.Level}/{BacklogGuard.MaxLevel}, {Describe(Effective(_settings))})");
        if (action == BacklogAction.Lower) await RestartOnItsOwnAsync();

        if (State == RecorderState.Recording) EncoderBehind?.Invoke(action);
    }

    private const double OverloadGrowth = 0.25;
    private static readonly TimeSpan OverloadHold = TimeSpan.FromSeconds(30);

    private double _lastBacklog;
    private long _overloadedUntil;

    public bool Overloaded { get; private set; }

    public event Action? OverloadedChanged;

    private void HoldOverload()
    {
        _overloadedUntil = Environment.TickCount64 + (long)OverloadHold.TotalMilliseconds;
        SetOverloaded(true);
    }

    private void SetOverloaded(bool overloaded)
    {
        if (Overloaded == overloaded) return;
        Overloaded = overloaded;
        OverloadedChanged?.Invoke();
    }

    public bool RestartingOnItsOwn { get; private set; }

    private async Task RestartOnItsOwnAsync()
    {
        RestartingOnItsOwn = true;
        try
        {
            await ApplyAsync(_settings, forceRestart: true);
        }
        finally
        {
            RestartingOnItsOwn = false;
        }
    }

    public string RecordingSummary => Describe(Effective(_settings));

    private async Task RestartAfterStallAsync(bool notify = true)
    {
        _stalledChecks = 0;
        _lastFrames = -1;
        _stalled = true;
        try
        {
            await RestartOnItsOwnAsync();
        }
        finally
        {
            _stalled = false;
        }

        if (notify && State == RecorderState.Recording) Recovered?.Invoke();
    }

    public event Action<QualityChange>? QualityChanged;

    public bool QualityLowered => _settings.AutoAdjustQuality && _governor.Level > 0;

    public string? LoweredSummary => QualityLowered ? Describe(Effective(_settings)) : null;

    private async Task CheckLoadAsync()
    {
        var cpu = _load.SampleCpu();
        if (_disposed || State != RecorderState.Recording || !_settings.AutoAdjustQuality)
        {
            _lastCounters = null;
            return;
        }

        if (!_gate.Wait(0)) return;
        FrameCounters? counters;
        try
        {
            counters = _recorder.ReadFrameCounters();
        }
        finally
        {
            _gate.Release();
        }

        var previous = _lastCounters;
        _lastCounters = counters;
        if (counters is not { } now || previous is not { } then || now.Composed < then.Composed || now.Output < then.Output) return;

        var sample = new LoadSample(
            Ratio(now.Lagged - then.Lagged, now.Composed - then.Composed),
            Ratio(now.Skipped - then.Skipped, now.Output - then.Output),
            cpu,
            SystemLoad.MemoryLoad(),
            _recorder.Options?.Encoder == RecorderEncoder.X264);
        if (DebugFakeLoad)
        {
            Log.Info($"DEBUG real load sample: {sample}");
            sample = sample with { RenderLag = 1 };
        }

        var ladder = Ladder(_settings);
        _governor.MaxLevel = ladder.Count - 1;
        var change = _governor.Observe(sample, Environment.TickCount64, canChange: !_saving && !IsTimelapseRunning && !IsLongRecording);
        if (change == QualityChange.None) return;

        Log.Info($"{(change == QualityChange.Lowered ? "PC under load" : "Load calmed down")} " +
                 $"(render lag {sample.RenderLag:P0}, encode lag {sample.EncodeLag:P0}, CPU {sample.Cpu:P0}, memory {sample.Memory:P0}): " +
                 $"recording at step {_governor.Level}/{ladder.Count - 1}, {Describe(ladder[_governor.Level])}");
        await RestartOnItsOwnAsync();
        QualityChanged?.Invoke(change);
    }

    private static double Ratio(long part, long whole) => whole > 0 ? Math.Clamp(part / (double)whole, 0, 1) : 0;

    private RecorderSettings Effective(RecorderSettings settings)
    {
        var effective = settings;
        if (settings.AutoAdjustQuality && _governor.Level > 0)
        {
            var ladder = Ladder(settings);
            effective = ladder[Math.Min(_governor.Level, ladder.Count - 1)];
        }

        return _backlog.Level == 0 ? effective : AdaptiveQuality.Relief(effective, NativeHeight(effective), _backlog.Level);
    }

    private static IReadOnlyList<RecorderSettings> Ladder(RecorderSettings settings) => AdaptiveQuality.Ladder(settings, NativeHeight(settings));

    private static int NativeHeight(RecorderSettings settings)
    {
        IReadOnlyList<System.Windows.Forms.Screen> screens = settings.UsesWindow
            ? [System.Windows.Forms.Screen.PrimaryScreen ?? System.Windows.Forms.Screen.AllScreens[0]]
            : ChosenScreens(settings);
        return screens.Max(s => s.Bounds.Height);
    }

    private static string Describe(RecorderSettings settings)
    {
        var quality = Loc.T(settings.Quality switch
        {
            RecordingQuality.High => "editor.quality.high",
            RecordingQuality.Normal => "editor.quality.normal",
            _ => "editor.quality.light",
        }).ToLower(Loc.Instance.Culture);
        return Loc.F("adaptive.summary", AdaptiveQuality.EffectiveHeight(settings, NativeHeight(settings)), settings.Fps, quality);
    }

    public event Action<string>? Progress;

    public event Action<string>? GameHooked;

    public event Action? GameUnhooked;

    public bool GameActive { get; private set; }

    public uint RecordingHeight => _recorder.Options?.Height ?? 1080;

    public async Task FocusGameAsync(DetectedGame game)
    {
        var focus = ++_focus;
        await RunGatedAsync(() => _recorder.FocusGame(new GameTarget(game.ExeName, game.Title, game.WindowClass)));

        await Task.Delay(HookTimeout);
        var waited = HookTimeout;
        while (focus == _focus && !GameActive && _recorder.GameHookInjected && waited < HookPatience)
        {
            await Task.Delay(TimeSpan.FromSeconds(2));
            waited += TimeSpan.FromSeconds(2);
        }

        if (focus == _focus && !GameActive && State == RecorderState.Recording)
        {
            await RunGatedAsync(() => _recorder.UseWindowCapture());
        }
    }

    public Task SetGameMonitorAsync(string? deviceName) => RunGatedAsync(() => _recorder.SetGameMonitor(deviceName));

    public Task FocusScreenAsync()
    {
        _focus++;
        return RunGatedAsync(() => _recorder.FocusScreen());
    }

    public async Task SetGameOutOfFocusAsync(bool outOfFocus)
    {
        var change = ++_focusChange;
        if (!outOfFocus)
        {
            await RunGatedAsync(() => _recorder.ShowOutOfFocus(null));
            return;
        }

        if (State != RecorderState.Recording || !GameActive) return;
        var frame = _recorder.LastGameFrame;
        var (width, height) = _recorder.CanvasSize;
        string path;
        try
        {
            path = await _ui.InvokeAsync(() => Utils.OutOfFocusImage.Render(frame, (int)width, (int)height));
        }
        catch (Exception ex)
        {
            Log.Error("Could not draw the out-of-focus picture", ex);
            return;
        }

        if (change != _focusChange) return;
        await RunGatedAsync(() => _recorder.ShowOutOfFocus(path));
    }

    private int _focusChange;

    private static readonly TimeSpan HookTimeout = TimeSpan.FromSeconds(6);

    private static readonly TimeSpan HookPatience = TimeSpan.FromSeconds(30);

    private int _focus;

    public event Action<int>? SaveStarted;

    public event Action<string>? ClipSaved;

    public event Action<string>? SaveFailed;

    public RecorderState State { get; private set; } = RecorderState.Off;

    public string? Error { get; private set; }

    public RecorderProblem? Problem { get; private set; }

    public string EncoderDescription => _recorder.EncoderDescription;

    public RecorderSettings Settings => _settings;

    public bool IsSaving => _saving;

    public async Task ApplyAsync(RecorderSettings settings, bool forceRestart = false)
    {
        var previous = _settings;
        _settings = settings.Clone();
        var running = State is RecorderState.Recording or RecorderState.Starting;
        var restoreQuality = _governor.Level > 0 && !settings.AutoAdjustQuality;
        if (previous.RequiresRestart(settings) || previous.AutoAdjustQuality != settings.AutoAdjustQuality) _governor.Reset();
        _lastCounters = null;
        var restoreRelief = _backlog.Level > 0 && !settings.RestartWhenBehind;
        if (previous.RequiresRestart(settings) || restoreRelief || !settings.Enabled) _backlog.Reset();
        if (!forceRestart && running && !previous.RequiresRestart(settings) && !restoreQuality && !restoreRelief)
        {
            ApplyLiveVolumes(settings);
            return;
        }

        if (!settings.Enabled)
        {
            DiscardRescued();
            SetOverloaded(false);
            await RunGatedAsync(() => _recorder.Stop());
            SetState(RecorderState.Off, null);
            return;
        }

        var keep = State == RecorderState.Recording && !_saving;
        _restarting = true;
        SetState(RecorderState.Starting, null);
        if (keep) await RescueBufferAsync();
        GameActive = false;
        Progress?.Invoke(Loc.T("loading.recorder"));
        var options = BuildOptions(Effective(settings));
        if (OverlayProvider is { } overlays) options = options with { Overlays = overlays(options.BaseWidth, options.BaseHeight) };
        try
        {
            await RunGatedAsync(() => _recorder.Start(options));
            SetState(RecorderState.Recording, null);
        }
        catch (Exception ex) when (options.Encoder != RecorderEncoder.X264 && IsEncoderFailure(ex))
        {
            Log.Error($"Recorder failed to start with {options.Encoder}; retrying on the CPU", ex);
            try
            {
                await RunGatedAsync(() => _recorder.Start(options with { Encoder = RecorderEncoder.X264 }));
                SetState(RecorderState.Recording, null);
            }
            catch (Exception retry)
            {
                Fail(retry);
            }
        }
        catch (Exception ex)
        {
            Fail(ex);
        }

        _restarting = false;
        _bufferStarted = Environment.TickCount64;
        var clip = _clipAfterRestart;
        _clipAfterRestart = false;
        if (clip && State == RecorderState.Recording) _ = SaveAfterRestartAsync();
    }

    public Func<uint, uint, IReadOnlyList<OverlaySpec>>? OverlayProvider { get; set; }

    public void SetAudioVolume(string key, double volume) => _recorder.SetAudioVolume(key, volume);

    public void SetMetering(bool enabled) => _recorder.SetMetering(enabled);

    public float AudioLevelDb(string key) => _recorder.AudioLevelDb(key);

    private void ApplyLiveVolumes(RecorderSettings settings)
    {
        _recorder.SetAudioVolume(AudioKeys.Pc, settings.DesktopVolume);
        _recorder.SetAudioVolume(AudioKeys.Mic, settings.MicrophoneVolume);
        _recorder.SetAudioVolume(AudioKeys.Discord, settings.DiscordVolume);
        for (var i = 0; i < settings.CustomAudio.Count; i++) _recorder.SetAudioVolume(AudioKeys.Custom(i), settings.CustomAudio[i].Volume);
    }

    public (uint Width, uint Height) CanvasSize
    {
        get
        {
            if (_recorder.Options is { } options) return (options.BaseWidth, options.BaseHeight);
            var layout = Layout(_settings);
            return ((uint)layout.Width, (uint)layout.Height);
        }
    }

    public bool BrowserAvailable => _recorder.BrowserAvailable;

    public Task SetOverlaysAsync(IReadOnlyList<OverlaySpec> overlays) => RunGatedAsync(() => _recorder.SetOverlays(overlays));

    public Task<CapturedFrame?> CaptureFrameAsync() =>
        RunGatedAsync(() => Task.FromResult(_recorder.CaptureFrame(TimeSpan.FromSeconds(2))));

    public Task SetPreviewAsync(PreviewFrameHandler? handler, uint width) => RunGatedAsync(() => _recorder.SetPreview(handler, width));

    public Task RefreshBrowserAsync(string layerId) => RunGatedAsync(() => _recorder.RefreshBrowser(layerId));

    public event Action<string>? NoCompatibleEncoder;

    private static bool IsEncoderFailure(Exception ex) =>
        ex is not DllNotFoundException and not RecorderException { Reason: RecorderFailure.RuntimeMissing or RecorderFailure.NoPath };

    private void Fail(Exception ex)
    {
        Log.Error("Recorder failed to start", ex);
        var hint = ex switch
        {
            RecorderException { Reason: RecorderFailure.RuntimeMissing } => RecorderFailureHint.EngineMissing,
            RecorderException { Reason: RecorderFailure.NoPath } => RecorderFailureHint.NoPath,
            _ => RecorderFailureHint.None,
        };
        var problem = RecorderProblems.Diagnose(ex, AppContext.BaseDirectory, hint);
        Log.Info($"Recorder problem: {problem.Kind}{(problem.MissingFile is { } file ? $" ({file})" : string.Empty)}");
        SetState(RecorderState.Error, ex.Message, problem);
        if (!IsEncoderFailure(ex)) return;

        void Raise() => NoCompatibleEncoder?.Invoke(ex.Message);
        if (_ui.CheckAccess()) Raise();
        else _ui.Invoke(Raise);
    }

    public async Task SaveClipAsync()
    {
        if (_restarting)
        {
            _clipAfterRestart = true;
            return;
        }

        if (State != RecorderState.Recording || _saving) return;
        _saving = true;
        SavingChanged?.Invoke();
        try
        {
            var after = Math.Max(0, _settings.SecondsAfter);
            SaveStarted?.Invoke(after);
            if (after > 0) await Task.Delay(TimeSpan.FromSeconds(after));

            var saving = await RunGatedAsync(() => Task.FromResult(_recorder.BeginSave()));
            var path = await saving;
            if (ToolLocator.FindFfmpeg() is { } ffmpeg && ToolLocator.FindFfprobe() is { } ffprobe)
            {
                await ClipSync.FixAsync(ffmpeg, ffprobe, path);
            }

            await AddRescuedAsync(path);

            var limit = ClipStorage.GigabytesToBytes(_settings.StorageLimitGb);
            if (limit > 0)
            {
                var deleted = await Task.Run(() => ClipStorage.Enforce(_settings.ResolvedClipsFolder, limit, keep: path));
                if (deleted.Count > 0) Log.Info(Loc.F("storage.deleted", deleted.Count));
            }

            ClipSaved?.Invoke(path);
        }
        catch (TimeoutException ex)
        {
            Log.Error("Could not save the clip (the recorder is stuck)", ex);
            SaveFailed?.Invoke(Loc.T("clip.failed.stuck"));
            _saving = false;
            await RestartAfterStallAsync(notify: false);
        }
        catch (Exception ex)
        {
            Log.Error("Could not save the clip", ex);
            SaveFailed?.Invoke(ex.Message);
        }
        finally
        {
            _saving = false;
            SavingChanged?.Invoke();
        }
    }

    public event Action? SavingChanged;

    private int _timelapseSpeed;

    public bool IsTimelapseRunning { get; private set; }

    public DateTime TimelapseStartedAt { get; private set; }

    public event Action? TimelapseStarted;

    public event Action<string, TimeSpan, TimeSpan>? TimelapseSaved;

    public event Action<string>? TimelapseFailed;

    private bool _timelapseStarting;
    private bool _stopTimelapseWhenStarted;

    public bool IsTimelapseActive => IsTimelapseRunning || _timelapseStarting;

    public Task ToggleTimelapseAsync() => IsTimelapseActive ? StopTimelapseAsync() : StartTimelapseAsync();

    public async Task StartTimelapseAsync()
    {
        if (IsTimelapseActive) return;
        if (State != RecorderState.Recording)
        {
            TimelapseFailed?.Invoke(Loc.T("timelapse.needsRecorder"));
            return;
        }

        var speed = Math.Max(1, _settings.TimelapseSpeed);
        var fps = _recorder.Options?.Fps ?? 60;
        var raw = TimelapseFile.NewRawPath(_settings.ResolvedClipsFolder, DateTime.Now);
        _timelapseStarting = true;
        _stopTimelapseWhenStarted = false;
        try
        {
            await RunGatedAsync(() => _recorder.StartTimelapse(raw, TimelapseFile.Divisor(fps, speed)));
        }
        catch (Exception ex)
        {
            Log.Error("Could not start the timelapse", ex);
            TimelapseFailed?.Invoke(ex.Message);
            return;
        }
        finally
        {
            _timelapseStarting = false;
        }

        _timelapseSpeed = speed;
        TimelapseStartedAt = DateTime.Now;
        IsTimelapseRunning = true;
        TimelapseStarted?.Invoke();
        StateChanged?.Invoke();
        if (_stopTimelapseWhenStarted) await StopTimelapseAsync();
    }

    public async Task StopTimelapseAsync()
    {
        if (_timelapseStarting)
        {
            _stopTimelapseWhenStarted = true;
            return;
        }

        if (!IsTimelapseRunning) return;
        string? raw = null;
        await RunGatedAsync(() => raw = _recorder.StopTimelapse());
        IsTimelapseRunning = false;
        StateChanged?.Invoke();
        if (raw is not null) await FinishTimelapseAsync(raw, _timelapseSpeed, DateTime.Now - TimelapseStartedAt);
    }

    private void OnTimelapseInterrupted(string raw) => _ui.BeginInvoke(async () =>
    {
        if (!IsTimelapseRunning) return;
        IsTimelapseRunning = false;
        StateChanged?.Invoke();
        await FinishTimelapseAsync(raw, _timelapseSpeed, DateTime.Now - TimelapseStartedAt);
    });

    private async Task FinishTimelapseAsync(string raw, int speed, TimeSpan realLength)
    {
        var final = TimelapseFile.FinalPathFor(raw);
        try
        {
            var ffmpeg = ToolLocator.FindFfmpeg() ?? throw new FileNotFoundException(Loc.T("timelapse.noFfmpeg"));
            await TimelapseFile.SpeedUpAsync(ffmpeg, raw, final, speed);
            var result = realLength / speed;
            if (ToolLocator.FindFfprobe() is { } ffprobe)
            {
                try
                {
                    result = TimeSpan.FromSeconds((await Core.Media.MediaProbe.ProbeAsync(ffprobe, final)).Duration);
                }
                catch (Exception ex)
                {
                    Log.Warn($"Could not measure the timelapse: {ex.Message}");
                }
            }

            Log.Info($"Timelapse saved: {final} ({realLength:hh\\:mm\\:ss} -> {result.TotalSeconds:0.0}s at {speed}x)");
            TimelapseSaved?.Invoke(final, realLength, result);
        }
        catch (Exception ex)
        {
            Log.Error("Could not finish the timelapse", ex);
            TimelapseFailed?.Invoke(ex.Message);
        }
    }

    public void FinishTimelapseOnExit()
    {
        if (!IsTimelapseRunning) return;
        IsTimelapseRunning = false;
        try
        {
            if (!_gate.Wait(TimeSpan.FromSeconds(15))) return;
            string? raw;
            try
            {
                raw = _recorder.StopTimelapse();
            }
            finally
            {
                _gate.Release();
            }

            var ffmpeg = ToolLocator.FindFfmpeg();
            if (raw is null || ffmpeg is null) return;
            var speed = _timelapseSpeed;
            Task.Run(() => TimelapseFile.SpeedUpAsync(ffmpeg, raw, TimelapseFile.FinalPathFor(raw), speed)).Wait(TimeSpan.FromSeconds(30));
        }
        catch (Exception ex)
        {
            Log.Error("Could not finish the timelapse on exit", ex);
        }
    }

    public bool IsLongRecording { get; private set; }

    public DateTime LongRecordingStartedAt { get; private set; }

    public event Action? LongRecordingStarted;

    public event Action<string, TimeSpan, DateTime>? LongRecordingSaved;

    public event Action<string>? LongRecordingFailed;

    public Task ToggleLongRecordingAsync() => IsLongRecording ? StopLongRecordingAsync() : StartLongRecordingAsync();

    public async Task StartLongRecordingAsync()
    {
        if (IsLongRecording) return;
        if (State != RecorderState.Recording)
        {
            LongRecordingFailed?.Invoke(Loc.T("long.needsRecorder"));
            return;
        }

        var raw = Path.Combine(_settings.ResolvedClipsFolder, $".{ClipNames.Stem("Long", DateTime.Now)}-{Environment.TickCount64 % 100000}.rawr-raw.mp4");
        try
        {
            await RunGatedAsync(() => _recorder.StartLongRecording(raw));
        }
        catch (Exception ex)
        {
            Log.Error("Could not start the long recording", ex);
            LongRecordingFailed?.Invoke(ex.Message);
            return;
        }

        LongRecordingStartedAt = DateTime.Now;
        IsLongRecording = true;
        LongRecordingStarted?.Invoke();
        StateChanged?.Invoke();
    }

    public async Task StopLongRecordingAsync()
    {
        if (!IsLongRecording) return;
        string? raw = null;
        await RunGatedAsync(() => raw = _recorder.StopLongRecording());
        if (raw is not null) FinishLongRecording(raw);
    }

    private void FinishLongRecording(string raw)
    {
        if (!IsLongRecording) return;
        IsLongRecording = false;
        StateChanged?.Invoke();
        try
        {
            var final = TimelapseFile.FinalPathFor(raw);
            File.Move(raw, final);
            LongRecordingSaved?.Invoke(final, DateTime.Now - LongRecordingStartedAt, LongRecordingStartedAt);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error("Could not finish the long recording", ex);
            LongRecordingFailed?.Invoke(ex.Message);
        }
    }

    private IReadOnlyList<AudioDevice> _desktopDevices = [];
    private IReadOnlyList<AudioDevice> _microphones = [];

    public IReadOnlyList<AudioDevice> ListDesktopDevices() => _desktopDevices = SafeList(_recorder.ListDesktopDevices, _desktopDevices);

    public IReadOnlyList<AudioDevice> ListMicrophones() => _microphones = SafeList(_recorder.ListMicrophones, _microphones);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _watchdog.Stop();
        _loadMonitor.Stop();
        _gate.Wait(TimeSpan.FromSeconds(15));
        _recorder.Dispose();
    }

    public static RecorderOptions BuildOptions(RecorderSettings settings)
    {
        var layout = Layout(settings);
        var baseWidth = (uint)layout.Width;
        var baseHeight = (uint)layout.Height;
        var (width, height) = ((uint)layout.OutputWidth, (uint)layout.OutputHeight);
        var bufferSeconds = RecorderSettings.ClampClipSeconds(settings.SecondsBefore) + Math.Clamp(settings.SecondsAfter, 0, 120);

        return new RecorderOptions
        {
            RuntimeDirectory = AppContext.BaseDirectory,
            OutputDirectory = settings.ResolvedClipsFolder,
            Screens = settings.Screens.Count == 0 || settings.UsesWindow ? [] : layout.Screens,
            Window = settings.UsesWindow
                ? new GameTarget(Path.GetFileName(settings.WindowExecutable!), settings.WindowTitle ?? string.Empty, settings.WindowClass ?? string.Empty)
                : null,
            BaseWidth = baseWidth,
            BaseHeight = baseHeight,
            Width = width,
            Height = height,
            Fps = (uint)Math.Clamp(settings.Fps, 10, 240),
            BufferSeconds = bufferSeconds,
            BufferMaxMegabytes = Math.Max(2048, bufferSeconds * 5),
            Encoder = settings.Encoder == RecordingEncoder.Cpu ? RecorderEncoder.X264 : PickGpuEncoder(),
            Quality = settings.QualityLevel,
            AutoGameFocus = settings.AutoGameFocus,
            GameAudioOnly = settings.UsesGameAudio,
            CaptureDiscord = settings.CaptureDiscord,
            DiscordVolume = settings.DiscordVolume,
            CaptureDesktopAudio = settings.CaptureDesktopAudio,
            DesktopAudioDevice = string.IsNullOrWhiteSpace(settings.DesktopAudioDevice) ? "default" : settings.DesktopAudioDevice,
            DesktopVolume = settings.DesktopVolume,
            CaptureMicrophone = settings.CaptureMicrophone,
            MicrophoneDevice = string.IsNullOrWhiteSpace(settings.MicrophoneDevice) ? "default" : settings.MicrophoneDevice,
            MicrophoneVolume = settings.MicrophoneVolume,
            CustomAudio = settings.CustomAudio,
            TrackTitles =
            [
                Loc.T("track.mix"),
                Loc.T(settings.UsesGameAudio ? "track.game" : "track.desktop"),
                Loc.T("track.mic"),
                TrackNames.Discord,
                Loc.T("track.custom"),
            ],
        };
    }

    public static IReadOnlyList<System.Windows.Forms.Screen> ChosenScreens(RecorderSettings settings)
    {
        var all = System.Windows.Forms.Screen.AllScreens;
        var chosen = settings.Screens
            .Select(name => all.FirstOrDefault(s => string.Equals(s.DeviceName, name, StringComparison.OrdinalIgnoreCase)))
            .OfType<System.Windows.Forms.Screen>()
            .Take(2)
            .ToList();
        if (chosen.Count == 0) chosen.Add(System.Windows.Forms.Screen.PrimaryScreen ?? all[0]);
        return chosen;
    }

    public static CanvasLayout Layout(RecorderSettings settings) =>
        ScreenLayout.Compute(
            (settings.UsesWindow ? [System.Windows.Forms.Screen.PrimaryScreen ?? System.Windows.Forms.Screen.AllScreens[0]] : ChosenScreens(settings))
                .Select(s => new ScreenSource(s.DeviceName, s.Bounds.Width, s.Bounds.Height)).ToList(),
            settings.Arrangement,
            settings.TargetHeight);

    internal static (uint Width, uint Height) ScaleTo(uint baseWidth, uint baseHeight, RecordingResolution resolution)
    {
        uint target = resolution switch
        {
            RecordingResolution.P1440 => 1440,
            RecordingResolution.P1080 => 1080,
            RecordingResolution.P720 => 720,
            _ => baseHeight,
        };
        if (target >= baseHeight) return (baseWidth, baseHeight);
        var width = (uint)Math.Round(baseWidth * (double)target / baseHeight) & ~1u;
        return (width, target);
    }

    private static RecorderEncoder PickGpuEncoder()
    {
        var vendors = EncoderDetector.InstalledGpuVendors();
        if (vendors.Contains(EncoderVendor.Nvidia)) return RecorderEncoder.NvencH264;
        if (vendors.Contains(EncoderVendor.Amd)) return RecorderEncoder.AmdH264;
        if (vendors.Contains(EncoderVendor.Intel)) return RecorderEncoder.QsvH264;
        return RecorderEncoder.X264;
    }

    private IReadOnlyList<AudioDevice> SafeList(Func<IReadOnlyList<AudioDevice>> list, IReadOnlyList<AudioDevice> previous)
    {
        if (_disposed || !_gate.Wait(TimeSpan.Zero)) return previous;
        try
        {
            return list();
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not list audio devices: {ex.Message}");
            return previous;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task RunGatedAsync(Action action)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await Task.Run(action).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<T> RunGatedAsync<T>(Func<Task<T>> action)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run(action).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void SetState(RecorderState state, string? error, RecorderProblem? problem = null)
    {
        void Apply()
        {
            State = state;
            Error = error;
            Problem = state == RecorderState.Error ? problem : null;
            _stalledChecks = 0;
            _lastFrames = -1;
            _lastCheck = 0;
            if (state is RecorderState.Off or RecorderState.Error) SetOverloaded(false);
            if (state == RecorderState.Recording) _watchdog.Start();
            else _watchdog.Stop();
            StateChanged?.Invoke();
        }

        if (_ui.CheckAccess()) Apply();
        else _ui.Invoke(Apply);
    }
}
