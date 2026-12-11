using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Rawr.Core.Clips;
using Rawr.Core.Diagnostics;

namespace Rawr.Core.Import;

public readonly record struct Foreground(string? Process, string? Window);

public sealed record ImportedClip(string Path, DateTime Created, string? Game, string? Title, bool Favorite, IReadOnlyList<string> Leftovers)
{
    public long Size => File.Exists(Path) ? new FileInfo(Path).Length : 0;

    public Foreground Foreground { get; init; }
}

public sealed record ImportScan(string Program, IReadOnlyList<ImportedClip> Clips, IReadOnlyList<string> Folders);

public static partial class MedalImport
{
    private static readonly byte[] TitleKey = [0x57, .."title"u8];
    private static readonly byte[] DurationKey = [0xC7, 0x0C, .."clipDuration"u8];
    private static readonly byte[] FavoriteKey = "isFavorited"u8.ToArray();

    public static IReadOnlyList<string> FindDatabases(string? roamingFolder = null)
    {
        var folder = roamingFolder ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Medal");
        if (!Directory.Exists(folder)) return [];
        return Directory.GetFiles(folder, "medal-*.db").Where(f => !f.EndsWith("-guest.db", StringComparison.OrdinalIgnoreCase)).ToList();
    }

    public static ImportScan Scan(IEnumerable<string> databases)
    {
        var clips = new Dictionary<string, ImportedClip>(StringComparer.OrdinalIgnoreCase);
        foreach (var database in databases)
        {
            foreach (var clip in Read(database)) clips.TryAdd(clip.Path, clip);
        }

        var known = clips.Values
            .Where(c => c.Game is not null && IsInClipsFolder(c.Path))
            .Select(c => c.Game!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(Normalize, g => g, StringComparer.OrdinalIgnoreCase);
        foreach (var key in clips.Keys.ToList())
        {
            var clip = clips[key];
            if (clip.Game is { } game && known.TryGetValue(Normalize(game), out var name)) clips[key] = clip with { Game = name };
            else if (clip.Game is null && GameFromForeground(clip.Foreground, known) is { } detected) clips[key] = clip with { Game = detected };
        }

        var folders = clips.Values
            .Select(c => MedalRoot(c.Path) ?? System.IO.Path.GetDirectoryName(c.Path)!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new ImportScan("Medal", clips.Values.OrderBy(c => c.Created).ToList(), folders);
    }

    public static IReadOnlyList<ImportedClip> Read(string database)
    {
        var copy = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"rawr-medal-{Guid.NewGuid():N}.db");
        try
        {
            File.Copy(database, copy);
            if (File.Exists(database + "-wal")) File.Copy(database + "-wal", copy + "-wal");
            var clips = new List<ImportedClip>();
            using var reader = new SqliteReader(copy);
            foreach (var row in reader.Query(
                         "SELECT created_at, video_path, thumbnail_path, film_reel_path, storyboard_path, metadata FROM contents WHERE video_path IS NOT NULL"))
            {
                if (row[1] is not string path || !File.Exists(path)) continue;
                var created = row[0] is long seconds ? DateTimeOffset.FromUnixTimeSeconds(seconds).LocalDateTime : File.GetCreationTime(path);
                var metadata = row[5] as byte[] ?? [];
                var leftovers = new[] { row[2], row[3], row[4] }.OfType<string>().Where(File.Exists).ToList();
                clips.Add(new ImportedClip(path, created, GameFromPath(path), TitleOf(metadata), IsFavorite(metadata), leftovers)
                {
                    Foreground = ForegroundOf(metadata),
                });
            }

            return clips;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException)
        {
            Log.Warn($"Could not read the Medal library {database}: {ex.Message}");
            return [];
        }
        finally
        {
            foreach (var file in new[] { copy, copy + "-wal", copy + "-shm" })
            {
                try
                {
                    File.Delete(file);
                }
                catch (IOException)
                {
                }
            }
        }
    }

    public static string? TitleOf(byte[] metadata)
    {
        var key = metadata.AsSpan().IndexOf(TitleKey);
        if (key < 0) return null;
        var start = key + TitleKey.Length;
        if (ReadString(metadata, start, out var title, out var end) && metadata.AsSpan(end).StartsWith(DurationKey))
        {
            return string.IsNullOrWhiteSpace(title) ? null : title.Trim();
        }

        return null;
    }

    public static Foreground ForegroundOf(byte[] metadata)
    {
        var recorder = metadata.AsSpan().IndexOf(KeyOf("recorder"));
        if (recorder < 0) return default;
        return new Foreground(ValueOf(metadata, "processName", recorder), ValueOf(metadata, "activeWindowTitle", recorder));
    }

    public static string? GameFromForeground(Foreground foreground, IReadOnlyDictionary<string, string> known)
    {
        if (foreground.Process is not { Length: > 0 } process || NotGames.Contains(process)) return null;

        string? Known(string name) => known.TryGetValue(Normalize(name), out var spelled) ? spelled : null;

        if (ProcessGames.TryGetValue(process, out var game)) return Known(game) ?? game;
        if (Known(process) is { } byProcess) return byProcess;
        if (foreground.Window is not { Length: > 0 } window) return null;

        var title = Normalize(window);
        return known
            .Where(k => k.Key.Length >= 3 && title.StartsWith(k.Key, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(k => k.Key.Length)
            .Select(k => k.Value)
            .FirstOrDefault();
    }

    private static readonly Dictionary<string, string> ProcessGames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["RobloxPlayerBeta"] = "Roblox", ["javaw"] = "Minecraft", ["Minecraft.Windows"] = "Minecraft", ["osu!"] = "osu!",
        ["FortniteClient-Win64-Shipping"] = "Fortnite", ["VALORANT-Win64-Shipping"] = "VALORANT", ["cs2"] = "Counter-Strike 2",
        ["GTA5"] = "GTA V", ["GTA5_Enhanced"] = "GTA V", ["r5apex"] = "Apex Legends", ["r5apex_dx12"] = "Apex Legends",
        ["RocketLeague"] = "Rocket League", ["League of Legends"] = "League of Legends", ["Overwatch"] = "Overwatch",
        ["TslGame"] = "PUBG", ["GeometryDash"] = "Geometry Dash", ["Terraria"] = "Terraria", ["StardewValley"] = "Stardew Valley",
        ["Among Us"] = "Among Us", ["GenshinImpact"] = "Genshin Impact", ["StarRail"] = "Honkai: Star Rail",
        ["MarvelRivals-Win64-Shipping"] = "Marvel Rivals", ["dota2"] = "Dota 2", ["VRChat"] = "VRChat", ["gmod"] = "Garry's Mod",
        ["FallGuys_client_game"] = "Fall Guys", ["eldenring"] = "Elden Ring", ["Cyberpunk2077"] = "Cyberpunk 2077",
        ["Brawlhalla"] = "Brawlhalla", ["Warframe.x64"] = "Warframe", ["destiny2"] = "Destiny 2", ["RainbowSix"] = "Rainbow Six Siege",
    };

    private static readonly HashSet<string> NotGames = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "opera", "opera_gx", "brave", "vivaldi", "Discord", "DiscordPTB", "DiscordCanary", "Vesktop",
        "explorer", "SearchHost", "ShellExperienceHost", "Medal", "steam", "steamwebhelper", "Spotify", "obs64", "wallpaper64",
        "wallpaperui", "Code", "devenv", "WindowsTerminal", "claude", "Claude",
    };

    private static byte[] KeyOf(string key) =>
        key.Length < 16 ? [(byte)((key.Length << 4) | 0x07), ..Encoding.ASCII.GetBytes(key)] : [0xC7, (byte)key.Length, ..Encoding.ASCII.GetBytes(key)];

    private static string? ValueOf(byte[] metadata, string key, int from)
    {
        var bytes = KeyOf(key);
        var index = metadata.AsSpan(from).IndexOf(bytes);
        if (index < 0) return null;
        return ReadString(metadata, from + index + bytes.Length, out var value, out _) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;
    }

    public static bool IsFavorite(byte[] metadata)
    {
        var key = metadata.AsSpan().IndexOf(FavoriteKey);
        return key >= 0 && key + FavoriteKey.Length < metadata.Length && metadata[key + FavoriteKey.Length] is 0x01 or 0x03;
    }

    private static bool ReadString(byte[] data, int index, out string value, out int end)
    {
        value = string.Empty;
        end = index;
        if (index >= data.Length) return false;
        var tag = data[index];
        int length;
        int offset;
        if (tag == 0xC7 && index + 1 < data.Length)
        {
            length = data[index + 1];
            offset = index + 2;
        }
        else if ((tag & 0x0F) == 0x07)
        {
            length = tag >> 4;
            offset = index + 1;
        }
        else
        {
            return false;
        }

        if (offset + length > data.Length) return false;
        value = Encoding.UTF8.GetString(data, offset, length);
        end = offset + length;
        return true;
    }

    public static string? GameFromPath(string path)
    {
        var folder = System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(path)) ?? string.Empty;
        var parent = System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(System.IO.Path.GetDirectoryName(path))) ?? string.Empty;
        string? game = null;
        if (parent.Equals("Clips", StringComparison.OrdinalIgnoreCase) && !folder.Equals("Clips", StringComparison.OrdinalIgnoreCase)) game = folder;
        else if (MedalFileName().Match(System.IO.Path.GetFileNameWithoutExtension(path)) is { Success: true } match) game = SplitWords(match.Groups["game"].Value);
        return game is null || IsScreenRecording(game) ? null : game;
    }

    private static string Normalize(string game) => new(game.Where(char.IsLetterOrDigit).ToArray());

    private static bool IsInClipsFolder(string path) =>
        string.Equals(System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(System.IO.Path.GetDirectoryName(path))), "Clips", StringComparison.OrdinalIgnoreCase);

    private static bool IsScreenRecording(string game) =>
        game.Replace(" ", string.Empty, StringComparison.Ordinal).Equals("ScreenRecording", StringComparison.OrdinalIgnoreCase);

    private static string SplitWords(string name) => CamelCase().Replace(name, " ");

    private static string? MedalRoot(string path)
    {
        for (var dir = System.IO.Path.GetDirectoryName(path); dir is not null; dir = System.IO.Path.GetDirectoryName(dir))
        {
            if (System.IO.Path.GetFileName(dir).Equals("Medal", StringComparison.OrdinalIgnoreCase)) return dir;
        }

        return null;
    }

    [GeneratedRegex(@"^MedalTV(?<game>.+?)\d{17}")]
    private static partial Regex MedalFileName();

    [GeneratedRegex(@"(?<=[a-z])(?=[A-Z])")]
    private static partial Regex CamelCase();
}

public static class FolderImport
{
    private static readonly HashSet<string> Videos = new(StringComparer.OrdinalIgnoreCase) { ".mp4", ".mkv", ".mov", ".m4v" };

    public static ImportScan Scan(string folder)
    {
        var clips = new List<ImportedClip>();
        try
        {
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories))
            {
                if (!Videos.Contains(file.Extension) || file.Name.StartsWith('.')) continue;
                var parent = file.Directory?.FullName;
                var game = parent is null || string.Equals(parent.TrimEnd('\\'), folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
                    ? null
                    : file.Directory!.Name;
                var created = file.CreationTime < file.LastWriteTime ? file.CreationTime : file.LastWriteTime;
                clips.Add(new ImportedClip(file.FullName, created, game, null, false, []));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Could not list the videos in {folder}: {ex.Message}");
        }

        return new ImportScan(Path.GetFileName(folder.TrimEnd('\\')), clips.OrderBy(c => c.Created).ToList(), [folder]);
    }
}

public sealed record ImportResult(int Imported, int Failed, long Bytes, IReadOnlyDictionary<string, string> Paths);

public static class ClipImporter
{
    public static ClipSource SourceOf(ImportedClip clip) =>
        clip.Game is null
            ? new ClipSource(ClipSourceKind.Screen, "Desktop", null, clip.Title)
            : new ClipSource(ClipSourceKind.Game, clip.Game, null, clip.Title);

    public static ImportResult Move(IReadOnlyList<ImportedClip> clips, string targetFolder, bool removeLeftovers, IProgress<double>? progress, CancellationToken ct)
    {
        var moved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var failed = 0;
        long bytes = 0;
        var emptied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < clips.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var clip = clips[i];
            try
            {
                var extension = Path.GetExtension(clip.Path);
                var stem = clip.Title is { } title && ClipNames.IsValidName(title) ? title : ClipNames.Stem(clip.Game ?? "Desktop", clip.Created);
                var folder = ClipFolders.ForSource(targetFolder, SourceOf(clip));
                Directory.CreateDirectory(folder);
                var target = ClipNames.Unique(folder, stem, extension);
                var size = new FileInfo(clip.Path).Length;
                File.Move(clip.Path, target);
                File.SetCreationTime(target, clip.Created);
                File.SetLastWriteTime(target, clip.Created);
                ClipSourceStore.Write(target, SourceOf(clip) with { Title = null });
                moved[clip.Path] = target;
                bytes += size;
                emptied.Add(Path.GetDirectoryName(clip.Path)!);
                if (removeLeftovers)
                {
                    foreach (var leftover in clip.Leftovers)
                    {
                        try
                        {
                            File.Delete(leftover);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed++;
                Log.Warn($"Could not import {Path.GetFileName(clip.Path)}: {ex.Message}");
            }

            progress?.Report((i + 1) / (double)clips.Count);
        }

        if (removeLeftovers)
        {
            foreach (var folder in emptied) RemoveIfEmpty(folder);
        }

        Log.Info($"Imported {moved.Count} clips into {targetFolder} ({failed} failed)");
        return new ImportResult(moved.Count, failed, bytes, moved);
    }

    public static ImportResult Link(IReadOnlyList<ImportedClip> clips, IProgress<double>? progress, CancellationToken ct)
    {
        long bytes = 0;
        for (var i = 0; i < clips.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var clip = clips[i];
            ClipSourceStore.Write(clip.Path, SourceOf(clip));
            bytes += clip.Size;
            progress?.Report((i + 1) / (double)clips.Count);
        }

        Log.Info($"Linked {clips.Count} clips");
        return new ImportResult(clips.Count, 0, bytes, clips.ToDictionary(c => c.Path, c => c.Path, StringComparer.OrdinalIgnoreCase));
    }

    private static void RemoveIfEmpty(string folder)
    {
        try
        {
            if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public static string Describe(long bytes) => bytes >= 1L << 30
        ? string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)(1L << 30):0.0} GB")
        : string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)(1L << 20):0} MB");
}
