using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rawr.Core.Diagnostics;

namespace Rawr.Core.Discord;

public sealed record PresenceInfo(string Title, string State, DateTimeOffset Since);

public enum DiscordOp
{
    Handshake = 0,
    Frame = 1,
    Close = 2,
    Ping = 3,
    Pong = 4,
}

public sealed class DiscordPresence : IDisposable
{
    private const int MaxText = 128;
    private const int MaxFrame = 64 * 1024;

    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RejectedDelay = TimeSpan.FromMinutes(10);

    private readonly string _clientId;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Timer _retry;
    private NamedPipeClientStream? _pipe;
    private CancellationTokenSource? _reading;
    private PresenceInfo? _wanted;
    private PresenceInfo? _shown;
    private DateTime _nextAttempt = DateTime.MinValue;
    private bool _disposed;

    public DiscordPresence(string? clientId)
    {
        _clientId = clientId?.Trim() ?? string.Empty;
        _retry = new Timer(_ => _ = SyncAsync(), null, RetryDelay, RetryDelay);
    }

    public bool IsConfigured => _clientId.Length > 0;

    public bool IsConnected => _pipe?.IsConnected == true;

    public void Show(PresenceInfo? presence)
    {
        _wanted = presence;
        _ = SyncAsync();
    }

    public async Task SyncAsync()
    {
        if (!IsConfigured || _disposed) return;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var wanted = _wanted;
            if (wanted == _shown && (wanted is null || IsConnected)) return;
            if (wanted is null)
            {
                if (IsConnected) await SendActivityAsync(null).ConfigureAwait(false);
                _shown = null;
                return;
            }

            if (!IsConnected)
            {
                if (DateTime.UtcNow < _nextAttempt) return;
                if (!await ConnectAsync().ConfigureAwait(false)) return;
            }

            await SendActivityAsync(wanted).ConfigureAwait(false);
            _shown = wanted;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or TimeoutException or OperationCanceledException or InvalidDataException)
        {
            Log.Warn($"Discord presence lost: {ex.Message}");
            Disconnect();
            _nextAttempt = DateTime.UtcNow + RetryDelay;
        }
        finally
        {
            _gate.Release();
        }
    }

    public static byte[] EncodeFrame(DiscordOp op, string json)
    {
        var payload = Encoding.UTF8.GetBytes(json);
        var frame = new byte[8 + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, (int)op);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4), payload.Length);
        payload.CopyTo(frame, 8);
        return frame;
    }

    public static string ActivityJson(PresenceInfo? presence, int processId, string nonce)
    {
        JsonNode? activity = presence is null
            ? null
            : new JsonObject
            {
                ["name"] = Fit(presence.Title),
                ["details"] = Fit(presence.Title),
                ["state"] = Fit(presence.State),
                ["timestamps"] = new JsonObject { ["start"] = presence.Since.ToUnixTimeSeconds() },
                ["type"] = 0,
                ["status_display_type"] = 2,
            };
        var message = new JsonObject
        {
            ["cmd"] = "SET_ACTIVITY",
            ["args"] = new JsonObject { ["pid"] = processId, ["activity"] = activity },
            ["nonce"] = nonce,
        };
        return message.ToJsonString();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _retry.Dispose();
        Disconnect();
        _gate.Dispose();
    }

    private async Task<bool> ConnectAsync()
    {
        for (var i = 0; i < 10; i++)
        {
            var pipe = new NamedPipeClientStream(".", $"discord-ipc-{i}", PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                await pipe.ConnectAsync(300).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                continue;
            }

            var handshake = new JsonObject { ["v"] = 1, ["client_id"] = _clientId }.ToJsonString();
            await pipe.WriteAsync(EncodeFrame(DiscordOp.Handshake, handshake)).ConfigureAwait(false);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var (op, json) = await ReadFrameAsync(pipe, timeout.Token).ConfigureAwait(false);
            if (op != DiscordOp.Frame || !json.Contains("\"READY\"", StringComparison.Ordinal))
            {
                Log.Warn($"Discord refused the presence connection: {json}");
                await pipe.DisposeAsync().ConfigureAwait(false);
                _nextAttempt = DateTime.UtcNow + RejectedDelay;
                return false;
            }

            _pipe = pipe;
            _reading = new CancellationTokenSource();
            _ = ReadLoopAsync(pipe, _reading.Token);
            Log.Info($"Connected to Discord on discord-ipc-{i}");
            return true;
        }

        _nextAttempt = DateTime.UtcNow + RetryDelay;
        return false;
    }

    private async Task SendActivityAsync(PresenceInfo? presence)
    {
        var json = ActivityJson(presence, Environment.ProcessId, Guid.NewGuid().ToString());
        await _pipe!.WriteAsync(EncodeFrame(DiscordOp.Frame, json)).ConfigureAwait(false);
        await _pipe.FlushAsync().ConfigureAwait(false);
    }

    private async Task ReadLoopAsync(NamedPipeClientStream pipe, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var (op, json) = await ReadFrameAsync(pipe, ct).ConfigureAwait(false);
                switch (op)
                {
                    case DiscordOp.Ping:
                        await pipe.WriteAsync(EncodeFrame(DiscordOp.Pong, json), ct).ConfigureAwait(false);
                        break;
                    case DiscordOp.Close:
                        Log.Warn($"Discord closed the presence connection: {json}");
                        return;
                    default:
                        if (json.Contains("\"ERROR\"", StringComparison.Ordinal)) Log.Warn($"Discord presence error: {json}");
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or InvalidDataException)
        {
        }
        finally
        {
            if (ReferenceEquals(pipe, _pipe)) _shown = null;
            try
            {
                pipe.Dispose();
            }
            catch (IOException)
            {
            }
        }
    }

    private static async Task<(DiscordOp Op, string Json)> ReadFrameAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[8];
        await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        var op = (DiscordOp)BinaryPrimitives.ReadInt32LittleEndian(header);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
        if (length is < 0 or > MaxFrame) throw new InvalidDataException($"Discord sent a frame of {length} bytes");
        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
        return (op, Encoding.UTF8.GetString(payload));
    }

    private static string Fit(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length > MaxText) trimmed = trimmed[..(MaxText - 1)] + "…";
        return trimmed.Length < 2 ? trimmed.PadRight(2) : trimmed;
    }

    private void Disconnect()
    {
        _reading?.Cancel();
        _reading?.Dispose();
        _reading = null;
        try
        {
            _pipe?.Dispose();
        }
        catch (IOException)
        {
        }

        _pipe = null;
        _shown = null;
    }
}
