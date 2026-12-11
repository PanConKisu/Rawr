using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using Rawr.Core.Diagnostics;

namespace Rawr.Player;

public sealed class MpvPlayer : IDisposable
{
    private const ulong PropTimePos = 1;
    private const ulong PropPause = 2;
    private const ulong PropIdle = 3;
    private const int EndFileReasonError = 4;

    private readonly Dispatcher _dispatcher;
    private readonly Thread _eventThread;
    private IntPtr _ctx;
    private volatile bool _disposed;
    private volatile bool _idle = true;
    private TaskCompletionSource? _idleWaiter;

    private double _pendingPosition;
    private int _positionPosted;

    public MpvPlayer(IntPtr hostWindow, Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _ctx = MpvNative.mpv_create();
        if (_ctx == IntPtr.Zero) throw new InvalidOperationException("No se pudo crear el reproductor (libmpv).");

        SetOption("wid", hostWindow.ToInt64().ToString(CultureInfo.InvariantCulture));
        (string Name, string Value)[] options =
        [
            ("config", "no"),
            ("terminal", "no"),
            ("load-scripts", "no"),
            ("ytdl", "no"),
            ("osc", "no"),
            ("osd-level", "0"),
            ("input-default-bindings", "no"),
            ("input-vo-keyboard", "no"),
            ("input-cursor", "no"),
            ("input-cursor-passthrough", "yes"),
            ("cursor-autohide", "no"),
            ("idle", "yes"),
            ("force-window", "yes"),
            ("keep-open", "always"),
            ("pause", "yes"),
            ("hwdec", "auto-safe"),
            ("gpu-api", "d3d11"),
            ("audio-display", "no"),
            ("sub-auto", "no"),
            ("hr-seek-framedrop", "no"),
            ("volume-max", "200"),
            ("osd-font-size", "44"),
            ("osd-border-size", "2"),
            ("osd-align-x", "center"),
            ("osd-align-y", "center"),
        ];
        foreach (var (name, value) in options) SetOption(name, value);
#if DEBUG
        var hwdec = Array.IndexOf(Environment.GetCommandLineArgs(), "--debug-hwdec");
        if (hwdec > 0 && hwdec + 1 < Environment.GetCommandLineArgs().Length) SetOption("hwdec", Environment.GetCommandLineArgs()[hwdec + 1]);
#endif

        MpvNative.mpv_request_log_messages(_ctx, "warn");
        var init = MpvNative.mpv_initialize(_ctx);
        if (init < 0)
        {
            MpvNative.mpv_terminate_destroy(_ctx);
            _ctx = IntPtr.Zero;
            throw new InvalidOperationException($"No se pudo iniciar mpv: {MpvNative.ErrorString(init)}");
        }

        MpvNative.mpv_observe_property(_ctx, PropTimePos, "time-pos", MpvFormat.Double);
        MpvNative.mpv_observe_property(_ctx, PropPause, "pause", MpvFormat.Flag);
        MpvNative.mpv_observe_property(_ctx, PropIdle, "idle-active", MpvFormat.Flag);

        _eventThread = new Thread(EventLoop) { IsBackground = true, Name = "mpv-events" };
        _eventThread.Start();
    }

    public event Action<double>? PositionChanged;

    public event Action<bool>? PauseChanged;

    public event Action? FileLoaded;

    public event Action? Ready;

    public event Action<string>? PlaybackError;

    public bool IsPaused { get; private set; } = true;

    public static bool IsLibraryPresent =>
        File.Exists(Path.Combine(AppContext.BaseDirectory, "libmpv-2.dll"));

    public void Load(string path)
    {
        _idle = false;
        Command("loadfile", path, "replace");
    }

    public async Task UnloadAsync(TimeSpan timeout)
    {
        if (_disposed || _idle) return;
        var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _idleWaiter = waiter;
        Command("stop");
        await Task.WhenAny(waiter.Task, Task.Delay(timeout)).ConfigureAwait(true);
    }

    public void SetPaused(bool paused)
    {
        IsPaused = paused;
        CommandAsync("set", "pause", paused ? "yes" : "no");
    }

    public void Seek(double seconds, bool exact) =>
        CommandAsync("seek", Math.Max(0, seconds).ToString("0.000", CultureInfo.InvariantCulture),
            exact ? "absolute+exact" : "absolute+keyframes");

    public void FrameStep(bool forward) => CommandAsync(forward ? "frame-step" : "frame-back-step");

    public void SetSpeed(double speed) =>
        CommandAsync("set", "speed", Math.Clamp(speed, 0.01, 100).ToString("0.####", CultureInfo.InvariantCulture));

    public void SetVolume(double percent) =>
        CommandAsync("set", "volume", Math.Clamp(percent, 0, 200).ToString("0", CultureInfo.InvariantCulture));

    public void ShowText(string text, TimeSpan duration) =>
        CommandAsync("show-text", text, ((int)duration.TotalMilliseconds).ToString(CultureInfo.InvariantCulture), "0");

    public void SetAudioGraph(string? graph)
    {
        if (graph is null)
        {
            CommandAsync("set", "mute", "yes");
            CommandAsync("set", "lavfi-complex", string.Empty);
        }
        else
        {
            CommandAsync("set", "lavfi-complex", graph);
            CommandAsync("set", "mute", "no");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        var ctx = _ctx;
        if (ctx == IntPtr.Zero) return;
        MpvNative.mpv_wakeup(ctx);
        _eventThread.Join(TimeSpan.FromSeconds(2));
        MpvNative.mpv_terminate_destroy(ctx);
        _ctx = IntPtr.Zero;
    }

    private void SetOption(string name, string value)
    {
        var result = MpvNative.mpv_set_option_string(_ctx, name, value);
        if (result < 0) Log.Warn($"mpv option {name}={value} rejected: {MpvNative.ErrorString(result)}");
    }

    private void Command(params string[] args)
    {
        if (_disposed || _ctx == IntPtr.Zero) return;
        using var native = new Utf8Args(args);
        var result = MpvNative.mpv_command(_ctx, native.Pointers);
        if (result < 0) Log.Warn($"mpv command {args[0]} failed: {MpvNative.ErrorString(result)}");
    }

    private void CommandAsync(params string[] args)
    {
        if (_disposed || _ctx == IntPtr.Zero) return;
        using var native = new Utf8Args(args);
        var result = MpvNative.mpv_command_async(_ctx, 0, native.Pointers);
        if (result < 0) Log.Warn($"mpv command {args[0]} failed: {MpvNative.ErrorString(result)}");
    }

    private void EventLoop()
    {
        while (!_disposed)
        {
            var ptr = MpvNative.mpv_wait_event(_ctx, -1);
            if (_disposed) break;
            if (ptr == IntPtr.Zero) continue;

            var ev = Marshal.PtrToStructure<MpvEvent>(ptr);
            switch (ev.EventId)
            {
                case MpvEventId.Shutdown:
                    return;
                case MpvEventId.PropertyChange:
                    HandlePropertyChange(ev);
                    break;
                case MpvEventId.FileLoaded:
                    Post(() => FileLoaded?.Invoke());
                    break;
                case MpvEventId.PlaybackRestart:
                    Post(() => Ready?.Invoke());
                    break;
                case MpvEventId.EndFile when ev.Data != IntPtr.Zero:
                    var end = Marshal.PtrToStructure<MpvEventEndFile>(ev.Data);
                    if (end.Reason == EndFileReasonError)
                    {
                        var message = MpvNative.ErrorString(end.Error);
                        Log.Warn($"mpv could not play the file: {message}");
                        Post(() => PlaybackError?.Invoke(message));
                    }

                    break;
                case MpvEventId.LogMessage when ev.Data != IntPtr.Zero:
                    var log = Marshal.PtrToStructure<MpvEventLogMessage>(ev.Data);
                    Log.Warn($"mpv [{Marshal.PtrToStringUTF8(log.Prefix)}] {Marshal.PtrToStringUTF8(log.Text)?.TrimEnd()}");
                    break;
                case MpvEventId.CommandReply when ev.Error < 0:
                    Log.Warn($"mpv async command failed: {MpvNative.ErrorString(ev.Error)}");
                    break;
            }
        }
    }

    private void HandlePropertyChange(MpvEvent ev)
    {
        if (ev.Data == IntPtr.Zero) return;
        var property = Marshal.PtrToStructure<MpvEventProperty>(ev.Data);

        switch (ev.ReplyUserdata)
        {
            case PropTimePos when property.Format == MpvFormat.Double:
                Volatile.Write(ref _pendingPosition, ReadDouble(property.Data));
                if (Interlocked.Exchange(ref _positionPosted, 1) == 0)
                {
                    Post(() =>
                    {
                        Interlocked.Exchange(ref _positionPosted, 0);
                        PositionChanged?.Invoke(Volatile.Read(ref _pendingPosition));
                    });
                }

                break;
            case PropPause when property.Format == MpvFormat.Flag:
                var paused = Marshal.ReadInt32(property.Data) != 0;
                IsPaused = paused;
                Post(() => PauseChanged?.Invoke(paused));
                break;
            case PropIdle when property.Format == MpvFormat.Flag:
                var idle = Marshal.ReadInt32(property.Data) != 0;
                _idle = idle;
                if (idle) Interlocked.Exchange(ref _idleWaiter, null)?.TrySetResult();
                break;
        }
    }

    private static double ReadDouble(IntPtr ptr) => BitConverter.Int64BitsToDouble(Marshal.ReadInt64(ptr));

    private void Post(Action action)
    {
        if (_disposed) return;
        try
        {
            _dispatcher.BeginInvoke(action);
        }
        catch (InvalidOperationException)
        {
        }
    }
}
