using System.IO.Compression;
using Rawr.Core.Tools;

namespace Rawr.Core.Tests;

public sealed class StreamDeckPluginTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("rawr-streamdeck-test-").FullName;

    private string Plugin => Path.Combine(_root, "installed");

    private string Work => Path.Combine(_root, "work");

    private string PluginExe => Path.Combine(Plugin, StreamDeckPlugin.Executable);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void NotInstalledNeedsNoUpdate()
    {
        Assert.Null(StreamDeckPlugin.InstalledVersion(Plugin));
        Assert.False(StreamDeckPlugin.NeedsUpdate(Plugin, new Version(9, 0, 0)));
    }

    [Theory]
    [InlineData("0.9.29.0", true)]
    [InlineData("0.9.30.0", false)]
    [InlineData("0.10.0.0", false)]
    public void OnlyOlderVersionsNeedAnUpdate(string installed, bool expected)
    {
        Write(Plugin, installed, "old");
        Assert.Equal(expected, StreamDeckPlugin.NeedsUpdate(Plugin, new Version(0, 9, 30)));
    }

    [Fact]
    public void DamagedManifestIsIgnored()
    {
        Directory.CreateDirectory(Plugin);
        File.WriteAllText(Path.Combine(Plugin, "manifest.json"), "{ \"UUID\": ");
        Assert.False(StreamDeckPlugin.NeedsUpdate(Plugin, new Version(0, 9, 30)));
    }

    [Fact]
    public void ReplacesThePluginWhileItsExeIsInUse()
    {
        Write(Plugin, "0.9.29.0", "old");
        var running = new FileStream(PluginExe, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var stopped = 0;

        StreamDeckPlugin.Replace(Package("0.9.30.0"), Plugin, Work, () =>
        {
            stopped++;
            running.Dispose();
        });

        Assert.Equal(1, stopped);
        Assert.Equal(new Version(0, 9, 30, 0), StreamDeckPlugin.InstalledVersion(Plugin));
        Assert.Equal("new", File.ReadAllText(PluginExe));
        Assert.Equal("new", File.ReadAllText(Path.Combine(Plugin, "imgs", "key.png")));
        Assert.False(File.Exists(PluginExe + ".old"));
    }

    [Fact]
    public void KeepsTheOldPluginWhenAFileCannotBeReplaced()
    {
        Write(Plugin, "0.9.29.0", "old");
        var stopped = false;
        using (new FileStream(Path.Combine(Plugin, "manifest.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.ThrowsAny<IOException>(() => StreamDeckPlugin.Replace(Package("0.9.30.0"), Plugin, Work, () => stopped = true));
        }

        Assert.False(stopped);
        Assert.Equal("old", File.ReadAllText(PluginExe));
        Assert.True(StreamDeckPlugin.NeedsUpdate(Plugin, new Version(0, 9, 30)));
    }

    [Fact]
    public void RejectsAnotherPlugin()
    {
        Write(Plugin, "0.9.29.0", "old");
        Assert.Throws<InvalidDataException>(() => StreamDeckPlugin.Replace(Package("0.9.30.0", "com.someone.else"), Plugin, Work, () => { }));
        Assert.Equal("old", File.ReadAllText(PluginExe));
    }

    private string Package(string version, string id = StreamDeckPlugin.Id)
    {
        var source = Path.Combine(_root, "source");
        Write(Path.Combine(source, "com.kiisum.rawr.sdPlugin"), version, "new", id);
        var package = Path.Combine(_root, StreamDeckPlugin.PackageName);
        ZipFile.CreateFromDirectory(source, package);
        return package;
    }

    private static void Write(string folder, string version, string content, string id = StreamDeckPlugin.Id)
    {
        Directory.CreateDirectory(Path.Combine(folder, "imgs"));
        File.WriteAllText(Path.Combine(folder, StreamDeckPlugin.Executable), content);
        File.WriteAllText(Path.Combine(folder, "imgs", "key.png"), content);
        File.WriteAllText(Path.Combine(folder, "manifest.json"), $$"""{ "UUID": "{{id}}", "Version": "{{version}}" }""");
    }
}
