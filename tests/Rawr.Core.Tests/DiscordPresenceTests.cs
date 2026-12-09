using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Rawr.Core.Discord;

namespace Rawr.Core.Tests;

public class DiscordPresenceTests
{
    [Fact]
    public void Frames_StartWithOpAndLengthInLittleEndian()
    {
        var frame = DiscordPresence.EncodeFrame(DiscordOp.Frame, "{\"a\":\"é\"}");

        Assert.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(frame));
        Assert.Equal(frame.Length - 8, BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(4)));
        Assert.Equal("{\"a\":\"é\"}", Encoding.UTF8.GetString(frame, 8, frame.Length - 8));
    }

    [Fact]
    public void Activity_NamesTheGame_SoDiscordSaysPlayingGameWithRawr()
    {
        var since = new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
        var json = DiscordPresence.ActivityJson(new PresenceInfo("Geometry Dash with Rawr", "Recording · F8 saves a clip", since), 42, "n1");

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal("SET_ACTIVITY", root.GetProperty("cmd").GetString());
        Assert.Equal(42, root.GetProperty("args").GetProperty("pid").GetInt32());
        var activity = root.GetProperty("args").GetProperty("activity");
        Assert.Equal("Geometry Dash with Rawr", activity.GetProperty("name").GetString());
        Assert.Equal("Geometry Dash with Rawr", activity.GetProperty("details").GetString());
        Assert.Equal("Recording · F8 saves a clip", activity.GetProperty("state").GetString());
        Assert.Equal(2, activity.GetProperty("status_display_type").GetInt32());
        Assert.Equal(since.ToUnixTimeSeconds(), activity.GetProperty("timestamps").GetProperty("start").GetInt64());
    }

    [Fact]
    public void Activity_ClearsWithNull_AndFitsDiscordLimits()
    {
        using var cleared = JsonDocument.Parse(DiscordPresence.ActivityJson(null, 1, "n"));
        Assert.Equal(JsonValueKind.Null, cleared.RootElement.GetProperty("args").GetProperty("activity").ValueKind);

        var json = DiscordPresence.ActivityJson(new PresenceInfo(new string('x', 300), "a", DateTimeOffset.UnixEpoch), 1, "n");
        using var doc = JsonDocument.Parse(json);
        var activity = doc.RootElement.GetProperty("args").GetProperty("activity");
        Assert.Equal(128, activity.GetProperty("name").GetString()!.Length);
        Assert.Equal(2, activity.GetProperty("state").GetString()!.Length);
    }

    [Fact]
    public void WithoutAClientId_ItStaysOff()
    {
        using var presence = new DiscordPresence("  ");
        Assert.False(presence.IsConfigured);
    }
}
