using Rawr.Core.Settings;

namespace Rawr.Core.Tests;

public class BacklogGuardTests
{
    private const long Minute = 60_000;

    private static BacklogAction Behind(BacklogGuard guard, long now)
    {
        Assert.Equal(BacklogAction.None, guard.Observe(10, now));
        return guard.Observe(10, now + 5_000);
    }

    [Fact]
    public void ASingleSpikeIsIgnored()
    {
        var guard = new BacklogGuard();

        Assert.Equal(BacklogAction.None, guard.Observe(10, 0));
        Assert.Equal(BacklogAction.None, guard.Observe(0.2, 5_000));
        Assert.Equal(BacklogAction.None, guard.Observe(10, 10_000));
    }

    [Fact]
    public void RestartsFirstThenLowersWhenItHappensAgain()
    {
        var guard = new BacklogGuard();

        Assert.Equal(BacklogAction.Restart, Behind(guard, 0));
        Assert.Equal(BacklogAction.Lower, Behind(guard, Minute));
        Assert.Equal(BacklogAction.Lower, Behind(guard, 2 * Minute));
        Assert.Equal(BacklogAction.Restart, Behind(guard, 3 * Minute));
        Assert.Equal(BacklogGuard.MaxLevel, guard.Level);
    }

    [Fact]
    public void GoesBackUpAfterAQuietStretch()
    {
        var guard = new BacklogGuard();
        Behind(guard, 0);
        Behind(guard, Minute);

        Assert.Equal(BacklogAction.None, guard.Observe(0, 20 * Minute));
        Assert.Equal(BacklogAction.Raise, guard.Observe(0, 40 * Minute));
        Assert.Equal(0, guard.Level);
    }

    [Fact]
    public void ReliefHalvesTheFrameRateBeforeTheResolution()
    {
        var settings = new RecorderSettings { Fps = 60, Resolution = RecordingResolution.P1080 };

        var first = AdaptiveQuality.Relief(settings, 1080, 1);
        var second = AdaptiveQuality.Relief(settings, 1080, 2);

        Assert.Equal((30, 1080), (first.Fps, AdaptiveQuality.EffectiveHeight(first, 1080)));
        Assert.Equal((30, 720), (second.Fps, AdaptiveQuality.EffectiveHeight(second, 1080)));
        Assert.Equal(60, settings.Fps);
    }
}
