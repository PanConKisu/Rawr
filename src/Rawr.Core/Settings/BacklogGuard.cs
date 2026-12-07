namespace Rawr.Core.Settings;

public enum BacklogAction
{
    None,
    Restart,
    Lower,
    Raise,
}

public sealed class BacklogGuard
{
    public const double LimitSeconds = 4;

    public const int ChecksNeeded = 2;

    public const int MaxLevel = 2;

    public static readonly TimeSpan RepeatWindow = TimeSpan.FromMinutes(10);

    public static readonly TimeSpan Recovery = TimeSpan.FromMinutes(30);

    private int _behind;
    private long? _lastAction;

    public int Level { get; private set; }

    public void Reset()
    {
        Level = 0;
        _behind = 0;
        _lastAction = null;
    }

    public BacklogAction Observe(double seconds, long nowMs)
    {
        if (seconds < LimitSeconds)
        {
            _behind = 0;
            if (Level == 0 || _lastAction is not { } since || nowMs - since < Recovery.TotalMilliseconds) return BacklogAction.None;
            Level--;
            _lastAction = nowMs;
            return BacklogAction.Raise;
        }

        if (++_behind < ChecksNeeded) return BacklogAction.None;
        _behind = 0;
        var repeated = _lastAction is { } last && nowMs - last < RepeatWindow.TotalMilliseconds;
        _lastAction = nowMs;
        if (!repeated || Level >= MaxLevel) return BacklogAction.Restart;
        Level++;
        return BacklogAction.Lower;
    }
}
