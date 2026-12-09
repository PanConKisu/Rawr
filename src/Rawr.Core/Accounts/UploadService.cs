namespace Rawr.Core.Accounts;

public enum UploadError
{
    NotSignedIn,
    FileMissing,
    Unavailable,
    Network,
}

public sealed record UploadResult(string? Link, UploadError? Error)
{
    public bool Succeeded => Error is null;

    public static UploadResult Success(string? link) => new(link, null);

    public static UploadResult Failure(UploadError error) => new(null, error);
}

public interface IUploadService
{
    Task<UploadResult> UploadAsync(string clipPath, string? account, IProgress<double>? progress = null, CancellationToken ct = default);
}

public sealed class OfflineUploadService : IUploadService
{
    public async Task<UploadResult> UploadAsync(string clipPath, string? account, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        if (account is null) return UploadResult.Failure(UploadError.NotSignedIn);
        if (!File.Exists(clipPath)) return UploadResult.Failure(UploadError.FileMissing);
        await Task.Delay(400, ct).ConfigureAwait(false);
        return UploadResult.Failure(UploadError.Unavailable);
    }
}

public sealed class PreviewUploadService : IUploadService
{
    public async Task<UploadResult> UploadAsync(string clipPath, string? account, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        if (account is null) return UploadResult.Failure(UploadError.NotSignedIn);
        if (!File.Exists(clipPath)) return UploadResult.Failure(UploadError.FileMissing);
        for (var step = 1; step <= 20; step++)
        {
            await Task.Delay(100, ct).ConfigureAwait(false);
            progress?.Report(step / 20.0);
        }

        return UploadResult.Success($"https://rawr.invalid/c/{Guid.NewGuid():N}"[..34]);
    }
}
