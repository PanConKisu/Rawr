using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using Rawr.Core.Diagnostics;
using Rawr.Core.Tools;

namespace Rawr.Services;

public sealed record UpdateInfo(Version Version, string Tag, string PageUrl, string? AppZipUrl, string? SetupUrl, string? Runtime, string Notes)
{
    public IReadOnlyList<UpdateComponent> Components { get; init; } = [];
}

public sealed record UpdateComponent(string Name, string Id, string Sha256, string Url);

public sealed class UpdateService
{
    private static HttpClient? _http;
    private UpdateInfo? _available;

    public static string Repository { get; } = Metadata("Repository");

    public static bool IsConfigured => Repository.Contains('/');

    public static Version CurrentVersion { get; } = Normalize(Assembly.GetEntryAssembly()?.GetName().Version ?? new Version(0, 1, 0));

    public static string CurrentVersionText => CurrentVersion.ToString(3);

    private static HttpClient Http => _http ??= CreateClient();

    public UpdateInfo? Available
    {
        get => _available;
        private set
        {
            _available = value;
            AvailableChanged?.Invoke();
        }
    }

    public bool LastCheckSucceeded { get; private set; }

    public event Action? AvailableChanged;

    public async Task<UpdateInfo?> CheckAsync(CancellationToken ct = default)
    {
        LastCheckSucceeded = false;
        if (!IsConfigured) return null;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repository}/releases/latest");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await Http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                Log.Info($"Update check: GitHub answered {(int)response.StatusCode}");
                return Available = null;
            }

            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var root = json.RootElement;
            var tag = root.GetProperty("tag_name").GetString() ?? string.Empty;
            if (!TryParseVersion(tag, out var version)) return Available = null;
            if (version <= CurrentVersion)
            {
                LastCheckSucceeded = true;
                return Available = null;
            }

            string? appZip = null, setup = null, offline = null, manifest = null;
            var parts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var asset in root.GetProperty("assets").EnumerateArray())
            {
                var name = asset.GetProperty("name").GetString() ?? string.Empty;
                var url = asset.GetProperty("browser_download_url").GetString();
                if (name.EndsWith("-update.zip", StringComparison.OrdinalIgnoreCase)) appZip = url;
                else if (name.StartsWith("Rawr-Offline-Setup", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) offline = url;
                else if (name.StartsWith("Rawr-Setup", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) setup = url;
                else if (name.Equals("rawr-release.json", StringComparison.OrdinalIgnoreCase)) manifest = url;
                else if (name.StartsWith("rawr-", StringComparison.Ordinal) && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && url is not null) parts[name[5..^4]] = url;
            }

            string? runtime = null;
            var components = new List<UpdateComponent>();
            if (manifest is not null)
            {
                using var manifestJson = JsonDocument.Parse(await Http.GetStringAsync(manifest, ct));
                if (manifestJson.RootElement.TryGetProperty("runtime", out var r)) runtime = r.GetString();
                if (manifestJson.RootElement.TryGetProperty("components", out var list) && list.ValueKind == JsonValueKind.Object)
                {
                    foreach (var part in list.EnumerateObject())
                    {
                        if (part.Value.GetProperty("id").GetString() is { } id && part.Value.GetProperty("sha256").GetString() is { } sha
                            && parts.TryGetValue(part.Name, out var partUrl))
                        {
                            components.Add(new UpdateComponent(part.Name, id, sha, partUrl));
                        }
                    }
                }
            }

            var info = new UpdateInfo(version, tag, root.GetProperty("html_url").GetString() ?? $"https://github.com/{Repository}/releases",
                appZip, offline ?? setup, runtime, root.TryGetProperty("body", out var body) ? body.GetString() ?? string.Empty : string.Empty)
            {
                Components = components,
            };
            Log.Info($"Update available: {CurrentVersionText} -> {version.ToString(3)}");
            LastCheckSucceeded = true;
            return Available = info;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            Log.Info($"Update check failed: {ex.Message}");
            return null;
        }
    }

    public async Task<bool> InstallAsync(UpdateInfo info, IProgress<double>? progress, CancellationToken ct = default)
    {
        var appFolder = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        var work = Path.Combine(Path.GetTempPath(), $"Rawr-update-{info.Version.ToString(3)}");
        if (await PrepareAsync(info, appFolder, work, progress, ct) is not { } source)
        {
            OpenPage(info.PageUrl);
            return false;
        }

        var useZip = Directory.Exists(source);
        var script = Path.Combine(work, "apply-update.ps1");
        await File.WriteAllTextAsync(script, ApplyScript, ct);
        var elevate = useZip && !CanWrite(appFolder);
        var arguments = string.Join(' ', new[]
        {
            "-NoProfile", "-ExecutionPolicy", "Bypass", "-WindowStyle", "Hidden", "-File", Quote(script),
            "-ProcessId", Environment.ProcessId.ToString(), "-Source", Quote(source), "-Target", Quote(appFolder), "-Work", Quote(work),
        });
        var start = new ProcessStartInfo("powershell.exe", arguments)
        {
            UseShellExecute = elevate,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            Verb = elevate ? "runas" : string.Empty,
        };

        try
        {
            Process.Start(start);
        }
        catch (Win32Exception ex)
        {
            Log.Info($"Update {info.Tag} not applied: {ex.Message}");
            return false;
        }

        Log.Info($"Update {info.Tag} ready; Rawr closes so it can be applied{(elevate ? " (elevated)" : string.Empty)}");
        return true;
    }

    public static async Task<string?> PrepareAsync(UpdateInfo info, string appFolder, string work, IProgress<double>? progress, CancellationToken ct = default)
    {
        var sameRuntime = info.Runtime is not null && string.Equals(info.Runtime, InstalledRuntime(appFolder), StringComparison.Ordinal);
        var changed = sameRuntime ? [] : ChangedComponents(info, appFolder);
        var useZip = info.AppZipUrl is not null && (sameRuntime || changed is not null);
        var url = useZip ? info.AppZipUrl : info.SetupUrl;
        if (url is null) return null;

        if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
        Directory.CreateDirectory(work);

        string source;
        if (useZip)
        {
            var downloads = new List<(string Url, string Path, string? Sha256)> { (url!, Path.Combine(work, "update.zip"), null) };
            foreach (var part in changed ?? []) downloads.Add((part.Url, Path.Combine(work, $"rawr-{part.Name}.zip"), part.Sha256));
            Log.Info($"Downloading update {info.Tag}: app{string.Concat((changed ?? []).Select(p => " + " + p.Name))}");

            for (var i = 0; i < downloads.Count; i++)
            {
                var index = i;
                var step = new Progress<double>(f => progress?.Report((index + f) / downloads.Count));
                await DownloadAsync(downloads[i].Url, downloads[i].Path, step, ct);
                if (downloads[i].Sha256 is { } expected && !string.Equals(await Sha256Async(downloads[i].Path, ct), expected, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"{Path.GetFileName(downloads[i].Path)} is corrupted.");
                }
            }

            var files = Path.Combine(work, "files");
            await Task.Run(() =>
            {
                foreach (var download in downloads) ZipFile.ExtractToDirectory(download.Path, files, overwriteFiles: true);
            }, ct);
            if (!File.Exists(Path.Combine(files, "Rawr.exe"))) throw new InvalidDataException("The update doesn't contain Rawr.exe.");
            if (changed is { Count: > 0 })
            {
                await File.WriteAllTextAsync(Path.Combine(files, "runtime.id"), info.Runtime, ct);
                var installed = InstalledComponents(appFolder) ?? [];
                foreach (var part in info.Components) installed[part.Name] = part.Id;
                await File.WriteAllTextAsync(Path.Combine(files, "components.json"), JsonSerializer.Serialize(installed, new JsonSerializerOptions { WriteIndented = true }), ct);
            }

            source = files;
        }
        else
        {
            Log.Info($"Downloading update {info.Tag} (installer): {url}");
            source = Path.Combine(work, "Rawr-Setup.exe");
            await DownloadAsync(url, source, progress, ct);
        }

        return source;
    }

    public static string StreamDeckPackageUrl => $"https://github.com/{Repository}/releases/download/v{CurrentVersionText}/{StreamDeckPlugin.PackageName}";

    public static async Task<bool> UpdateStreamDeckPluginAsync(string folder, Version version, string url, CancellationToken ct = default)
    {
        if (!StreamDeckPlugin.NeedsUpdate(folder, version)) return false;
        var work = Path.Combine(Path.GetTempPath(), $"Rawr-streamdeck-{Environment.ProcessId}");
        try
        {
            Directory.CreateDirectory(work);
            var package = Path.Combine(work, StreamDeckPlugin.PackageName);
            await DownloadAsync(url, package, null, ct);
            await Task.Run(() => StreamDeckPlugin.Replace(package, folder, Path.Combine(work, "files"), () => StopStreamDeckPlugin(folder)), ct);
            Log.Info($"Stream Deck plugin updated to {StreamDeckPlugin.InstalledVersion(folder)}");
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Log.Info($"Stream Deck plugin not updated: {ex.Message}");
            return false;
        }
        finally
        {
            try
            {
                if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Info($"Could not remove {work}: {ex.Message}");
            }
        }
    }

    private static void StopStreamDeckPlugin(string folder)
    {
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(StreamDeckPlugin.Executable)))
        {
            using (process)
            {
                try
                {
                    if (process.MainModule?.FileName.StartsWith(folder, StringComparison.OrdinalIgnoreCase) != true) continue;
                    process.Kill();
                    process.WaitForExit(3000);
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
                {
                    Log.Info($"Could not restart the Stream Deck plugin: {ex.Message}");
                }
            }
        }
    }

    private static async Task DownloadAsync(string url, string path, IProgress<double>? progress, CancellationToken ct)
    {
        using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength ?? 0;
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        await using var output = File.Create(path);
        var buffer = new byte[1 << 16];
        long done = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, ct)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
            done += read;
            if (total > 0) progress?.Report((double)done / total);
        }
    }

    public static void OpenPage(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not open {url}: {ex.Message}");
        }
    }

    private const string ApplyScript = """
        param([int]$ProcessId, [string]$Source, [string]$Target, [string]$Work)
        $ErrorActionPreference = 'SilentlyContinue'
        Wait-Process -Id $ProcessId -Timeout 90
        Start-Sleep -Milliseconds 800
        $exe = Join-Path $Target 'Rawr.exe'
        if (Test-Path $Source -PathType Leaf) {
            $setup = Start-Process $Source -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/SP-', "/DIR=`"$Target`"" -PassThru
            $setup.WaitForExit()
            if ($setup.ExitCode -ne 0 -and (Test-Path $exe)) { Start-Process $exe }
        }
        else {
            $ok = $false
            for ($i = 0; $i -lt 10 -and -not $ok; $i++) {
                robocopy $Source $Target /E /R:2 /W:1 /NFL /NDL /NJH /NJS /NP | Out-Null
                $ok = $LASTEXITCODE -lt 8
                if (-not $ok) { Start-Sleep -Seconds 2 }
            }
            $principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
            if ($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { Start-Process explorer.exe "`"$exe`"" }
            else { Start-Process $exe -ArgumentList '--updated' }
        }
        Start-Sleep -Seconds 2
        Remove-Item $Work -Recurse -Force
        """;

    private static List<UpdateComponent>? ChangedComponents(UpdateInfo info, string appFolder)
    {
        if (info.Components.Count == 0 || info.Runtime is null || InstalledComponents(appFolder) is not { } installed) return null;
        return info.Components.Where(p => !installed.TryGetValue(p.Name, out var id) || id != p.Id).ToList();
    }

    private static Dictionary<string, string>? InstalledComponents(string appFolder)
    {
        try
        {
            var file = Path.Combine(appFolder, "components.json");
            return File.Exists(file) ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(file)) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static async Task<string> Sha256Async(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(stream, ct));
    }

    private static string Quote(string value) => $"\"{value}\"";

    private static string? InstalledRuntime(string appFolder)
    {
        try
        {
            var file = Path.Combine(appFolder, "runtime.id");
            return File.Exists(file) ? File.ReadAllText(file).Trim() : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static bool CanWrite(string folder)
    {
        try
        {
            var probe = Path.Combine(folder, $".write-test-{Environment.ProcessId}");
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static bool TryParseVersion(string tag, out Version version)
    {
        var text = tag.Trim().TrimStart('v', 'V');
        var dash = text.IndexOfAny(['-', '+']);
        if (dash >= 0) text = text[..dash];
        if (Version.TryParse(text, out var parsed))
        {
            version = Normalize(parsed);
            return true;
        }

        version = new Version(0, 0, 0);
        return false;
    }

    private static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));

    private static string Metadata(string key) =>
        Assembly.GetEntryAssembly()?.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == key)?.Value?.Trim() ?? string.Empty;

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"Rawr-Updater/{CurrentVersionText}");
        return client;
    }
}
