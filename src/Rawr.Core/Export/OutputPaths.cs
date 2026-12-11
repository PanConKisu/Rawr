namespace Rawr.Core.Export;

public static class OutputPaths
{
    private static readonly HashSet<string> KeptExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".mov", ".m4v",
    };

    public static string OutputExtension(string sourcePath)
    {
        var ext = Path.GetExtension(sourcePath);
        return KeptExtensions.Contains(ext) ? ext.ToLowerInvariant() : ".mp4";
    }

    public static string NewCopyPath(string sourcePath, string? suffix = null, string? folder = null)
    {
        suffix ??= Localization.Loc.T("file.editedSuffix");
        var dir = folder ?? Path.GetDirectoryName(Path.GetFullPath(sourcePath))!;
        var name = Path.GetFileNameWithoutExtension(sourcePath);
        var ext = OutputExtension(sourcePath);

        var candidate = Path.Combine(dir, $"{name} ({suffix}){ext}");
        for (var i = 2; File.Exists(candidate); i++)
        {
            candidate = Path.Combine(dir, $"{name} ({suffix} {i}){ext}");
        }

        return candidate;
    }

    public static string TempPathFor(string sourcePath)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(sourcePath))!;
        var name = Path.GetFileNameWithoutExtension(sourcePath);
        var ext = OutputExtension(sourcePath);
        return Path.Combine(dir, $".{name}.rawr-{Guid.NewGuid().ToString("N")[..8]}{ext}");
    }

    public static string OverwriteTargetPath(string sourcePath) =>
        Path.ChangeExtension(Path.GetFullPath(sourcePath), OutputExtension(sourcePath));
}
