using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Rawr.Controls;
using Rawr.Core.Clips;
using Rawr.Core.Diagnostics;
using Rawr.Core.Export;
using Rawr.Core.Localization;
using Rawr.Core.Media;
using Rawr.Core.Settings;
using Rawr.Core.Tools;
using Rawr.Player;
using Rawr.Services;
using Rawr.Utils;
using Rawr.ViewModels;
using Microsoft.Win32;

namespace Rawr;

public partial class EditorView : UserControl
{
    internal static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".mov", ".m4v", ".flv", ".ts", ".m2ts", ".webm", ".avi",
    };

    private readonly EditorViewModel _vm = new();
    private readonly AppSettings _settings = App.Instance.Settings;
    private readonly string? _ffmpeg = ToolLocator.FindFfmpeg();
    private readonly string? _ffprobe = ToolLocator.FindFfprobe();
    private string? _pendingFile;
    private bool _loadedOnce;
    private readonly DispatcherTimer _graphTimer;
    private readonly TaskCompletionSource<IntPtr> _hostHandle = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private Task<IReadOnlyList<VideoEncoder>> _encoders = Task.FromResult<IReadOnlyList<VideoEncoder>>([]);
    private MpvPlayer? _player;
    private MediaInfo? _media;
    private CancellationTokenSource? _waveformCts;
    private CancellationTokenSource? _exportCts;
    private bool _loopSelection;
    private long _lastLoopSeek;
    private double _playerSpeed = 1;
    private bool _opening;

    public EditorView()
    {
        InitializeComponent();
        DataContext = _vm;

        _vm.AudioMode = _settings.AudioMode;
        _vm.VideoMode = _settings.VideoMode;
        _vm.Quality = _settings.Quality;
        _vm.SendToRecycleBin = _settings.SendOriginalToRecycleBin;
        _vm.PropertyChanged += OnViewModelPropertyChanged;

        _graphTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(110) };
        _graphTimer.Tick += (_, _) =>
        {
            _graphTimer.Stop();
            ApplyPreviewGraph();
        };

        VideoHost.HandleCreated += (_, _) => _hostHandle.TrySetResult(VideoHost.VideoHandle);
        VideoHost.VideoClicked += (_, _) =>
        {
            TogglePlay();
            Keyboard.Focus(this);
        };
        VideoHost.VideoDoubleClicked += (_, _) =>
        {
            TogglePlay();
            ToggleFullscreen();
            Keyboard.Focus(this);
        };
        VolumeSlider.Value = Math.Clamp(_settings.EditorVolume, 0, 100);
        UpdateVolumeUi();
        VideoHost.FilesDropped += async (_, files) => await OpenFirstSupportedAsync(files);

        AddHandler(TimelineEvents.SeekRequestedEvent, new SeekRequestedEventHandler(OnSeekRequested));
        PlayheadLayer.SizeChanged += (_, _) => UpdatePlayhead();
        TimelineGrid.PreviewMouseWheel += OnTimelineWheel;
        Trim.SplitDoubleClicked += time => _vm.Edits.JoinAt(time, 0.001);

        Loc.Instance.LanguageChanged += OnLanguageChanged;
        Themes.ThemeManager.Changed += UpdateRecorderChip;
        App.Instance.RecorderStatusChanged += UpdateRecorderChip;
        UpdateRecorderChip();

        Loaded += OnLoaded;
        DragOver += OnDragOver;
        Drop += OnDrop;
    }

    public event Action? BackRequested;

    private Window? HostWindow => Window.GetWindow(this);

    public Task OpenExternalAsync(string path)
    {
        if (_loadedOnce) return OpenFileAsync(path);
        _pendingFile = path;
        return Task.CompletedTask;
    }

    public void Pause()
    {
        _player?.SetPaused(true);
        _loopSelection = false;
    }

    public void Shutdown()
    {
        _exportCts?.Cancel();
        _waveformCts?.Cancel();
        _player?.Dispose();
        _player = null;
        _settings.Save();
            Loc.Instance.LanguageChanged -= OnLanguageChanged;
            Themes.ThemeManager.Changed -= UpdateRecorderChip;
            App.Instance.RecorderStatusChanged -= UpdateRecorderChip;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_loadedOnce) return;
        _loadedOnce = true;
        if (HostWindow is { } host)
        {
            host.PreviewKeyDown += (s, args) =>
            {
                if (IsVisible) OnPreviewKeyDown(s, args);
            };
        }

        if (_ffmpeg is null || _ffprobe is null)
        {
            MemeDialog.Present(MemeKind.NoCodecs, Loc.T("meme.noEncoder.title"), Loc.T("meme.noEncoder.ffmpeg"), owner: HostWindow);
        }
        else
        {
            _encoders = DetectEncodersAsync(_ffmpeg);
        }

        if (!MpvPlayer.IsLibraryPresent) _vm.PlayerError = Loc.T("msg.mpvMissing");

        if (_pendingFile is { } pending)
        {
            _pendingFile = null;
            await OpenFileAsync(pending);
        }

#if DEBUG
        await RunDebugHooksAsync();
#endif
    }

    private async Task<IReadOnlyList<VideoEncoder>> DetectEncodersAsync(string ffmpeg)
    {
        try
        {
            return await EncoderDetector.DetectAsync(ffmpeg);
        }
        catch (Exception ex)
        {
            Log.Error("Encoder detection failed", ex);
            return [EncoderDetector.Libx264];
        }
        finally
        {
            _ = Dispatcher.InvokeAsync(UpdateEncoderText);
        }
    }

    private void OnLanguageChanged()
    {
        _vm.RefreshLocalizedText();
        UpdateEncoderText();
        UpdateRecorderChip();
    }

    private void UpdateRecorderChip()
    {
        var app = App.Instance;
        var recorder = app.Recorder;
        if (recorder is null)
        {
            RecorderChip.Visibility = Visibility.Collapsed;
            return;
        }

        RecorderChip.Visibility = Visibility.Visible;
        var (key, brush) = recorder.State switch
        {
            RecorderState.Recording => ("rec.chip.recording", (Brush)FindResource("DangerBrush")),
            RecorderState.Starting => ("rec.chip.starting", (Brush)FindResource("WarningBrush")),
            RecorderState.Error => ("rec.chip.error", (Brush)FindResource("DangerBrush")),
            _ => ("rec.chip.off", (Brush)FindResource("TextMutedBrush")),
        };
        RecorderDot.Fill = brush;
        RecorderText.Text = Loc.T(key);
        var seconds = _settings.Recorder.SecondsBefore + _settings.Recorder.SecondsAfter;
        RecorderChip.ToolTip = recorder.State == RecorderState.Error
            ? Loc.F("tray.error", recorder.Error ?? string.Empty)
            : Loc.F("rec.chip.tip", app.HotkeyText, seconds);
    }

    private void OnSettingsClick(object sender, RoutedEventArgs e) => App.Instance.ShowSettings();

    private void OnBackClick(object sender, RoutedEventArgs e) => RequestBack();

    private void RequestBack()
    {
        if (HasUnsavedChanges)
        {
            var text = Loc.T("editor.leave.unsaved");
            var answer = HostWindow is { } owner
                ? MessageBox.Show(owner, text, "Rawr", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
                : MessageBox.Show(text, "Rawr", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes) return;
        }

        ExitFullscreen();
        BackRequested?.Invoke();
    }

    private string? _savedState;

    private string EditState() => string.Join("|",
        _vm.FilePath,
        FormattableString.Invariant($"{_vm.InPoint:0.000}-{_vm.OutPoint:0.000}"),
        string.Join(";", _vm.Edits.Parts.Select(p => FormattableString.Invariant($"{p.Start:0.000},{p.End:0.000},{p.Removed},{p.Speed}"))),
        string.Join(";", _vm.Tracks.Select(t => FormattableString.Invariant($"{t.Enabled},{t.Volume:0.###}"))));

    public bool HasUnsavedChanges => _vm.HasFile && _savedState is not null && EditState() != _savedState;

    private bool _fullscreen;
    private (WindowStyle Style, ResizeMode Resize, WindowState State) _windowBefore;
    private Thickness _layoutMargin;
    private readonly List<(UIElement Element, Visibility Visibility)> _hiddenForFullscreen = [];

    private void ToggleFullscreen()
    {
        if (_fullscreen) ExitFullscreen();
        else EnterFullscreen();
    }

    private void EnterFullscreen()
    {
        if (_fullscreen || !_vm.HasFile || HostWindow is not { } window) return;
        _fullscreen = true;
        _windowBefore = (window.WindowStyle, window.ResizeMode, window.WindowState);
        _hiddenForFullscreen.Clear();
        foreach (UIElement child in LayoutRoot.Children)
        {
            if (ReferenceEquals(child, VideoArea)) continue;
            _hiddenForFullscreen.Add((child, child.Visibility));
            child.Visibility = Visibility.Collapsed;
        }

        _hiddenForFullscreen.Add((VolumePanel, VolumePanel.Visibility));
        VolumePanel.Visibility = Visibility.Collapsed;
        _layoutMargin = LayoutRoot.Margin;
        LayoutRoot.Margin = new Thickness(0);
        VideoFrame.CornerRadius = new CornerRadius(0);
        VideoFrame.BorderThickness = new Thickness(0);
        window.WindowStyle = WindowStyle.None;
        window.ResizeMode = ResizeMode.NoResize;
        if (window.WindowState == WindowState.Maximized) window.WindowState = WindowState.Normal;
        window.WindowState = WindowState.Maximized;
    }

    private void ExitFullscreen()
    {
        if (!_fullscreen) return;
        _fullscreen = false;
        foreach (var (element, visibility) in _hiddenForFullscreen) element.Visibility = visibility;
        _hiddenForFullscreen.Clear();
        LayoutRoot.Margin = _layoutMargin;
        VideoFrame.CornerRadius = new CornerRadius(12);
        VideoFrame.BorderThickness = new Thickness(1);
        if (HostWindow is not { } window) return;
        window.WindowState = WindowState.Normal;
        window.WindowStyle = _windowBefore.Style;
        window.ResizeMode = _windowBefore.Resize;
        window.WindowState = _windowBefore.State;
    }

    private bool _hintPending;

    private void ShowFullscreenHint()
    {
        if (!_hintPending || _player is null) return;
        _hintPending = false;
        if (_settings.FullscreenHintsShown >= 2) return;
        _settings.FullscreenHintsShown++;
        _settings.Save();
        _player.ShowText(Loc.T("editor.fullscreenHint"), TimeSpan.FromSeconds(2));
    }

    private double _volumeBeforeMute = 100;

    private void OnVolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        _settings.EditorVolume = e.NewValue;
        _player?.SetVolume(e.NewValue);
        UpdateVolumeUi();
    }

    private void OnMuteClick(object sender, RoutedEventArgs e)
    {
        if (VolumeSlider.Value > 0)
        {
            _volumeBeforeMute = VolumeSlider.Value;
            VolumeSlider.Value = 0;
        }
        else
        {
            VolumeSlider.Value = _volumeBeforeMute > 0 ? _volumeBeforeMute : 100;
        }
    }

    private void UpdateVolumeUi()
    {
        if (VolumeText is null || MuteButton is null) return;
        var volume = VolumeSlider.Value;
        VolumeText.Text = volume.ToString("0", Loc.Instance.Culture);
        MuteButton.Content = volume <= 0 ? "\uE74F" : volume < 34 ? "\uE993" : volume < 67 ? "\uE994" : "\uE995";
    }

    private async Task OpenFileAsync(string path)
    {
        if (_opening || _vm.Overlay is OverlayMode.Exporting or OverlayMode.ConfirmOverwrite) return;
        if (!File.Exists(path))
        {
            _vm.ShowStatus(Loc.F("msg.fileMissing", Path.GetFileName(path)), isError: true);
            return;
        }

        if (_ffprobe is null) return;

        _opening = true;
        SetLoading(true);
        try
        {
            MediaInfo info;
            try
            {
                info = await MediaProbe.ProbeAsync(_ffprobe, path);
            }
            catch (Exception ex)
            {
                Log.Error($"Could not probe {path}", ex);
                SetLoading(false);
                _vm.ShowError(Loc.T("msg.openFailed"), ex.Message);
                return;
            }

            if (info.Duration <= 0 || (info.Video is null && info.AudioTracks.Count == 0))
            {
                SetLoading(false);
                _vm.ShowError(Loc.T("msg.openFailed"), Loc.T("msg.noStreams"));
                return;
            }

            if (_vm.IsError) _vm.CloseOverlay();
            _waveformCts?.Cancel();
            _player?.SetPaused(true);
            _loopSelection = false;
            _media = info;

            foreach (var track in _vm.Tracks) track.PropertyChanged -= OnTrackPropertyChanged;
            _vm.LoadMedia(info);
            foreach (var track in _vm.Tracks) track.PropertyChanged += OnTrackPropertyChanged;
            _savedState = EditState();
            _hintPending = true;

            if (HostWindow is { } window) window.Title = $"{info.FileName} — Rawr";
            _settings.LastOpenFolder = Path.GetDirectoryName(path);
            _settings.Save();
            UpdateEncoderText();
            UpdatePlayhead();

            var player = await EnsurePlayerAsync();
            if (player is not null)
            {
                player.SetAudioGraph(AudioMixGraph.BuildPreviewGraph(CurrentTrackSettings()));
                player.SetPaused(true);
                player.Load(path);
            }
            else
            {
                SetLoading(false);
            }

            UpdateVideoVisibility();
            Log.Info($"Opened {path}: {info.Duration:0.00}s, {info.AudioTracks.Count} audio track(s), video={info.Video?.Codec}");

            if (_ffmpeg is not null && info.AudioTracks.Count > 0)
            {
                var cts = new CancellationTokenSource();
                _waveformCts = cts;
                _ = LoadWaveformsAsync(info, cts.Token);
            }
        }
        finally
        {
            _opening = false;
        }
    }

    private int _loadingGeneration;

    private async void SetLoading(bool loading)
    {
        var generation = ++_loadingGeneration;
        _vm.IsLoadingClip = loading;
        UpdateVideoVisibility();
        if (!loading) return;
        await Task.Delay(TimeSpan.FromSeconds(15));
        if (generation == _loadingGeneration && _vm.IsLoadingClip) SetLoading(false);
    }

    private async Task LoadWaveformsAsync(MediaInfo info, CancellationToken ct)
    {
        try
        {
            var buckets = (int)Math.Clamp(info.Duration * 500, 2400, 400_000);
            float[][]? live = null;
            var refresh = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Background, (_, _) =>
            {
                if (live is null || ct.IsCancellationRequested || !ReferenceEquals(info, _media)) return;
                for (var i = 0; i < live.Length && i < _vm.Tracks.Count; i++) _vm.Tracks[i].Peaks = (float[])live[i].Clone();
            }, Dispatcher);
            float[][] peaks;
            try
            {
                peaks = await WaveformExtractor.ExtractAsync(_ffmpeg!, info, buckets, ct, started: p => live = p);
            }
            finally
            {
                refresh.Stop();
            }

            if (ct.IsCancellationRequested || !ReferenceEquals(info, _media)) return;
            for (var i = 0; i < peaks.Length && i < _vm.Tracks.Count; i++) _vm.Tracks[i].Peaks = peaks[i];
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.Warn($"Waveforms unavailable: {ex.Message}");
        }
    }

    private async Task OpenFirstSupportedAsync(IEnumerable<string> files)
    {
        var file = files.FirstOrDefault(f => SupportedExtensions.Contains(Path.GetExtension(f)) && File.Exists(f));
        if (file is null)
        {
            _vm.ShowStatus(Loc.T("msg.unsupported"), isError: true);
            return;
        }

        await OpenFileAsync(file);
    }

    private async Task PromptOpenAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = Loc.T("dialog.open.title"),
            Filter = Loc.T("dialog.open.filter"),
            InitialDirectory = Directory.Exists(_settings.LastOpenFolder)
                ? _settings.LastOpenFolder
                : _settings.Recorder.ResolvedClipsFolder,
        };
        if (dialog.ShowDialog(HostWindow) == true) await OpenFileAsync(dialog.FileName);
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) && !_vm.IsOverlayVisible
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files) await OpenFirstSupportedAsync(files);
    }

    private async Task<MpvPlayer?> EnsurePlayerAsync()
    {
        if (_player is not null) return _player;
        if (!MpvPlayer.IsLibraryPresent) return null;

        try
        {
            if (VideoHost.Visibility != Visibility.Visible) VideoHost.Visibility = Visibility.Visible;
            var completed = await Task.WhenAny(_hostHandle.Task, Task.Delay(TimeSpan.FromSeconds(5)));
            if (completed != _hostHandle.Task) throw new TimeoutException("The video window was not created in time.");

            var handle = _hostHandle.Task.Result;
            var player = await Task.Run(() => new MpvPlayer(handle, Dispatcher));
            player.PositionChanged += OnPlayerPositionChanged;
            player.PauseChanged += paused => _vm.IsPlaying = !paused;
            player.PlaybackError += message =>
            {
                SetLoading(false);
                _vm.ShowStatus(Loc.F("msg.playbackFailed", message), isError: true);
            };
            player.Ready += () =>
            {
                if (_vm.IsLoadingClip) SetLoading(false);
                ShowFullscreenHint();
            };
            player.SetVolume(VolumeSlider.Value);
            _player = player;
            _vm.PlayerError = null;
            return player;
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException
                                       or InvalidOperationException or TimeoutException)
        {
            Log.Error("Could not start the mpv preview", ex);
            _vm.PlayerError = Loc.F("msg.mpvFailed", ex.Message);
            return null;
        }
        finally
        {
            UpdateVideoVisibility();
        }
    }

    private void OnPlayerPositionChanged(double t)
    {
        _vm.Position = t;
        UpdatePlayhead();
        if (_player is not { IsPaused: false } player) return;

        _vm.KeepVisible(t);
        ApplyPlaybackSpeed(t);

        double? target = null;
        var edits = _vm.Edits;
        var index = edits.IndexAt(t);
        if (index >= 0 && edits.Parts[index].Removed) target = edits.Parts[index].End;
        if (_loopSelection && (t >= _vm.OutPoint || t < _vm.InPoint - 0.05 || (target is { } next && next >= _vm.OutPoint)))
        {
            target = edits.NextPlayable(_vm.InPoint, _vm.InPoint, _vm.OutPoint) ?? _vm.InPoint;
        }

        if (target is { } seekTo && Environment.TickCount64 - _lastLoopSeek > 250)
        {
            _lastLoopSeek = Environment.TickCount64;
            player.Seek(seekTo, exact: true);
        }
    }

    private void ApplyPlaybackSpeed(double t)
    {
        if (_player is null) return;
        var speed = _vm.Edits.SpeedAt(t);
        if (Math.Abs(speed - _playerSpeed) < 1e-9) return;
        _playerSpeed = speed;
        _player.SetSpeed(speed);
    }

    private void UpdateVideoVisibility()
    {
        var show = _vm.HasFile && _player is not null && _vm.Overlay == OverlayMode.None && !_vm.IsLoadingClip;
        VideoHost.Visibility = show ? Visibility.Visible : Visibility.Hidden;
    }

    private void UpdatePlayhead()
    {
        var width = PlayheadLayer.ActualWidth;
        var span = _vm.ViewSpan;
        var x = span > 0 ? (_vm.Position - _vm.ViewStart) / span * width : 0;
        var visible = _vm.HasFile && x >= -1 && x <= width + 1;
        Playhead.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        Canvas.SetLeft(Playhead, x - Playhead.Width / 2);
    }

    private void TogglePlay()
    {
        if (_player is null || !_vm.HasFile || _vm.IsOverlayVisible) return;

        if (_player.IsPaused)
        {
            var position = _vm.Position;
            var atSelectionEnd = position >= _vm.OutPoint - 0.05 && position <= _vm.OutPoint + 0.25;
            var atFileEnd = position >= _vm.Duration - 0.05;
            if (atSelectionEnd || atFileEnd)
            {
                position = _vm.InPoint;
                SeekTo(position, exact: true);
            }

            if (_vm.HasEdits && _vm.Edits.NextPlayable(position, 0, _vm.Duration) is { } playable && playable > position + 1e-3)
            {
                position = playable;
                SeekTo(position, exact: true);
            }

            _loopSelection = true;
            ApplyPlaybackSpeed(position);
            _player.SetPaused(false);
        }
        else
        {
            _player.SetPaused(true);
        }
    }

    private double ClampToSelection(double time)
    {
        time = Math.Clamp(time, 0, _vm.Duration);
        return _vm.OutPoint > _vm.InPoint ? Math.Clamp(time, _vm.InPoint, _vm.OutPoint) : time;
    }

    private void SeekTo(double time, bool exact)
    {
        if (!_vm.HasFile) return;
        time = ClampToSelection(time);
        _vm.Position = time;
        _vm.KeepVisible(time);
        UpdatePlayhead();
        _player?.Seek(time, exact);
        if (_player is { IsPaused: false }) _loopSelection = true;
    }

    private void OnSeekRequested(object sender, SeekRequestedEventArgs e) => SeekTo(e.Time, e.Exact);

    private void SetInAtPlayhead()
    {
        if (!_vm.HasFile) return;
        _vm.InPoint = Math.Clamp(_vm.Position, 0, Math.Max(0, _vm.OutPoint - EditorViewModel.MinSelection));
    }

    private void SetOutAtPlayhead()
    {
        if (!_vm.HasFile) return;
        _vm.OutPoint = Math.Clamp(_vm.Position, Math.Min(_vm.Duration, _vm.InPoint + EditorViewModel.MinSelection), _vm.Duration);
    }

    private IReadOnlyList<TrackSetting> CurrentTrackSettings() => _vm.Tracks.Select(t => t.ToSetting()).ToList();

    private void OnTrackPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TrackViewModel.Enabled) or nameof(TrackViewModel.Volume))
        {
            _graphTimer.Stop();
            _graphTimer.Start();
        }
    }

    private void ApplyPreviewGraph()
    {
        if (_player is null || _vm.Tracks.Count == 0) return;
        _player.SetAudioGraph(AudioMixGraph.BuildPreviewGraph(CurrentTrackSettings()));
    }

    private void OnVolumeSliderDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: TrackViewModel track }) track.Volume = 1.0;
        e.Handled = true;
    }

    private void UpdateEncoderText()
    {
        if (_media?.Video is null)
        {
            _vm.EncoderText = string.Empty;
            return;
        }

        if (_vm.EffectiveVideoMode == VideoExportMode.FastCopy)
        {
            _vm.EncoderText = Loc.T("encoder.copy");
            return;
        }

        if (!_encoders.IsCompleted)
        {
            _vm.EncoderText = Loc.T("encoder.detecting");
            return;
        }

        var encoder = EncoderDetector.Choose(_encoders.Result, EncoderDetector.FamilyFromCodec(_media.Video.Codec));
        _vm.EncoderText = encoder is null ? Loc.T("encoder.none") : Loc.F("encoder.using", encoder.DisplayName);
    }

    private async Task RunExportAsync(bool overwrite)
    {
        if (_media is null) return;
        var media = _media;
        var sourcePath = media.FilePath;
        if (_ffmpeg is null)
        {
            ShowNoEncoder(null);
            return;
        }

        if (!File.Exists(sourcePath))
        {
            ShowClipGone(media);
            return;
        }

        _player?.SetPaused(true);
        _loopSelection = false;
        using var cts = new CancellationTokenSource();
        _exportCts = cts;
        _vm.BeginExport(Loc.T(overwrite ? "export.overwriting" : "export.savingCopy"));
        UpdateVideoVisibility();

        var unloaded = false;
        var stopwatch = Stopwatch.StartNew();
        try
        {
            VideoEncoder? encoder = null;
            VideoEncoder? fallback = null;
            if (_vm.EffectiveVideoMode == VideoExportMode.Precise && media.Video is not null)
            {
                _vm.ProgressText = Loc.T("export.preparingEncoder");
                var encoders = await _encoders;
                encoder = EncoderDetector.Choose(encoders, EncoderDetector.FamilyFromCodec(media.Video.Codec));
                if (encoder is null)
                {
                    _vm.CloseOverlay();
                    ShowNoEncoder(null);
                    return;
                }

                fallback = encoder.IsHardware ? EncoderDetector.SoftwareFallback(encoders, encoder) : null;
            }

            var editsFolder = ClipFolders.Edits(_settings.Recorder.ResolvedClipsFolder);
            if (!overwrite) Directory.CreateDirectory(editsFolder);
            var output = overwrite ? OutputPaths.TempPathFor(sourcePath) : OutputPaths.NewCopyPath(sourcePath, folder: editsFolder);
            var request = new ExportRequest
            {
                Source = media,
                OutputPath = output,
                Start = _vm.InPoint,
                End = _vm.OutPoint,
                Segments = _vm.HasEdits ? _vm.Edits.Segments(_vm.InPoint, _vm.OutPoint) : null,
                Tracks = CurrentTrackSettings(),
                AudioMode = _vm.AudioMode,
                VideoMode = _vm.EffectiveVideoMode,
                Quality = _vm.Quality,
                Encoder = encoder,
            };

            var stage = encoder is null ? Loc.T("export.exporting") : Loc.F("export.exportingWith", encoder.DisplayName);
            var progress = new Progress<ExportProgress>(p =>
            {
                if (p.Stage is not null) stage = p.Stage;
                _vm.Progress = p.Fraction;
                _vm.ProgressText = string.Format(Loc.Instance.Culture, "{0}  ·  {1:P0}", stage, p.Fraction);
            });

            var clipSource = ClipSourceStore.Read(sourcePath);
            var used = await new ClipExporter(_ffmpeg).ExportAsync(request, progress, fallback, cts.Token);
            var finalPath = output;

            if (overwrite)
            {
                _vm.CanCancel = false;
                _vm.ProgressText = Loc.T("export.replacing");
                if (_player is not null)
                {
                    await _player.UnloadAsync(TimeSpan.FromSeconds(3));
                    unloaded = true;
                }

                finalPath = await FileReplacer.ReplaceAsync(sourcePath, output, _vm.SendToRecycleBin);
                _settings.SendOriginalToRecycleBin = _vm.SendToRecycleBin;
                _settings.Save();
            }

            if (clipSource is not null) ClipSourceStore.Write(finalPath, clipSource);
            _vm.CloseOverlay();
            var size = EditorViewModel.FormatSize(new FileInfo(finalPath).Length);
            var how = used is null ? string.Empty : $" · {used.DisplayName}";
            var seconds = stopwatch.Elapsed.TotalSeconds;
            Log.Info($"Exported {finalPath} ({size}) in {seconds:0.0}s{how}");

            if (overwrite)
            {
                await OpenFileAsync(finalPath);
                var bin = _vm.SendToRecycleBin ? Loc.T("export.originalInBin") : string.Empty;
                _vm.ShowStatus(Loc.F("export.overwritten", size, seconds, how, bin), finalPath);
            }
            else
            {
                _savedState = EditState();
                _vm.ShowStatus(Loc.F("export.copySaved", Path.GetFileName(finalPath), size, seconds, how), finalPath);
            }
        }
        catch (OperationCanceledException)
        {
            _vm.CloseOverlay();
            _vm.ShowStatus(Loc.T("export.cancelled"));
        }
        catch (Exception) when (!File.Exists(sourcePath) && !unloaded)
        {
            _vm.CloseOverlay();
            ShowClipGone(media);
        }
        catch (ExportException ex) when (ex.EncoderFailure)
        {
            _vm.CloseOverlay();
            ShowNoEncoder(ex.Details ?? ex.Message);
        }
        catch (ExportException ex)
        {
            _vm.ShowError(Loc.T("export.failed"), ex.Message, ex.Details);
        }
        catch (Exception ex)
        {
            Log.Error("Export failed", ex);
            _vm.ShowError(Loc.T("export.unexpected"), ex.Message);
        }
        finally
        {
            _exportCts = null;
            if (unloaded && _vm.Overlay == OverlayMode.Error && File.Exists(sourcePath)) _player?.Load(sourcePath);
            UpdateVideoVisibility();
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(EditorViewModel.AudioMode):
                _settings.AudioMode = _vm.AudioMode;
                _settings.Save();
                break;
            case nameof(EditorViewModel.VideoMode):
                _settings.VideoMode = _vm.VideoMode;
                _settings.Save();
                UpdateEncoderText();
                break;
            case nameof(EditorViewModel.Quality):
                _settings.Quality = _vm.Quality;
                _settings.Save();
                break;
            case nameof(EditorViewModel.Overlay):
            case nameof(EditorViewModel.HasFile):
                UpdateVideoVisibility();
                break;
            case nameof(EditorViewModel.InPoint):
            case nameof(EditorViewModel.OutPoint):
                if (_vm.HasFile && Math.Abs(ClampToSelection(_vm.Position) - _vm.Position) > 1e-6) SeekTo(_vm.Position, exact: true);
                break;
            case nameof(EditorViewModel.Duration):
            case nameof(EditorViewModel.ViewStart):
            case nameof(EditorViewModel.ViewEnd):
                UpdatePlayhead();
                break;
            case nameof(EditorViewModel.HasEdits):
                UpdateEncoderText();
                break;
            case nameof(EditorViewModel.Parts):
                if (_player is { IsPaused: false }) ApplyPlaybackSpeed(_vm.Position);
                UpdateRemovePartButton();
                break;
            case nameof(EditorViewModel.CurrentPartRemoved):
            case nameof(EditorViewModel.CurrentPart):
                UpdateRemovePartButton();
                break;
        }
    }

    private void UpdateRemovePartButton()
    {
        var removed = _vm.CurrentPartRemoved;
        RemovePartText.Text = Loc.T(removed ? "editor.restorePart" : "editor.removePart");
        RemovePartGlyph.Text = removed ? "\uE777" : "\uE74D";
    }

    private void SplitAtPlayhead()
    {
        if (!_vm.HasFile) return;
        if (!_vm.Edits.Split(_vm.Position)) _vm.ShowStatus(Loc.T("editor.split.tooClose"));
    }

    private void ToggleCurrentPart()
    {
        if (!_vm.HasFile || _vm.CurrentPart < 0) return;
        _vm.Edits.ToggleRemoved(_vm.CurrentPart);
    }

    private void ZoomAtPlayhead(double factor)
    {
        if (!_vm.HasFile) return;
        var anchor = _vm.Position >= _vm.ViewStart && _vm.Position <= _vm.ViewEnd
            ? _vm.Position
            : (_vm.ViewStart + _vm.ViewEnd) / 2;
        _vm.Zoom(factor, anchor);
    }

    private void OnTimelineWheel(object sender, MouseWheelEventArgs e)
    {
        if (!_vm.HasFile || Trim.ActualWidth <= 0) return;
        var notches = e.Delta / 120.0;
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            var x = e.GetPosition(Trim).X;
            var anchor = Math.Clamp(_vm.ViewStart + x / Trim.ActualWidth * _vm.ViewSpan, 0, _vm.Duration);
            _vm.Zoom(Math.Pow(1.25, notches), anchor);
            e.Handled = true;
        }
        else if (_vm.IsZoomed)
        {
            _vm.ScrollValue = _vm.ViewStart - notches * _vm.ViewSpan * 0.15;
            e.Handled = true;
        }
    }

    private void OnSplitClick(object sender, RoutedEventArgs e) => SplitAtPlayhead();

    private void OnRemovePartClick(object sender, RoutedEventArgs e) => ToggleCurrentPart();

    private void OnSpeedAllClick(object sender, RoutedEventArgs e)
    {
        if (_vm.CurrentSpeed is { } speed) _vm.Edits.SetSpeedForAll(speed.Value);
    }

    private void OnUndoClick(object sender, RoutedEventArgs e) => _vm.Edits.Undo();

    private void OnRedoClick(object sender, RoutedEventArgs e) => _vm.Edits.Redo();

    private void OnZoomInClick(object sender, RoutedEventArgs e) => ZoomAtPlayhead(2);

    private void OnZoomOutClick(object sender, RoutedEventArgs e) => ZoomAtPlayhead(0.5);

    private void OnZoomFitClick(object sender, RoutedEventArgs e) => _vm.ZoomToFit();

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBox) return;

        if (_vm.IsOverlayVisible)
        {
            if (e.Key == Key.Escape)
            {
                if (_vm.IsExporting) _exportCts?.Cancel();
                else _vm.CloseOverlay();
                e.Handled = true;
            }

            return;
        }

        var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        var shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        var step = shift ? 1.0 : 5.0;

        switch (e.Key)
        {
            case Key.O when ctrl:
                _ = PromptOpenAsync();
                break;
            case Key.S when ctrl:
                if (_vm.CanExport) _ = RunExportAsync(overwrite: false);
                break;
            case Key.S:
                SplitAtPlayhead();
                break;
            case Key.Delete:
            case Key.Back:
                ToggleCurrentPart();
                break;
            case Key.Z when ctrl && shift:
            case Key.Y when ctrl:
                _vm.Edits.Redo();
                break;
            case Key.Z when ctrl:
                _vm.Edits.Undo();
                break;
            case Key.D0 when ctrl:
            case Key.NumPad0 when ctrl:
                _vm.ZoomToFit();
                break;
            case Key.OemPlus:
            case Key.Add:
                ZoomAtPlayhead(2);
                break;
            case Key.OemMinus:
            case Key.Subtract:
                ZoomAtPlayhead(0.5);
                break;
            case Key.Space:
            case Key.K:
                TogglePlay();
                break;
            case Key.Left:
            case Key.J:
                SeekTo(_vm.Position - step, exact: true);
                break;
            case Key.Right:
            case Key.L:
                SeekTo(_vm.Position + step, exact: true);
                break;
            case Key.OemComma:
                _player?.FrameStep(forward: false);
                break;
            case Key.OemPeriod:
                _player?.FrameStep(forward: true);
                break;
            case Key.I:
                SetInAtPlayhead();
                break;
            case Key.O:
                SetOutAtPlayhead();
                break;
            case Key.Home:
                SeekTo(_vm.InPoint, exact: true);
                break;
            case Key.End:
                SeekTo(_vm.OutPoint, exact: true);
                break;
            case Key.F when !ctrl:
                ToggleFullscreen();
                break;
            case Key.Escape:
                if (_fullscreen) ExitFullscreen();
                else RequestBack();
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    private async void OnOpenClick(object sender, RoutedEventArgs e) => await PromptOpenAsync();

    private void OnShowInFolderClick(object sender, RoutedEventArgs e)
    {
        if (_media is not null) ShowInExplorer(_media.FilePath);
    }

    private void OnStatusShowClick(object sender, RoutedEventArgs e)
    {
        if (_vm.StatusPath is { } path) ShowInExplorer(path);
    }

    private void OnStatusCloseClick(object sender, RoutedEventArgs e) => _vm.ShowStatus(null);

    private void OnPlayPauseClick(object sender, RoutedEventArgs e) => TogglePlay();

    private void OnFrameBackClick(object sender, RoutedEventArgs e) => _player?.FrameStep(forward: false);

    private void OnFrameForwardClick(object sender, RoutedEventArgs e) => _player?.FrameStep(forward: true);

    private void OnGoToInClick(object sender, RoutedEventArgs e) => SeekTo(_vm.InPoint, exact: true);

    private void OnGoToOutClick(object sender, RoutedEventArgs e) => SeekTo(_vm.OutPoint, exact: true);

    private void OnSetInClick(object sender, RoutedEventArgs e) => SetInAtPlayhead();

    private void OnSetOutClick(object sender, RoutedEventArgs e) => SetOutAtPlayhead();

    private async void OnSaveCopyClick(object sender, RoutedEventArgs e) => await RunExportAsync(overwrite: false);

    private void OnOverwriteClick(object sender, RoutedEventArgs e)
    {
        if (!_vm.CanExport) return;
        _player?.SetPaused(true);
        if (_media is not null && !File.Exists(_media.FilePath))
        {
            ShowClipGone(_media);
            return;
        }

        _vm.ShowConfirmOverwrite();
    }

    private void ShowNoEncoder(string? details) =>
        MemeDialog.Present(MemeKind.NoCodecs, Loc.T("meme.noEncoder.title"), Loc.T("meme.noEncoder.body"), details, HostWindow);

    private void ShowClipGone(MediaInfo media) =>
        MemeDialog.Present(MemeKind.NoVideoData, Loc.T("meme.clipGone.title"), Loc.F("meme.clipGone.body", media.FileName), owner: HostWindow);

    private async void OnConfirmOverwriteClick(object sender, RoutedEventArgs e) => await RunExportAsync(overwrite: true);

    private void OnOverlayCancelClick(object sender, RoutedEventArgs e) => _exportCts?.Cancel();

    private void OnOverlayCloseClick(object sender, RoutedEventArgs e) => _vm.CloseOverlay();

    private static void ShowInExplorer(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not open Explorer: {ex.Message}");
        }
    }
}
