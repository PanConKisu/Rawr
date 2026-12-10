using System.Text;
using System.Text.Json;
using Rawr.Core.Discord;

namespace Rawr.Core.Tests;

public class DiscordGameIconsTests
{
    private const string Detectable = """
        [
          {"id":"1","name":"Geometry Dash","icon_hash":"gd","executables":[{"os":"win32","name":"geometrydash.exe","is_launcher":false},{"os":"darwin","name":"Geometry Dash.app"}]},
          {"id":"2","name":"Minecraft","icon_hash":"mc","executables":[{"os":"win32","name":">javaw.exe"},{"os":"win32","name":"content/minecraft.exe"}]},
          {"id":"3","name":"Launcher","icon_hash":"l","executables":[{"os":"win32","name":"launcher.exe","is_launcher":true}]},
          {"id":"4","name":"No icon","icon_hash":null,"executables":[{"os":"win32","name":"plain.exe"}]}
        ]
        """;

    [Fact]
    public void Parse_KeepsWindowsGameExecutablesWithIcons()
    {
        using var doc = JsonDocument.Parse(Detectable);
        var map = DiscordGameIcons.ParseDetectable(doc.RootElement);

        Assert.Equal("https://cdn.discordapp.com/app-icons/1/gd.png?size=512", map["geometrydash.exe"]);
        Assert.Equal("https://cdn.discordapp.com/app-icons/2/mc.png?size=512", map["content/minecraft.exe"]);
        Assert.Equal(2, map.Count);
    }

    [Fact]
    public async Task Find_MatchesByFileNameOrPathEnding()
    {
        var cache = Path.Combine(Path.GetTempPath(), $"rawr-icons-{Guid.NewGuid():N}.json");
        var icons = new DiscordGameIcons(cache, "99", (url, _) => Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(
            url.Contains("detectable") ? Detectable : """{"id":"99","icon":"star"}"""))));
        try
        {
            await icons.LoadAsync();

            Assert.Equal("https://cdn.discordapp.com/app-icons/1/gd.png?size=512", icons.Find(@"C:\Games\Geometry Dash\GeometryDash.exe"));
            Assert.Equal("https://cdn.discordapp.com/app-icons/2/mc.png?size=512", icons.Find(@"D:\Minecraft\Content\Minecraft.exe"));
            Assert.Null(icons.Find(@"C:\Tools\minecraft.exe"));
            Assert.Equal("https://cdn.discordapp.com/app-icons/99/star.png?size=512", icons.AppIcon);

            var cached = new DiscordGameIcons(cache, "99", (_, _) => throw new HttpRequestException("offline"));
            await cached.LoadAsync();
            Assert.NotNull(cached.Find(@"C:\x\geometrydash.exe"));
        }
        finally
        {
            File.Delete(cache);
        }
    }

    [Fact]
    public void Activity_ShowsTheGameLargeAndRawrSmall()
    {
        var info = new PresenceInfo("GD with Rawr", "Recording", DateTimeOffset.UnixEpoch)
        {
            GameName = "Geometry Dash",
            GameIcon = "https://game.png",
            AppIcon = "https://rawr.png",
        };
        using var doc = JsonDocument.Parse(DiscordPresence.ActivityJson(info, 1, "n"));
        var assets = doc.RootElement.GetProperty("args").GetProperty("activity").GetProperty("assets");

        Assert.Equal("https://game.png", assets.GetProperty("large_image").GetString());
        Assert.Equal("Geometry Dash", assets.GetProperty("large_text").GetString());
        Assert.Equal("https://rawr.png", assets.GetProperty("small_image").GetString());

        using var noGame = JsonDocument.Parse(DiscordPresence.ActivityJson(info with { GameIcon = null }, 1, "n"));
        var fallback = noGame.RootElement.GetProperty("args").GetProperty("activity").GetProperty("assets");
        Assert.Equal("https://rawr.png", fallback.GetProperty("large_image").GetString());
        Assert.False(fallback.TryGetProperty("small_image", out _));
    }
}
