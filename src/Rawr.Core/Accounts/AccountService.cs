namespace Rawr.Core.Accounts;

public enum SignInError
{
    MissingFields,
    InvalidCredentials,
    Unavailable,
    Network,
}

public sealed record SignInResult(string? DisplayName, SignInError? Error)
{
    public bool Succeeded => Error is null && DisplayName is not null;

    public static SignInResult Success(string displayName) => new(displayName, null);

    public static SignInResult Failure(SignInError error) => new(null, error);
}

public interface IAccountService
{
    Task<SignInResult> SignInAsync(string username, string password, CancellationToken ct = default);
}

public static class AccountInput
{
    public static string CleanUsername(string? username) => (username ?? string.Empty).Trim();

    public static SignInError? Validate(string? username, string? password) =>
        CleanUsername(username).Length == 0 || string.IsNullOrEmpty(password) ? SignInError.MissingFields : null;
}

public sealed class OfflineAccountService : IAccountService
{
    public async Task<SignInResult> SignInAsync(string username, string password, CancellationToken ct = default)
    {
        if (AccountInput.Validate(username, password) is { } invalid) return SignInResult.Failure(invalid);
        await Task.Delay(600, ct).ConfigureAwait(false);
        return SignInResult.Failure(SignInError.Unavailable);
    }
}

public sealed class PreviewAccountService : IAccountService
{
    public async Task<SignInResult> SignInAsync(string username, string password, CancellationToken ct = default)
    {
        if (AccountInput.Validate(username, password) is { } invalid) return SignInResult.Failure(invalid);
        await Task.Delay(600, ct).ConfigureAwait(false);
        return SignInResult.Success(AccountInput.CleanUsername(username));
    }
}
