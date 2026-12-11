namespace Rawr.Core.Settings;

public enum RecordingResolution
{
    Native,
    P1440,
    P1080,
    P720,
}

public enum RecordingQuality
{
    High,
    Normal,
    Light,
}

public enum PcAudioSource
{
    Desktop,

    GameOnly,
}

public enum RecordingEncoder
{
    Auto,
    Cpu,
}

public enum SoundPreset
{
    Chime,

    None,

    Custom,

    ChimeClip,

    ChimeSaved,

    ChimeStartup,

    DevsPickClip,

    DevsPickSaved,

    DevsPickStartup,
}

public sealed class RecorderSettings
{
    public const int MinClipSeconds = 5;

    public const int MaxClipSeconds = 600;

    public static IReadOnlyList<int> ClipLengthPresets { get; } = [60, 120, 300, 600];

    public bool Enabled { get; set; } = true;

    public string Hotkey { get; set; } = "F8";

    public string TimelapseHotkey { get; set; } = "F9";

    public double TimelapseHoldSeconds { get; set; } = 1;

    public int TimelapseSpeed { get; set; } = 30;

    public int SecondsBefore { get; set; } = 60;

    public int SecondsAfter { get; set; } = 0;

    public string? ClipsFolder { get; set; }

    public RecordingResolution Resolution { get; set; } = RecordingResolution.P1080;

    public int Fps { get; set; } = 60;

    public RecordingQuality Quality { get; set; } = RecordingQuality.Normal;

    public RecordingEncoder Encoder { get; set; } = RecordingEncoder.Auto;

    public bool AutoAdjustQuality { get; set; }

    public bool LongRecordingEnabled { get; set; }

    public string LongRecordingHotkey { get; set; } = "F8";

    public double LongRecordingHoldSeconds { get; set; } = 2;

    public bool AutoGameFocus { get; set; } = true;

    public List<string> Screens { get; set; } = [];

    public bool RecordWindow { get; set; }

    public string? WindowExecutable { get; set; }

    public string? WindowTitle { get; set; }

    public string? WindowClass { get; set; }

    public bool UsesWindow => RecordWindow && !string.IsNullOrWhiteSpace(WindowExecutable);

    public ScreenArrangement Arrangement { get; set; } = ScreenArrangement.SideBySide;

    public int TargetHeight => Resolution switch
    {
        RecordingResolution.P1440 => 1440,
        RecordingResolution.P1080 => 1080,
        RecordingResolution.P720 => 720,
        _ => 0,
    };

    [System.Text.Json.Serialization.JsonPropertyName("CaptureGames")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? LegacyCaptureGames
    {
        get => null;
        set
        {
            if (value is { } enabled) AutoGameFocus = enabled;
        }
    }

    public PcAudioSource PcAudio { get; set; } = PcAudioSource.Desktop;

    public bool CaptureDiscord { get; set; } = true;

    public double DiscordVolume { get; set; } = 1.0;

    public bool UsesGameAudio => AutoGameFocus && PcAudio == PcAudioSource.GameOnly;

    public bool CaptureDesktopAudio { get; set; } = true;

    public string DesktopAudioDevice { get; set; } = "default";

    public double DesktopVolume { get; set; } = 1.0;

    public bool CaptureMicrophone { get; set; } = true;

    public string MicrophoneDevice { get; set; } = "default";

    public double MicrophoneVolume { get; set; } = 1.0;

    public bool PlaySounds { get; set; } = true;

    public bool PlayStartupSound { get; set; } = true;

    public string? StartupSoundPath { get; set; }

    public string? StartSoundPath { get; set; }

    public string? SavedSoundPath { get; set; }

    public SoundPreset? StartupSound { get; set; }

    public SoundPreset? StartSound { get; set; }

    public SoundPreset? SavedSound { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public SoundPreset StartupSoundPreset => ResolveSound(StartupSound, StartupSoundPath, SoundPreset.Chime);

    [System.Text.Json.Serialization.JsonIgnore]
    public SoundPreset StartSoundPreset => ResolveSound(StartSound, StartSoundPath, SoundPreset.Chime);

    [System.Text.Json.Serialization.JsonIgnore]
    public SoundPreset SavedSoundPreset => ResolveSound(SavedSound, SavedSoundPath, SoundPreset.Chime);

    public double SoundVolume { get; set; } = 0.6;

    public double StorageLimitGb { get; set; }

    public bool OpenEditorAfterSave { get; set; }

    public string ResolvedClipsFolder => string.IsNullOrWhiteSpace(ClipsFolder)
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Rawr")
        : ClipsFolder;

    public int QualityLevel => Quality switch
    {
        RecordingQuality.High => 20,
        RecordingQuality.Normal => 23,
        _ => 27,
    };

    public static int ClampClipSeconds(int seconds) => Math.Clamp(seconds, MinClipSeconds, MaxClipSeconds);

    public static SoundPreset ResolveSound(SoundPreset? chosen, string? customPath, SoundPreset fallback)
    {
        var hasFile = !string.IsNullOrWhiteSpace(customPath);
        return chosen switch
        {
            null => hasFile ? SoundPreset.Custom : fallback,
            SoundPreset.Custom when !hasFile => fallback,
            _ => chosen.Value,
        };
    }

    public RecorderSettings Clone()
    {
        var copy = (RecorderSettings)MemberwiseClone();
        copy.Screens = [.. Screens];
        return copy;
    }

    public bool RequiresRestart(RecorderSettings other) =>
        Enabled != other.Enabled
        || SecondsBefore != other.SecondsBefore
        || SecondsAfter != other.SecondsAfter
        || !string.Equals(ResolvedClipsFolder, other.ResolvedClipsFolder, StringComparison.OrdinalIgnoreCase)
        || Resolution != other.Resolution
        || Fps != other.Fps
        || Quality != other.Quality
        || Encoder != other.Encoder
        || AutoGameFocus != other.AutoGameFocus
        || !Screens.SequenceEqual(other.Screens, StringComparer.OrdinalIgnoreCase)
        || UsesWindow != other.UsesWindow
        || (UsesWindow && (WindowExecutable != other.WindowExecutable || WindowClass != other.WindowClass || WindowTitle != other.WindowTitle))
        || (Screens.Count > 1 && Arrangement != other.Arrangement)
        || PcAudio != other.PcAudio
        || CaptureDiscord != other.CaptureDiscord
        || CaptureDesktopAudio != other.CaptureDesktopAudio
        || DesktopAudioDevice != other.DesktopAudioDevice
        || CaptureMicrophone != other.CaptureMicrophone
        || MicrophoneDevice != other.MicrophoneDevice;
}
