using System.Globalization;
using System.IO;
using Rawr.Core.Localization;
using Rawr.Core.Settings;

namespace Rawr.ViewModels;

public sealed record DeviceOption(string Id, string Name)
{
    public override string ToString() => Name;
}

public sealed class SettingsViewModel : ObservableObject
{
    private readonly AppLanguage _originalLanguage;
    private AppLanguage _language;
    private bool _startWithWindows;
    private string _hotkey;
    private bool _capturingHotkey;
    private string _timelapseHotkey = string.Empty;
    private string _longHotkey = string.Empty;
    private bool _capturingLongHotkey;
    private string? _longHotkeyError;
    private bool _capturingTimelapseHotkey;
    private string _encoderInfo = string.Empty;
    private IReadOnlyList<DeviceOption> _desktopDevices = [];
    private IReadOnlyList<DeviceOption> _microphones = [];
    private readonly AppTheme _originalTheme;
    private readonly AccentColor _originalAccent;
    private AppTheme _theme;
    private AccentColor _accent;
    private string _userName;
    private bool _showOverlay;
    private bool _showOverlayInCaptures;
    private bool _showDiscordPresence;
    private IconColorMode _iconColor;
    private bool _checkForUpdates;
    private bool _sendErrorReports;
    private string _updateStatus = string.Empty;
    private string? _hotkeyError;
    private string? _timelapseHotkeyError;
    private bool _customClipLength;

    public SettingsViewModel(AppSettings settings, string hotkeyText)
    {
        _originalLanguage = Loc.Instance.Language;
        _language = Loc.Instance.Language;
        _startWithWindows = settings.StartWithWindows;
        _originalTheme = _theme = settings.Theme;
        _originalAccent = _accent = settings.Accent;
        _userName = settings.UserName ?? string.Empty;
        _showOverlay = settings.ShowOverlay;
        _showOverlayInCaptures = settings.ShowOverlayInCaptures;
        _showDiscordPresence = settings.ShowDiscordPresence;
        _iconColor = settings.IconColor;
        _checkForUpdates = settings.CheckForUpdates;
        _sendErrorReports = settings.SendErrorReports;
        Recorder = settings.Recorder.Clone();
        _hotkey = hotkeyText;
        _longHotkey = Services.HotkeyGesture.TryParse(settings.Recorder.LongRecordingHotkey, out var hold)
            ? hold.ToString()
            : settings.Recorder.LongRecordingHotkey;
        _timelapseHotkey = Services.HotkeyGesture.TryParse(settings.Recorder.TimelapseHotkey, out var lapse)
            ? lapse.ToString()
            : settings.Recorder.TimelapseHotkey;
        ClipLengths =
        [
            .. RecorderSettings.ClipLengthPresets.Select(seconds => new Choice<int>(seconds, () => seconds < 120
                ? Loc.F("settings.clipLength.seconds", seconds)
                : Loc.F("settings.clipLength.minutes", seconds / 60))),
            new Choice<int>(0, () => Loc.T("settings.clipLength.custom")),
        ];
        _customClipLength = !RecorderSettings.ClipLengthPresets.Contains(Recorder.SecondsBefore);
        StartSound = new SoundSlot(Services.ClipSound.Start, Recorder.StartSoundPreset, Recorder.StartSoundPath);
        SavedSound = new SoundSlot(Services.ClipSound.Saved, Recorder.SavedSoundPreset, Recorder.SavedSoundPath);
        StartupSound = new SoundSlot(Services.ClipSound.Startup, Recorder.StartupSoundPreset, Recorder.StartupSoundPath);
        Loc.Instance.LanguageChanged += OnLanguageChanged;
    }

    public RecorderSettings Recorder { get; }

    public bool IsSpanish
    {
        get => _language == AppLanguage.Spanish;
        set
        {
            if (value) SetLanguage(AppLanguage.Spanish);
        }
    }

    public bool IsEnglish
    {
        get => _language == AppLanguage.English;
        set
        {
            if (value) SetLanguage(AppLanguage.English);
        }
    }

    public bool StartWithWindows { get => _startWithWindows; set => Set(ref _startWithWindows, value); }

    public AppTheme Theme
    {
        get => _theme;
        set
        {
            if (!Set(ref _theme, value)) return;
            Themes.ThemeManager.Apply(_theme, _accent);
        }
    }

    public AccentColor Accent
    {
        get => _accent;
        set
        {
            if (!Set(ref _accent, value)) return;
            Themes.ThemeManager.Apply(_theme, _accent);
            OnPropertyChanged(nameof(AccentIcon));
        }
    }

    public IconColorMode IconColor
    {
        get => _iconColor;
        set
        {
            if (!Set(ref _iconColor, value)) return;
            OnPropertyChanged(nameof(IsStatusIcon));
        }
    }

    public bool IsStatusIcon => _iconColor == IconColorMode.Status;

    public System.Windows.Media.ImageSource AccentIcon => Utils.AppIcon.Tinted(Utils.AppIcon.AccentOf(_accent), 48);

    public IReadOnlyList<IconExample> StatusExamples =>
    [
        Example(Utils.IconState.Ready, "settings.icon.ready", "settings.icon.ready.hint"),
        Example(Utils.IconState.Recording, "settings.icon.recording", "settings.icon.recording.hint"),
        Example(Utils.IconState.Starting, "settings.icon.starting", "settings.icon.starting.hint"),
        Example(Utils.IconState.Paused, "settings.icon.paused", "settings.icon.paused.hint"),
        Example(Utils.IconState.Error, "settings.icon.error", "settings.icon.error.hint"),
    ];

    private static IconExample Example(Utils.IconState state, string name, string hint) =>
        new(Utils.AppIcon.Tinted(Utils.AppIcon.ColorOf(state), 48), Loc.T(name), Loc.T(hint));

    public bool CheckForUpdates { get => _checkForUpdates; set => Set(ref _checkForUpdates, value); }

    public bool SendErrorReports { get => _sendErrorReports; set => Set(ref _sendErrorReports, value); }

    public string VersionText => Loc.F("settings.version", Services.UpdateService.CurrentVersionText);

    public bool UpdatesConfigured => Services.UpdateService.IsConfigured;

    public string UpdateStatus { get => _updateStatus; set => Set(ref _updateStatus, value); }

    public string ReportsHint => Loc.T(App.Instance.Reporter?.CanSend == true ? "settings.reports.hint" : "settings.reports.hint.local");

    public string UserName { get => _userName; set => Set(ref _userName, value ?? string.Empty); }

    public bool ShowOverlay { get => _showOverlay; set => Set(ref _showOverlay, value); }

    public bool ShowOverlayInCaptures { get => _showOverlayInCaptures; set => Set(ref _showOverlayInCaptures, value); }

    public bool ShowDiscordPresence { get => _showDiscordPresence; set => Set(ref _showDiscordPresence, value); }

    public bool DiscordPresenceUnavailable => App.Instance.DiscordPresenceAvailable == false;

    public bool OpenEditorAfterSave
    {
        get => Recorder.OpenEditorAfterSave;
        set
        {
            Recorder.OpenEditorAfterSave = value;
            OnPropertyChanged();
        }
    }

    public bool RecorderEnabled
    {
        get => Recorder.Enabled;
        set
        {
            Recorder.Enabled = value;
            OnPropertyChanged();
        }
    }

    public string Hotkey
    {
        get => _hotkey;
        set
        {
            if (Set(ref _hotkey, value)) OnPropertyChanged(nameof(HotkeyDisplay));
        }
    }

    public bool CapturingHotkey
    {
        get => _capturingHotkey;
        set
        {
            if (Set(ref _capturingHotkey, value)) OnPropertyChanged(nameof(HotkeyDisplay));
        }
    }

    public string HotkeyDisplay => CapturingHotkey ? Loc.T("settings.hotkey.press") : Hotkey;

    public string? HotkeyError { get => _hotkeyError; set => Set(ref _hotkeyError, value); }

    public string? TimelapseHotkeyError { get => _timelapseHotkeyError; set => Set(ref _timelapseHotkeyError, value); }

    public string TimelapseHotkey
    {
        get => _timelapseHotkey;
        set
        {
            if (Set(ref _timelapseHotkey, value)) OnPropertyChanged(nameof(TimelapseHotkeyDisplay));
        }
    }

    public bool CapturingTimelapseHotkey
    {
        get => _capturingTimelapseHotkey;
        set
        {
            if (Set(ref _capturingTimelapseHotkey, value)) OnPropertyChanged(nameof(TimelapseHotkeyDisplay));
        }
    }

    public string TimelapseHotkeyDisplay => CapturingTimelapseHotkey ? Loc.T("settings.hotkey.press") : TimelapseHotkey;

    public bool LongRecordingEnabled
    {
        get => Recorder.LongRecordingEnabled;
        set
        {
            Recorder.LongRecordingEnabled = value;
            OnPropertyChanged();
        }
    }

    public string LongHotkey
    {
        get => _longHotkey;
        set
        {
            if (Set(ref _longHotkey, value)) OnPropertyChanged(nameof(LongHotkeyDisplay));
        }
    }

    public bool CapturingLongHotkey
    {
        get => _capturingLongHotkey;
        set
        {
            if (Set(ref _capturingLongHotkey, value)) OnPropertyChanged(nameof(LongHotkeyDisplay));
        }
    }

    public string LongHotkeyDisplay => CapturingLongHotkey ? Loc.T("settings.hotkey.press") : LongHotkey;

    public string? LongHotkeyError { get => _longHotkeyError; set => Set(ref _longHotkeyError, value); }

    public double LongHoldSeconds
    {
        get => Recorder.LongRecordingHoldSeconds;
        set
        {
            Recorder.LongRecordingHoldSeconds = Math.Clamp(Math.Round(value * 2) / 2, 0.5, 10);
            OnPropertyChanged();
            OnPropertyChanged(nameof(LongHoldText));
        }
    }

    public string LongHoldText => string.Create(Loc.Instance.Culture, $"{Recorder.LongRecordingHoldSeconds:0.#} s");

    public double TimelapseHoldSeconds
    {
        get => Recorder.TimelapseHoldSeconds;
        set
        {
            Recorder.TimelapseHoldSeconds = Math.Clamp(Math.Round(value * 2) / 2, 0, 5);
            OnPropertyChanged();
            OnPropertyChanged(nameof(TimelapseHoldText));
        }
    }

    public string TimelapseHoldText => Recorder.TimelapseHoldSeconds <= 0
        ? Loc.T("settings.timelapseHold.tap")
        : string.Create(Loc.Instance.Culture, $"{Recorder.TimelapseHoldSeconds:0.#} s");

    public IReadOnlyList<int> TimelapseSpeeds { get; } = Core.Clips.TimelapseFile.Speeds;

    public int TimelapseSpeed
    {
        get => Recorder.TimelapseSpeed;
        set
        {
            if (Recorder.TimelapseSpeed == value) return;
            Recorder.TimelapseSpeed = value;
            OnPropertyChanged();
        }
    }

    public IReadOnlyList<Choice<int>> ClipLengths { get; }

    public Choice<int>? SelectedClipLength
    {
        get => _customClipLength
            ? ClipLengths[^1]
            : ClipLengths.FirstOrDefault(o => o.Value == Recorder.SecondsBefore) ?? ClipLengths[^1];
        set
        {
            if (value is null) return;
            _customClipLength = value.Value == 0;
            if (!_customClipLength) Recorder.SecondsBefore = value.Value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsCustomClipLength));
            OnPropertyChanged(nameof(CustomClipSeconds));
        }
    }

    public bool IsCustomClipLength => _customClipLength;

    public string CustomClipSeconds
    {
        get => Recorder.SecondsBefore.ToString(CultureInfo.InvariantCulture);
        set
        {
            if (int.TryParse(value?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds))
            {
                Recorder.SecondsBefore = RecorderSettings.ClampClipSeconds(seconds);
            }

            OnPropertyChanged();
        }
    }

    public string ClipLengthRange =>
        Loc.F("settings.clipLength.range", RecorderSettings.MinClipSeconds, RecorderSettings.MaxClipSeconds / 60);

    public double SecondsAfter
    {
        get => Recorder.SecondsAfter;
        set
        {
            Recorder.SecondsAfter = (int)Math.Round(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(SecondsAfterText));
        }
    }

    public string SecondsAfterText => FormatSeconds(Recorder.SecondsAfter);

    public string ClipsFolder
    {
        get => Recorder.ResolvedClipsFolder;
        set
        {
            Recorder.ClipsFolder = value;
            OnPropertyChanged();
        }
    }

    public RecordingResolution Resolution
    {
        get => Recorder.Resolution;
        set
        {
            Recorder.Resolution = value;
            OnPropertyChanged();
        }
    }

    public bool Fps30
    {
        get => Recorder.Fps == 30;
        set
        {
            if (!value) return;
            Recorder.Fps = 30;
            OnPropertyChanged();
            OnPropertyChanged(nameof(Fps60));
        }
    }

    public bool Fps60
    {
        get => Recorder.Fps == 60;
        set
        {
            if (!value) return;
            Recorder.Fps = 60;
            OnPropertyChanged();
            OnPropertyChanged(nameof(Fps30));
        }
    }

    public RecordingQuality Quality
    {
        get => Recorder.Quality;
        set
        {
            Recorder.Quality = value;
            OnPropertyChanged();
        }
    }

    public RecordingEncoder Encoder
    {
        get => Recorder.Encoder;
        set
        {
            Recorder.Encoder = value;
            OnPropertyChanged();
        }
    }

    public string EncoderInfo { get => _encoderInfo; set => Set(ref _encoderInfo, value); }

    public bool AutoAdjustQuality
    {
        get => Recorder.AutoAdjustQuality;
        set
        {
            Recorder.AutoAdjustQuality = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(AutoQualityStatus));
        }
    }

    public string? AutoQualityStatus =>
        Recorder.AutoAdjustQuality && App.Instance.Recorder?.LoweredSummary is { } summary ? Loc.F("settings.autoQuality.now", summary) : null;

    public bool AutoGameFocus
    {
        get => Recorder.AutoGameFocus;
        set
        {
            Recorder.AutoGameFocus = value;
            OnPropertyChanged();
            RaisePcAudio();
        }
    }

    public bool PcAudioDesktop
    {
        get => !Recorder.UsesGameAudio;
        set
        {
            if (!value) return;
            Recorder.PcAudio = PcAudioSource.Desktop;
            RaisePcAudio();
        }
    }

    public bool PcAudioGame
    {
        get => Recorder.UsesGameAudio;
        set
        {
            if (!value) return;
            Recorder.PcAudio = PcAudioSource.GameOnly;
            RaisePcAudio();
        }
    }

    public bool IsDesktopAudioMode => !Recorder.UsesGameAudio;

    public bool CaptureDiscord
    {
        get => Recorder.CaptureDiscord;
        set
        {
            Recorder.CaptureDiscord = value;
            OnPropertyChanged();
        }
    }

    public double DiscordVolume
    {
        get => Recorder.DiscordVolume;
        set
        {
            Recorder.DiscordVolume = Math.Round(value, 2);
            OnPropertyChanged();
            OnPropertyChanged(nameof(DiscordVolumeText));
        }
    }

    public string DiscordVolumeText => Percent(Recorder.DiscordVolume);

    public bool CaptureDesktopAudio
    {
        get => Recorder.CaptureDesktopAudio;
        set
        {
            Recorder.CaptureDesktopAudio = value;
            OnPropertyChanged();
        }
    }

    public string DesktopAudioDevice
    {
        get => Recorder.DesktopAudioDevice;
        set
        {
            Recorder.DesktopAudioDevice = value ?? "default";
            OnPropertyChanged();
        }
    }

    public double DesktopVolume
    {
        get => Recorder.DesktopVolume;
        set
        {
            Recorder.DesktopVolume = Math.Round(value, 2);
            OnPropertyChanged();
            OnPropertyChanged(nameof(DesktopVolumeText));
        }
    }

    public string DesktopVolumeText => Percent(Recorder.DesktopVolume);

    public bool CaptureMicrophone
    {
        get => Recorder.CaptureMicrophone;
        set
        {
            Recorder.CaptureMicrophone = value;
            OnPropertyChanged();
        }
    }

    public string MicrophoneDevice
    {
        get => Recorder.MicrophoneDevice;
        set
        {
            Recorder.MicrophoneDevice = value ?? "default";
            OnPropertyChanged();
        }
    }

    public double MicrophoneVolume
    {
        get => Recorder.MicrophoneVolume;
        set
        {
            Recorder.MicrophoneVolume = Math.Round(value, 2);
            OnPropertyChanged();
            OnPropertyChanged(nameof(MicrophoneVolumeText));
        }
    }

    public string MicrophoneVolumeText => Percent(Recorder.MicrophoneVolume);

    public IReadOnlyList<DeviceOption> DesktopDevices { get => _desktopDevices; set => Set(ref _desktopDevices, value); }

    public IReadOnlyList<DeviceOption> Microphones { get => _microphones; set => Set(ref _microphones, value); }

    public bool PlaySounds
    {
        get => Recorder.PlaySounds;
        set
        {
            Recorder.PlaySounds = value;
            OnPropertyChanged();
        }
    }

    public bool PlayStartupSound
    {
        get => Recorder.PlayStartupSound;
        set
        {
            Recorder.PlayStartupSound = value;
            OnPropertyChanged();
        }
    }

    public SoundSlot StartSound { get; }

    public SoundSlot SavedSound { get; }

    public SoundSlot StartupSound { get; }

    public IEnumerable<SoundSlot> SoundSlots => [StartSound, SavedSound, StartupSound];

    public double SoundVolume
    {
        get => Recorder.SoundVolume;
        set
        {
            Recorder.SoundVolume = Math.Round(value, 2);
            OnPropertyChanged();
            OnPropertyChanged(nameof(SoundVolumeText));
        }
    }

    public string SoundVolumeText => Percent(Recorder.SoundVolume);

    private string? _soundError;

    public string? SoundError { get => _soundError; set => Set(ref _soundError, value); }

    public double StorageLimitGb
    {
        get => Recorder.StorageLimitGb;
        set
        {
            Recorder.StorageLimitGb = Math.Max(0, Math.Round(value));
            OnPropertyChanged();
            OnPropertyChanged(nameof(StorageLimitText));
        }
    }

    public string StorageLimitText => Recorder.StorageLimitGb <= 0 ? "∞" : string.Create(Loc.Instance.Culture, $"{Recorder.StorageLimitGb:0} GB");

    public void ApplyTo(AppSettings settings)
    {
        settings.Language = _language;
        settings.StartWithWindows = StartWithWindows;
        settings.Theme = _theme;
        settings.Accent = _accent;
        settings.UserName = _userName.Trim();
        settings.ShowOverlay = _showOverlay;
        settings.ShowOverlayInCaptures = _showOverlayInCaptures;
        settings.ShowDiscordPresence = _showDiscordPresence;
        settings.IconColor = _iconColor;
        settings.CheckForUpdates = _checkForUpdates;
        settings.SendErrorReports = _sendErrorReports;
        Recorder.Hotkey = Hotkey;
        Recorder.TimelapseHotkey = TimelapseHotkey;
        Recorder.LongRecordingHotkey = LongHotkey;
        (Recorder.StartSound, Recorder.StartSoundPath) = (StartSound.Preset, StartSound.CustomPath);
        (Recorder.SavedSound, Recorder.SavedSoundPath) = (SavedSound.Preset, SavedSound.CustomPath);
        (Recorder.StartupSound, Recorder.StartupSoundPath) = (StartupSound.Preset, StartupSound.CustomPath);
        settings.Recorder = Recorder.Clone();
        Detach();
    }

    public void Cancel()
    {
        if (Loc.Instance.Language != _originalLanguage) Loc.Instance.SetLanguage(_originalLanguage);
        if (_theme != _originalTheme || _accent != _originalAccent) Themes.ThemeManager.Apply(_originalTheme, _originalAccent);
        Detach();
    }

    public static IReadOnlyList<DeviceOption> WithDefault(IEnumerable<DeviceOption> devices, string currentId)
    {
        var list = new List<DeviceOption> { new("default", Loc.T("settings.device.default")) };
        list.AddRange(devices.Where(d => d.Id != "default"));
        if (list.All(d => d.Id != currentId)) list.Add(new DeviceOption(currentId, currentId));
        return list;
    }

    private void SetLanguage(AppLanguage language)
    {
        if (_language == language) return;
        _language = language;
        Loc.Instance.SetLanguage(language);
        OnPropertyChanged(nameof(IsSpanish));
        OnPropertyChanged(nameof(IsEnglish));
    }

    private void OnLanguageChanged()
    {
        OnPropertyChanged(nameof(StatusExamples));
        OnPropertyChanged(nameof(VersionText));
        OnPropertyChanged(nameof(ReportsHint));
        OnPropertyChanged(nameof(HotkeyDisplay));
        OnPropertyChanged(nameof(TimelapseHotkeyDisplay));
        OnPropertyChanged(nameof(LongHotkeyDisplay));
        OnPropertyChanged(nameof(LongHoldText));
        OnPropertyChanged(nameof(TimelapseHoldText));
        foreach (var slot in SoundSlots) slot.RefreshNames();
        foreach (var length in ClipLengths) length.Refresh();
        OnPropertyChanged(nameof(ClipLengthRange));
        OnPropertyChanged(nameof(AutoQualityStatus));
        OnPropertyChanged(nameof(SecondsAfterText));
        OnPropertyChanged(nameof(StorageLimitText));
        DesktopDevices = WithDefault(DesktopDevices.Skip(1), DesktopAudioDevice);
        Microphones = WithDefault(Microphones.Skip(1), MicrophoneDevice);
    }

    private void RaisePcAudio()
    {
        OnPropertyChanged(nameof(PcAudioDesktop));
        OnPropertyChanged(nameof(PcAudioGame));
        OnPropertyChanged(nameof(IsDesktopAudioMode));
    }

    private void Detach() => Loc.Instance.LanguageChanged -= OnLanguageChanged;

    private static string FormatSeconds(int seconds) => string.Create(CultureInfo.InvariantCulture, $"{seconds} s");

    private static string Percent(double value) => string.Create(Loc.Instance.Culture, $"{value * 100:0} %");
}

public sealed record IconExample(System.Windows.Media.ImageSource Icon, string Name, string Hint);
