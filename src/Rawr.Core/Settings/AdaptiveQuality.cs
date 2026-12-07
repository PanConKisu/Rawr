namespace Rawr.Core.Settings;

public static class AdaptiveQuality
{
    private static readonly int[] StepHeights = [1440, 1080, 720];

    public static IReadOnlyList<RecorderSettings> Ladder(RecorderSettings settings, int nativeHeight)
    {
        var rungs = new List<RecorderSettings> { settings };
        Func<RecorderSettings, RecorderSettings?>[] steps =
        [
            LighterQuality,
            s => LowerResolution(s, nativeHeight),
            HalfFps,
            s => LowerResolution(s, nativeHeight),
            LighterQuality,
        ];

        var current = settings;
        foreach (var step in steps)
        {
            if (step(current) is not { } next) continue;
            rungs.Add(next);
            current = next;
        }

        return rungs;
    }

    public static RecorderSettings Relief(RecorderSettings settings, int nativeHeight, int level)
    {
        var current = settings;
        for (var i = 0; i < level; i++) current = HalfFps(current) ?? LowerResolution(current, nativeHeight) ?? current;
        return current;
    }

    public static int EffectiveHeight(RecorderSettings settings, int nativeHeight) =>
        settings.TargetHeight > 0 && settings.TargetHeight < nativeHeight ? settings.TargetHeight : nativeHeight;

    private static RecorderSettings? LighterQuality(RecorderSettings settings)
    {
        RecordingQuality? lighter = settings.Quality switch
        {
            RecordingQuality.High => RecordingQuality.Normal,
            RecordingQuality.Normal => RecordingQuality.Light,
            _ => null,
        };
        if (lighter is null) return null;
        var copy = settings.Clone();
        copy.Quality = lighter.Value;
        return copy;
    }

    private static RecorderSettings? LowerResolution(RecorderSettings settings, int nativeHeight)
    {
        var current = EffectiveHeight(settings, nativeHeight);
        var target = StepHeights.FirstOrDefault(height => height < current);
        if (target == 0) return null;
        var copy = settings.Clone();
        copy.Resolution = target switch
        {
            1440 => RecordingResolution.P1440,
            1080 => RecordingResolution.P1080,
            _ => RecordingResolution.P720,
        };
        return copy;
    }

    private static RecorderSettings? HalfFps(RecorderSettings settings)
    {
        if (settings.Fps <= 30) return null;
        var copy = settings.Clone();
        copy.Fps = 30;
        return copy;
    }
}

public readonly record struct LoadSample(double RenderLag, double EncodeLag, double Cpu, double Memory, bool CpuEncoder)
{
    public const double LagLimit = 0.02;

    public const double CpuLimit = 0.9;

    public const double MemoryLimit = 0.92;

    public bool IsStrained =>
        RenderLag > LagLimit || EncodeLag > LagLimit || Memory >= MemoryLimit || (CpuEncoder && Cpu >= CpuLimit);
}

public enum QualityChange
{
    None,
    Lowered,
    Raised,
}

public sealed class QualityGovernor
{
    public const int Window = 10;

    public const int StrainedToLower = 8;

    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(45);

    public static readonly TimeSpan BaseCalm = TimeSpan.FromMinutes(10);

    public static readonly TimeSpan MaxCalm = TimeSpan.FromHours(1);

    private readonly Queue<bool> _recent = new();
    private long? _lastChange;
    private long? _lastStrain;
    private long? _lastRaise;
    private TimeSpan _calm = BaseCalm;

    public int Level { get; private set; }

    public int MaxLevel { get; set; }

    public TimeSpan CalmNeeded => _calm;

    public void Reset()
    {
        Level = 0;
        _recent.Clear();
        _lastChange = null;
        _lastStrain = null;
        _lastRaise = null;
        _calm = BaseCalm;
    }

    public QualityChange Observe(LoadSample sample, long nowMs, bool canChange = true)
    {
        var strained = sample.IsStrained;
        _recent.Enqueue(strained);
        if (_recent.Count > Window) _recent.Dequeue();
        if (strained) _lastStrain = nowMs;
        Level = Math.Clamp(Level, 0, Math.Max(0, MaxLevel));

        if (!canChange || (_lastChange is { } changed && nowMs - changed < Settle.TotalMilliseconds)) return QualityChange.None;

        if (Level < MaxLevel && _recent.Count == Window && _recent.Count(s => s) >= StrainedToLower)
        {
            if (_lastRaise is { } raised && nowMs - raised < BaseCalm.TotalMilliseconds)
            {
                _calm = TimeSpan.FromTicks(Math.Min(_calm.Ticks * 2, MaxCalm.Ticks));
            }

            Level++;
            MarkChanged(nowMs);
            return QualityChange.Lowered;
        }

        if (Level > 0 && _lastChange is { } last && nowMs - Math.Max(last, _lastStrain ?? long.MinValue) >= _calm.TotalMilliseconds)
        {
            Level--;
            _lastRaise = nowMs;
            MarkChanged(nowMs);
            return QualityChange.Raised;
        }

        return QualityChange.None;
    }

    private void MarkChanged(long nowMs)
    {
        _lastChange = nowMs;
        _recent.Clear();
    }
}
