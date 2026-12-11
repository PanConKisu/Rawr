using Rawr.Core.Clips;

namespace Rawr.Core.Tests;

public class ClipFoldersTests
{
    [Fact]
    public void Sources_GetTheirOwnFolder()
    {
        Assert.Equal(Path.Combine("R", "Clips", "Geometry Dash"), ClipFolders.ForSource("R", new ClipSource(ClipSourceKind.Game, "Geometry Dash")));
        Assert.Equal(Path.Combine("R", "Clips", "Screen Recording"), ClipFolders.ForSource("R", new ClipSource(ClipSourceKind.Screen, "1 + 2")));
        Assert.Equal(Path.Combine("R", "Clips", "Screen Recording"), ClipFolders.ForSource("R", null));
        Assert.Equal("ab", ClipFolders.FolderName(new ClipSource(ClipSourceKind.Window, "a:b?.")));
        Assert.Equal("Other", ClipFolders.FolderName(new ClipSource(ClipSourceKind.Game, "<>")));
    }

    [Fact]
    public void Organize_MovesOnlyRawrClips()
    {
        var root = Directory.CreateTempSubdirectory("rawr-folders-").FullName;
        try
        {
            string Make(string name)
            {
                var path = Path.Combine(root, name);
                File.WriteAllText(path, "x");
                return path;
            }

            var tagged = Make("best play.mp4");
            ClipSourceStore.Write(tagged, new ClipSource(ClipSourceKind.Game, "Roblox"));
            var desktop = Make("rawr-Desktop-202612091200.mp4");
            var game = Make("rawr-VALORANT-202612091201-2.mp4");
            var edited = Make("rawr-VALORANT-202612091201 (editado).mp4");
            var personal = Make("holiday.mp4");
            Make(".rawr-Long-202612091200-1.rawr-raw.mp4");

            var moved = ClipFolders.Organize(root, ["edited", "editado"]);

            Assert.Equal(Path.Combine(root, "Clips", "Roblox", "best play.mp4"), moved[tagged]);
            Assert.Equal("Roblox", ClipSourceStore.Read(moved[tagged])?.Name);
            Assert.Equal(Path.Combine(root, "Clips", "Screen Recording", "rawr-Desktop-202612091200.mp4"), moved[desktop]);
            Assert.Equal(Path.Combine(root, "Clips", "VALORANT", "rawr-VALORANT-202612091201-2.mp4"), moved[game]);
            Assert.Equal(Path.Combine(root, "Edits", "rawr-VALORANT-202612091201 (editado).mp4"), moved[edited]);
            Assert.True(File.Exists(personal));
            Assert.Equal(4, moved.Count);
            Assert.Empty(ClipFolders.Organize(root, ["edited"]));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
