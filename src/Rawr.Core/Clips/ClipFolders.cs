using System.Text.RegularExpressions;
using Rawr.Core.Diagnostics;

namespace Rawr.Core.Clips;

public static partial class ClipFolders
{
    public const string ClipsName = "Clips";
    public const string EditsName = "Edits";
    public const string ScreenName = "Screen Recording";
    public const string OtherName = "Other";

    private static readonly HashSet<string> ClipExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".mov", ".m4v",
    };

    public static string Clips(string root) => Path.Combine(root, ClipsName);

    public static string Edits(string root) => Path.Combine(root, EditsName);

    public static string ForSource(string root, ClipSource? source) => Path.Combine(Clips(root), FolderName(source));

    public static string FolderName(ClipSource? source)
    {
        if (source is null || source.Kind == ClipSourceKind.Screen) return ScreenName;
        var name = Clean(source.Name);
        return name.Length == 0 ? OtherName : name;
    }

    public static string Clean(string? name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string((name ?? string.Empty).Where(c => !invalid.Contains(c)).ToArray()).Trim().TrimEnd('.').Trim();
        return cleaned.Length > 80 ? cleaned[..80].Trim() : cleaned;
    }

    public static string MoveInto(string path, string folder)
    {
        var current = Path.GetFullPath(path);
        if (string.Equals(Path.GetDirectoryName(current), Path.GetFullPath(folder).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return current;
        try
        {
            Directory.CreateDirectory(folder);
            var target = ClipNames.Unique(folder, Path.GetFileNameWithoutExtension(current), Path.GetExtension(current));
            File.Move(current, target);
            return target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Could not move {Path.GetFileName(current)} into {folder}: {ex.Message}");
            return current;
        }
    }

    public static IReadOnlyDictionary<string, string> Organize(string root, IEnumerable<string> editedSuffixes)
    {
        var moved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(root)) return moved;
        var suffixes = editedSuffixes.Select(s => $" ({s}").ToArray();
        IEnumerable<FileInfo> files;
        try
        {
            files = new DirectoryInfo(root).EnumerateFiles().Where(f => ClipExtensions.Contains(f.Extension) && !ClipLibrary.IsTemporary(f.Name)).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Could not list {root}: {ex.Message}");
            return moved;
        }

        foreach (var file in files)
        {
            var name = Path.GetFileNameWithoutExtension(file.Name);
            var source = ClipSourceStore.Read(file.FullName);
            var edited = suffixes.Any(s => name.Contains(s, StringComparison.OrdinalIgnoreCase));
            string? folder = null;
            if (edited && (source is not null || RawrName().IsMatch(name))) folder = Edits(root);
            else if (source is not null) folder = ForSource(root, source);
            else if (RawrName().Match(name) is { Success: true } match)
            {
                var label = match.Groups["source"].Value;
                folder = label is "Desktop" or "Timelapse" or "Long"
                    ? Path.Combine(Clips(root), ScreenName)
                    : Path.Combine(Clips(root), Clean(label) is { Length: > 0 } clean ? clean : OtherName);
            }

            if (folder is null) continue;
            var target = MoveInto(file.FullName, folder);
            if (!string.Equals(target, file.FullName, StringComparison.OrdinalIgnoreCase)) moved[file.FullName] = target;
        }

        if (moved.Count > 0) Log.Info($"Organized {moved.Count} clips into {Clips(root)} and {Edits(root)}");
        return moved;
    }

    [GeneratedRegex(@"^rawr-(?<source>[^-]+)-\d{12}")]
    private static partial Regex RawrName();
}
