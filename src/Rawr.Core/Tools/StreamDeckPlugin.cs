using System.IO.Compression;
using System.Text.Json;

namespace Rawr.Core.Tools;

public static class StreamDeckPlugin
{
    public const string Id = "com.kiisum.rawr";
    public const string PackageName = Id + ".streamDeckPlugin";
    public const string Executable = "Rawr.StreamDeck.exe";

    private const string FolderName = Id + ".sdPlugin";
    private const string Manifest = "manifest.json";
    private const string OldSuffix = ".old";

    public static string DefaultFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Elgato", "StreamDeck", "Plugins", FolderName);

    public static Version? InstalledVersion(string folder)
    {
        try
        {
            var file = Path.Combine(folder, Manifest);
            if (!File.Exists(file)) return null;
            using var json = JsonDocument.Parse(File.ReadAllText(file));
            var root = json.RootElement;
            return root.GetProperty("UUID").GetString() == Id && Version.TryParse(root.GetProperty("Version").GetString(), out var version) ? version : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }

    public static bool NeedsUpdate(string folder, Version wanted) => InstalledVersion(folder) is { } installed && installed < wanted;

    public static void Replace(string package, string folder, string work, Action stopPlugin)
    {
        ZipFile.ExtractToDirectory(package, work, overwriteFiles: true);
        var source = Path.Combine(work, FolderName);
        var executable = Path.Combine(folder, Executable);
        var old = executable + OldSuffix;
        if (InstalledVersion(source) is null || !File.Exists(Path.Combine(source, Executable)))
        {
            throw new InvalidDataException("The package isn't Rawr's Stream Deck plugin.");
        }

        if (File.Exists(executable)) File.Move(executable, old, overwrite: true);
        try
        {
            File.Copy(Path.Combine(source, Executable), executable, overwrite: true);
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(source, file);
                if (relative is Executable or Manifest) continue;
                var target = Path.Combine(folder, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, overwrite: true);
            }

            File.Copy(Path.Combine(source, Manifest), Path.Combine(folder, Manifest), overwrite: true);
        }
        catch
        {
            if (File.Exists(old)) File.Move(old, executable, overwrite: true);
            throw;
        }

        stopPlugin();
        try
        {
            File.Delete(old);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
