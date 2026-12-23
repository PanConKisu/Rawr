using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace Rawr.StreamDeck;

public static class Program
{
    public const string SaveClipAction = "com.kiisum.rawr.saveclip";
    public const string SaveClipArgument = "--save-clip";

    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{7C2B4E1A-5F3D-4B8E-9A61-2D0C8E4F7B35}_is1";

    private static readonly SemaphoreSlim SendLock = new(1, 1);
    private static readonly ConcurrentDictionary<string, string> Shown = new();
    private static readonly TimeSpan StartupGrace = TimeSpan.FromSeconds(20);
    private static DateTime? _unsupportedSince;

    private static string _pipeName = $"Kiisum.Rawr-{Environment.UserName}";
    private static string _mutexName = @"Local\Kiisum.Rawr";
    private static string _keyPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Kiisum!", "Rawr", "streamdeck", "key.png");

    public static async Task<int> Main(string[] args)
    {
        var port = Arg(args, "-port");
        var uuid = Arg(args, "-pluginUUID");
        var register = Arg(args, "-registerEvent");
        if (port is null || uuid is null || register is null) return 1;
        if (Arg(args, "-rawrPipe") is { } pipe) _pipeName = pipe;
        if (Arg(args, "-rawrMutex") is { } mutex) _mutexName = mutex;
        if (Arg(args, "-rawrKey") is { } key) _keyPath = key;

        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{port}"), CancellationToken.None);
        await SendAsync(socket, w =>
        {
            w.WriteString("event", register);
            w.WriteString("uuid", uuid);
        });

        using var stop = new CancellationTokenSource();
        var keys = Task.Run(() => RefreshKeysAsync(socket, stop.Token));
        while (socket.State == WebSocketState.Open)
        {
            var message = await ReceiveAsync(socket);
            if (message is null) break;
            _ = Task.Run(() => HandleAsync(socket, message));
        }

        stop.Cancel();
        try
        {
            await keys;
        }
        catch (OperationCanceledException)
        {
        }

        return 0;
    }

    private static async Task RefreshKeysAsync(ClientWebSocket socket, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(500, ct);
            try
            {
                await PushKeysAsync(socket);
            }
            catch (WebSocketException)
            {
                return;
            }
        }
    }

    private static async Task PushKeysAsync(ClientWebSocket socket)
    {
        if (Shown.IsEmpty) return;
        var (version, image) = CurrentKey();
        var title = NeedsUpdate() ? "Update\nRawr" : null;
        version += title;
        foreach (var (context, shown) in Shown)
        {
            if (shown == version) continue;
            Shown[context] = version;
            await SendAsync(socket, w =>
            {
                w.WriteString("event", "setImage");
                w.WriteString("context", context);
                w.WriteStartObject("payload");
                if (image is not null) w.WriteString("image", image);
                w.WriteNumber("target", 0);
                w.WriteEndObject();
            });
            await SendAsync(socket, w =>
            {
                w.WriteString("event", "setTitle");
                w.WriteString("context", context);
                w.WriteStartObject("payload");
                if (title is not null) w.WriteString("title", title);
                w.WriteNumber("target", 0);
                w.WriteEndObject();
            });
        }
    }

    public static (string Version, string? Image) CurrentKey()
    {
        if (!RawrRunning()) return ("default", null);
        try
        {
            var info = new FileInfo(_keyPath);
            if (!info.Exists) return ("default", null);
            var version = $"{info.LastWriteTimeUtc.Ticks}-{info.Length}";
            return (version, "data:image/png;base64," + Convert.ToBase64String(File.ReadAllBytes(_keyPath)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ("default", null);
        }
    }

    private static bool NeedsUpdate()
    {
        if (!RawrRunning() || RawrState() is not null)
        {
            _unsupportedSince = null;
            return false;
        }

        _unsupportedSince ??= DateTime.UtcNow;
        return DateTime.UtcNow - _unsupportedSince > StartupGrace;
    }

    private static bool RawrRunning()
    {
        if (!Mutex.TryOpenExisting(_mutexName, out var mutex)) return false;
        mutex.Dispose();
        return true;
    }

    private static async Task HandleAsync(ClientWebSocket socket, string message)
    {
        try
        {
            using var json = JsonDocument.Parse(message);
            var root = json.RootElement;
            var name = Text(root, "event");
            if (Text(root, "action") != SaveClipAction || Text(root, "context") is not { } context) return;
            if (name == "willAppear")
            {
                Shown[context] = string.Empty;
                await PushKeysAsync(socket);
                return;
            }

            if (name == "willDisappear")
            {
                Shown.TryRemove(context, out _);
                return;
            }

            if (name != "keyDown") return;
            var problem = PressSaveClip();
            await SendAsync(socket, w =>
            {
                w.WriteString("event", problem is null ? "showOk" : "showAlert");
                w.WriteString("context", context);
            });
            if (problem is not null) await LogAsync(socket, problem);
        }
        catch (Exception ex) when (ex is JsonException or WebSocketException or InvalidOperationException)
        {
            await LogAsync(socket, $"Could not handle a Stream Deck event: {ex.Message}");
        }
    }

    private static string? PressSaveClip()
    {
        if (!RawrRunning())
        {
            return StartRawr() ? "Rawr wasn't running; started it in the tray." : "Rawr isn't running and Rawr.exe wasn't found.";
        }

        if (RawrState() is not { } state) return "This version of Rawr doesn't support the Stream Deck, or it is still starting.";
        if (!SendToRawr(SaveClipArgument)) return "Rawr is running but didn't answer.";
        return state == "Recording" ? null : $"Rawr isn't recording (state: {state}).";
    }

    private static string? RawrState()
    {
        try
        {
            var path = Path.Combine(Path.GetDirectoryName(_keyPath)!, "state");
            return File.Exists(path) ? File.ReadAllText(path).Trim() : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static bool SendToRawr(string argument)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", _pipeName, PipeDirection.Out);
            client.Connect(1500);
            var payload = Encoding.UTF8.GetBytes(argument);
            client.Write(payload, 0, payload.Length);
            return true;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool StartRawr()
    {
        if (FindRawr() is not { } exe) return false;
        try
        {
            Process.Start(new ProcessStartInfo(exe, "--tray") { UseShellExecute = true });
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string? FindRawr()
    {
        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
                using var key = root.OpenSubKey(UninstallKey);
                if (key?.GetValue("InstallLocation") is string folder && File.Exists(Path.Combine(folder, "Rawr.exe")))
                {
                    return Path.Combine(folder, "Rawr.exe");
                }
            }
            catch (Exception)
            {
            }
        }

        var fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Kiisum!", "Rawr", "Rawr.exe");
        return File.Exists(fallback) ? fallback : null;
    }

    private static Task LogAsync(ClientWebSocket socket, string text) => SendAsync(socket, w =>
    {
        w.WriteString("event", "logMessage");
        w.WriteStartObject("payload");
        w.WriteString("message", text);
        w.WriteEndObject();
    });

    private static async Task SendAsync(ClientWebSocket socket, Action<Utf8JsonWriter> write)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            write(writer);
            writer.WriteEndObject();
        }

        await SendLock.WaitAsync();
        try
        {
            if (socket.State != WebSocketState.Open) return;
            await socket.SendAsync(buffer.ToArray(), WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);
        }
        finally
        {
            SendLock.Release();
        }
    }

    private static async Task<string?> ReceiveAsync(ClientWebSocket socket)
    {
        var chunk = new byte[8192];
        using var message = new MemoryStream();
        while (true)
        {
            WebSocketReceiveResult result;
            try
            {
                result = await socket.ReceiveAsync(chunk, CancellationToken.None);
            }
            catch (WebSocketException)
            {
                return null;
            }

            if (result.MessageType == WebSocketMessageType.Close) return null;
            message.Write(chunk, 0, result.Count);
            if (result.EndOfMessage) return Encoding.UTF8.GetString(message.ToArray());
        }
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? Arg(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
}
