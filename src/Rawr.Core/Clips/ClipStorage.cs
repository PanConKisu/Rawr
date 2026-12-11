using Rawr.Core.Diagnostics;

namespace Rawr.Core.Clips;

public static class ClipStorage
{
    private static readonly HashSet<string> ClipExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".mov", ".m4v",
    };

    public static IReadOnlyList<string> Enforce(string folder, long limitBytes, string? keep = null)
    {
        if (limitBytes <= 0 || !Directory.Exists(folder)) return [];

        var clips = new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories)
            .Where(f => ClipExtensions.Contains(f.Extension) && !ClipLibrary.IsTemporary(f.Name))
            .OrderBy(f => f.CreationTimeUtc)
            .ToList();

        var total = clips.Sum(f => f.Length);
        var deleted = new List<string>();
        foreach (var clip in clips)
        {
            if (total <= limitBytes) break;
            if (keep is not null && string.Equals(clip.FullName, Path.GetFullPath(keep), StringComparison.OrdinalIgnoreCase)) continue;

            try
            {
                var size = clip.Length;
                clip.Delete();
                total -= size;
                deleted.Add(clip.FullName);
                Log.Info($"Storage limit: deleted {clip.FullName}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"Storage limit: could not delete {clip.FullName}: {ex.Message}");
            }
        }

        return deleted;
    }

    public static long GigabytesToBytes(double gigabytes) => (long)(gigabytes * 1024 * 1024 * 1024);
}
