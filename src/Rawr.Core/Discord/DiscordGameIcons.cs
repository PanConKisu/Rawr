using System.Text.Json;
using Rawr.Core.Diagnostics;

namespace Rawr.Core.Discord;

public sealed class DiscordGameIcons
{
    private const string Cdn = "https://cdn.discordapp.com/app-icons";
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);

    private readonly string _cacheFile;
    private readonly string _clientId;
    private readonly Func<string, CancellationToken, Task<Stream>> _download;
    private readonly SemaphoreSlim _loading = new(1, 1);
    private Dictionary<string, string> _byExecutable = new(StringComparer.OrdinalIgnoreCase);
    private string? _appIcon;
    private bool _loaded;

    public DiscordGameIcons(string cacheFile, string clientId, Func<string, CancellationToken, Task<Stream>> download)
    {
        _cacheFile = cacheFile;
        _clientId = clientId;
        _download = download;
    }

    public string? AppIcon => _appIcon is null ? null : IconUrl(_clientId, _appIcon);

    public string? Find(string exePath)
    {
        var path = exePath.Replace('\\', '/').ToLowerInvariant();
        var name = Path.GetFileName(path);
        if (_byExecutable.TryGetValue(name, out var icon)) return icon;
        foreach (var (key, value) in _byExecutable)
        {
            if (key.Contains('/') && path.EndsWith("/" + key, StringComparison.Ordinal)) return value;
        }

        return null;
    }

    public async Task LoadAsync(CancellationToken ct = default)
    {
        await _loading.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_loaded) return;
            var cache = File.Exists(_cacheFile) ? new FileInfo(_cacheFile) : null;
            if (cache is not null && TryRead(cache.FullName)) _loaded = DateTime.UtcNow - cache.LastWriteTimeUtc < MaxAge;
            if (_loaded) return;

            try
            {
                await RefreshAsync(ct).ConfigureAwait(false);
                _loaded = true;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or TaskCanceledException or UnauthorizedAccessException)
            {
                Log.Info($"Could not refresh Discord's game icons: {ex.Message}");
            }
        }
        finally
        {
            _loading.Release();
        }
    }

    public static Dictionary<string, string> ParseDetectable(JsonElement games)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var game in games.EnumerateArray())
        {
            if (!game.TryGetProperty("id", out var id) || !game.TryGetProperty("icon_hash", out var hash) || hash.ValueKind != JsonValueKind.String) continue;
            if (!game.TryGetProperty("executables", out var executables) || executables.ValueKind != JsonValueKind.Array) continue;
            var url = IconUrl(id.GetString()!, hash.GetString()!);
            foreach (var exe in executables.EnumerateArray())
            {
                if (exe.TryGetProperty("os", out var os) && os.GetString() != "win32") continue;
                if (exe.TryGetProperty("is_launcher", out var launcher) && launcher.ValueKind == JsonValueKind.True) continue;
                var name = exe.TryGetProperty("name", out var n) ? n.GetString() : null;
                if (string.IsNullOrWhiteSpace(name) || name.StartsWith('>')) continue;
                map.TryAdd(name.Replace('\\', '/').Trim('/').ToLowerInvariant(), url);
            }
        }

        return map;
    }

    private static string IconUrl(string applicationId, string hash) => $"{Cdn}/{applicationId}/{hash}.png?size=512";

    private async Task RefreshAsync(CancellationToken ct)
    {
        Dictionary<string, string> map;
        await using (var stream = await _download("https://discord.com/api/v10/applications/detectable", ct).ConfigureAwait(false))
        {
            using var games = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            map = ParseDetectable(games.RootElement);
        }

        string? appIcon = null;
        await using (var stream = await _download($"https://discord.com/api/v10/applications/{_clientId}/rpc", ct).ConfigureAwait(false))
        {
            using var app = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            if (app.RootElement.TryGetProperty("icon", out var icon) && icon.ValueKind == JsonValueKind.String) appIcon = icon.GetString();
        }

        _byExecutable = map;
        _appIcon = appIcon;
        Directory.CreateDirectory(Path.GetDirectoryName(_cacheFile)!);
        var temp = _cacheFile + ".tmp";
        await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(new Cache(appIcon, map)), ct).ConfigureAwait(false);
        File.Move(temp, _cacheFile, overwrite: true);
        Log.Info($"Discord game icons refreshed: {map.Count} executables");
    }

    private bool TryRead(string file)
    {
        try
        {
            if (JsonSerializer.Deserialize<Cache>(File.ReadAllText(file)) is not { Games: { } games } cache) return false;
            _byExecutable = new Dictionary<string, string>(games, StringComparer.OrdinalIgnoreCase);
            _appIcon = cache.AppIcon;
            return true;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private sealed record Cache(string? AppIcon, Dictionary<string, string> Games);
}
