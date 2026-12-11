using System.Text;
using Rawr.Core.Clips;
using Rawr.Core.Import;

namespace Rawr.Core.Tests;

public class ImportTests
{
    private static byte[] Metadata(string? title, string audioTitle = "All Audio", byte favorite = 0x02)
    {
        var data = new List<byte>();
        if (title is not null)
        {
            data.Add(0x57);
            data.AddRange("title"u8.ToArray());
            var bytes = Encoding.UTF8.GetBytes(title);
            if (bytes.Length < 16) data.Add((byte)((bytes.Length << 4) | 0x07));
            else data.AddRange([0xC7, (byte)bytes.Length]);
            data.AddRange(bytes);
        }

        data.AddRange([0xC7, 0x0C]);
        data.AddRange("clipDuration"u8.ToArray());
        data.AddRange([0xC5, 0x02]);
        data.AddRange("13"u8.ToArray());
        data.Add(0x57);
        data.AddRange("title"u8.ToArray());
        data.Add(0x97);
        data.AddRange(Encoding.UTF8.GetBytes(audioTitle));
        data.AddRange("isFavorited"u8.ToArray());
        data.Add(favorite);
        return [.. data];
    }

    [Theory]
    [InlineData("cagó")]
    [InlineData("67")]
    [InlineData("medalla no clipees una")]
    public void TitleOf_ReadsTheClipTitle(string title)
    {
        Assert.Equal(title, MedalImport.TitleOf(Metadata(title)));
    }

    [Fact]
    public void TitleOf_IgnoresAudioTrackTitles()
    {
        Assert.Null(MedalImport.TitleOf(Metadata(null)));
        Assert.Null(MedalImport.TitleOf(Metadata(string.Empty)));
    }

    [Fact]
    public void IsFavorite_ReadsTheFlag()
    {
        Assert.False(MedalImport.IsFavorite(Metadata(null)));
        Assert.True(MedalImport.IsFavorite(Metadata(null, favorite: 0x01)));
    }

    [Theory]
    [InlineData(@"A:\Medal\Clips\Roblox\MedalTVRoblox20261130212714504.mp4", "Roblox")]
    [InlineData(@"A:\Medal\Clips\Fl Studio\MedalTVFlStudio20261130212714504.mp4", "Fl Studio")]
    [InlineData(@"A:\Medal\Edits\MedalTVRoblox20261130212903014-trim-1796085005392.mp4", "Roblox")]
    [InlineData(@"A:\Medal\Edits\MedalTVTheForest20261130212903014-trim-1.mp4", "The Forest")]
    [InlineData(@"A:\Medal\Clips\Screen Recording\MedalTVScreenRecording20261118014445109.mp4", null)]
    [InlineData(@"A:\Medal\Edits\MedalTVScreenRecording20261118014445109-trim-1.mp4", null)]
    public void GameFromPath_UsesTheFolderOrTheFileName(string path, string? game)
    {
        Assert.Equal(game, MedalImport.GameFromPath(path));
    }

    private static byte[] Recorder(string process, string window)
    {
        var data = new List<byte>();
        void Text(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            if (bytes.Length < 16) data.Add((byte)((bytes.Length << 4) | 0x07));
            else data.AddRange([0xC7, (byte)bytes.Length]);
            data.AddRange(bytes);
        }

        Text("captureInfo");
        Text("processName");
        Text("wallpaper64");
        Text("recorder");
        Text("processName");
        Text(process);
        Text("activeWindowTitle");
        Text(window);
        return [.. data];
    }

    [Fact]
    public void ForegroundOf_ReadsTheRecorderProcessAndWindow()
    {
        var foreground = MedalImport.ForegroundOf(Recorder("RobloxPlayerBeta", "Roblox"));
        Assert.Equal(new Foreground("RobloxPlayerBeta", "Roblox"), foreground);
        Assert.Equal(default, MedalImport.ForegroundOf(Metadata("x")));
    }

    [Theory]
    [InlineData("RobloxPlayerBeta", "Roblox", "Roblox")]
    [InlineData("javaw", "Better MC [FABRIC] 1.21.1", "Minecraft")]
    [InlineData("osu!", "osu!  - Someone - Cutest Way", "osu")]
    [InlineData("TheForest", "The Forest", "The Forest")]
    [InlineData("SomeGame", "Minecraft* 26.1.2 - Multiplayer", "Minecraft")]
    [InlineData("chrome", "Roblox Dance Engine - Google Chrome", null)]
    [InlineData("Discord", "@friend - Discord", null)]
    [InlineData("vegas170", "Untitled - VEGAS Pro 17.0", null)]
    public void GameFromForeground_DetectsGames(string process, string window, string? game)
    {
        var known = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Roblox"] = "Roblox", ["Minecraft"] = "Minecraft", ["osu"] = "osu", ["TheForest"] = "The Forest", ["Discord"] = "Discord",
        };
        Assert.Equal(game, MedalImport.GameFromForeground(new Foreground(process, window), known));
    }

    [Fact]
    public void Move_KeepsDateTitleAndGame()
    {
        var root = Directory.CreateTempSubdirectory("rawr-import-").FullName;
        try
        {
            var source = Directory.CreateDirectory(Path.Combine(root, "Medal", "Clips", "Roblox")).FullName;
            var thumbs = Directory.CreateDirectory(Path.Combine(root, "Medal", "Thumbnails")).FullName;
            var target = Path.Combine(root, "Rawr");
            var created = new DateTime(2026, 11, 30, 21, 27, 14);
            var named = Path.Combine(source, "MedalTVRoblox20261130212714504.mp4");
            var plain = Path.Combine(source, "MedalTVRoblox20261130212903014.mp4");
            var thumb = Path.Combine(thumbs, "MedalTVRoblox20261130212714504.jpg");
            File.WriteAllText(named, "a");
            File.WriteAllText(plain, "b");
            File.WriteAllText(thumb, "t");
            ImportedClip[] clips =
            [
                new(named, created, "Roblox", "best play", true, [thumb]),
                new(plain, created.AddMinutes(2), "Roblox", null, false, []),
            ];

            var result = ClipImporter.Move(clips, target, removeLeftovers: true, null, CancellationToken.None);

            Assert.Equal(2, result.Imported);
            var first = Path.Combine(target, "Clips", "Roblox", "best play.mp4");
            var second = Path.Combine(target, "Clips", "Roblox", "rawr-Roblox-202611302129.mp4");
            Assert.True(File.Exists(first));
            Assert.True(File.Exists(second));
            Assert.Equal(created, File.GetCreationTime(first));
            Assert.Equal(ClipSourceKind.Game, ClipSourceStore.Read(first)?.Kind);
            Assert.Equal("Roblox", ClipSourceStore.Read(first)?.Name);
            Assert.False(File.Exists(thumb));
            Assert.False(Directory.Exists(source));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Link_TagsClipsWhereTheyAre()
    {
        var root = Directory.CreateTempSubdirectory("rawr-import-").FullName;
        try
        {
            var clip = Path.Combine(root, "MedalTVRoblox20261130212714504.mp4");
            File.WriteAllText(clip, "a");

            var result = ClipImporter.Link([new ImportedClip(clip, DateTime.Now, "Roblox", "best play", false, [])], null, CancellationToken.None);

            Assert.Equal(1, result.Imported);
            Assert.True(File.Exists(clip));
            Assert.Equal("best play", ClipSourceStore.Read(clip)?.Title);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void FolderImport_UsesSubfoldersAsGames()
    {
        var root = Directory.CreateTempSubdirectory("rawr-import-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "Valorant"));
            File.WriteAllText(Path.Combine(root, "Valorant", "clip.mp4"), "a");
            File.WriteAllText(Path.Combine(root, "loose.mkv"), "b");
            File.WriteAllText(Path.Combine(root, "notes.txt"), "c");

            var scan = FolderImport.Scan(root);

            Assert.Equal(2, scan.Clips.Count);
            Assert.Contains(scan.Clips, c => c.Game == "Valorant");
            Assert.Contains(scan.Clips, c => c.Game is null);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Read_LoadsAMedalStyleDatabase()
    {
        var root = Directory.CreateTempSubdirectory("rawr-import-").FullName;
        try
        {
            var clip = Path.Combine(root, "Clips", "Roblox", "MedalTVRoblox20261130212714504.mp4");
            Directory.CreateDirectory(Path.GetDirectoryName(clip)!);
            File.WriteAllText(clip, "a");
            var database = Path.Combine(root, "medal-1.db");
            using (var db = new SqliteTestDatabase(database))
            {
                db.Execute("CREATE TABLE contents (created_at INTEGER NOT NULL, video_path TEXT, thumbnail_path TEXT, film_reel_path TEXT, storyboard_path TEXT, metadata BLOB NOT NULL)");
                db.Insert(1796085000, clip, Metadata("best play"));
                db.Insert(1796085100, null, Metadata(null));
            }

            var clips = MedalImport.Read(database);

            var only = Assert.Single(clips);
            Assert.Equal("best play", only.Title);
            Assert.Equal("Roblox", only.Game);
            Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1796085000).LocalDateTime, only.Created);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
