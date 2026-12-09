using Rawr.Core.Accounts;

namespace Rawr.Core.Tests;

public class UploadTests
{
    [Fact]
    public async Task SignedOut_CannotUpload()
    {
        var result = await new OfflineUploadService().UploadAsync("C:\\clip.mp4", account: null);

        Assert.Equal(UploadError.NotSignedIn, result.Error);
    }

    [Fact]
    public async Task MissingFile_IsReported()
    {
        var result = await new OfflineUploadService().UploadAsync(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".mp4"), "games");

        Assert.Equal(UploadError.FileMissing, result.Error);
    }

    [Fact]
    public async Task Offline_SaysUploadingIsNotAvailableYet()
    {
        var clip = Path.GetTempFileName();
        try
        {
            var result = await new OfflineUploadService().UploadAsync(clip, "games");

            Assert.Equal(UploadError.Unavailable, result.Error);
        }
        finally
        {
            File.Delete(clip);
        }
    }

    [Fact]
    public async Task Preview_ReportsProgressUpToDone_AndReturnsALink()
    {
        var clip = Path.GetTempFileName();
        var reported = new List<double>();
        try
        {
            var result = await new PreviewUploadService().UploadAsync(clip, "games", new SyncProgress(reported.Add));

            Assert.True(result.Succeeded);
            Assert.StartsWith("https://rawr.invalid/c/", result.Link);
            Assert.Equal(1.0, reported[^1]);
            Assert.True(reported.SequenceEqual(reported.Order()));
        }
        finally
        {
            File.Delete(clip);
        }
    }

    private sealed class SyncProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
