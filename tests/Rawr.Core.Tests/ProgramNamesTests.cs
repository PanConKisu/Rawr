using Rawr.Core.Clips;

namespace Rawr.Core.Tests;

public class ProgramNamesTests
{
    [Theory]
    [InlineData("Roblox Game Client", "Roblox", "RobloxPlayerBeta", "Roblox")]
    [InlineData("Roblox Studio", "Roblox", "RobloxStudioBeta", "Roblox Studio")]
    [InlineData("Geometry Dash", "Geometry Dash", "GeometryDash", "Geometry Dash")]
    [InlineData("", "Minecraft", "Minecraft.Windows", "Minecraft")]
    [InlineData(null, null, "game", "game")]
    [InlineData("Discord", "Discord", "Discord", "Discord")]
    public void Picks_TheShortestMeaningfulName(string? description, string? product, string file, string expected) =>
        Assert.Equal(expected, ProgramNames.Pick(description, product, file));
}
