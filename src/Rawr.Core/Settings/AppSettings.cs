using System.Text.Json;
using System.Text.Json.Serialization;
using Rawr.Core.Diagnostics;
using Rawr.Core.Export;
using Rawr.Core.Localization;

namespace Rawr.Core.Settings;

public sealed class AppSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public AudioExportMode AudioMode { get; set; } = AudioExportMode.MixToSingleTrack;

    public VideoExportMode VideoMode { get; set; } = VideoExportMode.Precise;

    public ExportQuality Quality { get; set; } = ExportQuality.High;

    public bool SendOriginalToRecycleBin { get; set; } = true;

    public string? LastOpenFolder { get; set; }

    public AppLanguage? Language { get; set; }

    public bool StartWithWindows { get; set; }

    public bool TrayHintShown { get; set; }

    public RecorderSettings Recorder { get; set; } = new();

    public AppTheme Theme { get; set; } = AppTheme.Dark;

    public AccentColor Accent { get; set; } = AccentColor.Pink;

    public IconColorMode IconColor { get; set; } = IconColorMode.Accent;

    public bool CheckForUpdates { get; set; } = true;

    public string? SkippedVersion { get; set; }

    public bool SendErrorReports { get; set; } = true;

    public string? UserName { get; set; }

    public bool ShowOverlay { get; set; } = true;

    public bool ShowOverlayInCaptures { get; set; }

    public bool ShowDiscordPresence { get; set; } = true;

    public double EditorVolume { get; set; } = 100;

    public int FullscreenHintsShown { get; set; }

    public string? LastVersion { get; set; }

    public List<string> Favorites { get; set; } = [];

    public List<string> LinkedClipFolders { get; set; } = [];

    public Streak.StreakData Streak { get; set; } = new();

    public static string DefaultPath { get; } = Path.Combine(AppPaths.Roaming, "settings.json");

    [JsonIgnore]
    public string? FilePath { get; private set; }

    public static AppSettings Load(string? path = null)
    {
        path ??= DefaultPath;
        AppSettings? settings = null;
        try
        {
            if (File.Exists(path)) settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), JsonOptions);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Log.Warn($"Could not read settings, using defaults: {ex.Message}");
        }

        settings ??= new AppSettings();
        settings.FilePath = path;
        return settings;
    }

    public void Save(string? path = null)
    {
        path ??= FilePath ?? DefaultPath;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Could not save settings: {ex.Message}");
        }
    }
}
